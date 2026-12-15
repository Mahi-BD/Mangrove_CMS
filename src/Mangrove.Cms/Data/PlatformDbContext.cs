using Mangrove.Cms.Models;
using Microsoft.EntityFrameworkCore;

namespace Mangrove.Cms.Data;

/// <summary>App_Data/platform.db: the list of websites, their domains and the super admins. No website content.</summary>
public class PlatformDbContext : DbContext
{
    public PlatformDbContext(DbContextOptions<PlatformDbContext> options) : base(options) { }

    public DbSet<Site> Sites => Set<Site>();
    public DbSet<SiteDomain> Domains => Set<SiteDomain>();
    public DbSet<PlatformAdmin> Admins => Set<PlatformAdmin>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Site>(e =>
        {
            e.HasIndex(x => x.Uid).IsUnique();
            e.HasIndex(x => x.Key).IsUnique();
            e.HasMany(x => x.Domains).WithOne().HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<SiteDomain>().HasIndex(x => x.Host).IsUnique();
        b.Entity<PlatformAdmin>(e =>
        {
            e.Property(x => x.UserName).UseCollation("NOCASE");
            e.HasIndex(x => x.UserName).IsUnique();
        });
    }
}
