using LicensingWorkflow.Api.Auth;
using LicensingWorkflow.Api.Contracts;
using LicensingWorkflow.Api.Data;
using LicensingWorkflow.Api.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace LicensingWorkflow.Api.Controllers;

[ApiController]
[Route("api/applications")]
[Authorize]
public class ApplicationsController(AppDbContext db, TimeProvider clock) : ControllerBase
{
    [HttpPost]
    [Authorize(Policy = Policies.Applicant)]
    public async Task<ActionResult<ApplicationDetail>> Create(CreateApplicationRequest request)
    {
        var app = new LicenseApplication
        {
            ApplicantId = User.SubjectId(),
            ApplicantName = User.DisplayName(),
            LicenseType = request.LicenseType.Trim(),
            CreatedAt = clock.GetUtcNow(),
        };
        db.Applications.Add(app);
        await db.SaveChangesAsync();
        return CreatedAtAction(nameof(Get), new { id = app.Id }, ToDetail(app));
    }

    // Applicants see only their own records; reviewers see all, optionally filtered by status.
    [HttpGet]
    public async Task<ActionResult<PagedResult<ApplicationSummary>>> List(
        [FromQuery] ApplicationStatus? status, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = VisibleToCaller();
        if (status is not null)
            query = query.Where(a => a.Status == status);

        var total = await query.CountAsync();
        var items = await query
            .OrderByDescending(a => a.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(a => new ApplicationSummary(a.Id, a.ApplicantName, a.LicenseType, a.Status, a.CreatedAt, a.SubmittedAt))
            .ToListAsync();

        return new PagedResult<ApplicationSummary>(items, page, pageSize, total);
    }

    [HttpGet("{id:int}")]
    public async Task<ActionResult<ApplicationDetail>> Get(int id)
    {
        // Records the caller may not see return 404, not 403, so ids of other people's records aren't confirmed.
        var app = await VisibleToCaller().Include(a => a.History).FirstOrDefaultAsync(a => a.Id == id);
        return app is null ? NotFound() : ToDetail(app);
    }

    [HttpPost("{id:int}/transitions")]
    public async Task<ActionResult<ApplicationDetail>> Transition(int id, TransitionRequest request)
    {
        var app = await VisibleToCaller().Include(a => a.History).FirstOrDefaultAsync(a => a.Id == id);
        if (app is null)
            return NotFound();

        var role = User.AppRole();
        if (role is null)
            return Forbid();

        switch (StatusTransitions.Check(app.Status, request.To, role))
        {
            case TransitionCheck.WrongRole:
                return Forbid();
            case TransitionCheck.NotAllowed:
                return Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "Transition not allowed",
                    detail: $"Cannot move an application from {app.Status} to {request.To}.");
        }

        var now = clock.GetUtcNow();

        if (db.Database.IsSqlServer())
        {
            // The stored procedure updates the status and writes the audit row in one transaction,
            // and only if the record is still in the status this request read.
            var applied = await SqlServerDatabase.RecordTransitionAsync(
                db, app.Id, app.Status, request.To, User.SubjectId(), request.Note, now);
            if (!applied)
                return Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "Application changed",
                    detail: "Someone else changed this application. Reload it and try again.");

            db.ChangeTracker.Clear();
            var updated = await db.Applications.Include(a => a.History).FirstAsync(a => a.Id == id);
            return ToDetail(updated);
        }

        app.History.Add(new StatusChange
        {
            From = app.Status,
            To = request.To,
            ChangedBy = User.SubjectId(),
            Note = request.Note,
            ChangedAt = now,
        });
        app.Status = request.To;

        if (request.To == ApplicationStatus.Submitted)
            app.SubmittedAt = now;
        if (request.To == ApplicationStatus.UnderReview)
            app.ReviewerId = User.SubjectId();
        if (request.To is ApplicationStatus.Approved or ApplicationStatus.Denied)
            app.DecidedAt = now;

        await db.SaveChangesAsync();
        return ToDetail(app);
    }

    private IQueryable<LicenseApplication> VisibleToCaller()
    {
        if (User.IsInRole(Roles.Reviewer))
            return db.Applications;

        var me = User.SubjectId();
        return db.Applications.Where(a => a.ApplicantId == me);
    }

    private ApplicationDetail ToDetail(LicenseApplication a)
    {
        var role = User.AppRole();
        var next = role is null ? [] : StatusTransitions.NextFor(a.Status, role).ToList();
        var history = a.History
            .OrderBy(h => h.ChangedAt)
            .Select(h => new StatusChangeDto(h.From, h.To, h.ChangedBy, h.Note, h.ChangedAt))
            .ToList();
        return new ApplicationDetail(
            a.Id, a.ApplicantName, a.LicenseType, a.Status, a.CreatedAt, a.SubmittedAt, a.DecidedAt, next, history);
    }
}
