using System.Security.Claims;
using GuestEvents.Data;
using GuestEvents.Models;
using GuestEvents.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;

namespace GuestEvents.Tests;

/// <summary>A throw-away app: in-memory SQLite database plus the real services, with an unconfigured mailer (mails are only logged).</summary>
public sealed class TestApp : IDisposable
{
    readonly SqliteConnection _conn = new("DataSource=:memory:");
    public AppDb Db { get; }
    public SettingsService Settings { get; }
    public ApprovalChain Chain { get; }
    public DepartmentService Depts { get; }
    public WorkflowService Wf { get; }
    public FlowService Flow { get; }

    sealed class Env : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "t"; public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Path.GetTempPath(); public string EnvironmentName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = Path.GetTempPath(); public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    public TestApp()
    {
        _conn.Open();
        Db = new AppDb(new DbContextOptionsBuilder<AppDb>().UseSqlite(_conn).Options);
        Db.Database.EnsureCreated();
        Settings = new SettingsService(Db);
        Chain = new ApprovalChain(Db, Settings);
        var audit = new AuditService(Db, new HttpContextAccessor(), NullLogger<AuditService>.Instance);
        Depts = new DepartmentService(Db, audit);
        var cfg = new ConfigurationBuilder().Build();
        var mail = new MailService(new ConnectionConfig(Db, cfg, DataProtectionProvider.Create("tests")), Db, NullLogger<MailService>.Instance);
        var wfMail = mail;
        Wf = new WorkflowService(Db, Settings, mail, new QrService(cfg), new ImageService(new Env()), cfg, new Env(), Chain, audit);
        Flow = new FlowService(Db, Settings, mail, Chain, audit, Wf);
        ApprovalChain.EnsureDefaultsAsync(Db, Settings).GetAwaiter().GetResult();
    }

    public async Task<Department> Dept(string code, string aliases = "", bool active = true)
    {
        var d = new Department { NameEn = code, NameAr = code, Code = code, AdAliases = aliases, Active = active };
        Db.Departments.Add(d); await Db.SaveChangesAsync(); return d;
    }

    public async Task Hod(Department d, string username)
    {
        Db.DepartmentHods.Add(new DepartmentHod { DepartmentId = d.Id, Username = username, Email = username + "@example.com", AssignedBy = "test" });
        await Db.SaveChangesAsync();
    }

    public async Task<EventRequest> Submitted(string requester, Department? d)
    {
        var e = new EventRequest { Name = "E", Type = "Workshop", Presenter = "P", CompanyName = "C", ContactName = "n", ContactEmail = "c@x.com", ContactPhone = "1", Venue = "V",
            Date = DateTime.Today.AddDays(5), StartTime = new TimeSpan(9, 0, 0), EndTime = new TimeSpan(10, 0, 0), ExpectedAttendees = 10,
            RequesterUsername = requester, RequesterName = requester, DepartmentId = d?.Id };
        Db.Events.Add(e); await Db.SaveChangesAsync();
        await Wf.Submit(e, requester);
        return await Db.Events.Include(x => x.Approvals).AsNoTracking().FirstAsync(x => x.Id == e.Id);
    }

    public async Task Steps(string flow, params (string name, string role, bool byDept)[] steps)
    {
        int i = 1;
        foreach (var (n, r, b) in steps) Db.ApprovalSteps.Add(new ApprovalStep { Flow = flow, Order = i++, Name = n, Role = r, ByDepartment = b, RequiredApprovals = 1 });
        await Db.SaveChangesAsync();
    }

    public async Task<ExternalVisit> Visit(string requester, Department? d)
    {
        var v = new ExternalVisit { Name = "Trip", Destination = "Museum", Date = DateTime.Today.AddDays(10), DepartureTime = new TimeSpan(8, 0, 0), ReturnTime = new TimeSpan(12, 0, 0), PickupLocation = "Gate", StudentCount = 10, StaffCount = 1,
            SupervisorName = "S", SupervisorPhone = "1", RequesterUsername = requester, RequesterName = requester, DepartmentId = d?.Id, Status = VisitStatus.Submitted, SubmittedAt = DateTime.UtcNow };
        Db.Visits.Add(v); await Db.SaveChangesAsync();
        await Flow.StartAsync(Flows.Visit, v);
        return v;
    }

    public async Task<FoodRequest> Food(string requester, Department? d)
    {
        var e = await Submitted(requester, d);
        var f = new FoodRequest { EventRequestId = e.Id, People = 5, Meal = MealType.Lunch, DeliveryTime = new TimeSpan(11, 0, 0), Location = "Hall", RequesterUsername = requester, DepartmentId = d?.Id };
        Db.FoodRequests.Add(f); await Db.SaveChangesAsync();
        f.EventRequest = await Db.Events.FindAsync(e.Id);
        await Flow.StartAsync(Flows.Food, f);
        return f;
    }

    public Task<RoutingContext?> Ctx() => Chain.RoutingAsync();
    public Task SetFallback(string mode) => Settings.SetAsync("HodFallback", mode);

    public static ClaimsPrincipal User(string name, params string[] roles) =>
        new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, name), new Claim(ClaimTypes.Email, name + "@example.com") }.Concat(roles.Select(r => new Claim(ClaimTypes.Role, r))), "t"));

    public void Dispose() { Db.Dispose(); _conn.Dispose(); }
}
