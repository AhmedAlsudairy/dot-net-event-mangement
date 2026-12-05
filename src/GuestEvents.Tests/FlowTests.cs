using GuestEvents.Models;
using GuestEvents.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace GuestEvents.Tests;

/// <summary>Approval chains for visits (bus requests) and food requests.</summary>
public class FlowTests
{
    [Fact]
    public async Task Flows_without_steps_use_the_old_rules()
    {
        using var a = new TestApp();
        Assert.False(await a.Flow.HasChainAsync(Flows.Visit));
        Assert.False(await a.Flow.HasChainAsync(Flows.Food));
        Assert.True(await a.Flow.HasChainAsync(Flows.Event) || (await a.Chain.StepsAsync()).Count > 0);
    }

    [Fact]
    public async Task Steps_of_one_flow_do_not_leak_into_another()
    {
        using var a = new TestApp();
        await a.Steps(Flows.Visit, ("Boss", Roles.Dean, false));
        Assert.Equal(new[] { "HOD", "Dean" }, (await a.Chain.StepsAsync()).Select(s => s.Name).ToArray());
        Assert.Equal(new[] { "Boss" }, (await a.Chain.StepsAsync(true, Flows.Visit)).Select(s => s.Name).ToArray());
        Assert.Empty(await a.Chain.StepsAsync(true, Flows.Food));
    }

    [Fact]
    public async Task Visit_goes_through_every_step_then_is_approved()
    {
        using var a = new TestApp();
        var mk = await a.Dept("MK"); await a.Hod(mk, "hod");
        await a.Steps(Flows.Visit, ("HOD", Roles.Hod, true), ("Dean", Roles.Dean, false));
        var v = await a.Visit("staff", mk);
        var ctx = await a.Ctx();
        Assert.False(await a.Flow.CanDecideAsync(Flows.Visit, v, TestApp.User("dean", Roles.Dean), ctx));      // not at the Dean step yet
        Assert.False(await a.Flow.CanDecideAsync(Flows.Visit, v, TestApp.User("other", Roles.Hod), ctx));     // HOD of nobody
        Assert.True(await a.Flow.CanDecideAsync(Flows.Visit, v, TestApp.User("hod", Roles.Hod), ctx));
        Assert.Null(await a.Flow.DecideAsync(Flows.Visit, v, TestApp.User("hod", Roles.Hod), "Hamad", true, null));
        Assert.Equal(VisitStatus.Submitted, v.Status);
        Assert.True(await a.Flow.CanDecideAsync(Flows.Visit, v, TestApp.User("dean", Roles.Dean), ctx));
        Assert.Null(await a.Flow.DecideAsync(Flows.Visit, v, TestApp.User("dean", Roles.Dean), "Dina", true, null));
        Assert.Equal(VisitStatus.Approved, (await a.Db.Visits.AsNoTracking().FirstAsync(x => x.Id == v.Id)).Status);
    }

    [Fact]
    public async Task Visit_rejection_ends_it_and_requester_cannot_decide()
    {
        using var a = new TestApp();
        await a.Steps(Flows.Visit, ("HOD", Roles.Hod, false));
        var v = await a.Visit("hod", null);
        Assert.False(await a.Flow.CanDecideAsync(Flows.Visit, v, TestApp.User("hod", Roles.Hod)));            // own request
        Assert.True(await a.Flow.CanDecideAsync(Flows.Visit, v, TestApp.User("hodb", Roles.Hod)));
        await a.Flow.DecideAsync(Flows.Visit, v, TestApp.User("hodb", Roles.Hod), "B", false, "no bus");
        var after = await a.Db.Visits.AsNoTracking().FirstAsync(x => x.Id == v.Id);
        Assert.Equal(VisitStatus.Rejected, after.Status);
        Assert.Equal("no bus", after.DecisionComment);
    }

    [Fact]
    public async Task Visit_step_needing_two_approvals_waits_for_two_different_people()
    {
        using var a = new TestApp();
        await a.Steps(Flows.Visit, ("Committee", Roles.Hod, false));
        (await a.Db.ApprovalSteps.FirstAsync(s => s.Flow == Flows.Visit)).RequiredApprovals = 2; await a.Db.SaveChangesAsync();
        var v = await a.Visit("staff", null);
        await a.Flow.DecideAsync(Flows.Visit, v, TestApp.User("h1", Roles.Hod), "H1", true, null);
        Assert.Equal(VisitStatus.Submitted, v.Status);
        Assert.False(await a.Flow.CanDecideAsync(Flows.Visit, v, TestApp.User("h1", Roles.Hod)));
        await a.Flow.DecideAsync(Flows.Visit, v, TestApp.User("h2", Roles.Hod), "H2", true, null);
        Assert.Equal(VisitStatus.Approved, v.Status);
    }

    [Fact]
    public async Task Food_request_follows_the_department_of_its_event()
    {
        using var a = new TestApp();
        var mk = await a.Dept("MK"); var op = await a.Dept("OP");
        await a.Hod(mk, "hod"); await a.Hod(op, "hod2");
        await a.Steps(Flows.Food, ("HOD", Roles.Hod, true));
        var f = await a.Food("staff", mk);
        var ctx = await a.Ctx();
        Assert.False(await a.Flow.CanDecideAsync(Flows.Food, f, TestApp.User("hod2", Roles.Hod), ctx));
        Assert.Equal(new[] { f.Id }, (await a.Flow.PendingForAsync<FoodRequest>(Flows.Food, TestApp.User("hod", Roles.Hod))).Select(x => x.Id).ToArray());
        Assert.Empty(await a.Flow.PendingForAsync<FoodRequest>(Flows.Food, TestApp.User("hod2", Roles.Hod)));
        await a.Flow.DecideAsync(Flows.Food, f, TestApp.User("hod", Roles.Hod), "H", true, null);
        Assert.Equal(FoodStatus.Confirmed, f.Status);
    }

    [Fact]
    public async Task Visit_skip_fallback_moves_to_next_step()
    {
        using var a = new TestApp();
        await a.SetFallback("SkipStep");
        var mk = await a.Dept("MK");
        await a.Steps(Flows.Visit, ("HOD", Roles.Hod, true), ("Dean", Roles.Dean, false));
        var v = await a.Visit("staff", mk);
        var steps = await a.Chain.StepsAsync(true, Flows.Visit);
        Assert.Equal("Dean", ApprovalChain.Current(v.CurrentStepId, steps)!.Name);
        Assert.Equal(VisitStatus.Submitted, v.Status);
    }
}
