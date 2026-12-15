using System.ComponentModel.DataAnnotations;

namespace Mangrove.Cms.Models;

/// <summary>One website. Its content lives in its own database file, not here (see Services/Sites.cs).</summary>
public class Site
{
    public int Id { get; set; }
    public Guid Uid { get; set; } = Guid.NewGuid();

    /// <summary>Folder name under App_Data/sites. Never changes, even when the domains do.</summary>
    [MaxLength(120)]
    public string Key { get; set; } = "";

    [MaxLength(200)]
    public string Name { get; set; } = "";

    /// <summary>The first website. It keeps using App_Data/mangrove.db and wwwroot/uploads.</summary>
    public bool IsDefault { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public List<SiteDomain> Domains { get; set; } = new();
}

public class SiteDomain
{
    public int Id { get; set; }
    public int SiteId { get; set; }

    /// <summary>Lower-case ASCII (punycode) host name without a port.</summary>
    [MaxLength(253)]
    public string Host { get; set; } = "";
}

/// <summary>A super admin: manages websites, not their content. Separate from every website's own users.</summary>
public class PlatformAdmin
{
    public int Id { get; set; }

    [MaxLength(60)]
    public string UserName { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public string SecurityStamp { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastLoginAt { get; set; }
}

public class SiteCreateForm
{
    [Required, MaxLength(200), Display(Name = "Site name")]
    public string SiteTitle { get; set; } = "";

    [MaxLength(300)]
    public string? Tagline { get; set; }

    [Required, MaxLength(253), Display(Name = "Domain")]
    public string Domain { get; set; } = "";

    [Required]
    public string Theme { get; set; } = "Mangrove";

    [Required, MaxLength(60), RegularExpression(@"^[A-Za-z0-9_.-]+$", ErrorMessage = "Letters, digits, _ . - only."), Display(Name = "Username")]
    public string UserName { get; set; } = "admin";

    [Required, EmailAddress, MaxLength(200)]
    public string Email { get; set; } = "";

    [Required, MinLength(8), DataType(DataType.Password)]
    public string Password { get; set; } = "";

    public bool SampleContent { get; set; } = true;
}

public class PlatformAdminForm
{
    [Required, MaxLength(60), RegularExpression(@"^[A-Za-z0-9_.-]+$", ErrorMessage = "Letters, digits, _ . - only."), Display(Name = "Username")]
    public string UserName { get; set; } = "superadmin";

    [Required, MinLength(10), DataType(DataType.Password)]
    public string Password { get; set; } = "";

    [Compare(nameof(Password)), DataType(DataType.Password), Display(Name = "Confirm password")]
    public string ConfirmPassword { get; set; } = "";
}

public class PlatformPasswordForm
{
    [Required, DataType(DataType.Password), Display(Name = "Current password")]
    public string CurrentPassword { get; set; } = "";

    [Required, MinLength(10), DataType(DataType.Password), Display(Name = "New password")]
    public string Password { get; set; } = "";

    [Compare(nameof(Password)), DataType(DataType.Password), Display(Name = "Confirm password")]
    public string ConfirmPassword { get; set; } = "";
}

public class PlatformLoginForm
{
    [Required, Display(Name = "Username")]
    public string UserName { get; set; } = "";

    [Required, DataType(DataType.Password)]
    public string Password { get; set; } = "";
}

public record SiteRow(Services.SiteInfo Site, string Theme, long DatabaseBytes, string? Error);

public class SiteDetailsViewModel
{
    public Services.SiteInfo Site { get; init; } = null!;
    public string Theme { get; init; } = "";
    public IReadOnlyList<Services.ThemeInfo> Themes { get; init; } = Array.Empty<Services.ThemeInfo>();
    public List<User> Administrators { get; init; } = new();
}
