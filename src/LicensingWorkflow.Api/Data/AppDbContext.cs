using LicensingWorkflow.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace LicensingWorkflow.Api.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<LicenseApplication> Applications => Set<LicenseApplication>();
    public DbSet<StatusChange> StatusChanges => Set<StatusChange>();
    internal DbSet<DecisionReceipt> DecisionReceipts => Set<DecisionReceipt>();
    public DbSet<ImportRun> ImportRuns => Set<ImportRun>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<LicenseApplication>(e =>
        {
            e.Property(a => a.ApplicantId).HasMaxLength(200);
            e.Property(a => a.ApplicantName).HasMaxLength(200);
            e.Property(a => a.LicenseType).HasMaxLength(100);
            e.Property(a => a.Status).HasConversion<string>().HasMaxLength(20).IsConcurrencyToken();
            var legacyId = e.Property(a => a.LegacyId).HasMaxLength(64);
            if (Database.IsSqlServer())
                legacyId.UseCollation("Latin1_General_100_BIN2");
            e.HasIndex(a => a.LegacyId).IsUnique();
            e.HasIndex(a => a.ApplicantId);
            e.HasIndex(a => a.Status);
            e.HasMany(a => a.History).WithOne().HasForeignKey(h => h.LicenseApplicationId);
        });

        model.Entity<ImportRun>(e =>
        {
            e.Property(r => r.FileName).HasMaxLength(255);
            e.Property(r => r.Sha256).HasMaxLength(64);
            e.HasIndex(r => r.Sha256).IsUnique();
        });

        model.Entity<DecisionReceipt>(e =>
        {
            e.HasKey(r => new { r.ApplicationId, r.RequestKey });
            var key = e.Property(r => r.RequestKey).HasMaxLength(64);
            if (Database.IsSqlServer())
                key.HasColumnType("char(64)");
            e.Property(r => r.ToStatus).HasConversion<string>().HasMaxLength(20);
            e.Property(r => r.Note).HasMaxLength(1000);
            e.HasOne<LicenseApplication>().WithMany().HasForeignKey(r => r.ApplicationId);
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
