using System.Globalization;
using System.Text;
using Dcd.Web.Data;
using Dcd.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Data;
using Microsoft.EntityFrameworkCore;

namespace Dcd.Web.Controllers;

[Route("admin")]
[Authorize(Roles = "Administrator")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AdminController(AppDbContext db, PortfolioStore portfolio) : Controller
{
    private IQueryable<string> AdministratorIds =>
        db.UserRoles.Where(membership => db.Roles.Any(role =>
            role.Id == membership.RoleId && role.NormalizedName == "ADMINISTRATOR"))
            .Select(membership => membership.UserId);

    private IQueryable<AdminUser> UserDetails(string? id = null) => db.Users.AsNoTracking().Where(u => id == null || u.Id == id)
        .OrderByDescending(u => u.JoinedAt).ThenBy(u => u.Id)
        .Select(u => new AdminUser(u.Id, u.FirstName, u.LastName, u.Email ?? "", u.Active,
            u.JoinedAt, u.LastSignInAt, AdministratorIds.Contains(u.Id)));

    private static IQueryable<AdminEvent> ActivityDetails(IQueryable<ActivityEntry> entries) =>
        entries
            .OrderByDescending(e => e.OccurredAt).ThenByDescending(e => e.Id)
            .Select(e => new AdminEvent(e.Id, e.Action, e.Subject, e.Icon, e.Actor, e.OccurredAt));

    [HttpGet("{sectionKey?}")]
    public async Task<IActionResult> Index(string sectionKey = "dashboard", int pageNumber = 1, DateOnly? start = null, DateOnly? end = null)
    {
        if (string.Equals(sectionKey, "activity-logs", StringComparison.OrdinalIgnoreCase))
            return RedirectToAction(nameof(Index), new { sectionKey = "activity" });
        if (string.Equals(sectionKey, "hero", StringComparison.OrdinalIgnoreCase))
            return RedirectToAction(nameof(Index), new { sectionKey = "home" });

        var section = FindSection(sectionKey);
        if (section is null) return NotFound();

        if (section.Key == "activity" && (!ModelState.IsValid || start > end)) return BadRequest("Choose a valid date range.");
        var page = new AdminPage(section, await portfolio.ReadAsync());
        return View(section.Key switch
        {
            "users" => page with { Users = await UserDetails().ToArrayAsync() },
            "activity" => await ActivityPage(page, pageNumber, start, end),
            "reports" => page with { Days = await ReportDays(), Hours = await ReportHours() },
            "dashboard" => page with { Days = await ReportDays(), Hours = await ReportHours(), Events = await ActivityDetails(db.Activities).Take(10).ToArrayAsync(),
                SignIns = await RecentSignIns() },
            _ => page
        });
    }

    private async Task<AdminPage> ActivityPage(AdminPage page, int pageNumber, DateOnly? start, DateOnly? end)
    {
        const int pageSize = 25;
        var entries = db.Activities.AsQueryable();
        var bounds = await entries.GroupBy(e => 1)
            .Select(g => new { First = g.Min(e => e.OccurredAt), Last = g.Max(e => e.OccurredAt) }).SingleOrDefaultAsync();
        if (bounds is null) return page;
        var earliest = DateOnly.FromDateTime(bounds.First);
        var latest = DateOnly.FromDateTime(bounds.Last);
        var first = start ?? earliest;
        var last = end ?? latest;
        var from = first.ToDateTime(TimeOnly.MinValue);
        var through = last.ToDateTime(TimeOnly.MaxValue);
        entries = entries.Where(e => e.OccurredAt >= from && e.OccurredAt <= through);
        var count = await entries.CountAsync();
        var pages = Math.Max(1, (int)Math.Ceiling(count / (double)pageSize));
        var current = Math.Clamp(pageNumber, 1, pages);
        return page with {
            Events = await ActivityDetails(entries).Skip((current - 1) * pageSize).Take(pageSize).ToArrayAsync(),
            ActivityPageNumber = current, ActivityPageCount = pages,
            ActivityDates = new("activity-dates", start == null && end == null ? "All dates" : $"{first:MMM d, yyyy} to {last:MMM d, yyyy}",
                earliest, latest, first, last)
        };
    }

    [HttpPost("users/{recordKey}/status")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SetStatus(string recordKey, bool? active)
    {
        if (!ModelState.IsValid || active is null) return BadRequest();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var user = await db.Users.FindAsync(recordKey);
        if (user is null) return NotFound();
        if (await AdministratorIds.ContainsAsync(recordKey)) return Forbid();
        if (user.Active != active.Value)
        {
            user.Active = active.Value;
            user.SecurityStamp = Guid.NewGuid().ToString();
            user.ConcurrencyStamp = Guid.NewGuid().ToString();
            ActivityLog.Add(db, user.Active ? "User activated" : "User deactivated",
                user.Email ?? user.Id, "users", User.Identity!.Name!);
            await db.SaveChangesAsync();
        }
        await transaction.CommitAsync();
        TempData["ContentMessage"] = active.Value ? "Account activated." : "Account deactivated. Sign-in is disabled.";
        return RedirectToAction(nameof(Index), new { sectionKey = "users" });
    }

    [HttpGet("reports/export.csv")]
    public async Task<IActionResult> ExportReport(DateOnly? start, DateOnly? end)
    {
        if (!ModelState.IsValid) return BadRequest("Choose valid report dates.");
        var days = await ReportDays();
        var first = start ?? days[0].Date;
        var last = end ?? days[^1].Date;
        if (first < days[0].Date || last > days[^1].Date || first > last)
            return BadRequest("Choose dates within the report period.");

        var csv = new StringBuilder("\uFEFFDate,Sign-ups,Total users,Enabled accounts,Disabled accounts,Recorded sign-ins\r\n");
        foreach (var day in days.Where(day => day.Date >= first && day.Date <= last))
            csv.Append(FormattableString.Invariant($"{day.Date:yyyy-MM-dd},{day.Signups},{day.Total},{day.Total - day.Inactive},{day.Inactive},{day.SignIns}\r\n"));

        var filename = FormattableString.Invariant($"user-report-{first:yyyy-MM-dd}_{last:yyyy-MM-dd}.csv");
        return File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", filename);
    }

    private async Task<SignInCounts> RecentSignIns()
    {
        var now = DateTime.UtcNow;
        var today = now.Date;
        var week = today.AddDays(-6);
        var month = today.AddDays(1 - today.Day);
        var earliest = week < month ? week : month;
        return await db.Users.Where(user => user.LastSignInAt >= earliest && user.LastSignInAt <= now)
            .GroupBy(user => 1)
            .Select(group => new SignInCounts(group.Count(user => user.LastSignInAt >= today),
                group.Count(user => user.LastSignInAt >= week), group.Count(user => user.LastSignInAt >= month)))
            .SingleOrDefaultAsync() ?? new(0, 0, 0);
    }

    private async Task<AnalyticsHour[]> ReportHours()
    {
        var now = DateTime.UtcNow;
        var start = now.Date;
        // SQL Server counts the rows. We fill in hours with no activity below.
        var registrations = await db.Users.Where(u => u.JoinedAt >= start && u.JoinedAt <= now)
            .GroupBy(u => u.JoinedAt.Hour).Select(g => new { Hour = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Hour, x => x.Count);
        var visits = await db.SignInHistory.Where(s => s.OccurredAt >= start && s.OccurredAt <= now)
            .GroupBy(s => s.OccurredAt.Hour).Select(g => new { Hour = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Hour, x => x.Count);
        return Enumerable.Range(0, now.Hour + 1)
            .Select(hour => new AnalyticsHour(hour, registrations.GetValueOrDefault(hour), visits.GetValueOrDefault(hour))).ToArray();
    }

    private async Task<AdminAnalyticsDay[]> ReportDays()
    {
        var registrations = await db.Users.GroupBy(u => DateOnly.FromDateTime(u.JoinedAt))
            .Select(g => new { Date = g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Date, x => x.Count);
        var changes = await db.Activities.Where(e => e.Action == "User activated" || e.Action == "User deactivated")
            .GroupBy(e => DateOnly.FromDateTime(e.OccurredAt))
            .Select(g => new { Date = g.Key, Delta = g.Sum(e => e.Action == "User deactivated" ? 1 : -1) })
            .ToDictionaryAsync(x => x.Date, x => x.Delta);
        var signIns = await db.SignInHistory.GroupBy(s => DateOnly.FromDateTime(s.OccurredAt))
            .Select(g => new { Date = g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Date, x => x.Count);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var earliest = registrations.Keys.Concat(changes.Keys).DefaultIfEmpty(today).Min();
        var first = new DateOnly(earliest.Year, earliest.Month, 1);
        var days = new List<AdminAnalyticsDay>();
        int total = 0, inactive = 0;
        for (var date = first; date <= today; date = date.AddDays(1))
        {
            var signups = registrations.GetValueOrDefault(date);
            total += signups;
            inactive += changes.GetValueOrDefault(date);
            days.Add(new(date, signups, total, inactive, signIns.GetValueOrDefault(date)));
        }
        return days.ToArray();
    }

    [HttpGet("{sectionKey}/{recordKey}")]
    public async Task<IActionResult> Record(string sectionKey, string recordKey)
    {
        var section = FindSection(sectionKey);
        if (section is null) return NotFound();

        var content = await portfolio.ReadAsync();
        AdminRecordPage? record;
        if (section.Key == "users")
        {
            var user = await UserDetails(recordKey).SingleOrDefaultAsync();
            record = user is null ? null : new(user.Name, [], User: user);
        }
        else if (section.Key == "activity")
        {
            if (!long.TryParse(recordKey, NumberStyles.None, CultureInfo.InvariantCulture, out var id)) return NotFound();
            var item = await ActivityDetails(db.Activities.Where(e => e.Id == id)).SingleOrDefaultAsync();
            record = item is null ? null : new(item.Action, [], Activity: item);
        }
        else record = AdminRecords.Find(section.Key, recordKey, content);
        return record is null ? NotFound() : View(new AdminPage(section, content, record));
    }

    private static AdminSection? FindSection(string key) => AdminPreview.Sections.FirstOrDefault(section =>
        string.Equals(section.Key, key, StringComparison.OrdinalIgnoreCase));
}
