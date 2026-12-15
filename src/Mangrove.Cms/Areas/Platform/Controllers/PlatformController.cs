using Mangrove.Cms.Models;
using Mangrove.Cms.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Mangrove.Cms.Areas.Platform.Controllers;

[Area("Platform")]
[Authorize(Policy = Policies.SuperAdmin)]
public abstract class PlatformController : Controller
{
    protected void Flash(string message, string kind = "success")
    {
        TempData["Flash"] = message;
        TempData["FlashKind"] = kind;
    }
}

public class AccountController : PlatformController
{
    private readonly PlatformAuth _auth;
    private readonly ILogger<AccountController> _log;

    public AccountController(PlatformAuth auth, ILogger<AccountController> log)
    {
        _auth = auth;
        _log = log;
    }

    [HttpGet, AllowAnonymous]
    public async Task<IActionResult> Login() =>
        await _auth.AnyAsync() ? View(new PlatformLoginForm()) : Redirect("/platform/start");

    [HttpPost, AllowAnonymous, EnableRateLimiting("forms")]
    public async Task<IActionResult> Login(PlatformLoginForm form)
    {
        if (!ModelState.IsValid) return View(form);
        var admin = await _auth.ValidateAsync(form.UserName, form.Password);
        if (admin == null)
        {
            _log.LogWarning("Failed super admin sign-in for {Name} from {Ip}", form.UserName, HttpContext.Connection.RemoteIpAddress);
            ModelState.AddModelError("", "Wrong username or password.");
            return View(form);
        }
        await PlatformAuth.SignInAsync(HttpContext, admin);
        _log.LogInformation("Super admin {Name} signed in from {Ip}", admin.UserName, HttpContext.Connection.RemoteIpAddress);
        return Redirect("/platform");
    }

    [HttpPost]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync(PlatformAuth.Scheme);
        return Redirect("/platform/account/login");
    }

    [HttpGet]
    public IActionResult Password() => View(new PlatformPasswordForm());

    [HttpPost, EnableRateLimiting("forms")]
    public async Task<IActionResult> Password(PlatformPasswordForm form)
    {
        if (!ModelState.IsValid) return View(form);
        var admin = await _auth.ValidateAsync(User.Identity!.Name!, form.CurrentPassword);
        if (admin == null)
        {
            ModelState.AddModelError(nameof(form.CurrentPassword), "Current password is wrong.");
            return View(form);
        }
        await _auth.SetPasswordAsync(admin, form.Password);
        await PlatformAuth.SignInAsync(HttpContext, admin);
        _log.LogWarning("Super admin {Name} changed their password", admin.UserName);
        Flash("Password changed. Other sessions are signed out.");
        return Redirect("/platform");
    }
}

/// <summary>Creates the first super admin. Only an administrator of the main website may do it, and only once.</summary>
[Area("Platform")]
[Authorize(Policy = Policies.Admin)]
public class StartController : Controller
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private readonly PlatformAuth _auth;
    private readonly CurrentSite _site;
    private readonly ActivityLogService _activity;

    public StartController(PlatformAuth auth, CurrentSite site, ActivityLogService activity)
    {
        _auth = auth;
        _site = site;
        _activity = activity;
    }

    private async Task<bool> OpenAsync() => _site.Info.IsDefault && !await _auth.AnyAsync();

    [HttpGet]
    public async Task<IActionResult> Index() =>
        await OpenAsync() ? View("~/Areas/Platform/Views/Account/Start.cshtml", new PlatformAdminForm()) : Redirect("/platform");

    [HttpPost]
    public async Task<IActionResult> Index(PlatformAdminForm form)
    {
        if (!ModelState.IsValid) return View("~/Areas/Platform/Views/Account/Start.cshtml", form);
        await Gate.WaitAsync();
        try
        {
            if (!await OpenAsync()) return Redirect("/platform");
            var admin = await _auth.CreateAsync(form.UserName, form.Password);
            await PlatformAuth.SignInAsync(HttpContext, admin);
            await _activity.DangerAsync("platform.start", admin.UserName, "Created the first super admin.");
        }
        finally { Gate.Release(); }
        return Redirect("/platform");
    }
}
