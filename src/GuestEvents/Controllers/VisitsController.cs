using GuestEvents.Data;
using GuestEvents.Models;
using GuestEvents.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GuestEvents.Controllers;

/// <summary>
/// External visits: staff request a bus to take students off campus.
/// Who approves, who confirms the bus and who gets the emails is configured in Settings > External visits.
/// </summary>
[Authorize(Policy = "EventsUser")]
public class VisitsController : AppController
{
    private readonly AppDb _db;
    private readonly MailService _mail;
    private readonly SettingsService _settings;
    private readonly WorkflowService _wf;
    private readonly FlowService _flow;
    private readonly DepartmentService _dept;
    private readonly ApprovalChain _chain;
    private readonly KpiPicker _kpi;
    public VisitsController(AppDb db, MailService mail, SettingsService settings, WorkflowService wf, KpiPicker kpi, DepartmentService dept, ApprovalChain chain, FlowService flow) { _flow = flow; _dept = dept; _chain = chain; _kpi = kpi; _db = db; _mail = mail; _settings = settings; _wf = wf; }

    public async Task<IActionResult> Index()
    {
        var s = await _settings.AllAsync();
        var ctx = await _chain.RoutingAsync();
        var cv = await ChainViewAsync();
        var all = await _db.Visits.AsNoTracking().Where(v => v.Status != VisitStatus.Draft || v.RequesterUsername == Username).OrderByDescending(v => v.Date).ToListAsync();
        return View(all.Where(v => CanSee(s, ctx, cv, v)).ToList());
    }

    /// <summary>The visit approval chain (when Admin set one up) and the visits this person already voted on.</summary>
    private async Task<(List<ApprovalStep> steps, HashSet<int> voted)> ChainViewAsync()
    {
        var steps = await _chain.StepsAsync(true, Flows.Visit);
        if (steps.Count == 0) return (steps, new());
        var me = Username.ToLower();
        var voted = (await _db.FlowDecisions.AsNoTracking().Where(d => d.Flow == Flows.Visit && d.ApproverUsername.ToLower() == me).Select(d => d.RequestId).ToListAsync()).ToHashSet();
        return (steps, voted);
    }

    /// <summary>Own visits; Admin and bus coordinators see every submitted one; deciders see the submitted visits they may decide (their department's, or all when no department routing applies). With a Visit chain, the people of its steps (and those who already voted) see them.</summary>
    private bool CanSee(Dictionary<string, string> s, RoutingContext? ctx, (List<ApprovalStep> steps, HashSet<int> voted) cv, ExternalVisit v)
    {
        if (v.RequesterUsername == Username) return true;
        if (v.Status == VisitStatus.Draft) return false;
        if (IsAdmin || SettingsService.IsVisitBusUser(s, User)) return true;
        if (cv.steps.Count == 0) return HodRouting.CanDecideVisit(s, ctx, v.DepartmentId, v.RequesterUsername, User);
        return cv.voted.Contains(v.Id) || cv.steps.Any(st => ApprovalChain.IsEligibleFor(v.DepartmentId, v.RequesterUsername, st, User, ctx));
    }

    public async Task<IActionResult> Details(int id)
    {
        var s = await _settings.AllAsync();
        var v = await _db.Visits.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
        var ctx = await _chain.RoutingAsync();
        var cv = await ChainViewAsync();
        if (v == null || !CanSee(s, ctx, cv, v)) return NotFound();
        ViewBag.Routing = ctx;
        if (cv.steps.Count > 0)
        {
            var cur = ApprovalChain.Current(v.CurrentStepId, cv.steps);
            ViewBag.CanDecide = v.Status == VisitStatus.Submitted && await _flow.CanDecideAsync(Flows.Visit, v, User, ctx);
            ViewBag.ChainStep = v.Status == VisitStatus.Submitted ? cur : null;
            ViewBag.ChainWaiting = cur == null ? null : ApprovalChain.WaitingFor(v.DepartmentId, v.RequesterUsername, cur, ctx);
            ViewBag.ChainCount = cv.steps.Count;
        }
        else ViewBag.CanDecide = v.Status == VisitStatus.Submitted && HodRouting.CanDecideVisit(s, ctx, v.DepartmentId, v.RequesterUsername, User);
        ViewBag.CanConfirm = v.Status == VisitStatus.Approved && SettingsService.IsVisitBusUser(s, User);
        return View(v);
    }

    [Authorize(Policy = "Requester")]
    public async Task<IActionResult> Create() { await PutChoice(); return View("Edit", new ExternalVisit { Date = DateTime.Today.AddDays(7) }); }

    /// <summary>Gives the form the department choice (dropdown or the resolved department).</summary>
    private async Task<DepartmentService.FormChoice> PutChoice()
    {
        var c = await _dept.FormChoiceAsync(User, await _settings.AllAsync());
        ViewBag.DeptChoice = c;
        return c;
    }

    [Authorize(Policy = "Requester")]
    public async Task<IActionResult> Edit(int id)
    {
        var v = await _db.Visits.FindAsync(id);
        if (v == null || !CanEdit(v)) return NotFound();
        await PutChoice();
        return View(v);
    }

    [Authorize(Policy = "Requester"), HttpPost]
    public async Task<IActionResult> Save(ExternalVisit m, string submitAction, int? departmentId)
    {
        ExternalVisit v;
        if (m.Id == 0)
        {
            v = new ExternalVisit { RequesterUsername = Username, RequesterName = DisplayName, RequesterDepartment = Department, RequesterEmail = UserEmail };
            _db.Visits.Add(v);
        }
        else
        {
            v = (await _db.Visits.FindAsync(m.Id))!;
            if (v == null || !CanEdit(v)) return NotFound();
        }
        ModelState.Remove("submitAction");
        if (m.ReturnTime <= m.DepartureTime) ModelState.AddModelError(nameof(m.ReturnTime), "Return time must be after departure time.");
        if (submitAction == "submit") await CheckNotice(m);
        var choice = await PutChoice();
        var deptId = DepartmentService.Pick(choice, departmentId, m.Id == 0 ? null : v.DepartmentId);
        if (choice.Show && deptId == null) ModelState.AddModelError("departmentId", "Choose the department.");
        if (!ModelState.IsValid) { if (m.Id == 0) _db.Entry(v).State = EntityState.Detached; return View("Edit", m); }
        v.DepartmentId = deptId;
        if (deptId != null && string.IsNullOrWhiteSpace(v.RequesterDepartment)) v.RequesterDepartment = choice.Options.FirstOrDefault(d => d.Id == deptId)?.NameEn;

        v.Name = m.Name; v.Destination = m.Destination; v.DestinationAddress = m.DestinationAddress; v.Purpose = m.Purpose;
        v.Date = m.Date.Date; v.DepartureTime = m.DepartureTime; v.ReturnTime = m.ReturnTime; v.PickupLocation = m.PickupLocation;
        v.KpiId = m.KpiId; v.KpiLabel = await _kpi.LabelAsync(m.KpiId);
        v.Grade = m.Grade; v.StudentCount = m.StudentCount; v.StaffCount = m.StaffCount;
        v.SupervisorName = m.SupervisorName; v.SupervisorPhone = m.SupervisorPhone; v.Notes = m.Notes;
        await _db.SaveChangesAsync();
        if (submitAction == "submit") await DoSubmit(v);
        else await _wf.Audit(Username, "SaveVisitDraft", $"Visit {v.Id}");
        return RedirectToAction(nameof(Details), new { id = v.Id });
    }

    [Authorize(Policy = "Requester"), HttpPost]
    public async Task<IActionResult> Submit(int id)
    {
        var v = await _db.Visits.FindAsync(id);
        if (v == null || !CanEdit(v)) return NotFound();
        if (v.DepartmentId == null && await _dept.ResolveAsync(User) is { } rd) { v.DepartmentId = rd.Id; await _db.SaveChangesAsync(); }
        await CheckNotice(v);
        if (!ModelState.IsValid) { TempData["Error"] = string.Join(" ", ModelState.Values.SelectMany(x => x.Errors).Select(e => e.ErrorMessage)); return RedirectToAction(nameof(Details), new { id }); }
        await DoSubmit(v);
        return RedirectToAction(nameof(Details), new { id });
    }

    // Approver decision (people chosen in Settings)
    [HttpPost]
    public async Task<IActionResult> Decide(int id, string decision, string? comment)
    {
        var s = await _settings.AllAsync();
        var v = await _db.Visits.FindAsync(id);
        if (v == null || v.Status != VisitStatus.Submitted) return NotFound();
        var reject = decision == "reject";
        if (await _flow.HasChainAsync(Flows.Visit))
        {
            if (!await _flow.CanDecideAsync(Flows.Visit, v, User)) return Forbid();
            if (reject && string.IsNullOrWhiteSpace(comment)) { TempData["Error"] = "CommentRequired"; return RedirectToAction(nameof(Details), new { id }); }
            await _flow.DecideAsync(Flows.Visit, v, User, DisplayName, !reject, comment?.Trim());
            return RedirectToAction(nameof(Details), new { id });
        }
        if (!HodRouting.CanDecideVisit(s, await _chain.RoutingAsync(), v.DepartmentId, v.RequesterUsername, User)) return Forbid();
        if (reject && string.IsNullOrWhiteSpace(comment)) { TempData["Error"] = "CommentRequired"; return RedirectToAction(nameof(Details), new { id }); }
        v.Status = reject ? VisitStatus.Rejected : VisitStatus.Approved;
        v.DecisionBy = DisplayName; v.DecisionComment = comment?.Trim(); v.DecidedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        await _wf.Audit(Username, reject ? "RejectVisit" : "ApproveVisit", $"Visit {id}" + (reject ? $": {comment}" : ""));

        var link = $"{_wf.InternalBase}/Visits/Details/{v.Id}";
        if (SettingsService.Bool(s, "VisitNotifyRequester") && !string.IsNullOrEmpty(v.RequesterEmail))
            await _mail.SendAsync(null, new[] { v.RequesterEmail }, null, $"External visit {(reject ? "rejected" : "approved")}: {v.Name}",
                reject ? $"Your external visit request \"{v.Name}\" was rejected by {DisplayName}.\nReason: {comment}\n{link}"
                       : $"Your external visit request \"{v.Name}\" was approved by {DisplayName}. The bus will now be confirmed.\n{link}");
        if (!reject) await SendBusRequest(v, s, $"Approved by: {DisplayName}");
        return RedirectToAction(nameof(Details), new { id });
    }

    // Bus coordinator confirms the bus
    [HttpPost]
    public async Task<IActionResult> ConfirmBus(int id, string? busDetails)
    {
        var s = await _settings.AllAsync();
        if (!SettingsService.IsVisitBusUser(s, User)) return Forbid();
        var v = await _db.Visits.FindAsync(id);
        if (v == null || v.Status != VisitStatus.Approved) return NotFound();
        v.Status = VisitStatus.BusConfirmed; v.BusDetails = busDetails?.Trim();
        await _db.SaveChangesAsync();
        await _wf.Audit(Username, "ConfirmBus", $"Visit {id}");
        if (SettingsService.Bool(s, "VisitNotifyRequester") && !string.IsNullOrEmpty(v.RequesterEmail))
            await _mail.SendAsync(null, new[] { v.RequesterEmail }, null, $"Bus confirmed: {v.Name}",
                $"The bus for \"{v.Name}\" on {v.Date:yyyy-MM-dd} at {v.DepartureTime:hh\\:mm} is confirmed.\nBus details: {v.BusDetails}\n{_wf.InternalBase}/Visits/Details/{v.Id}");
        return RedirectToAction(nameof(Details), new { id });
    }

    private async Task DoSubmit(ExternalVisit v)
    {
        var s = await _settings.AllAsync();
        v.Status = VisitStatus.Submitted; v.SubmittedAt = DateTime.UtcNow;
        v.DecisionBy = null; v.DecisionComment = null; v.DecidedAt = null;
        var auto = !SettingsService.Bool(s, "VisitApprovalRequired");
        if (auto) { v.Status = VisitStatus.Approved; v.DecisionBy = "(no approval required)"; v.DecidedAt = DateTime.UtcNow; }
        await _db.SaveChangesAsync();
        await _wf.Audit(Username, "SubmitVisit", $"Visit {v.Id}");
        if (auto) { await SendBusRequest(v, s, "Approval is not required."); return; }
        if (await _flow.HasChainAsync(Flows.Visit)) { await _flow.StartAsync(Flows.Visit, v); return; }   // Admin's visit approval chain

        var ctx = await _chain.RoutingAsync();
        var deptMail = HodRouting.HodsOfDepartment(v.DepartmentId, v.RequesterUsername, ctx)
            .Select(h => !string.IsNullOrWhiteSpace(h.Email) ? h.Email! : h.Username.Contains('@') ? h.Username : "").Where(x => x != "").ToList();
        var to = MailService.Split(s["VisitApproverEmail"]);
        if (deptMail.Count > 0) to = deptMail.Concat(to).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        else if (to.Count == 0) to = new List<string> { !string.IsNullOrWhiteSpace(s["HodEmail"]) ? s["HodEmail"] : s["AdminMailbox"] };
        await _mail.SendAsync(null, to, null, $"External visit awaiting approval: {v.Name}", VisitSummary(v) + $"\n{_wf.InternalBase}/Visits/Details/{v.Id}");
    }

    private Task SendBusRequest(ExternalVisit v, Dictionary<string, string> s, string note)
    {
        var to = MailService.Split(s["VisitBusEmail"]);
        if (to.Count == 0) to = new[] { s["AdminMailbox"] }.Concat(MailService.Split(s["AdminExtraTo"])).ToList();
        return _mail.SendAsync(null, to, MailService.Split(s["VisitBusCc"]), $"Bus request: {v.Name} ({v.Date:yyyy-MM-dd})",
            VisitSummary(v) + $"\n{note}\nConfirm the bus: {_wf.InternalBase}/Visits/Details/{v.Id}");
    }

    private async Task CheckNotice(ExternalVisit v)
    {
        var min = SettingsService.Int(await _settings.AllAsync(), "VisitMinDaysAhead");
        if (v.Date.Date < DateTime.Today) ModelState.AddModelError("Date", "The visit date cannot be in the past.");
        else if (min > 0 && (v.Date.Date - DateTime.Today).TotalDays < min) ModelState.AddModelError("Date", $"A visit must be submitted at least {min} day(s) before the trip.");
    }

    private string VisitSummary(ExternalVisit v) =>
        $"External visit \"{v.Name}\" to {v.Destination}\nDate: {v.Date:yyyy-MM-dd}, depart {v.DepartureTime:hh\\:mm} from {v.PickupLocation}, return {v.ReturnTime:hh\\:mm}\n" +
        $"Students: {v.StudentCount}{(string.IsNullOrWhiteSpace(v.Grade) ? "" : " (" + v.Grade + ")")}, accompanying staff: {v.StaffCount}\n" +
        $"Supervisor: {v.SupervisorName} {v.SupervisorPhone}\nRequested by: {v.RequesterName}";

    private bool CanEdit(ExternalVisit v) => v.RequesterUsername == Username && (v.Status == VisitStatus.Draft || v.Status == VisitStatus.Rejected);
}
