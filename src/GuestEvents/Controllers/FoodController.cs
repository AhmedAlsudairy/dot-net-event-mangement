using GuestEvents.Data;
using GuestEvents.Models;
using GuestEvents.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GuestEvents.Controllers;

[Authorize(Policy = "EventsUser")]
public class FoodController : AppController
{
    private readonly AppDb _db;
    private readonly MailService _mail;
    private readonly SettingsService _settings;
    private readonly WorkflowService _wf;
    private readonly FlowService _flow;
    private readonly ApprovalChain _chain;
    public FoodController(AppDb db, MailService mail, SettingsService settings, WorkflowService wf, FlowService flow, ApprovalChain chain) { _flow = flow; _chain = chain; _db = db; _mail = mail; _settings = settings; _wf = wf; }

    [Authorize(Policy = "Requester")]
    public async Task<IActionResult> Create(int eventId)
    {
        var e = await Owned(eventId);
        if (e == null) return NotFound();
        return View(new FoodRequest { EventRequestId = e.Id, People = e.ExpectedAttendees, Location = e.Venue, DeliveryTime = e.StartTime.Add(TimeSpan.FromMinutes(-30)) });
    }

    [Authorize(Policy = "Requester"), HttpPost]
    public async Task<IActionResult> Create(FoodRequest m)
    {
        var e = await Owned(m.EventRequestId);
        if (e == null) return NotFound();
        ModelState.Remove("EventRequest");
        if (!ModelState.IsValid) return View(m);
        m.Status = FoodStatus.Submitted; m.RequestedBy = DisplayName; m.CreatedAt = DateTime.UtcNow; m.Id = 0; m.RequesterUsername = e.RequesterUsername; m.DepartmentId = e.DepartmentId; m.CurrentStepId = null;
        _db.FoodRequests.Add(m);
        await _db.SaveChangesAsync();

        if (await _flow.HasChainAsync(Flows.Food))
        {
            // Admin set up an approval chain for food requests: the people of its first step decide; the admin mailbox is told once it is confirmed
            await _wf.Audit(Username, "FoodRequest", $"Event {e.Id}");
            m.EventRequest = e;
            await _flow.StartAsync(Flows.Food, m);
            return RedirectToAction("Details", "Events", new { id = e.Id });
        }
        var s = await _settings.AllAsync();
        var to = new[] { s["AdminMailbox"] }.Concat(MailService.Split(s["AdminExtraTo"]));
        var body = $"Food request for \"{e.Name}\" ({e.Date:yyyy-MM-dd}{(e.IsMultiDay ? " - " + e.LastDate.ToString("yyyy-MM-dd") : "")}, {e.Venue})\nPeople: {m.People}\nMeal: {m.Meal}\nDelivery: {m.DeliveryTime:hh\\:mm} at {m.Location}\nNotes: {m.Notes}\nRequested by: {DisplayName}\n{_wf.InternalBase}/Food";
        await _mail.SendAsync(e.Id, to, MailService.Split(s["AdminCc"]), $"Food request: {e.Name}", body);
        await _wf.Audit(Username, "FoodRequest", $"Event {e.Id}");
        return RedirectToAction("Details", "Events", new { id = e.Id });
    }

    // Admin: list and confirm / reject
    // Admin sees every request. With an approval chain for food, its approvers see the requests waiting for them.
    public async Task<IActionResult> Index()
    {
        var all = await _db.FoodRequests.Include(f => f.EventRequest).AsNoTracking().OrderByDescending(f => f.CreatedAt).ToListAsync();
        if (IsAdmin) { ViewBag.Mine = new HashSet<int>(); return View(all); }
        var mine = (await _flow.PendingForAsync<FoodRequest>(Flows.Food, User)).Select(f => f.Id).ToHashSet();
        if (mine.Count == 0 && !await IsFoodApprover()) return Forbid();
        ViewBag.Mine = mine;
        return View(all.Where(f => mine.Contains(f.Id)).ToList());
    }

    private async Task<bool> IsFoodApprover()
    {
        var steps = await _chain.StepsAsync(true, Flows.Food);
        if (steps.Count == 0) return false;
        var ctx = await _chain.RoutingAsync();
        return steps.Any(s => s.ByDepartment ? (ctx?.IsAnyHod(User) ?? false) || ApprovalChain.IsEligible(s, User) : ApprovalChain.IsEligible(s, User));
    }

    /// <summary>One decision at the current step of the food approval chain.</summary>
    [HttpPost]
    public async Task<IActionResult> Decide(int id, string decision, string? comment)
    {
        var f = await _db.FoodRequests.Include(x => x.EventRequest).FirstOrDefaultAsync(x => x.Id == id);
        if (f == null || f.Status != FoodStatus.Submitted) return NotFound();
        if (!await _flow.CanDecideAsync(Flows.Food, f, User)) return Forbid();
        var reject = decision == "reject";
        if (reject && string.IsNullOrWhiteSpace(comment)) { TempData["Error"] = "CommentRequired"; return RedirectToAction(nameof(Index)); }
        await _flow.DecideAsync(Flows.Food, f, User, DisplayName, !reject, comment?.Trim());
        return RedirectToAction(nameof(Index));
    }

    [Authorize(Policy = "Admin"), HttpPost]
    public async Task<IActionResult> SetStatus(int id, FoodStatus status)
    {
        var f = await _db.FoodRequests.Include(x => x.EventRequest).FirstOrDefaultAsync(x => x.Id == id);
        if (f == null) return NotFound();
        f.Status = status; f.CurrentStepId = null;   // an Admin decision ends any approval chain
        await _db.SaveChangesAsync();
        await _wf.Audit(Username, "FoodStatus", $"Food {id} -> {status}");
        if (f.EventRequest?.RequesterEmail is { Length: > 0 } email)
            await _mail.SendAsync(f.EventRequestId, new[] { email }, null, $"Food request {status}: {f.EventRequest.Name}", $"Your food request for \"{f.EventRequest.Name}\" is now: {status}.");
        return RedirectToAction(nameof(Index));
    }

    private async Task<EventRequest?> Owned(int eventId)
    {
        var e = await _db.Events.FindAsync(eventId);
        if (e == null || !e.Status.IsLive()) return null; // only approved events
        return e.RequesterUsername == Username || IsAdmin ? e : null;
    }
}
