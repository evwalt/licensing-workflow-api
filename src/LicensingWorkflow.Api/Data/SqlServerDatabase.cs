using System.Data;
using System.Reflection;
using LicensingWorkflow.Api.Domain;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace LicensingWorkflow.Api.Data;

/// <summary>
/// SQL Server-only database objects (a view and a stored procedure) and the calls that use them.
/// The T-SQL lives in Data/SqlServer/*.sql, embedded in the assembly and applied at startup.
/// </summary>
public static class SqlServerDatabase
{
    public static void ApplyObjects(AppDbContext db)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var scripts = assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith("LicensingWorkflow.Api.Data.SqlServer.", StringComparison.Ordinal)
                && n.EndsWith(".sql", StringComparison.Ordinal))
            .Order();

        foreach (var name in scripts)
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            // Each script is one CREATE OR ALTER statement, so re-running it on every start is safe.
            db.Database.ExecuteSqlRaw(reader.ReadToEnd());
        }
    }

    /// <summary>Returns false if the application was no longer in <paramref name="from"/> (someone else changed it).</summary>
    public static async Task<bool> RecordTransitionAsync(
        AppDbContext db, int applicationId, ApplicationStatus from, ApplicationStatus to,
        string changedBy, string? note, DateTimeOffset changedAt, CancellationToken cancellationToken = default)
    {
        var applied = new SqlParameter("@Applied", SqlDbType.Bit) { Direction = ParameterDirection.Output };

        await db.Database.ExecuteSqlRawAsync(
            "EXEC dbo.usp_RecordTransition @ApplicationId, @FromStatus, @ToStatus, @ChangedBy, @Note, @ChangedAt, @Applied OUTPUT",
            [new SqlParameter("@ApplicationId", applicationId),
            new SqlParameter("@FromStatus", SqlDbType.NVarChar, 20) { Value = from.ToString() },
            new SqlParameter("@ToStatus", SqlDbType.NVarChar, 20) { Value = to.ToString() },
            new SqlParameter("@ChangedBy", SqlDbType.NVarChar, 200) { Value = changedBy },
            new SqlParameter("@Note", SqlDbType.NVarChar, 1000) { Value = (object?)note ?? DBNull.Value },
            new SqlParameter("@ChangedAt", SqlDbType.DateTimeOffset) { Value = changedAt },
            applied], cancellationToken);

        return applied.Value is true;
    }

    public static async Task<DecisionStats> DecisionStatsAsync(AppDbContext db)
    {
        var rows = await db.Database
            .SqlQuery<DecisionStats>($"SELECT COUNT(*) AS DecidedCount, AVG(DaysToDecision) AS AverageDays FROM dbo.vw_DecisionTimes")
            .ToListAsync();
        return rows.Single();
    }

    public record DecisionStats(int DecidedCount, double? AverageDays);
}
