using System.Net;
using LicensingWorkflow.Api.Data;
using LicensingWorkflow.Api.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LicensingWorkflow.Api.Tests;

public class DatabaseTests : IDisposable
{
    private readonly ApiFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Health_endpoint_reports_healthy_without_a_token()
    {
        var response = await _factory.CreateClient().GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync());
    }

    [SqlServerFact]
    public async Task Stored_procedure_rejects_a_stale_status_and_writes_one_audit_row()
    {
        _factory.CreateClient(); // start the app so the schema, view, and procedure exist
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var app = new LicenseApplication
        {
            ApplicantId = "alice-sub",
            ApplicantName = "Alice Applicant",
            LicenseType = "Teaching Credential",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.Applications.Add(app);
        await db.SaveChangesAsync();

        var now = DateTimeOffset.UtcNow;
        var first = await SqlServerDatabase.RecordTransitionAsync(
            db, app.Id, ApplicationStatus.Draft, ApplicationStatus.Submitted, "alice-sub", null, now);
        // A second request that read the same Draft status must not apply.
        var second = await SqlServerDatabase.RecordTransitionAsync(
            db, app.Id, ApplicationStatus.Draft, ApplicationStatus.Withdrawn, "alice-sub", "late", now);

        db.ChangeTracker.Clear();
        var saved = await db.Applications.Include(a => a.History).SingleAsync(a => a.Id == app.Id);

        Assert.True(first);
        Assert.False(second);
        Assert.Equal(ApplicationStatus.Submitted, saved.Status);
        Assert.Equal(now, saved.SubmittedAt);
        Assert.Single(saved.History);
    }

    [SqlServerFact]
    public async Task Decision_stats_view_averages_days_in_the_database()
    {
        _factory.CreateClient();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var submitted = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        db.Applications.AddRange(
            Decided("a", submitted, submitted.AddDays(2)),
            Decided("b", submitted, submitted.AddDays(4)));
        await db.SaveChangesAsync();

        var stats = await SqlServerDatabase.DecisionStatsAsync(db);

        Assert.Equal(2, stats.DecidedCount);
        Assert.Equal(3.0, stats.AverageDays!.Value, precision: 6);
    }

    private static LicenseApplication Decided(string sub, DateTimeOffset submitted, DateTimeOffset decided) => new()
    {
        ApplicantId = sub,
        ApplicantName = sub,
        LicenseType = "Contractor",
        Status = ApplicationStatus.Approved,
        CreatedAt = submitted,
        SubmittedAt = submitted,
        DecidedAt = decided,
    };
}
