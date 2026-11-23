using LicensingWorkflow.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace LicensingWorkflow.Api.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<LicenseApplication> Applications => Set<LicenseApplication>();
    public DbSet<StatusChange> StatusChanges => Set<StatusChange>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<LicenseApplication>(e =>
        {
            e.Property(a => a.ApplicantId).HasMaxLength(200);
            e.Property(a => a.ApplicantName).HasMaxLength(200);
            e.Property(a => a.LicenseType).HasMaxLength(100);
            e.Property(a => a.Status).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(a => a.ApplicantId);
            e.HasIndex(a => a.Status);
            e.HasMany(a => a.History).WithOne().HasForeignKey(h => h.LicenseApplicationId);
        });

        model.Entity<StatusChange>(e =>
        {
            e.Property(h => h.From).HasConversion<string>().HasMaxLength(20);
            e.Property(h => h.To).HasConversion<string>().HasMaxLength(20);
            e.Property(h => h.ChangedBy).HasMaxLength(200);
            e.Property(h => h.Note).HasMaxLength(1000);
        });
    }
}
