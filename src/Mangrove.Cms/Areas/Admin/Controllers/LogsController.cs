using System.Globalization;
using System.Text;
using Mangrove.Cms.Data;
using Mangrove.Cms.Models;
using Mangrove.Cms.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Mangrove.Cms.Areas.Admin.Controllers;

/// <summary>Admin › Logs: the activity (audit) trail of this website. The system log covers all websites: see Areas/Platform.</summary>
[Authorize(Policy = Policies.Admin)]
public class LogsController : AdminController
{
    private const int PageSize = 50;

    private readonly CmsDbContext _db;

    public LogsController(CmsDbContext db) => _db = db;

    public async Task<IActionResult> Index([FromQuery] ActivityFilter f, int page = 1)
    {
        var query = Filter(f);
        page = Math.Max(1, page);
        var total = await query.CountAsync();
        var items = await query.OrderByDescending(a => a.Id).Skip((page - 1) * PageSize).Take(PageSize).ToListAsync();

        ViewBag.Filter = f;
        ViewBag.Categories = await _db.ActivityLogs.AsNoTracking().Select(a => a.Category).Distinct().OrderBy(c => c).ToListAsync();
        var since = DateTime.UtcNow.AddHours(-24);
        ViewBag.FailedLogins24h = await _db.ActivityLogs.CountAsync(a => a.Action == "auth.failed" && a.At >= since);
        return View(new PagedResult<ActivityLog>(items, page, PageSize, total));
    }

    /// <summary>The filtered activity list as CSV (up to 50 000 rows).</summary>
    [HttpGet]
    public async Task<IActionResult> Export([FromQuery] ActivityFilter f)
    {
        var rows = await Filter(f).OrderByDescending(a => a.Id).Take(50_000).ToListAsync();
        var sb = new StringBuilder("Time (UTC),Level,Action,User,Target,Details,IP,User agent\n");
        foreach (var a in rows)
            sb.AppendJoin(',', new[]
            {
                a.At.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), a.Level.ToString(), a.Action,
                a.UserName, a.Target, a.Details, a.Ip, a.UserAgent,
            }.Select(Csv)).Append('\n');
        await Activity.InfoAsync("logs.export", $"{rows.Count} row(s)", f.Describe());
        // BOM so Excel opens Bangla and other non-Latin text correctly.
        return File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray(),
            "text/csv", $"activity-{DateTime.UtcNow:yyyyMMdd-HHmm}.csv");
    }

    private IQueryable<ActivityLog> Filter(ActivityFilter f)
    {
        var query = _db.ActivityLogs.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(f.Category)) query = query.Where(a => a.Category == f.Category);
        if (f.Level.HasValue) query = query.Where(a => a.Level >= f.Level);
        if (f.From.HasValue) query = query.Where(a => a.At >= f.From.Value.ToDateTime(TimeOnly.MinValue));
        if (f.To.HasValue) query = query.Where(a => a.At < f.To.Value.AddDays(1).ToDateTime(TimeOnly.MinValue));
        if (!string.IsNullOrWhiteSpace(f.Q))
        {
            var like = $"%{f.Q.Trim()}%";
            query = query.Where(a => EF.Functions.Like(a.Action, like) || EF.Functions.Like(a.UserName ?? "", like)
                || EF.Functions.Like(a.Target ?? "", like) || EF.Functions.Like(a.Details ?? "", like)
                || EF.Functions.Like(a.Ip ?? "", like));
        }
        return query;
    }

    private static string? Csv(string? v)
    {
        if (string.IsNullOrEmpty(v)) return "";
        // Neutralise spreadsheet formulas, then quote.
        if ("=+-@\t\r".Contains(v[0])) v = "'" + v;
        return "\"" + v.Replace("\"", "\"\"") + "\"";
    }
}

public class ActivityFilter
{
    public string? Category { get; set; }
    public ActivityLevel? Level { get; set; }
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
    public string? Q { get; set; }

    public string QueryString(int? page = null)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(Category)) parts.Add("category=" + Uri.EscapeDataString(Category));
        if (Level.HasValue) parts.Add("level=" + Level);
        if (From.HasValue) parts.Add("from=" + From.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        if (To.HasValue) parts.Add("to=" + To.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(Q)) parts.Add("q=" + Uri.EscapeDataString(Q));
        if (page is > 1) parts.Add("page=" + page);
        return parts.Count == 0 ? "" : "?" + string.Join('&', parts);
    }

    public string Describe() =>
        string.Join(", ", new[]
        {
            Category != null ? $"category {Category}" : null, Level.HasValue ? $"level ≥ {Level}" : null,
            From.HasValue ? $"from {From:yyyy-MM-dd}" : null, To.HasValue ? $"to {To:yyyy-MM-dd}" : null,
            !string.IsNullOrWhiteSpace(Q) ? $"search “{Q}”" : null,
        }.Where(x => x != null)) is { Length: > 0 } s ? s : "no filter";
}
