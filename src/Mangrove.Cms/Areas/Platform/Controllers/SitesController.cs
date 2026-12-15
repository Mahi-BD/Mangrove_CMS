using Mangrove.Cms.Data;
using Mangrove.Cms.Models;
using Mangrove.Cms.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Mangrove.Cms.Areas.Platform.Controllers;

public class SitesController : PlatformController
{
    private readonly SiteRegistry _sites;
    private readonly ThemeService _themes;
    private readonly ILogger<SitesController> _log;

    public SitesController(SiteRegistry sites, ThemeService themes, ILogger<SitesController> log)
    {
        _sites = sites;
        _themes = themes;
        _log = log;
    }

    private void Audit(string what, SiteInfo site) =>
        _log.LogWarning("Super admin {Admin}: {What} ({Site})", User.Identity!.Name, what, site.Key);

    private IActionResult Back(SiteInfo site) => Redirect($"/platform/sites/edit/{site.Uid}");

    private IActionResult Done(SiteInfo site, string? error, string success)
    {
        if (error != null) Flash(error, "error");
        else
        {
            Audit(success, site);
            Flash(success);
        }
        return Back(site);
    }

    public async Task<IActionResult> Index()
    {
        var rows = new List<SiteRow>();
        foreach (var site in _sites.All)
        {
            // Recent changes sit in the -wal file until SQLite merges them.
            var size = new[] { "", "-wal" }.Select(x => new FileInfo(site.DatabasePath + x)).Sum(f => f.Exists ? f.Length : 0);
            if (_sites.IsBroken(site))
            {
                rows.Add(new SiteRow(site, "", size, "Database problem, see the system log"));
                continue;
            }
            await using var scope = _sites.CreateScope(site);
            var theme = await scope.ServiceProvider.GetRequiredService<SettingsService>().GetAsync(SettingKeys.Theme);
            rows.Add(new SiteRow(site, theme, size, null));
        }
        return View(rows);
    }

    [HttpGet]
    public IActionResult Create()
    {
        ViewBag.Themes = NewSiteThemes(null);
        return View(new SiteCreateForm());
    }

    // A theme reserved for one website is offered when the new domain matches.
    private List<ThemeInfo> NewSiteThemes(string? domain)
    {
        var host = SiteRegistry.NormalizeHost(domain);
        return _themes.List().Where(t => t.Sites.Count == 0 || host == null || t.AvailableTo(host)).ToList();
    }

    [HttpPost]
    public async Task<IActionResult> Create(SiteCreateForm form)
    {
        var host = SiteRegistry.NormalizeHost(form.Domain);
        var theme = _themes.List().FirstOrDefault(t => t.Folder == form.Theme);
        if (theme == null) ModelState.AddModelError(nameof(form.Theme), "Choose a theme.");
        else if (host != null && !theme.AvailableTo(host)) ModelState.AddModelError(nameof(form.Theme), "This theme is reserved for another website.");

        if (ModelState.IsValid)
        {
            var (site, error) = await _sites.CreateAsync(form);
            if (site != null)
            {
                Audit("website created", site);
                Flash($"{site.Name} is ready. Point {site.Domains[0]} at this server to open it.");
                return Back(site);
            }
            ModelState.AddModelError(nameof(form.Domain), error!);
        }
        ViewBag.Themes = NewSiteThemes(form.Domain);
        return View(form);
    }

    [HttpGet]
    public async Task<IActionResult> Edit(Guid id)
    {
        if (_sites.Find(id) is not { } site) return NotFound();
        ViewBag.Broken = _sites.IsBroken(site);
        if (_sites.IsBroken(site)) return View(new SiteDetailsViewModel { Site = site });

        await using var scope = _sites.CreateScope(site);
        return View(new SiteDetailsViewModel
        {
            Site = site,
            Theme = await scope.ServiceProvider.GetRequiredService<SettingsService>().GetAsync(SettingKeys.Theme),
            Themes = _themes.ListFor(site),
            Administrators = await scope.ServiceProvider.GetRequiredService<CmsDbContext>().Users.AsNoTracking()
                .Where(u => u.Role == UserRole.Administrator).OrderBy(u => u.UserName).ToListAsync(),
        });
    }

    [HttpPost]
    public async Task<IActionResult> Rename(Guid id, string? name)
    {
        if (_sites.Find(id) is not { } site) return NotFound();
        name = name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 200) return Done(site, "Enter a name of up to 200 characters.", "");
        await _sites.RenameAsync(site, name);
        return Done(site, null, "Name saved.");
    }

    [HttpPost]
    public async Task<IActionResult> Theme(Guid id, string? folder)
    {
        if (_sites.Find(id) is not { } site || _sites.IsBroken(site)) return NotFound();
        var theme = _themes.Pick(site, folder);
        if (theme == null) return Done(site, "That theme is not available for this website.", "");
        await using var scope = _sites.CreateScope(site);
        await scope.ServiceProvider.GetRequiredService<SettingsService>().SetAsync(SettingKeys.Theme, theme);
        await scope.ServiceProvider.GetRequiredService<ActivityLogService>().WarningAsync("theme.activate", theme, "By a super admin.");
        return Done(site, null, $"Theme changed to {theme}.");
    }

    [HttpPost]
    public async Task<IActionResult> AddDomain(Guid id, string? domain)
    {
        if (_sites.Find(id) is not { } site) return NotFound();
        return Done(site, await _sites.AddDomainAsync(site, domain, Request.Host.Host), $"Domain {SiteRegistry.NormalizeHost(domain)} added.");
    }

    [HttpPost]
    public async Task<IActionResult> RemoveDomain(Guid id, string domain)
    {
        if (_sites.Find(id) is not { } site) return NotFound();
        return Done(site, await _sites.RemoveDomainAsync(site, domain, Request.Host.Host), $"Domain {domain} removed.");
    }

    [HttpPost]
    public async Task<IActionResult> SetActive(Guid id, bool active)
    {
        if (_sites.Find(id) is not { } site || site.IsDefault) return NotFound();
        await _sites.SetActiveAsync(site, active);
        return Done(site, null, active ? "The website is online again." : "The website is suspended.");
    }

    [HttpPost]
    public async Task<IActionResult> ResetPassword(Guid id, Guid user, string? password)
    {
        if (_sites.Find(id) is not { } site || _sites.IsBroken(site)) return NotFound();
        if (password is not { Length: >= 8 }) return Done(site, "The new password needs at least 8 characters.", "");
        await using var scope = _sites.CreateScope(site);
        var db = scope.ServiceProvider.GetRequiredService<CmsDbContext>();
        var admin = await db.Users.FirstOrDefaultAsync(u => u.Uid == user && u.Role == UserRole.Administrator);
        if (admin == null) return NotFound();
        scope.ServiceProvider.GetRequiredService<AuthService>().SetPassword(admin, password);
        await db.SaveChangesAsync();
        await scope.ServiceProvider.GetRequiredService<ActivityLogService>().WarningAsync("user.security", admin.UserName, "Password reset by a super admin.");
        return Done(site, null, $"New password set for {admin.UserName}.");
    }

    [HttpPost]
    public async Task<IActionResult> Remove(Guid id, string? confirm)
    {
        if (_sites.Find(id) is not { } site || site.IsDefault) return NotFound();
        if (!string.Equals(confirm?.Trim(), site.Key, StringComparison.OrdinalIgnoreCase))
            return Done(site, $"Type {site.Key} to confirm.", "");
        var folder = await _sites.RemoveAsync(site);
        Audit("website removed, files kept in " + folder, site);
        Flash($"{site.Name} was removed. Its database and uploads are kept in removed-sites/{Path.GetFileName(folder)}.");
        return Redirect("/platform");
    }
}
