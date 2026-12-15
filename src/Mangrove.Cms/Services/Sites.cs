using System.Collections.Concurrent;
using System.Globalization;
using Mangrove.Cms.Data;
using Mangrove.Cms.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;

namespace Mangrove.Cms.Services;

/// <summary>A website as the running app sees it, with the paths of its own database and uploads.</summary>
public sealed record SiteInfo(int Id, Guid Uid, string Key, string Name, bool IsDefault, bool IsActive, DateTime CreatedAt,
    IReadOnlyList<string> Domains, string ConnectionString, string DatabasePath, string UploadsPath);

/// <summary>The website this request (or background scope) works on. Everything that touches content goes through it.</summary>
public sealed class CurrentSite
{
    private SiteInfo? _site;

    public bool IsSet => _site != null;
    public SiteInfo Info => _site ?? throw new InvalidOperationException("No website has been selected for this scope.");

    /// <summary>True when the super admin panel may be used on this request's domain.</summary>
    public bool IsPanelHost { get; set; }

    public void Set(SiteInfo site)
    {
        if (_site != null && _site.Uid != site.Uid)
            throw new InvalidOperationException("A scope can't switch to another website.");
        _site = site;
    }
}

public sealed record SitePaths(string DataDirectory, string DefaultConnectionString, string DefaultUploads, string? PanelHost)
{
    public string SitesDirectory => Path.Combine(DataDirectory, "sites");
    public string RemovedDirectory => Path.Combine(DataDirectory, "removed-sites");
}

/// <summary>Finds the website for a domain, and creates, changes and removes websites.</summary>
public sealed class SiteRegistry
{
    private sealed record Snapshot(IReadOnlyList<SiteInfo> Sites, Dictionary<string, SiteInfo> ByHost, SiteInfo Default);

    private readonly IDbContextFactory<PlatformDbContext> _factory;
    private readonly IServiceScopeFactory _scopes;
    private readonly SitePaths _paths;
    private readonly ILogger<SiteRegistry> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, bool> _broken = new();
    private volatile Snapshot? _snapshot;

    public SiteRegistry(IDbContextFactory<PlatformDbContext> factory, IServiceScopeFactory scopes, SitePaths paths, ILogger<SiteRegistry> log)
    {
        _factory = factory;
        _scopes = scopes;
        _paths = paths;
        _log = log;
    }

    private Snapshot Current => _snapshot ?? throw new InvalidOperationException("The website list is not loaded yet.");
    public IReadOnlyList<SiteInfo> All => Current.Sites;
    public SiteInfo? Find(Guid uid) => Current.Sites.FirstOrDefault(s => s.Uid == uid);

    /// <summary>The site's database could not be opened or upgraded when the app started.</summary>
    public bool IsBroken(SiteInfo site) => _broken.ContainsKey(site.Uid);

    /// <summary>
    /// Website for a Host header. "www.x" also finds "x". The default website answers unknown domains only
    /// until it has a domain of its own; after that an unknown domain belongs to nobody.
    /// </summary>
    public SiteInfo? Resolve(string? host)
    {
        var snap = Current;
        host = (host ?? "").TrimEnd('.').ToLowerInvariant();
        if (snap.ByHost.TryGetValue(host, out var site)) return site;
        if (host.StartsWith("www.", StringComparison.Ordinal) && snap.ByHost.TryGetValue(host[4..], out site)) return site;
        if (_paths.PanelHost != null && host == _paths.PanelHost) return snap.Default;
        return snap.Default.Domains.Count == 0 ? snap.Default : null;
    }

    public bool IsPanelHost(string? host, SiteInfo site) =>
        _paths.PanelHost != null ? (host ?? "").TrimEnd('.').ToLowerInvariant() == _paths.PanelHost : site.IsDefault;

    /// <summary>A DI scope whose database, settings and files are those of one website.</summary>
    public AsyncServiceScope CreateScope(SiteInfo site)
    {
        var scope = _scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<CurrentSite>().Set(site);
        return scope;
    }

    public async Task StartAsync()
    {
        var firstStart = false;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.Database.MigrateAsync();
            await db.Database.ExecuteSqlAsync($"PRAGMA journal_mode=WAL;");
            if (!await db.Sites.AnyAsync(s => s.IsDefault))
            {
                firstStart = true;
                db.Sites.Add(new Site { Key = "default", Name = "Main website", IsDefault = true });
                await db.SaveChangesAsync();
            }
        }
        await ReloadAsync();

        foreach (var site in All)
        {
            try
            {
                // Without this, SQLite would create an empty database and the setup wizard would be open to anybody.
                if (!site.IsDefault && !File.Exists(site.DatabasePath))
                    throw new FileNotFoundException("The website's database file is missing.", site.DatabasePath);
                await MigrateAsync(site);
            }
            // One damaged client database must not take the other websites down.
            catch (Exception ex) when (!site.IsDefault)
            {
                _broken[site.Uid] = true;
                _log.LogCritical(ex, "Website {Site} could not be started; the others keep running", site.Key);
            }
        }

        if (firstStart) // an existing single-site install: list it under its own title
        {
            var main = Current.Default;
            string title;
            await using (var scope = CreateScope(main))
            {
                var settings = scope.ServiceProvider.GetRequiredService<SettingsService>();
                title = await settings.GetBoolAsync(SettingKeys.Installed) ? await settings.GetAsync(SettingKeys.SiteTitle) : "";
            }
            if (title.Length > 0) await RenameAsync(main, title);
        }
    }

    private async Task MigrateAsync(SiteInfo site)
    {
        await using var scope = CreateScope(site);
        var db = scope.ServiceProvider.GetRequiredService<CmsDbContext>();
        await db.Database.MigrateAsync();
        await db.Database.ExecuteSqlAsync($"PRAGMA journal_mode=WAL;");
    }

    private async Task ReloadAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        var sites = (await db.Sites.AsNoTracking().Include(s => s.Domains).ToListAsync())
            .OrderByDescending(s => s.IsDefault).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase).Select(ToInfo).ToList();
        _snapshot = new Snapshot(sites,
            sites.SelectMany(s => s.Domains.Select(d => (d, s))).ToDictionary(x => x.d, x => x.s, StringComparer.Ordinal),
            sites.Single(s => s.IsDefault));
    }

    private SiteInfo ToInfo(Site s)
    {
        var dir = Path.Combine(_paths.SitesDirectory, s.Key);
        var file = Path.Combine(dir, "site.db");
        var connection = s.IsDefault
            ? _paths.DefaultConnectionString
            : new SqliteConnectionStringBuilder { DataSource = file, Cache = SqliteCacheMode.Shared }.ToString();
        return new SiteInfo(s.Id, s.Uid, s.Key, s.Name, s.IsDefault, s.IsActive, s.CreatedAt,
            s.Domains.OrderBy(d => d.Id).Select(d => d.Host).ToList(), connection,
            s.IsDefault ? new SqliteConnectionStringBuilder(connection).DataSource : file,
            s.IsDefault ? _paths.DefaultUploads : Path.Combine(dir, "uploads"));
    }

    /// <summary>"https://Shop.Example.com/x" → "shop.example.com"; null when it isn't a host name.</summary>
    public static string? NormalizeHost(string? input)
    {
        var s = (input ?? "").Trim();
        var scheme = s.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) s = s[(scheme + 3)..];
        s = s.Split('/', '?', '#')[0];
        var colon = s.LastIndexOf(':');
        if (colon >= 0) s = s[..colon];
        s = s.TrimEnd('.');
        if (s.Length == 0) return null;
        try { s = new IdnMapping().GetAscii(s).ToLowerInvariant(); }
        catch (ArgumentException) { return null; }
        return s.Length <= 253 && s.Split('.').All(l => l.Length is > 0 and <= 63 && l[0] != '-' && l[^1] != '-'
            && l.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) ? s : null;
    }

    private string? HostProblem(string host) =>
        Current.ByHost.TryGetValue(host, out var owner) ? $"{host} already belongs to “{owner.Name}”."
        : host == _paths.PanelHost ? $"{host} is the super admin panel's domain."
        : null;

    /// <summary>Creates the database file, then the first administrator, and only then puts the website online.</summary>
    public async Task<(SiteInfo? site, string? error)> CreateAsync(SiteCreateForm form)
    {
        var host = NormalizeHost(form.Domain);
        if (host == null) return (null, "That is not a valid domain name.");

        await _gate.WaitAsync();
        try
        {
            if (HostProblem(host) is { } problem) return (null, problem);

            var key = host;
            for (var i = 2; Current.Sites.Any(s => s.Key == key) || Directory.Exists(Path.Combine(_paths.SitesDirectory, key)); i++)
                key = $"{host}-{i}";

            var row = new Site { Key = key, Name = form.SiteTitle.Trim(), Domains = { new SiteDomain { Host = host } } };
            var draft = ToInfo(row);
            var dir = Path.GetDirectoryName(draft.DatabasePath)!;
            Directory.CreateDirectory(draft.UploadsPath);
            try
            {
                await MigrateAsync(draft);
                await using (var scope = CreateScope(draft))
                    await scope.ServiceProvider.GetRequiredService<SiteInstaller>().InstallAsync(new SetupForm
                    {
                        SiteTitle = form.SiteTitle, Tagline = form.Tagline, UserName = form.UserName, Email = form.Email,
                        Password = form.Password, SampleContent = form.SampleContent,
                    }, form.Theme);

                await using var db = await _factory.CreateDbContextAsync();
                db.Sites.Add(row);
                await db.SaveChangesAsync();
            }
            catch
            {
                // This folder was created a moment ago by this very call and was never online.
                ReleaseFile(draft);
                Directory.Delete(dir, recursive: true);
                throw;
            }
            await ReloadAsync();
            return (Find(row.Uid), null);
        }
        finally { _gate.Release(); }
    }

    public async Task<string?> AddDomainAsync(SiteInfo site, string? input, string currentHost)
    {
        var host = NormalizeHost(input);
        if (host == null) return "That is not a valid domain name.";
        await _gate.WaitAsync();
        try
        {
            if (HostProblem(host) is { } problem) return problem;
            // The first domain ends the "answers every domain" mode, so it must keep the panel reachable.
            if (site.IsDefault && _paths.PanelHost == null && Find(site.Uid)!.Domains.Count == 0 && !Covers(host, currentHost))
                return $"Add {currentHost} first. It is the domain you are using now, and the panel would stop working without it.";
            await using var db = await _factory.CreateDbContextAsync();
            db.Domains.Add(new SiteDomain { SiteId = site.Id, Host = host });
            await db.SaveChangesAsync();
            await ReloadAsync();
            return null;
        }
        finally { _gate.Release(); }
    }

    public async Task<string?> RemoveDomainAsync(SiteInfo site, string host, string currentHost)
    {
        await _gate.WaitAsync();
        try
        {
            var domains = Find(site.Uid)!.Domains;
            if (!domains.Contains(host)) return "That domain is not on this website.";
            if (!site.IsDefault && domains.Count == 1) return "A website needs at least one domain. Add the new one first.";
            var rest = domains.Where(d => d != host).ToList();
            if (site.IsDefault && _paths.PanelHost == null && rest.Count > 0 && !rest.Any(d => Covers(d, currentHost)))
                return "You are using this domain now. Open the panel on another domain to remove it.";
            await using var db = await _factory.CreateDbContextAsync();
            await db.Domains.Where(d => d.SiteId == site.Id && d.Host == host).ExecuteDeleteAsync();
            await ReloadAsync();
            return null;
        }
        finally { _gate.Release(); }
    }

    private static bool Covers(string domain, string host) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase) || host.Equals("www." + domain, StringComparison.OrdinalIgnoreCase);

    public Task RenameAsync(SiteInfo site, string name) => UpdateAsync(site, s => s.Name = name);

    public Task SetActiveAsync(SiteInfo site, bool active)
    {
        if (site.IsDefault) throw new InvalidOperationException("The main website can't be suspended.");
        return UpdateAsync(site, s => s.IsActive = active);
    }

    private async Task UpdateAsync(SiteInfo site, Action<Site> change)
    {
        await _gate.WaitAsync();
        try
        {
            await using var db = await _factory.CreateDbContextAsync();
            change(await db.Sites.SingleAsync(s => s.Id == site.Id));
            await db.SaveChangesAsync();
            await ReloadAsync();
        }
        finally { _gate.Release(); }
    }

    /// <summary>Takes a website offline for good. Its folder is moved to App_Data/removed-sites, never deleted.</summary>
    public async Task<string> RemoveAsync(SiteInfo site)
    {
        if (site.IsDefault) throw new InvalidOperationException("The main website can't be removed.");
        await _gate.WaitAsync();
        try
        {
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Sites.Where(s => s.Id == site.Id).ExecuteDeleteAsync();
            await ReloadAsync();

            ReleaseFile(site);
            var target = Path.Combine(_paths.RemovedDirectory, $"{site.Key}-{DateTime.UtcNow:yyyyMMdd-HHmmss}");
            var source = Path.GetDirectoryName(site.DatabasePath)!;
            if (Directory.Exists(source))
            {
                Directory.CreateDirectory(_paths.RemovedDirectory);
                Directory.Move(source, target);
            }
            _broken.TryRemove(site.Uid, out _);
            return target;
        }
        finally { _gate.Release(); }
    }

    private static void ReleaseFile(SiteInfo site)
    {
        using var connection = new SqliteConnection(site.ConnectionString);
        SqliteConnection.ClearPool(connection);
    }
}

/// <summary>Serves /uploads from the current website's own folder.</summary>
public sealed class SiteUploadsFileProvider : IFileProvider
{
    private readonly IHttpContextAccessor _http;
    private readonly ConcurrentDictionary<string, PhysicalFileProvider> _providers = new();
    public SiteUploadsFileProvider(IHttpContextAccessor http) => _http = http;

    public IFileInfo GetFileInfo(string subpath)
    {
        var site = _http.HttpContext?.RequestServices.GetRequiredService<CurrentSite>();
        if (site is not { IsSet: true } || !Directory.Exists(site.Info.UploadsPath)) return new NotFoundFileInfo(subpath);
        return _providers.GetOrAdd(site.Info.UploadsPath, p => new PhysicalFileProvider(p)).GetFileInfo(subpath);
    }

    public IDirectoryContents GetDirectoryContents(string subpath) => NotFoundDirectoryContents.Singleton;
    public IChangeToken Watch(string filter) => NullChangeToken.Singleton;
}

/// <summary>wwwroot without /uploads, so the main website's files can't be fetched through another domain.</summary>
public sealed class SharedAssetsFileProvider : IFileProvider
{
    private readonly IFileProvider _inner;
    public SharedAssetsFileProvider(IFileProvider inner) => _inner = inner;

    private static bool IsUpload(string path)
    {
        var p = path.Replace('\\', '/').TrimStart('/');
        return p.Equals("uploads", StringComparison.OrdinalIgnoreCase) || p.StartsWith("uploads/", StringComparison.OrdinalIgnoreCase);
    }

    public IFileInfo GetFileInfo(string subpath) => IsUpload(subpath) ? new NotFoundFileInfo(subpath) : _inner.GetFileInfo(subpath);
    public IDirectoryContents GetDirectoryContents(string subpath) => NotFoundDirectoryContents.Singleton;
    public IChangeToken Watch(string filter) => _inner.Watch(filter);
}

/// <summary>The super admin routes exist only on the panel's domain. Elsewhere /platform is an ordinary page address.</summary>
public sealed class PanelHostConstraint : IRouteConstraint
{
    public bool Match(HttpContext? httpContext, IRouter? route, string routeKey, RouteValueDictionary values, RouteDirection direction) =>
        // No HttpContext: routing is checking the route table at startup, not a request.
        direction == RouteDirection.UrlGeneration || httpContext == null
        || httpContext.RequestServices.GetRequiredService<CurrentSite>().IsPanelHost;
}
