using System.Security.Claims;
using GuestEvents.Data;
using GuestEvents.Models;
using Microsoft.EntityFrameworkCore;

namespace GuestEvents.Services;

/// <summary>
/// The configurable event approval chain: which steps exist, in which order, who may decide at each step and how many
/// different approvals each step needs. An Admin edits it at Admin > Approval flow.
/// </summary>
public class ApprovalChain
{
    private readonly AppDb _db;
    private readonly SettingsService? _settings;
    public ApprovalChain(AppDb db, SettingsService? settings = null) { _db = db; _settings = settings; }

    /// <summary>Loads the department HOD mappings and fallback mode once (null when settings are not available: then steps route the old way).</summary>
    public Task<RoutingContext?> RoutingAsync() => _settings == null ? Task.FromResult<RoutingContext?>(null) : DepartmentService.LoadContextAsync(_db, _settings).ContinueWith(t => (RoutingContext?)t.Result);

    public async Task<List<ApprovalStep>> StepsAsync(bool enabledOnly = true, string flow = Flows.Event)
    {
        var q = _db.ApprovalSteps.AsNoTracking().Where(s => s.Flow == flow);
        if (enabledOnly) q = q.Where(s => s.Enabled);
        return await q.OrderBy(s => s.Order).ThenBy(s => s.Id).ToListAsync();
    }

    /// <summary>Creates the default two-step chain (HOD, then Dean) the first time, taking over the old HOD/Dean settings.</summary>
    public static async Task EnsureDefaultsAsync(AppDb db, SettingsService settings)
    {
        if (await db.ApprovalSteps.AnyAsync(s => s.Flow == Flows.Event)) return;
        var s = await settings.AllAsync();
        db.ApprovalSteps.Add(new ApprovalStep { Order = 1, Name = "HOD", Role = Roles.Hod, ByDepartment = true, Approvers = Blank(s.GetValueOrDefault("HodUsername")), NotifyEmail = Blank(s.GetValueOrDefault("HodEmail")), RequiredApprovals = 1 });
        db.ApprovalSteps.Add(new ApprovalStep { Order = 2, Name = "Dean", Role = Roles.Dean, Approvers = Blank(s.GetValueOrDefault("DeanUsername")), NotifyEmail = Blank(s.GetValueOrDefault("DeanEmail")), RequiredApprovals = 1 });
        await db.SaveChangesAsync();
    }
    private static string? Blank(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();

    /// <summary>May this person decide at this step? Named people win; with none named, the role decides.</summary>
    public static bool IsEligible(ApprovalStep step, ClaimsPrincipal u)
    {
        if (!string.IsNullOrWhiteSpace(step.Approvers)) return SettingsService.InUserList(step.Approvers, u);
        return !string.IsNullOrWhiteSpace(step.Role) && u.IsInRole(step.Role);
    }

    /// <summary>
    /// May this person decide at this step for this request? For a by-department step only the HODs of the requester's department
    /// (who also hold the step's role), or, when the department has none, whoever the fallback mode allows.
    /// </summary>
    public static bool IsEligibleFor(EventRequest e, ApprovalStep step, ClaimsPrincipal u, RoutingContext? ctx) => IsEligibleFor(e.DepartmentId, e.RequesterUsername, step, u, ctx);

    /// <summary>Same rule for any request type (event, visit, food request).</summary>
    public static bool IsEligibleFor(int? departmentId, string requester, ApprovalStep step, ClaimsPrincipal u, RoutingContext? ctx)
    {
        var route = HodRouting.Resolve(departmentId, requester, step, ctx);
        return route.Kind switch
        {
            RouteKind.NotByDepartment or RouteKind.FallbackAnyHod => IsEligible(step, u),
            RouteKind.Department => route.Hods.Any(h => HodRouting.Matches(h, u)) && (string.IsNullOrWhiteSpace(step.Role) || u.IsInRole(step.Role)),
            _ => u.IsInRole(Roles.Admin), // Admin fallback, and a skip step that cannot be skipped
        };
    }

    /// <summary>May this person decide on this request right now? Eligible for the step, not the requester (nobody approves their own request), and not already voted at this step.</summary>
    public static bool CanDecide(EventRequest e, ApprovalStep step, ClaimsPrincipal u, RoutingContext? ctx = null)
    {
        var me = u.Identity?.Name ?? "";
        return IsEligibleFor(e, step, u, ctx)
            && !e.RequesterUsername.Equals(me, StringComparison.OrdinalIgnoreCase)
            && !Given(e, step).Any(a => a.ApproverUsername.Equals(me, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>May this person decide on this visit / food request right now (eligible, not the requester, no vote yet at this step in this round)?</summary>
    public static bool CanDecide(IFlowEntity e, ApprovalStep step, IEnumerable<FlowDecision> decisions, DateTime since, ClaimsPrincipal u, RoutingContext? ctx)
    {
        var me = u.Identity?.Name ?? "";
        return IsEligibleFor(e.DepartmentId, e.RequesterUsername, step, u, ctx)
            && !e.RequesterUsername.Equals(me, StringComparison.OrdinalIgnoreCase)
            && !decisions.Any(d => d.Approved && d.StepId == step.Id && d.DecidedAt >= since && d.ApproverUsername.Equals(me, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Who the request waits for at this step, in words for the details pages (null when the normal role/named rules apply).</summary>
    public static List<string>? WaitingFor(EventRequest e, ApprovalStep step, RoutingContext? ctx) => WaitingFor(e.DepartmentId, e.RequesterUsername, step, ctx);

    public static List<string>? WaitingFor(int? departmentId, string requester, ApprovalStep step, RoutingContext? ctx)
    {
        var route = HodRouting.Resolve(departmentId, requester, step, ctx);
        return route.Kind switch
        {
            RouteKind.Department => route.Hods.Select(h => string.IsNullOrWhiteSpace(h.DisplayName) ? h.Username : h.DisplayName!).ToList(),
            RouteKind.FallbackAdmin or RouteKind.FallbackSkip => new() { "Admin" },
            _ => null,
        };
    }

    /// <summary>The step a submitted request is waiting at (the first enabled step at or after its stored step; the first step if none stored).</summary>
    public static ApprovalStep? Current(EventRequest e, List<ApprovalStep> steps) => Current(e.CurrentStepId, steps);

    /// <summary>The step a request waits at (the stored step if it still exists, else the first step).</summary>
    public static ApprovalStep? Current(int? currentStepId, List<ApprovalStep> steps)
    {
        if (steps.Count == 0) return null;
        if (currentStepId is int id)
        {
            var at = steps.FirstOrDefault(s => s.Id == id);
            if (at != null) return at;
        }
        return steps[0];
    }

    public static ApprovalStep? Next(ApprovalStep cur, List<ApprovalStep> steps) =>
        steps.Where(s => s.Order > cur.Order || (s.Order == cur.Order && s.Id > cur.Id)).OrderBy(s => s.Order).ThenBy(s => s.Id).FirstOrDefault();

    /// <summary>Approvals already given at this step in the current submission round.</summary>
    public static List<Approval> Given(EventRequest e, ApprovalStep step) =>
        e.Approvals.Where(a => a.Approved && a.StepId == step.Id && a.DecidedAt >= (e.SubmittedAt ?? DateTime.MinValue)).ToList();

    /// <summary>Submitted requests that wait for a decision from this person (not those they already approved at the current step).</summary>
    public async Task<List<EventRequest>> PendingForAsync(ClaimsPrincipal u)
    {
        var steps = await StepsAsync();
        if (steps.Count == 0) return new();
        var ctx = await RoutingAsync();
        var open = await _db.Events.AsNoTracking().Include(e => e.Approvals).Where(e => e.Status == EventStatus.Submitted).OrderBy(e => e.SubmittedAt).ToListAsync();
        return open.Where(e => Current(e, steps) is { } cur && CanDecide(e, cur, u, ctx)).ToList();
    }

    public async Task<bool> IsApproverAsync(ClaimsPrincipal u)
    {
        var steps = await StepsAsync();
        if (steps.Any(s => IsEligible(s, u))) return true;
        if (!steps.Any(s => s.ByDepartment) || await RoutingAsync() is not { } ctx) return false;
        // a department HOD (holding the step's role) is an approver even when the step lists other named people
        return steps.Any(s => s.ByDepartment && (string.IsNullOrWhiteSpace(s.Role) || u.IsInRole(s.Role)) && ctx.HodsByDepartment.Values.Any(l => l.Any(h => HodRouting.Matches(h, u) && HodRouting.HodsFor(h.DepartmentId, "", s, ctx).Contains(h))))
            || (u.IsInRole(Roles.Admin) && steps.Any(s => s.ByDepartment) && ctx.Fallback != HodFallbackMode.AnyHod);
    }
}
