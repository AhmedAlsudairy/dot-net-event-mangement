using GuestEvents.Models;
using GuestEvents.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace GuestEvents.Tests;

public class DepartmentRoutingTests
{
    // ---- resolving a user's department ----

    [Fact]
    public async Task Resolve_matches_ad_alias_ignoring_case_and_spaces()
    {
        using var a = new TestApp();
        var it = await a.Dept("IT", "Information Technology; IT Dept");
        var r = await a.Depts.ResolveAsync("bob", "  information technology ");
        Assert.Equal(it.Id, r?.Id);
    }

    [Fact]
    public async Task Resolve_unknown_ad_value_gives_none()
    {
        using var a = new TestApp();
        await a.Dept("IT", "Information Technology");
        Assert.Null(await a.Depts.ResolveAsync("bob", "Cooking"));
        Assert.Null(await a.Depts.ResolveAsync("bob", ""));
    }

    [Fact]
    public async Task User_override_wins_over_ad_value()
    {
        using var a = new TestApp();
        await a.Dept("IT", "Information Technology");
        var hr = await a.Dept("HR", "Human Resources");
        Assert.Null(await a.Depts.SetUserDepartmentAsync("bob", hr.Id, "admin"));
        Assert.Equal(hr.Id, (await a.Depts.ResolveAsync("BOB", "Information Technology"))?.Id);
    }

    [Fact]
    public async Task Inactive_department_is_not_resolved()
    {
        using var a = new TestApp();
        await a.Dept("OLD", "Old Dept", active: false);
        Assert.Null(await a.Depts.ResolveAsync("bob", "Old Dept"));
    }

    [Fact]
    public async Task Unmapped_values_are_listed_and_backfill_fills_old_requests_once()
    {
        using var a = new TestApp();
        a.Db.Events.Add(new EventRequest { Name = "Old", Type = "Workshop", Presenter = "p", CompanyName = "c", ContactName = "n", ContactEmail = "c@x.com", ContactPhone = "1", Venue = "v", RequesterUsername = "u", RequesterName = "u", RequesterDepartment = "Marketing" });
        await a.Db.SaveChangesAsync();
        Assert.Contains(await a.Depts.UnmappedAsync(), x => x.Value == "Marketing");
        var mk = await a.Dept("MK");
        Assert.Null(await a.Depts.AddAliasAsync(mk.Id, "marketing", "admin"));   // also runs the backfill
        Assert.Equal(mk.Id, (await a.Db.Events.AsNoTracking().FirstAsync()).DepartmentId);
        Assert.DoesNotContain(await a.Depts.UnmappedAsync(), x => x.Value == "Marketing");
        Assert.Equal(0, await a.Depts.BackfillAsync());   // nothing left to do: safe to repeat
    }

    // ---- who may decide ----

    [Fact]
    public async Task Request_goes_only_to_the_hod_of_the_requesters_department()
    {
        using var a = new TestApp();
        var mk = await a.Dept("MK"); var op = await a.Dept("OP");
        await a.Hod(mk, "hod"); await a.Hod(op, "hod2");
        var e = await a.Submitted("staff", mk);
        var step = ApprovalChain.Current(e, await a.Chain.StepsAsync())!;
        var ctx = await a.Ctx();
        Assert.True(ApprovalChain.CanDecide(e, step, TestApp.User("hod", Roles.Hod), ctx));
        Assert.False(ApprovalChain.CanDecide(e, step, TestApp.User("hod2", Roles.Hod), ctx));        // HOD of another department
        Assert.False(ApprovalChain.CanDecide(e, step, TestApp.User("other", Roles.Hod), ctx));       // HOD role but not of this department
    }

    [Fact]
    public async Task Hod_cannot_approve_own_request()
    {
        using var a = new TestApp();
        var mk = await a.Dept("MK");
        await a.Hod(mk, "hod"); await a.Hod(mk, "hodb");
        var e = await a.Submitted("hod", mk);
        var step = ApprovalChain.Current(e, await a.Chain.StepsAsync())!;
        var ctx = await a.Ctx();
        Assert.False(ApprovalChain.CanDecide(e, step, TestApp.User("hod", Roles.Hod), ctx));
        Assert.True(ApprovalChain.CanDecide(e, step, TestApp.User("hodb", Roles.Hod), ctx));
    }

    [Fact]
    public async Task Pending_list_shows_only_the_own_departments_requests()
    {
        using var a = new TestApp();
        var mk = await a.Dept("MK"); var op = await a.Dept("OP");
        await a.Hod(mk, "hod"); await a.Hod(op, "hod2");
        var e1 = await a.Submitted("s1", mk); await a.Submitted("s2", op);
        var mine = await a.Chain.PendingForAsync(TestApp.User("hod", Roles.Hod));
        Assert.Equal(new[] { e1.Id }, mine.Select(x => x.Id).ToArray());
    }

    [Fact]
    public async Task Step_not_by_department_keeps_the_old_rule()
    {
        using var a = new TestApp();
        var mk = await a.Dept("MK"); await a.Hod(mk, "hod");
        var s = await a.Db.ApprovalSteps.FirstAsync(x => x.Role == Roles.Hod); s.ByDepartment = false; await a.Db.SaveChangesAsync();
        var e = await a.Submitted("staff", mk);
        var step = ApprovalChain.Current(e, await a.Chain.StepsAsync())!;
        Assert.True(ApprovalChain.CanDecide(e, step, TestApp.User("anyhod", Roles.Hod), await a.Ctx()));
    }

    // ---- the three fallback modes (department without an HOD) ----

    [Fact]
    public async Task Fallback_AnyHod_lets_any_hod_decide()
    {
        using var a = new TestApp();
        var mk = await a.Dept("MK");
        var e = await a.Submitted("staff", mk);
        var step = ApprovalChain.Current(e, await a.Chain.StepsAsync())!;
        var ctx = await a.Ctx();
        Assert.True(ApprovalChain.CanDecide(e, step, TestApp.User("anyhod", Roles.Hod), ctx));
        Assert.False(ApprovalChain.CanDecide(e, step, TestApp.User("dean", Roles.Dean), ctx));
    }

    [Fact]
    public async Task Fallback_Admin_lets_only_admin_decide()
    {
        using var a = new TestApp();
        await a.SetFallback("Admin");
        var mk = await a.Dept("MK");
        var e = await a.Submitted("staff", mk);
        var step = ApprovalChain.Current(e, await a.Chain.StepsAsync())!;
        var ctx = await a.Ctx();
        Assert.False(ApprovalChain.CanDecide(e, step, TestApp.User("anyhod", Roles.Hod), ctx));
        Assert.True(ApprovalChain.CanDecide(e, step, TestApp.User("adam", Roles.Admin), ctx));
    }

    [Fact]
    public async Task Fallback_SkipStep_moves_the_request_to_the_next_step_and_audits_it()
    {
        using var a = new TestApp();
        await a.SetFallback("SkipStep");
        var mk = await a.Dept("MK");
        var e = await a.Submitted("staff", mk);
        var steps = await a.Chain.StepsAsync();
        Assert.Equal("Dean", ApprovalChain.Current(e, steps)!.Name);
        Assert.Contains(await a.Db.AuditLogs.ToListAsync(), l => l.Action == "StepSkipped");
        Assert.Equal(EventStatus.Submitted, e.Status);   // never finalized without a human decision
    }

    [Fact]
    public async Task Fallback_SkipStep_waits_for_admin_when_the_only_step_is_skipped()
    {
        using var a = new TestApp();
        await a.SetFallback("SkipStep");
        a.Db.ApprovalSteps.RemoveRange(a.Db.ApprovalSteps.Where(s => s.Role == Roles.Dean)); await a.Db.SaveChangesAsync();
        var mk = await a.Dept("MK");
        var e = await a.Submitted("staff", mk);
        Assert.Equal(EventStatus.Submitted, e.Status);
        var step = ApprovalChain.Current(e, await a.Chain.StepsAsync())!;
        var ctx = await a.Ctx();
        Assert.True(ApprovalChain.CanDecide(e, step, TestApp.User("adam", Roles.Admin), ctx));
        Assert.False(ApprovalChain.CanDecide(e, step, TestApp.User("anyhod", Roles.Hod), ctx));
    }

    [Fact]
    public async Task Requester_who_is_the_only_hod_falls_back()
    {
        using var a = new TestApp();
        await a.SetFallback("Admin");
        var mk = await a.Dept("MK"); await a.Hod(mk, "hod");
        var e = await a.Submitted("hod", mk);
        var step = ApprovalChain.Current(e, await a.Chain.StepsAsync())!;
        Assert.True(ApprovalChain.CanDecide(e, step, TestApp.User("adam", Roles.Admin), await a.Ctx()));
    }

    [Fact]
    public async Task Step_fallback_overrides_the_global_rule()
    {
        using var a = new TestApp();
        await a.SetFallback("AnyHod");                                   // global: any HOD
        var st = await a.Db.ApprovalSteps.FirstAsync(x => x.Role == Roles.Hod); st.HodFallback = "Admin"; await a.Db.SaveChangesAsync();
        var mk = await a.Dept("MK");
        var e = await a.Submitted("staff", mk);
        var step = ApprovalChain.Current(e, await a.Chain.StepsAsync())!;
        var ctx = await a.Ctx();
        Assert.False(ApprovalChain.CanDecide(e, step, TestApp.User("anyhod", Roles.Hod), ctx));
        Assert.True(ApprovalChain.CanDecide(e, step, TestApp.User("adam", Roles.Admin), ctx));
    }

    // ---- several HODs, two approvals needed ----

    [Fact]
    public async Task Two_approvals_needed_counts_two_different_hods_of_the_department()
    {
        using var a = new TestApp();
        var mk = await a.Dept("MK"); var op = await a.Dept("OP");
        await a.Hod(mk, "hod1"); await a.Hod(mk, "hod2"); await a.Hod(op, "hodx");
        var st = await a.Db.ApprovalSteps.FirstAsync(x => x.Role == Roles.Hod); st.RequiredApprovals = 2; await a.Db.SaveChangesAsync();
        var e = await a.Submitted("staff", mk);
        var steps = await a.Chain.StepsAsync();
        var step = ApprovalChain.Current(e, steps)!;

        await a.Wf.ApproveStep(e, step, steps, new AdUserLite("hod1", "H1"), null);
        e = await a.Db.Events.Include(x => x.Approvals).AsNoTracking().FirstAsync(x => x.Id == e.Id);
        Assert.Equal("HOD", ApprovalChain.Current(e, steps)!.Name);                                   // still collecting approvals
        var ctx = await a.Ctx();
        Assert.False(ApprovalChain.CanDecide(e, step, TestApp.User("hod1", Roles.Hod), ctx));          // one vote per person per step
        Assert.False(ApprovalChain.CanDecide(e, step, TestApp.User("hodx", Roles.Hod), ctx));          // other department
        Assert.True(ApprovalChain.CanDecide(e, step, TestApp.User("hod2", Roles.Hod), ctx));

        await a.Wf.ApproveStep(e, step, steps, new AdUserLite("hod2", "H2"), null);
        e = await a.Db.Events.Include(x => x.Approvals).AsNoTracking().FirstAsync(x => x.Id == e.Id);
        Assert.Equal("Dean", ApprovalChain.Current(e, steps)!.Name);                                    // moved on after two different people
    }

    // ---- visits ----

    [Fact]
    public async Task Visit_is_decided_by_the_department_hod_and_admin_only()
    {
        using var a = new TestApp();
        var mk = await a.Dept("MK"); await a.Hod(mk, "hod");
        var ctx = await a.Ctx();
        var s = await a.Settings.AllAsync();
        Assert.True(HodRouting.CanDecideVisit(s, ctx, mk.Id, "staff", TestApp.User("hod", Roles.Hod)));
        Assert.True(HodRouting.CanDecideVisit(s, ctx, mk.Id, "staff", TestApp.User("adam", Roles.Admin)));
        Assert.False(HodRouting.CanDecideVisit(s, ctx, mk.Id, "staff", TestApp.User("otherhod", Roles.Hod)));
        Assert.False(HodRouting.CanDecideVisit(s, ctx, mk.Id, "hod", TestApp.User("hod", Roles.Hod)));   // not their own visit
        Assert.True(HodRouting.CanDecideVisit(s, ctx, null, "staff", TestApp.User("otherhod", Roles.Hod))); // no department: old rule
    }
}
