using Mangrove.Cms.Data;
using Mangrove.Cms.Models;
using Microsoft.EntityFrameworkCore;

namespace Mangrove.Cms.Services;

/// <summary>
/// Writes the audit trail (Admin › Logs › Activity) and mirrors every entry to the system log.
/// Uses its own DbContext so logging never saves, or is rolled back with, the caller's pending changes.
/// A logging failure is reported to the system log and never breaks the request.
/// </summary>
public class ActivityLogService
{
    private readonly DbContextOptions<CmsDbContext> _options;
    private readonly IHttpContextAccessor _http;
    private readonly ILogger<ActivityLogService> _log;
    private readonly CurrentSite _site;

    public ActivityLogService(DbContextOptions<CmsDbContext> options, IHttpContextAccessor http, ILogger<ActivityLogService> log, CurrentSite site)
    {
        _options = options;
        _site = site;
        _http = http;
        _log = log;
    }

    public Task InfoAsync(string action, string? target = null, string? details = null) =>
        LogAsync(action, target, details, ActivityLevel.Info);

    public Task WarningAsync(string action, string? target = null, string? details = null) =>
        LogAsync(action, target, details, ActivityLevel.Warning);

    public Task DangerAsync(string action, string? target = null, string? details = null) =>
        LogAsync(action, target, details, ActivityLevel.Danger);

    /// <param name="actor">Who did it, when that isn't the signed-in user yet (login, registration, setup).</param>
    public async Task LogAsync(string action, string? target, string? details, ActivityLevel level, User? actor = null)
    {
        var ctx = _http.HttpContext;
        var user = ctx?.User;
        var entry = new ActivityLog
        {
            Action = Cut(action, 60)!,
            Category = Cut(action.Split('.')[0], 30)!,
            Level = level,
            UserId = actor?.Id ?? user?.UserId(),
            UserName = Cut(actor?.UserName ?? (user?.Identity?.IsAuthenticated == true ? user.Identity.Name : null), 120),
            Target = Cut(target, 300),
            Details = Cut(details, 2000),
            Ip = Cut(ctx?.Connection.RemoteIpAddress?.ToString(), 64),
            UserAgent = Cut(ctx?.Request.Headers.UserAgent.ToString(), 300),
        };

        var logLevel = level switch
        {
            ActivityLevel.Danger => LogLevel.Warning,
            ActivityLevel.Warning => LogLevel.Warning,
            _ => LogLevel.Information,
        };
        _log.Log(logLevel, "[{Site}] Activity {Action} by {User} on {Target} from {Ip}: {Details}",
            _site.Info.Key, entry.Action, entry.UserName ?? "anonymous", entry.Target, entry.Ip, entry.Details);

        try
        {
            await using var db = new CmsDbContext(_options);
            db.ActivityLogs.Add(entry);
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not write activity log entry {Action}", entry.Action);
        }
    }

    private static string? Cut(string? s, int max) =>
        string.IsNullOrEmpty(s) ? s : s.Length <= max ? s : s[..max];
}

/// <summary>Deletes activity entries older than Mangrove:Logging:ActivityRetainDays (default 365; 0 = keep forever), once a day.</summary>
public class ActivityLogCleanup : BackgroundService
{
    private readonly SiteRegistry _sites;
    private readonly IConfiguration _config;
    private readonly ILogger<ActivityLogCleanup> _log;

    public ActivityLogCleanup(SiteRegistry sites, IConfiguration config, ILogger<ActivityLogCleanup> log)
    {
        _sites = sites;
        _config = config;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            var days = _config.GetValue("Mangrove:Logging:ActivityRetainDays", 365);
            if (days > 0)
            foreach (var site in _sites.All.Where(s => !_sites.IsBroken(s)))
            {
                try
                {
                    await using var scope = _sites.CreateScope(site);
                    var db = scope.ServiceProvider.GetRequiredService<CmsDbContext>();
                    var cutoff = DateTime.UtcNow.AddDays(-days);
                    var removed = await db.ActivityLogs.Where(a => a.At < cutoff).ExecuteDeleteAsync(stoppingToken);
                    if (removed > 0) _log.LogInformation("Removed {Count} activity log entries older than {Days} days from {Site}", removed, days, site.Key);
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) { _log.LogError(ex, "Activity log cleanup failed for {Site}", site.Key); }
            }

            try { await Task.Delay(TimeSpan.FromDays(1), stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }
}

/// <summary>Where the rolling system log files are written (App_Data/logs). They cover every website, so only super admins see them.</summary>
public sealed record LogDirectory(string Path);
