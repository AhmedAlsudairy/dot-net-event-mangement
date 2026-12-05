using System.Security.Claims;
using GuestEvents.Data;
using GuestEvents.Models;
using Microsoft.EntityFrameworkCore;

namespace GuestEvents.Services;

/// <summary>
/// The configurable approval chain for external visits (bus requests) and food requests. Same rules as events: steps in order, each by role,
/// named people or the requester's department HOD(s); several approvals per step; nobody approves their own request; one vote per person per step.
/// When Admin has not set up a chain for a flow, the old rules stay in force (visits: Settings > External visits; food: Admin confirms).
/// </summary>
public class FlowService
{
    private readonly AppDb _db;
    private readonly SettingsService _settings;
    private readonly MailService _mail;
    private readonly ApprovalChain _chain;
    private readonly AuditService _audit;
    private readonly WorkflowService _wf;
    public FlowService(AppDb db, SettingsService settings, MailService mail, ApprovalChain chain, AuditService audit, WorkflowService wf)
    { _db = db; _settings = settings; _mail = mail; _chain = chain; _audit = audit; _wf = wf; }

    /// <summary>True when Admin defined at least one active step for this flow.</summary>
    public async Task<bool> HasChainAsync(string flow) => await _db.ApprovalSteps.AnyAsync(s => s.Flow == flow && s.Enabled);

    private static DateTime Since(IFlowEntity e) => e is ExternalVisit v ? v.SubmittedAt ?? DateTime.MinValue : e is FoodRequest f ? f.CreatedAt : DateTime.MinValue;

    public Task<List<FlowDecision>> DecisionsAsync(string flow, int id) => _db.FlowDecisions.AsNoTracking().Where(d => d.Flow == flow && d.RequestId == id).OrderBy(d => d.DecidedAt).ToListAsync();

    /// <summary>May this person decide on this item now? (false when the flow has no chain or the item is not waiting.)</summary>
    public async Task<bool> CanDecideAsync(string flow, IFlowEntity e, ClaimsPrincipal u, RoutingContext? ctx = null)
    {
        var steps = await _chain.StepsAsync(true, flow);
        if (steps.Count == 0 || e.CurrentStepId == null && !IsWaiting(e)) return false;
        if (ApprovalChain.Current(e.CurrentStepId, steps) is not { } cur) return false;
        return ApprovalChain.CanDecide(e, cur, await DecisionsAsync(flow, e.Id), Since(e), u, ctx ?? await _chain.RoutingAsync());
    }

    private static bool IsWaiting(IFlowEntity e) => e is ExternalVisit v ? v.Status == VisitStatus.Submitted : e is FoodRequest f && f.Status == FoodStatus.Submitted;

    /// <summary>Items of a flow waiting for a decision from this person.</summary>
    public async Task<List<T>> PendingForAsync<T>(string flow, ClaimsPrincipal u) where T : class, IFlowEntity
    {
        var steps = await _chain.StepsAsync(true, flow);
        if (steps.Count == 0) return new();
        var ctx = await _chain.RoutingAsync();
        List<T> open = typeof(T) == typeof(ExternalVisit)
            ? (await _db.Visits.AsNoTracking().Where(v => v.Status == VisitStatus.Submitted).ToListAsync()).Cast<T>().ToList()
            : (await _db.FoodRequests.AsNoTracking().Include(f => f.EventRequest).Where(f => f.Status == FoodStatus.Submitted).ToListAsync()).Cast<T>().ToList();
        var votes = (await _db.FlowDecisions.AsNoTracking().Where(d => d.Flow == flow).ToListAsync()).ToLookup(d => d.RequestId);
        return open.Where(e => ApprovalChain.Current(e.CurrentStepId, steps) is { } cur && ApprovalChain.CanDecide(e, cur, votes[e.Id], Since(e), u, ctx)).ToList();
    }

    /// <summary>How many visits wait for this person's decision (by the Visit chain when there is one, else by the Settings rule).</summary>
    public async Task<int> PendingVisitsAsync(ClaimsPrincipal u, Dictionary<string, string> s) =>
        await HasChainAsync(Flows.Visit) ? (await PendingForAsync<ExternalVisit>(Flows.Visit, u)).Count : await HodRouting.PendingVisitsAsync(_db, s, await _chain.RoutingAsync(), u);

    /// <summary>A visit or food request is submitted: it starts at the first step of its chain.</summary>
    public async Task StartAsync(string flow, IFlowEntity e)
    {
        var first = (await _chain.StepsAsync(true, flow)).FirstOrDefault();
        if (first == null) return;
        e.CurrentStepId = first.Id; e.StepStartedAt = DateTime.UtcNow; e.ReminderSentAt = null;
        await _db.SaveChangesAsync();
        await EnterAsync(flow, e, first, null, null);
    }

    /// <summary>
    /// The item arrives at a step: skip it when the department has no HOD and the rule says skip (audited), finish when nothing is left
    /// and a person already approved, otherwise tell the step's people. Returns the step it waits at (null when it was finished).
    /// </summary>
    private async Task<ApprovalStep?> EnterAsync(string flow, IFlowEntity e, ApprovalStep step, string? previousApprover, RoutingContext? ctx)
    {
        ctx ??= await _chain.RoutingAsync();
        var steps = await _chain.StepsAsync(true, flow);
        var cur = step;
        for (int guard = 0; guard < 50; guard++)
        {
            if (HodRouting.Resolve(e.DepartmentId, e.RequesterUsername, cur, ctx).Kind != RouteKind.FallbackSkip) break;
            await _audit.LogAsync("system", "StepSkipped", $"{flow} {e.Id}: step \"{cur.Name}\" skipped, no HOD for department {e.DepartmentId?.ToString() ?? "(none)"}");
            var next = ApprovalChain.Next(cur, steps);
            if (next == null)
            {
                var since = Since(e);
                var last = await _db.FlowDecisions.Where(d => d.Flow == flow && d.RequestId == e.Id && d.Approved && d.DecidedAt >= since).OrderByDescending(d => d.DecidedAt).FirstOrDefaultAsync();
                if (last == null) break;    // nobody approved yet: an Admin must decide
                await CompleteAsync(flow, e, last.ApproverName);
                return null;
            }
            e.CurrentStepId = next.Id; e.StepStartedAt = DateTime.UtcNow; e.ReminderSentAt = null;
            await _db.SaveChangesAsync();
            cur = next;
        }
        await NotifyAsync(flow, e, cur, previousApprover, ctx);
        return cur;
    }

    private async Task NotifyAsync(string flow, IFlowEntity e, ApprovalStep step, string? previousApprover, RoutingContext? ctx)
    {
        var s = await _settings.AllAsync();
        var to = WorkflowService.Recipients(e.DepartmentId, e.RequesterUsername, step, s, ctx);
        var what = Describe(flow, e);
        var from = previousApprover == null ? "" : $" It was approved by {previousApprover} at the previous step.";
        await _mail.SendAsync(null, to, null, $"Waiting for your approval ({step.Name}) - {what}",
            $"The {(flow == Flows.Food ? "food request" : "external visit")} \"{what}\" needs your approval at the step \"{step.Name}\".{from}\n{_wf.InternalBase}{Link(flow, e)}");
    }

    private static string Describe(string flow, IFlowEntity e) => e is ExternalVisit v ? v.Name : e is FoodRequest f ? $"{f.EventRequest?.Name ?? "event " + f.EventRequestId} ({f.People} people)" : flow;
    private static string Link(string flow, IFlowEntity e) => flow == Flows.Visit ? $"/Visits/Details/{e.Id}" : "/Food";

    /// <summary>
    /// Called periodically: a visit or food request that has waited at its step longer than the step's reminder time (the step's own setting,
    /// else the flow's general one; 0 = never) reminds that step's people once.
    /// </summary>
    public async Task RemindAsync()
    {
        var s = await _settings.AllAsync();
        var ctx = await _chain.RoutingAsync();
        var now = DateTime.Now;
        foreach (var flow in new[] { Flows.Visit, Flows.Food })
        {
            var steps = await _chain.StepsAsync(true, flow);
            if (steps.Count == 0) continue;
            var general = SettingsService.Int(s, flow == Flows.Visit ? "VisitReminderDays" : "FoodReminderDays");
            IEnumerable<IFlowEntity> open = flow == Flows.Visit
                ? await _db.Visits.Where(v => v.Status == VisitStatus.Submitted && v.ReminderSentAt == null).ToListAsync()
                : await _db.FoodRequests.Include(f => f.EventRequest).Where(f => f.Status == FoodStatus.Submitted && f.ReminderSentAt == null).ToListAsync();
            foreach (var e in open)
            {
                var step = ApprovalChain.Current(e.CurrentStepId, steps);
                var days = step?.ReminderDays ?? general;
                var since = e.StepStartedAt ?? Since(e);
                if (step == null || days <= 0 || WorkingDays.Between(since.ToLocalTime(), now) < days) continue;
                e.ReminderSentAt = DateTime.UtcNow;
                await _db.SaveChangesAsync();
                var what = Describe(flow, e);
                await _mail.SendAsync(null, WorkflowService.Recipients(e.DepartmentId, e.RequesterUsername, step, s, ctx), null, $"Reminder: pending approval ({step.Name}) - {what}",
                    $"The {(flow == Flows.Food ? "food request" : "external visit")} \"{what}\" has been waiting at the step \"{step.Name}\" for {days} working day(s).\n{_wf.InternalBase}{Link(flow, e)}");
            }
        }
    }

    /// <summary>One decision at the current step. A rejection ends the request; enough approvals move it on, and after the last step it is finished.</summary>
    public async Task<string?> DecideAsync(string flow, IFlowEntity e, ClaimsPrincipal u, string approverName, bool approve, string? comment)
    {
        var steps = await _chain.StepsAsync(true, flow);
        if (ApprovalChain.Current(e.CurrentStepId, steps) is not { } step) return "No approval step.";
        var ctx = await _chain.RoutingAsync();
        var decisions = await DecisionsAsync(flow, e.Id);
        if (!ApprovalChain.CanDecide(e, step, decisions, Since(e), u, ctx)) return "You cannot decide on this request.";
        var me = u.Identity?.Name ?? "";
        _db.FlowDecisions.Add(new FlowDecision { Flow = flow, RequestId = e.Id, StepId = step.Id, StepName = step.Name, ApproverUsername = me, ApproverName = approverName, Approved = approve, Comment = comment });
        await _db.SaveChangesAsync();
        if (!approve)
        {
            await RejectAsync(flow, e, approverName, comment);
            await _audit.LogAsync(me, flow == Flows.Visit ? "RejectVisit" : "FoodStatus", $"{flow} {e.Id} rejected at {step.Name}: {comment}");
            return null;
        }
        await _audit.LogAsync(me, flow == Flows.Visit ? "ApproveVisit" : "FoodStatus", $"{flow} {e.Id} approved at {step.Name}");
        var given = (await DecisionsAsync(flow, e.Id)).Where(d => d.Approved && d.StepId == step.Id && d.DecidedAt >= Since(e)).Select(d => d.ApproverUsername.ToLowerInvariant()).Distinct().Count();
        if (given < step.RequiredApprovals) return null;
        var next = ApprovalChain.Next(step, steps);
        if (next == null) { await CompleteAsync(flow, e, approverName); return null; }
        e.CurrentStepId = next.Id; e.StepStartedAt = DateTime.UtcNow; e.ReminderSentAt = null;
        await _db.SaveChangesAsync();
        await EnterAsync(flow, e, next, approverName, ctx);
        return null;
    }

    private async Task RejectAsync(string flow, IFlowEntity e, string by, string? comment)
    {
        e.CurrentStepId = null;
        string? email = null, name = null;
        if (e is ExternalVisit v) { v.Status = VisitStatus.Rejected; v.DecisionBy = by; v.DecisionComment = comment; v.DecidedAt = DateTime.UtcNow; email = v.RequesterEmail; name = v.Name; }
        else if (e is FoodRequest f) { f.Status = FoodStatus.Rejected; email = (await _db.Events.AsNoTracking().FirstOrDefaultAsync(x => x.Id == f.EventRequestId))?.RequesterEmail; name = Describe(flow, f); }
        await _db.SaveChangesAsync();
        var s = await _settings.AllAsync();
        var notify = flow == Flows.Visit ? SettingsService.Bool(s, "VisitNotifyRequester") : true;
        if (notify && !string.IsNullOrEmpty(email))
            await _mail.SendAsync(null, new[] { email }, null, $"Request rejected: {name}", $"Your request \"{name}\" was rejected by {by}.\nReason: {comment}\n{_wf.InternalBase}{Link(flow, e)}");
    }

    /// <summary>Every step approved: a visit becomes Approved and the bus coordinators are asked; a food request becomes Confirmed.</summary>
    public async Task CompleteAsync(string flow, IFlowEntity e, string by)
    {
        e.CurrentStepId = null;
        var s = await _settings.AllAsync();
        if (e is ExternalVisit v)
        {
            v.Status = VisitStatus.Approved; v.DecisionBy = by; v.DecisionComment = null; v.DecidedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            if (SettingsService.Bool(s, "VisitNotifyRequester") && !string.IsNullOrEmpty(v.RequesterEmail))
                await _mail.SendAsync(null, new[] { v.RequesterEmail }, null, $"External visit approved: {v.Name}", $"Your external visit request \"{v.Name}\" was approved. The bus will now be confirmed.\n{_wf.InternalBase}/Visits/Details/{v.Id}");
            await SendBusRequestAsync(v, s, $"Approved by: {by}");
        }
        else if (e is FoodRequest f)
        {
            f.Status = FoodStatus.Confirmed;
            await _db.SaveChangesAsync();
            var email = (await _db.Events.AsNoTracking().FirstOrDefaultAsync(x => x.Id == f.EventRequestId))?.RequesterEmail;
            if (!string.IsNullOrEmpty(email)) await _mail.SendAsync(f.EventRequestId, new[] { email }, null, $"Food request Confirmed: {Describe(flow, f)}", $"Your food request is now: Confirmed.");
            var ev = await _db.Events.AsNoTracking().FirstOrDefaultAsync(x => x.Id == f.EventRequestId);
            var to = new[] { s["AdminMailbox"] }.Concat(MailService.Split(s["AdminExtraTo"]));
            await _mail.SendAsync(f.EventRequestId, to, MailService.Split(s["AdminCc"]), $"Food request approved: {ev?.Name}",
                $"Food request for \"{ev?.Name}\" ({ev?.Date:yyyy-MM-dd}, {ev?.Venue}) was approved.\nPeople: {f.People}\nMeal: {f.Meal}\nDelivery: {f.DeliveryTime:hh\\:mm} at {f.Location}\nNotes: {f.Notes}\nRequested by: {f.RequestedBy}");
        }
    }

    /// <summary>Asks the bus coordinators to confirm the bus for an approved visit.</summary>
    public Task SendBusRequestAsync(ExternalVisit v, Dictionary<string, string> s, string note)
    {
        var to = MailService.Split(s["VisitBusEmail"]);
        if (to.Count == 0) to = new[] { s["AdminMailbox"] }.Concat(MailService.Split(s["AdminExtraTo"])).ToList();
        return _mail.SendAsync(null, to, MailService.Split(s["VisitBusCc"]), $"Bus request: {v.Name} ({v.Date:yyyy-MM-dd})",
            $"External visit \"{v.Name}\" to {v.Destination}\nDate: {v.Date:yyyy-MM-dd}, depart {v.DepartureTime:hh\\:mm} from {v.PickupLocation}, return {v.ReturnTime:hh\\:mm}\n" +
            $"Students: {v.StudentCount}{(string.IsNullOrWhiteSpace(v.Grade) ? "" : " (" + v.Grade + ")")}, accompanying staff: {v.StaffCount}\nSupervisor: {v.SupervisorName} {v.SupervisorPhone}\nRequested by: {v.RequesterName}" +
            $"\n{note}\nConfirm the bus: {_wf.InternalBase}/Visits/Details/{v.Id}");
    }
}
