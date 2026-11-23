using LicensingWorkflow.Api.Auth;
using LicensingWorkflow.Api.Contracts;
using LicensingWorkflow.Api.Data;
using LicensingWorkflow.Api.Domain;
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

        // SQLite can't do date arithmetic on DateTimeOffset, so fetch only the two dates and average in memory.
        var decided = await db.Applications
            .Where(a => a.DecidedAt != null && a.SubmittedAt != null)
            .Select(a => new { Submitted = a.SubmittedAt!.Value, Decided = a.DecidedAt!.Value })
            .ToListAsync();

        double? averageDays = decided.Count == 0
            ? null
            : Math.Round(decided.Average(d => (d.Decided - d.Submitted).TotalDays), 2);

        return new WorkloadReport(
            byStatus.OrderBy(s => s.Status).ToList(),
            decided.Count,
            averageDays);
    }
}
