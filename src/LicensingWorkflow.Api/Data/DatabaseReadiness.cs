using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace LicensingWorkflow.Api.Data;

internal sealed class DatabaseReadiness(IServiceScopeFactory scopes, IHostApplicationLifetime lifetime) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (lifetime.ApplicationStopping.IsCancellationRequested)
            return HealthCheckResult.Unhealthy("The host is stopping.");

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.SetCommandTimeout(2);
        if (db.Database.IsSqlServer())
        {
            // Bind each read and check permissions without scanning rows or invoking the procedure.
            await db.Database.ExecuteSqlRawAsync("""
                IF OBJECT_ID(N'dbo.usp_RecordTransition', N'P') IS NULL
                    OR ISNULL(HAS_PERMS_BY_NAME(N'dbo.usp_RecordTransition', N'OBJECT', N'EXECUTE'), 0) = 0
                    THROW 50001, 'The transition procedure is missing or inaccessible.', 1;

                SELECT TOP (0) * FROM dbo.Applications;
                SELECT TOP (0) * FROM dbo.StatusChanges;
                SELECT TOP (0) * FROM dbo.ImportRuns;
                SELECT TOP (0) * FROM dbo.DecisionReceipts;
                SELECT TOP (0) * FROM dbo.vw_DecisionTimes;
                """, cancellationToken);
        }
        else
        {
            await db.DecisionReceipts.AnyAsync(cancellationToken);
        }
        return HealthCheckResult.Healthy();
    }
}
