using System.Net;
using LicensingWorkflow.Api.Data;
using LicensingWorkflow.Api.Domain;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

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

    [Fact]
    public async Task Liveness_stays_healthy_when_readiness_loses_the_required_database_schema()
    {
        using var client = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE DecisionReceipts");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health/ready")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
    }

    [SqlServerFact]
    public async Task Readiness_requires_the_sql_procedure_view_and_import_table()
    {
        using var client = _factory.CreateClient();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
        await db.Database.ExecuteSqlRawAsync("DROP PROCEDURE dbo.usp_RecordTransition");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health/ready")).StatusCode);

        SqlServerDatabase.ApplyObjects(db);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
        await db.Database.ExecuteSqlRawAsync("DROP VIEW dbo.vw_DecisionTimes");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health/ready")).StatusCode);

        SqlServerDatabase.ApplyObjects(db);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
        await db.Database.ExecuteSqlRawAsync("DROP TABLE dbo.ImportRuns");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health/ready")).StatusCode);
    }

    [SqlServerFact]
    public async Task Readiness_requires_sql_read_and_execute_permissions()
    {
        using var client = _factory.CreateClient();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE USER readiness_worker WITHOUT LOGIN;
            ALTER ROLE db_datareader ADD MEMBER readiness_worker;
            GRANT EXECUTE ON OBJECT::dbo.usp_RecordTransition TO readiness_worker;
            EXECUTE AS USER = 'readiness_worker';
            """);

        // Use the impersonated session for the probe so the test runs with worker permissions.
        using var services = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlServer(db.Database.GetDbConnection()))
            .AddSingleton(_factory.Services.GetRequiredService<IHostApplicationLifetime>())
            .BuildServiceProvider();
        var readiness = _factory.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>()
            .Value.Registrations.Single(check => check.Name == "database").Factory(services);
        try
        {
            var result = await readiness.CheckHealthAsync(new());
            Assert.Equal(HealthStatus.Healthy, result.Status);

            await db.Database.ExecuteSqlRawAsync("""
                REVERT;
                DENY SELECT ON OBJECT::dbo.vw_DecisionTimes TO readiness_worker;
                EXECUTE AS USER = 'readiness_worker';
                """);
            var deniedRead = await Assert.ThrowsAsync<SqlException>(() => readiness.CheckHealthAsync(new()));
            Assert.Equal(229, deniedRead.Number);

            await db.Database.ExecuteSqlRawAsync("""
                REVERT;
                GRANT SELECT ON OBJECT::dbo.vw_DecisionTimes TO readiness_worker;
                DENY EXECUTE ON OBJECT::dbo.usp_RecordTransition TO readiness_worker;
                EXECUTE AS USER = 'readiness_worker';
                """);
            var deniedExecute = await Assert.ThrowsAsync<SqlException>(() => readiness.CheckHealthAsync(new()));
            Assert.Equal(50001, deniedExecute.Number);
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("REVERT");
            await db.Database.CloseConnectionAsync();
        }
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
