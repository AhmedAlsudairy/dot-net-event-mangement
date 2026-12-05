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
        Wf = new WorkflowService(Db, Settings, mail, new QrService(cfg), new ImageService(new Env()), cfg, new Env(), Chain, audit);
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

    public Task<RoutingContext?> Ctx() => Chain.RoutingAsync();
    public Task SetFallback(string mode) => Settings.SetAsync("HodFallback", mode);

    public static ClaimsPrincipal User(string name, params string[] roles) =>
        new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, name), new Claim(ClaimTypes.Email, name + "@example.com") }.Concat(roles.Select(r => new Claim(ClaimTypes.Role, r))), "t"));

    public void Dispose() { Db.Dispose(); _conn.Dispose(); }
}
