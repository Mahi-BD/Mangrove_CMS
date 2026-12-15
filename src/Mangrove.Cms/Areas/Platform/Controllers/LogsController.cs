using System.Text;
using System.Text.RegularExpressions;
using Mangrove.Cms.Services;
using Microsoft.AspNetCore.Mvc;

namespace Mangrove.Cms.Areas.Platform.Controllers;

/// <summary>The rolling system log files. They mix all websites, so website administrators can't see them.</summary>
public partial class LogsController : PlatformController
{
    private const int TailBytes = 2 * 1024 * 1024;   // the viewer reads the last 2 MB of a file
    private const int MaxEntries = 1000;

    private readonly LogDirectory _dir;
    private readonly ILogger<LogsController> _log;

    public LogsController(LogDirectory dir, ILogger<LogsController> log)
    {
        _dir = dir;
        _log = log;
    }

    [HttpGet]
    public IActionResult Index(string? file, string? level, string? q)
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
    public IActionResult Download(string file)
    {
        var f = ListFiles().FirstOrDefault(x => x.Name == file);
        if (f == null) return NotFound();
        _log.LogInformation("Super admin {Admin} downloaded {File}", User.Identity!.Name, f.Name);
        var stream = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return File(stream, "text/plain", f.Name);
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

    [GeneratedRegex(@"^mangrove-\d{8}(_\d{3})?\.log$")]
    private static partial Regex LogFileName();

    [GeneratedRegex(@"^(?<time>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} [+-]\d{2}:\d{2}) \[(?<level>[A-Z]{3})\] (?<rest>.*)$")]
    private static partial Regex EntryStart();
}

public sealed record SystemLogEntry(string Time, string Level, StringBuilder Body)
{
    public string Text => Body.ToString();
    /// <summary>0 = information or lower, 1 = warning, 2 = error or fatal.</summary>
    public int Severity => Level switch { "WRN" => 1, "ERR" or "FTL" => 2, _ => 0 };
}
