using LicensingWorkflow.Api.Auth;
using LicensingWorkflow.Api.Contracts;
using LicensingWorkflow.Api.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace LicensingWorkflow.Api.Controllers;

[ApiController]
[Route("api/reports")]
[Authorize(Policy = Policies.Reviewer)]
public class ReportsController(AppDbContext db) : ControllerBase
{
    [HttpGet("workload")]
    public async Task<WorkloadReport> Workload()
    {
        // Grouping and counting run in the database.
        var byStatus = await db.Applications
            .GroupBy(a => a.Status)
            .Select(g => new StatusCount(g.Key, g.Count()))
            .ToListAsync();

        var (decidedCount, averageDays) = await DecisionStats();

        return new WorkloadReport(
            byStatus.OrderBy(s => s.Status).ToList(),
            decidedCount,
            averageDays is null ? null : Math.Round(averageDays.Value, 2));
    }

    private async Task<(int Count, double? AverageDays)> DecisionStats()
    {
        // On SQL Server the average runs in the database, over the dbo.vw_DecisionTimes view.
        if (db.Database.IsSqlServer())
        {
            var stats = await SqlServerDatabase.DecisionStatsAsync(db);
            return (stats.DecidedCount, stats.AverageDays);
        }

        // SQLite can't do date arithmetic on DateTimeOffset, so fetch only the two dates and average in memory.
        var decided = await db.Applications
            .Where(a => a.DecidedAt != null && a.SubmittedAt != null)
            .Select(a => new { Submitted = a.SubmittedAt!.Value, Decided = a.DecidedAt!.Value })
            .ToListAsync();

        return decided.Count == 0
            ? (0, null)
            : (decided.Count, decided.Average(d => (d.Decided - d.Submitted).TotalDays));
    }
}
