using System.Security.Claims;
using GuestEvents.Data;
using GuestEvents.Models;
using Microsoft.EntityFrameworkCore;

namespace GuestEvents.Services;

/// <summary>What happens to an HOD step when the requester's department has no usable HOD (setting HodFallback).</summary>
public static class HodFallbackMode
{
    public const string AnyHod = "AnyHod", Admin = "Admin", SkipStep = "SkipStep";
    public static string Normalize(string? v) => v is Admin or SkipStep ? v : AnyHod;
}

/// <summary>How a step routes one request.</summary>
public enum RouteKind
{
    /// <summary>The step is not by department: the normal rules (Approvers or role) apply.</summary>
    NotByDepartment,
    /// <summary>Only the department's HODs (Hods) decide.</summary>
    Department,
    /// <summary>No department HOD: any person eligible by the step's normal rules decides.</summary>
    FallbackAnyHod,
    /// <summary>No department HOD: only Admin decides.</summary>
    FallbackAdmin,
    /// <summary>No department HOD: the step is skipped (an Admin decides when it cannot be skipped).</summary>
    FallbackSkip,
}

public record RouteResult(RouteKind Kind, List<DepartmentHod> Hods);

/// <summary>A per-call snapshot of the HOD mappings and the fallback mode, so deciding about many requests costs no extra queries.</summary>
public class RoutingContext
{
    public Dictionary<int, List<DepartmentHod>> HodsByDepartment { get; init; } = new();
    public Dictionary<int, Department> Departments { get; init; } = new();
    public string Fallback { get; init; } = HodFallbackMode.AnyHod;

    public Department? DepartmentOf(int? id) => id is int i && Departments.TryGetValue(i, out var d) ? d : null;
    public bool IsHodOf(ClaimsPrincipal u, int? departmentId) => departmentId is int d && HodsByDepartment.TryGetValue(d, out var l) && l.Any(h => HodRouting.Matches(h, u));
    public bool IsAnyHod(ClaimsPrincipal u) => HodsByDepartment.Values.Any(l => l.Any(h => HodRouting.Matches(h, u)));
}

/// <summary>The department routing rules (pure functions, unit tested).</summary>
public static class HodRouting
{
    public static bool Matches(DepartmentHod h, ClaimsPrincipal u)
    {
        var name = u.Identity?.Name;
        var mail = u.FindFirst(ClaimTypes.Email)?.Value;
        return (!string.IsNullOrEmpty(name) && h.Username.Equals(name, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrEmpty(mail) && !string.IsNullOrEmpty(h.Email) && h.Email.Equals(mail, StringComparison.OrdinalIgnoreCase));
    }

    static bool InStepList(ApprovalStep step, DepartmentHod h) =>
        string.IsNullOrWhiteSpace(step.Approvers)
        || MailService.Split(step.Approvers).Any(x => x.Equals(h.Username, StringComparison.OrdinalIgnoreCase) || (!string.IsNullOrEmpty(h.Email) && x.Equals(h.Email, StringComparison.OrdinalIgnoreCase)));

    /// <summary>The HODs a by-department step sends this request to: the department's HODs, narrowed by the step's Approvers, never the requester.</summary>
    public static List<DepartmentHod> HodsFor(int? departmentId, string requester, ApprovalStep step, RoutingContext ctx) =>
        departmentId is int d && ctx.HodsByDepartment.TryGetValue(d, out var all)
            ? all.Where(h => !h.Username.Equals(requester, StringComparison.OrdinalIgnoreCase) && InStepList(step, h)).ToList()
            : new();

    /// <summary>The HODs of a department, never the requester (used for visits, which have no approval steps).</summary>
    public static List<DepartmentHod> HodsOfDepartment(int? departmentId, string requester, RoutingContext? ctx) =>
        ctx != null && departmentId is int d && ctx.HodsByDepartment.TryGetValue(d, out var all)
            ? all.Where(h => !h.Username.Equals(requester, StringComparison.OrdinalIgnoreCase)).ToList() : new();

    /// <summary>
    /// May this person approve / reject this external visit? Admin always; the people listed in Settings > External visits keep their rights;
    /// the HODs of the requester's department (never the requester) may decide; when nobody is listed and the department has HODs only they and Admin decide,
    /// otherwise the old rule applies (anyone with the HOD role).
    /// </summary>
    public static bool CanDecideVisit(Dictionary<string, string> s, RoutingContext? ctx, int? departmentId, string requester, ClaimsPrincipal u)
    {
        if (u.IsInRole(Roles.Admin)) return true;
        var listed = !string.IsNullOrWhiteSpace(s.GetValueOrDefault("VisitApprovers"));
        if (listed && SettingsService.InUserList(s["VisitApprovers"], u)) return true;
        var hods = HodsOfDepartment(departmentId, requester, ctx);
        if (hods.Any(h => Matches(h, u))) return true;
        if (listed || hods.Count > 0) return false;
        // the department has HODs but the requester is the only one: they still cannot decide their own visit
        if (ctx != null && departmentId is int d && ctx.HodsByDepartment.ContainsKey(d) && requester.Equals(u.Identity?.Name, StringComparison.OrdinalIgnoreCase)) return false;
        return u.IsInRole(Roles.Hod);
    }

    /// <summary>How many submitted visits this person may decide (by the visit rule above).</summary>
    public static async Task<int> PendingVisitsAsync(AppDb db, Dictionary<string, string> s, RoutingContext? ctx, ClaimsPrincipal u) =>
        (await db.Visits.AsNoTracking().Where(v => v.Status == VisitStatus.Submitted).Select(v => new { v.DepartmentId, v.RequesterUsername }).ToListAsync())
            .Count(v => CanDecideVisit(s, ctx, v.DepartmentId, v.RequesterUsername, u));

    public static RouteResult Resolve(int? departmentId, string requester, ApprovalStep step, RoutingContext? ctx)
    {
        if (ctx == null || !step.ByDepartment) return new(RouteKind.NotByDepartment, new());
        var hods = HodsFor(departmentId, requester, step, ctx);
        if (hods.Count > 0) return new(RouteKind.Department, hods);
        return new(HodFallbackMode.Normalize(string.IsNullOrEmpty(step.HodFallback) ? ctx.Fallback : step.HodFallback) switch
        {
            HodFallbackMode.Admin => RouteKind.FallbackAdmin,
            HodFallbackMode.SkipStep => RouteKind.FallbackSkip,
            _ => RouteKind.FallbackAnyHod,
        }, new());
    }
}

/// <summary>
/// Departments managed in the app: who belongs to which department, who the HODs are, and how a user's AD department text maps onto them.
/// </summary>
public class DepartmentService
{
    private readonly AppDb _db;
    private readonly AuditService? _audit;
    public DepartmentService(AppDb db, AuditService? audit) { _db = db; _audit = audit; }

    /// <summary>Splits an alias list (semicolon, comma or new-line separated) into trimmed, non-empty values.</summary>
    public static List<string> Aliases(string? list) =>
        (list ?? "").Split(new[] { ';', '\n', '\r', '|' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).ToList();

    /// <summary>Finds the department whose aliases contain the AD value (case-insensitive, trimmed), active ones first. Null when none.</summary>
    public static Department? MatchAlias(IEnumerable<Department> departments, string? adValue)
    {
        var v = (adValue ?? "").Trim();
        if (v.Length == 0) return null;
        return departments.OrderByDescending(d => d.Active).ThenBy(d => d.Id)
            .FirstOrDefault(d => Aliases(d.AdAliases).Any(a => a.Equals(v, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Which department a person belongs to: the admin override first, then the AD department matched against the aliases, else none.</summary>
    public async Task<Department?> ResolveAsync(string username, string? adDepartment)
    {
        if (!string.IsNullOrWhiteSpace(username))
        {
            var u = username.Trim().ToLower();
            var ov = await _db.UserDepartments.AsNoTracking().FirstOrDefaultAsync(x => x.Username.ToLower() == u);
            if (ov != null)
            {
                var d = await _db.Departments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == ov.DepartmentId);
                if (d != null && d.Active) return d;
            }
        }
        if (string.IsNullOrWhiteSpace(adDepartment)) return null;
        var all = await _db.Departments.AsNoTracking().Where(d => d.Active).ToListAsync();
        return MatchAlias(all, adDepartment);
    }

    public Task<Department?> ResolveAsync(ClaimsPrincipal u) => ResolveAsync(u.Identity?.Name ?? "", u.FindFirst("department")?.Value);

    /// <summary>What a create form should show: the resolved department, and a dropdown when the person may choose (setting) or no department was resolved.</summary>
    public record FormChoice(Department? Resolved, List<Department> Options, bool Show);

    public async Task<FormChoice> FormChoiceAsync(ClaimsPrincipal u, Dictionary<string, string> settings)
    {
        var resolved = await ResolveAsync(u);
        var options = await ActiveAsync();
        var show = options.Count > 0 && (SettingsService.Bool(settings, "RequesterCanChooseDepartment") || resolved == null);
        return new FormChoice(resolved, options, show);
    }

    /// <summary>Picks the department id to store: the chosen one when the form offered a choice, otherwise the resolved one, otherwise what the request already had.</summary>
    public static int? Pick(FormChoice c, int? chosen, int? existing)
    {
        if (c.Show && chosen is int id && c.Options.Any(d => d.Id == id)) return id;
        if (c.Show && existing is int ex && chosen == null && c.Options.Any(d => d.Id == ex)) return ex;
        return c.Resolved?.Id ?? existing;
    }

    /// <summary>A department by id even when inactive (old requests keep showing it).</summary>
    public Task<Department?> ActiveOrAnyAsync(int? id) => id is int i ? _db.Departments.AsNoTracking().FirstOrDefaultAsync(d => d.Id == i) : Task.FromResult<Department?>(null);

    public Task<List<Department>> ActiveAsync() => _db.Departments.AsNoTracking().Where(d => d.Active).OrderBy(d => d.NameEn).ToListAsync();

    /// <summary>Loads the HOD mappings and the fallback mode once for a whole page or job.</summary>
    public static async Task<RoutingContext> LoadContextAsync(AppDb db, SettingsService settings)
    {
        var s = await settings.AllAsync();
        var hods = await db.DepartmentHods.AsNoTracking().ToListAsync();
        var deps = await db.Departments.AsNoTracking().ToDictionaryAsync(d => d.Id);
        return new RoutingContext
        {
            HodsByDepartment = hods.GroupBy(h => h.DepartmentId).ToDictionary(g => g.Key, g => g.ToList()),
            Departments = deps,
            Fallback = HodFallbackMode.Normalize(s.GetValueOrDefault("HodFallback")),
        };
    }

    /// <summary>Notes a department value seen at sign-in so the admin can map it to a department later.</summary>
    public async Task NoteSeenAsync(string? adDepartment)
    {
        var v = (adDepartment ?? "").Trim();
        if (v.Length == 0 || v.Length > 300) return;
        try
        {
            var row = await _db.SeenAdDepartments.FirstOrDefaultAsync(x => x.Value == v);
            if (row == null) _db.SeenAdDepartments.Add(new SeenAdDepartment { Value = v });
            else if (row.LastSeen < DateTime.UtcNow.AddHours(-12)) row.LastSeen = DateTime.UtcNow; else return;
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException) { _db.ChangeTracker.Clear(); } // two sign-ins at once: the other one stored it
    }

    /// <summary>Department text values (requests, visits, sign-ins) that match no alias of any department.</summary>
    public async Task<List<(string Value, int Count)>> UnmappedAsync()
    {
        var deps = await _db.Departments.AsNoTracking().ToListAsync();
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void Add(IEnumerable<string?> vals, bool weighted)
        {
            foreach (var x in vals) { var t = (x ?? "").Trim(); if (t.Length == 0) continue; counts[t] = counts.GetValueOrDefault(t) + (weighted ? 1 : 0); }
        }
        Add(await _db.Events.AsNoTracking().Select(e => e.RequesterDepartment).ToListAsync(), true);
        Add(await _db.Visits.AsNoTracking().Select(e => e.RequesterDepartment).ToListAsync(), true);
        Add(await _db.ResearchDocs.AsNoTracking().Select(e => e.UploaderDepartment).ToListAsync(), true);
        Add(await _db.SeenAdDepartments.AsNoTracking().Select(e => (string?)e.Value).ToListAsync(), false);
        return counts.Where(c => MatchAlias(deps, c.Key) == null).OrderByDescending(c => c.Value).ThenBy(c => c.Key).Select(c => (c.Key, c.Value)).ToList();
    }

    /// <summary>Fills DepartmentId on older requests and visits by alias match. Only rows without one are touched, so it is safe to run on every start.</summary>
    public async Task<int> BackfillAsync()
    {
        var deps = await _db.Departments.AsNoTracking().ToListAsync();
        if (deps.Count == 0) return 0;
        int n = 0;
        foreach (var e in await _db.Events.Where(e => e.DepartmentId == null && e.RequesterDepartment != null).ToListAsync())
            if (MatchAlias(deps, e.RequesterDepartment) is { } d) { e.DepartmentId = d.Id; n++; }
        foreach (var v in await _db.Visits.Where(e => e.DepartmentId == null && e.RequesterDepartment != null).ToListAsync())
            if (MatchAlias(deps, v.RequesterDepartment) is { } d) { v.DepartmentId = d.Id; n++; }
        if (n > 0) await _db.SaveChangesAsync();
        return n;
    }

    // ---- Admin operations (every change is audited under category "Admin"). Each returns an error message or null. ----

    private Task Log(string by, string action, string details) => _audit?.LogAsync(by, action, details) ?? Task.CompletedTask;

    /// <summary>Adds (id 0) or edits a department. The code must be unique; aliases may not be claimed by another department.</summary>
    public async Task<string?> SaveDepartmentAsync(int id, string? nameEn, string? nameAr, string? code, string? aliases, string by)
    {
        nameEn = (nameEn ?? "").Trim(); nameAr = (nameAr ?? "").Trim(); code = (code ?? "").Trim().ToUpperInvariant();
        if (nameEn.Length == 0 || nameAr.Length == 0 || nameEn.Length > 150 || nameAr.Length > 150) return "Give the department an English and an Arabic name.";
        if (code.Length == 0 || code.Length > 30 || code.Any(c => !(char.IsLetterOrDigit(c) || c is '-' or '_'))) return "The code must be short: letters, digits, - or _.";
        var list = Aliases(aliases);
        var others = await _db.Departments.Where(d => d.Id != id).ToListAsync();
        if (others.Any(d => d.Code == code)) return "Another department already uses this code.";
        var clash = list.FirstOrDefault(a => others.Any(d => Aliases(d.AdAliases).Any(x => x.Equals(a, StringComparison.OrdinalIgnoreCase))));
        if (clash != null) return $"The AD value \"{clash}\" already belongs to another department.";
        Department? d;
        if (id == 0) { d = new Department(); _db.Departments.Add(d); }
        else { d = await _db.Departments.FindAsync(id); if (d == null) return "Department not found."; }
        d.NameEn = nameEn; d.NameAr = nameAr; d.Code = code; d.AdAliases = list.Count == 0 ? null : string.Join("; ", list);
        await _db.SaveChangesAsync();
        await Log(by, "DepartmentSaved", $"{d.Code} ({d.NameEn}) aliases: {d.AdAliases}");
        await BackfillAsync();
        return null;
    }

    /// <summary>Activates or deactivates a department. Deactivated ones leave the pickers but stay on the requests that use them.</summary>
    public async Task<string?> SetActiveAsync(int id, bool active, string by)
    {
        var d = await _db.Departments.FindAsync(id);
        if (d == null) return "Department not found.";
        d.Active = active;
        await _db.SaveChangesAsync();
        await Log(by, "DepartmentActive", $"{d.Code}: {(active ? "active" : "inactive")}");
        return null;
    }

    /// <summary>Deletes a department that nothing uses yet. A used one can only be deactivated.</summary>
    public async Task<string?> DeleteUnusedAsync(int id, string by)
    {
        var d = await _db.Departments.FindAsync(id);
        if (d == null) return "Department not found.";
        if (await _db.Events.AnyAsync(e => e.DepartmentId == id) || await _db.Visits.AnyAsync(v => v.DepartmentId == id)
            || await _db.DepartmentHods.AnyAsync(h => h.DepartmentId == id) || await _db.UserDepartments.AnyAsync(u => u.DepartmentId == id))
            return "This department is in use: deactivate it instead.";
        _db.Departments.Remove(d);
        await _db.SaveChangesAsync();
        await Log(by, "DepartmentSaved", $"Deleted unused department {d.Code}");
        return null;
    }

    /// <summary>Adds an AD value to a department's aliases (the one-click action for unmapped values), then fills the older requests.</summary>
    public async Task<string?> AddAliasAsync(int id, string? value, string by)
    {
        var v = (value ?? "").Trim();
        if (v.Length == 0 || v.Length > 300) return "Nothing to add.";
        var all = await _db.Departments.ToListAsync();
        var d = all.FirstOrDefault(x => x.Id == id);
        if (d == null) return "Department not found.";
        if (MatchAlias(all, v) is { } owner && owner.Id != id) return $"This value already belongs to {owner.NameEn}.";
        var list = Aliases(d.AdAliases);
        if (!list.Any(a => a.Equals(v, StringComparison.OrdinalIgnoreCase))) list.Add(v);
        d.AdAliases = string.Join("; ", list);
        await _db.SaveChangesAsync();
        await Log(by, "DepartmentAlias", $"{d.Code} <- \"{v}\"");
        await BackfillAsync();
        return null;
    }

    /// <summary>Makes a person (found in AD by username or email) an HOD of a department. Their name and email are filled in from AD when it knows them.</summary>
    public async Task<string?> AddHodAsync(int departmentId, string? login, string by, IAuthService? auth)
    {
        var l = (login ?? "").Trim();
        if (l.Length == 0 || l.Length > 200) return "Enter a username or email.";
        var d = await _db.Departments.FindAsync(departmentId);
        if (d == null) return "Department not found.";
        string username = l, display = "", email = l.Contains('@') ? l : "";
        if (auth != null)
        {
            try { var r = await auth.LookupAsync(l); if (r.User != null) { username = r.User.Username; display = r.User.DisplayName; if (!string.IsNullOrWhiteSpace(r.User.Email)) email = r.User.Email!; } }
            catch (Exception) { /* AD not reachable: keep what was typed */ }
        }
        if (await _db.DepartmentHods.AnyAsync(h => h.DepartmentId == departmentId && h.Username.ToLower() == username.ToLower())) return "This person is already an HOD of the department.";
        _db.DepartmentHods.Add(new DepartmentHod { DepartmentId = departmentId, Username = username, DisplayName = display.Length == 0 ? null : display, Email = email.Length == 0 ? null : email, AssignedBy = by });
        await _db.SaveChangesAsync();
        await Log(by, "DepartmentHodAdded", $"{username} is HOD of {d.Code}");
        return null;
    }

    public async Task<string?> RemoveHodAsync(int id, string by)
    {
        var h = await _db.DepartmentHods.FindAsync(id);
        if (h == null) return "Not found.";
        var d = await _db.Departments.FindAsync(h.DepartmentId);
        _db.DepartmentHods.Remove(h);
        await _db.SaveChangesAsync();
        await Log(by, "DepartmentHodRemoved", $"{h.Username} is no longer HOD of {d?.Code}");
        return null;
    }

    /// <summary>Sets (or changes) the admin override that puts a person in a department whatever AD says.</summary>
    public async Task<string?> SetUserDepartmentAsync(string? username, int departmentId, string by)
    {
        var u = (username ?? "").Trim();
        if (u.Length == 0 || u.Length > 100) return "Enter a username.";
        var d = await _db.Departments.FindAsync(departmentId);
        if (d == null || !d.Active) return "Choose an active department.";
        var row = await _db.UserDepartments.FirstOrDefaultAsync(x => x.Username.ToLower() == u.ToLower());
        if (row == null) _db.UserDepartments.Add(new UserDepartment { Username = u, DepartmentId = departmentId, AssignedBy = by });
        else { row.DepartmentId = departmentId; row.AssignedBy = by; row.AssignedAt = DateTime.UtcNow; }
        await _db.SaveChangesAsync();
        await Log(by, "UserDepartmentSet", $"{u} -> {d.Code}");
        return null;
    }

    public async Task<string?> RemoveUserDepartmentAsync(int id, string by)
    {
        var row = await _db.UserDepartments.FindAsync(id);
        if (row == null) return "Not found.";
        _db.UserDepartments.Remove(row);
        await _db.SaveChangesAsync();
        await Log(by, "UserDepartmentRemoved", row.Username);
        return null;
    }

    /// <summary>Creates the tables and columns on an existing database (EnsureCreated adds neither). Safe to repeat.</summary>
    public static async Task EnsureSchemaAsync(AppDb db, bool sqlServer)
    {
        if (sqlServer)
        {
            await db.Database.ExecuteSqlRawAsync("IF OBJECT_ID(N'Departments') IS NULL CREATE TABLE Departments (Id INT IDENTITY PRIMARY KEY, NameEn NVARCHAR(150) NOT NULL, NameAr NVARCHAR(150) NOT NULL, Code NVARCHAR(30) NOT NULL, Active BIT NOT NULL, AdAliases NVARCHAR(2000) NULL); IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_Departments_Code') CREATE UNIQUE INDEX IX_Departments_Code ON Departments(Code)");
            await db.Database.ExecuteSqlRawAsync("IF OBJECT_ID(N'DepartmentHods') IS NULL CREATE TABLE DepartmentHods (Id INT IDENTITY PRIMARY KEY, DepartmentId INT NOT NULL, Username NVARCHAR(100) NOT NULL, Email NVARCHAR(200) NULL, DisplayName NVARCHAR(200) NULL, AssignedBy NVARCHAR(100) NOT NULL, AssignedAt DATETIME2 NOT NULL); IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_DepartmentHods_DepartmentId_Username') CREATE UNIQUE INDEX IX_DepartmentHods_DepartmentId_Username ON DepartmentHods(DepartmentId, Username)");
            await db.Database.ExecuteSqlRawAsync("IF OBJECT_ID(N'UserDepartments') IS NULL CREATE TABLE UserDepartments (Id INT IDENTITY PRIMARY KEY, Username NVARCHAR(100) NOT NULL, DepartmentId INT NOT NULL, AssignedBy NVARCHAR(100) NOT NULL, AssignedAt DATETIME2 NOT NULL); IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_UserDepartments_Username') CREATE UNIQUE INDEX IX_UserDepartments_Username ON UserDepartments(Username)");
            await db.Database.ExecuteSqlRawAsync("IF OBJECT_ID(N'SeenAdDepartments') IS NULL CREATE TABLE SeenAdDepartments (Id INT IDENTITY PRIMARY KEY, Value NVARCHAR(300) NOT NULL, LastSeen DATETIME2 NOT NULL); IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_SeenAdDepartments_Value') CREATE UNIQUE INDEX IX_SeenAdDepartments_Value ON SeenAdDepartments(Value)");
            await db.Database.ExecuteSqlRawAsync("IF COL_LENGTH('Events','DepartmentId') IS NULL ALTER TABLE Events ADD DepartmentId INT NULL");
            await db.Database.ExecuteSqlRawAsync("IF COL_LENGTH('Visits','DepartmentId') IS NULL ALTER TABLE Visits ADD DepartmentId INT NULL");
            await db.Database.ExecuteSqlRawAsync("IF COL_LENGTH('ApprovalSteps','ByDepartment') IS NULL BEGIN ALTER TABLE ApprovalSteps ADD ByDepartment BIT NOT NULL DEFAULT 0; EXEC('UPDATE ApprovalSteps SET ByDepartment = 1 WHERE Role = ''HOD''') END");
            await db.Database.ExecuteSqlRawAsync("IF COL_LENGTH('ApprovalSteps','ReminderDays') IS NULL ALTER TABLE ApprovalSteps ADD ReminderDays INT NULL");
            await db.Database.ExecuteSqlRawAsync("IF COL_LENGTH('Visits','ReminderSentAt') IS NULL ALTER TABLE Visits ADD ReminderSentAt DATETIME2 NULL");
            await db.Database.ExecuteSqlRawAsync("IF COL_LENGTH('FoodRequests','ReminderSentAt') IS NULL ALTER TABLE FoodRequests ADD ReminderSentAt DATETIME2 NULL");
            await db.Database.ExecuteSqlRawAsync("IF COL_LENGTH('ApprovalSteps','Flow') IS NULL ALTER TABLE ApprovalSteps ADD Flow NVARCHAR(10) NOT NULL DEFAULT 'Event'");
            await db.Database.ExecuteSqlRawAsync("IF COL_LENGTH('Visits','CurrentStepId') IS NULL ALTER TABLE Visits ADD CurrentStepId INT NULL; IF COL_LENGTH('Visits','StepStartedAt') IS NULL ALTER TABLE Visits ADD StepStartedAt DATETIME2 NULL");
            await db.Database.ExecuteSqlRawAsync("IF COL_LENGTH('FoodRequests','CurrentStepId') IS NULL ALTER TABLE FoodRequests ADD CurrentStepId INT NULL; IF COL_LENGTH('FoodRequests','StepStartedAt') IS NULL ALTER TABLE FoodRequests ADD StepStartedAt DATETIME2 NULL; IF COL_LENGTH('FoodRequests','DepartmentId') IS NULL ALTER TABLE FoodRequests ADD DepartmentId INT NULL; IF COL_LENGTH('FoodRequests','RequesterUsername') IS NULL BEGIN ALTER TABLE FoodRequests ADD RequesterUsername NVARCHAR(MAX) NOT NULL DEFAULT ''; EXEC('UPDATE f SET RequesterUsername = e.RequesterUsername, DepartmentId = e.DepartmentId FROM FoodRequests f JOIN Events e ON e.Id = f.EventRequestId') END");
            await db.Database.ExecuteSqlRawAsync("IF OBJECT_ID(N'FlowDecisions') IS NULL CREATE TABLE FlowDecisions (Id INT IDENTITY PRIMARY KEY, Flow NVARCHAR(10) NOT NULL, RequestId INT NOT NULL, StepId INT NULL, StepName NVARCHAR(MAX) NULL, ApproverUsername NVARCHAR(MAX) NOT NULL, ApproverName NVARCHAR(MAX) NOT NULL, Approved BIT NOT NULL, Comment NVARCHAR(MAX) NULL, DecidedAt DATETIME2 NOT NULL); IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_FlowDecisions_Flow_RequestId') CREATE INDEX IX_FlowDecisions_Flow_RequestId ON FlowDecisions(Flow, RequestId)");
            await db.Database.ExecuteSqlRawAsync("IF COL_LENGTH('ApprovalSteps','HodFallback') IS NULL ALTER TABLE ApprovalSteps ADD HodFallback NVARCHAR(10) NULL");
            return;
        }
        if (db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM pragma_table_info('ApprovalSteps') WHERE name='ReminderDays'").AsEnumerable().First() == 0)
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE ApprovalSteps ADD COLUMN ReminderDays INTEGER NULL");
        if (db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM pragma_table_info('Visits') WHERE name='ReminderSentAt'").AsEnumerable().First() == 0)
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE Visits ADD COLUMN ReminderSentAt TEXT NULL");
        if (db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM pragma_table_info('FoodRequests') WHERE name='ReminderSentAt'").AsEnumerable().First() == 0)
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE FoodRequests ADD COLUMN ReminderSentAt TEXT NULL");
        if (db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM pragma_table_info('ApprovalSteps') WHERE name='Flow'").AsEnumerable().First() == 0)
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE ApprovalSteps ADD COLUMN Flow TEXT NOT NULL DEFAULT 'Event'");
        if (db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM pragma_table_info('Visits') WHERE name='CurrentStepId'").AsEnumerable().First() == 0)
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE Visits ADD COLUMN CurrentStepId INTEGER NULL");
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE Visits ADD COLUMN StepStartedAt TEXT NULL");
        }
        if (db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM pragma_table_info('FoodRequests') WHERE name='CurrentStepId'").AsEnumerable().First() == 0)
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE FoodRequests ADD COLUMN CurrentStepId INTEGER NULL");
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE FoodRequests ADD COLUMN StepStartedAt TEXT NULL");
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE FoodRequests ADD COLUMN DepartmentId INTEGER NULL");
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE FoodRequests ADD COLUMN RequesterUsername TEXT NOT NULL DEFAULT ''");
            await db.Database.ExecuteSqlRawAsync("UPDATE FoodRequests SET RequesterUsername = COALESCE((SELECT RequesterUsername FROM Events WHERE Events.Id = FoodRequests.EventRequestId), ''), DepartmentId = (SELECT DepartmentId FROM Events WHERE Events.Id = FoodRequests.EventRequestId)");
        }
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE IF NOT EXISTS FlowDecisions (Id INTEGER PRIMARY KEY AUTOINCREMENT, Flow TEXT NOT NULL, RequestId INTEGER NOT NULL, StepId INTEGER NULL, StepName TEXT NULL, ApproverUsername TEXT NOT NULL, ApproverName TEXT NOT NULL, Approved INTEGER NOT NULL, Comment TEXT NULL, DecidedAt TEXT NOT NULL); CREATE INDEX IF NOT EXISTS IX_FlowDecisions_Flow_RequestId ON FlowDecisions(Flow, RequestId)");
        if (db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM pragma_table_info('ApprovalSteps') WHERE name='HodFallback'").AsEnumerable().First() == 0)
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE ApprovalSteps ADD COLUMN HodFallback TEXT NULL");
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE IF NOT EXISTS Departments (Id INTEGER PRIMARY KEY AUTOINCREMENT, NameEn TEXT NOT NULL, NameAr TEXT NOT NULL, Code TEXT NOT NULL, Active INTEGER NOT NULL, AdAliases TEXT NULL); CREATE UNIQUE INDEX IF NOT EXISTS IX_Departments_Code ON Departments(Code)");
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE IF NOT EXISTS DepartmentHods (Id INTEGER PRIMARY KEY AUTOINCREMENT, DepartmentId INTEGER NOT NULL, Username TEXT NOT NULL, Email TEXT NULL, DisplayName TEXT NULL, AssignedBy TEXT NOT NULL, AssignedAt TEXT NOT NULL); CREATE UNIQUE INDEX IF NOT EXISTS IX_DepartmentHods_DepartmentId_Username ON DepartmentHods(DepartmentId, Username)");
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE IF NOT EXISTS UserDepartments (Id INTEGER PRIMARY KEY AUTOINCREMENT, Username TEXT NOT NULL, DepartmentId INTEGER NOT NULL, AssignedBy TEXT NOT NULL, AssignedAt TEXT NOT NULL); CREATE UNIQUE INDEX IF NOT EXISTS IX_UserDepartments_Username ON UserDepartments(Username)");
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE IF NOT EXISTS SeenAdDepartments (Id INTEGER PRIMARY KEY AUTOINCREMENT, Value TEXT NOT NULL, LastSeen TEXT NOT NULL); CREATE UNIQUE INDEX IF NOT EXISTS IX_SeenAdDepartments_Value ON SeenAdDepartments(Value)");
        if (db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM pragma_table_info('Events') WHERE name='DepartmentId'").AsEnumerable().First() == 0)
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE Events ADD COLUMN DepartmentId INTEGER NULL");
        if (db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM pragma_table_info('Visits') WHERE name='DepartmentId'").AsEnumerable().First() == 0)
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE Visits ADD COLUMN DepartmentId INTEGER NULL");
        if (db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM pragma_table_info('ApprovalSteps') WHERE name='ByDepartment'").AsEnumerable().First() == 0)
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE ApprovalSteps ADD COLUMN ByDepartment INTEGER NOT NULL DEFAULT 0");
            await db.Database.ExecuteSqlRawAsync("UPDATE ApprovalSteps SET ByDepartment = 1 WHERE Role = 'HOD'");
        }
    }
}
