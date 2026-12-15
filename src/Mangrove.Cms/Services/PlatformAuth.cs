using System.Security.Claims;
using Mangrove.Cms.Data;
using Mangrove.Cms.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Mangrove.Cms.Services;

/// <summary>Super admin accounts (platform.db). They have nothing to do with the users of any website.</summary>
public class PlatformAuth
{
    public const string Scheme = "Platform";
    public const string Role = "SuperAdmin";
    private static readonly PasswordHasher<PlatformAdmin> Hasher = new();
    private readonly PlatformDbContext _db;

    public PlatformAuth(PlatformDbContext db) => _db = db;

    public Task<bool> AnyAsync() => _db.Admins.AnyAsync();

    public Task<PlatformAdmin?> FindAsync(string? userName) =>
        _db.Admins.FirstOrDefaultAsync(a => a.UserName == userName);

    public async Task<PlatformAdmin> CreateAsync(string userName, string password)
    {
        var admin = new PlatformAdmin { UserName = userName.Trim() };
        admin.PasswordHash = Hasher.HashPassword(admin, password);
        _db.Admins.Add(admin);
        await _db.SaveChangesAsync();
        return admin;
    }

    public async Task<PlatformAdmin?> ValidateAsync(string userName, string password)
    {
        var admin = await FindAsync(userName.Trim());
        if (admin == null)
        {
            Hasher.HashPassword(new PlatformAdmin(), password); // same time as a real check
            return null;
        }
        if (Hasher.VerifyHashedPassword(admin, admin.PasswordHash, password) == PasswordVerificationResult.Failed) return null;
        admin.LastLoginAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return admin;
    }

    public async Task SetPasswordAsync(PlatformAdmin admin, string password)
    {
        admin.PasswordHash = Hasher.HashPassword(admin, password);
        admin.SecurityStamp = Guid.NewGuid().ToString("N");
        await _db.SaveChangesAsync();
    }

    public static Task SignInAsync(HttpContext http, PlatformAdmin admin) =>
        // No NameIdentifier: that claim means "user id on this website" to the rest of the app.
        http.SignInAsync(Scheme, new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.Name, admin.UserName),
            new Claim(ClaimTypes.Role, Role),
            new Claim(ClaimsExtensions.StampClaim, admin.SecurityStamp),
        }, Scheme)));
}

/// <summary>Checks the super admin against the database on every request, so a password change works at once.</summary>
public class PlatformCookieEvents : CookieAuthenticationEvents
{
    private readonly PlatformAuth _auth;
    public PlatformCookieEvents(PlatformAuth auth) => _auth = auth;

    public override async Task ValidatePrincipal(CookieValidatePrincipalContext context)
    {
        var admin = await _auth.FindAsync(context.Principal?.Identity?.Name);
        if (admin == null || admin.SecurityStamp != context.Principal!.FindFirstValue(ClaimsExtensions.StampClaim))
            context.RejectPrincipal();
    }
}
