using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Mangrove.Cms.Data;
using Mangrove.Cms.Models;
using Mangrove.Cms.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Mangrove.Cms.Areas.Admin.Controllers;

/// <summary>Admin › Logs: the activity (audit) trail from the database and the rolling system log files.</summary>
[Authorize(Policy = Policies.Admin)]
public partial class LogsController : AdminController
{
    private const int PageSize = 50;
    private const int TailBytes = 2 * 1024 * 1024;   // the system log viewer reads the last 2 MB of a file
    private const int MaxEntries = 1000;

    private readonly CmsDbContext _db;
    private readonly LogDirectory _dir;

    public LogsController(CmsDbContext db, LogDirectory dir)
    {
        _db = db;
        _dir = dir;
    }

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

    [HttpGet, ActionName("System")]
    public IActionResult SystemLog(string? file, string? level, string? q)
    {
        var files = ListFiles();
        var selected = files.FirstOrDefault(x => x.Name == file) ?? files.FirstOrDefault();
        var entries = new List<SystemLogEntry>();
        var truncated = false;
        if (selected != null)
        {
            (entries, truncated) = ReadTail(selected.FullName);
            var min = level switch { "warning" => 1, "error" => 2, _ => 0 };
            if (min > 0) entries = entries.Where(e => e.Severity >= min).ToList();
            if (!string.IsNullOrWhiteSpace(q))
                entries = entries.Where(e => e.Text.Contains(q.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            entries.Reverse(); // newest first
            if (entries.Count > MaxEntries) { entries = entries.Take(MaxEntries).ToList(); truncated = true; }
        }

        ViewBag.Files = files;
        ViewBag.Selected = selected?.Name;
        ViewBag.Level = level;
        ViewBag.Q = q;
        ViewBag.Truncated = truncated;
        return View(entries);
    }

    [HttpGet]
    public async Task<IActionResult> Download(string file)
    {
        var f = ListFiles().FirstOrDefault(x => x.Name == file);
        if (f == null) return NotFound();
        await Activity.InfoAsync("logs.download", f.Name);
        var stream = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return File(stream, "text/plain", f.Name);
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

    private List<FileInfo> ListFiles()
    {
        var dir = new DirectoryInfo(_dir.Path);
        if (!dir.Exists) return new();
        // Only files the logger writes; nothing else in the folder can be read through this page.
        return dir.GetFiles("mangrove-*.log")
            .Where(f => LogFileName().IsMatch(f.Name))
            .OrderByDescending(f => f.Name, StringComparer.Ordinal)
            .ToList();
    }

    private static (List<SystemLogEntry>, bool) ReadTail(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var truncated = fs.Length > TailBytes;
        if (truncated) fs.Seek(-TailBytes, SeekOrigin.End);
        using var reader = new StreamReader(fs, Encoding.UTF8);
        if (truncated) reader.ReadLine(); // drop the partial first line

        var entries = new List<SystemLogEntry>();
        SystemLogEntry? current = null;
        while (reader.ReadLine() is { } line)
        {
            var m = EntryStart().Match(line);
            if (m.Success)
            {
                current = new SystemLogEntry(m.Groups["time"].Value, m.Groups["level"].Value, new StringBuilder(m.Groups["rest"].Value));
                entries.Add(current);
            }
            else if (current != null)
            {
                current.Body.Append('\n').Append(line); // exception stack trace or a multi-line message
            }
        }
        return (entries, truncated);
    }

    private static string? Csv(string? v)
    {
        if (string.IsNullOrEmpty(v)) return "";
        // Neutralise spreadsheet formulas, then quote.
        if ("=+-@\t\r".Contains(v[0])) v = "'" + v;
        return "\"" + v.Replace("\"", "\"\"") + "\"";
    }

    [GeneratedRegex(@"^mangrove-\d{8}(_\d{3})?\.log$")]
    private static partial Regex LogFileName();

    [GeneratedRegex(@"^(?<time>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} [+-]\d{2}:\d{2}) \[(?<level>[A-Z]{3})\] (?<rest>.*)$")]
    private static partial Regex EntryStart();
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

public sealed record SystemLogEntry(string Time, string Level, StringBuilder Body)
{
    public string Text => Body.ToString();
    /// <summary>0 = information or lower, 1 = warning, 2 = error or fatal.</summary>
    public int Severity => Level switch { "WRN" => 1, "ERR" or "FTL" => 2, _ => 0 };
}
