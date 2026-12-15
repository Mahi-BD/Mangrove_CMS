using Mangrove.Cms.Data;
using Mangrove.Cms.Models;
using Mangrove.Cms.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Mangrove.Cms.Controllers;

/// <summary>First-run wizard: site title + the first administrator. Disabled once installed.</summary>
[Route("setup")]
public class SetupController : Controller
{
    private readonly CmsDbContext _db;
    private readonly SiteInstaller _installer;
    private readonly SettingsService _settings;

    public SetupController(CmsDbContext db, SiteInstaller installer, SettingsService settings)
    {
        _db = db;
        _installer = installer;
        _settings = settings;
    }

    [HttpGet("")]
    public IActionResult Index() => View(new SetupForm());

    [HttpPost("")]
    public async Task<IActionResult> Index(SetupForm form)
    {
        if (await _settings.GetBoolAsync(SettingKeys.Installed) || await _db.Users.AnyAsync())
            return Redirect("/");
        if (!ModelState.IsValid) return View(form);

        var admin = await _installer.InstallAsync(form);
        await HttpContext.RequestServices.GetRequiredService<SiteRegistry>()
            .RenameAsync(HttpContext.RequestServices.GetRequiredService<CurrentSite>().Info, form.SiteTitle.Trim());
        await HttpContext.RequestServices.GetRequiredService<ActivityLogService>()
            .LogAsync("setup.install", form.SiteTitle.Trim(), $"First administrator {admin.UserName} created.", ActivityLevel.Info, admin);
        await AuthService.SignInAsync(HttpContext, admin, remember: true);
        return Redirect("/admin");
    }
}
