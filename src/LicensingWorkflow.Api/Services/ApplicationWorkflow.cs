using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using LicensingWorkflow.Api.Auth;
using LicensingWorkflow.Api.Contracts;
using LicensingWorkflow.Api.Data;
using LicensingWorkflow.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace LicensingWorkflow.Api.Services;

public class ApplicationWorkflow(AppDbContext db, TimeProvider clock)
{
    // Applicants see only their own records; reviewers see all, optionally filtered by status.
    public async Task<PagedResult<ApplicationSummary>> ListAsync(
        ClaimsPrincipal user, ApplicationStatus? status, int page, int pageSize)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = VisibleToCaller(user);
        if (status is not null)
            query = query.Where(a => a.Status == status);

        var total = await query.CountAsync();
        var offset = (long)(page - 1) * pageSize;
        if (offset >= total)
            return new PagedResult<ApplicationSummary>([], page, pageSize, total);

        var items = await query
            .OrderByDescending(a => a.Id)
            .Skip((int)offset)
            .Take(pageSize)
            .Select(a => new ApplicationSummary(a.Id, a.ApplicantName, a.LicenseType, a.Status, a.CreatedAt, a.SubmittedAt))
            .ToListAsync();

        return new PagedResult<ApplicationSummary>(items, page, pageSize, total);
    }

    public async Task<ApplicationDetail?> GetAsync(ClaimsPrincipal user, int id)
    {
        // Records the caller may not see return 404, not 403, so ids of other people's records aren't confirmed.
        var app = await VisibleToCaller(user).Include(a => a.History).FirstOrDefaultAsync(a => a.Id == id);
        return app is null ? null : ToDetail(app, user);
    }

    public async Task<TransitionResult> TransitionAsync(ClaimsPrincipal user, int id, TransitionRequest request,
        string? idempotencyKey = null, CancellationToken cancellationToken = default)
    {
        if (idempotencyKey is null)
            return await ApplyTransitionAsync(user, id, request, cancellationToken);

        if (user.AppRole() != Roles.Reviewer)
            return new(Failure: TransitionFailure.Forbidden);

        // Hash the reviewer and key together to keep comparison case-sensitive on both providers.
        var requestKey = Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new[] { user.SubjectId(), idempotencyKey })));

        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);

            // SQL Server locks this application until commit. SQLite's write transaction serializes writers.
            if (db.Database.IsSqlServer())
                await db.Database.SqlQuery<int>(
                    $"SELECT Id AS Value FROM dbo.Applications WITH (UPDLOCK, HOLDLOCK) WHERE Id = {id}")
                    .ToListAsync(ct);

            var receipt = await db.DecisionReceipts.FindAsync([id, requestKey], ct);
            if (receipt is not null)
            {
                return receipt.ToStatus == request.To && receipt.Note == request.Note
                    ? new(JsonSerializer.Deserialize<ApplicationDetail>(receipt.Response)!)
                    : new(Failure: TransitionFailure.Conflict, Title: "Idempotency key already used",
                        Detail: "Use the original decision and note when retrying a request.");
            }

            var result = await ApplyTransitionAsync(user, id, request, ct);
            if (result.Application is null)
                return result;

            db.DecisionReceipts.Add(new DecisionReceipt
            {
                ApplicationId = id,
                RequestKey = requestKey,
                ToStatus = request.To,
                Note = request.Note,
                Response = JsonSerializer.Serialize(result.Application),
            });
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return result;
        }, cancellationToken);
    }

    private async Task<TransitionResult> ApplyTransitionAsync(ClaimsPrincipal user, int id, TransitionRequest request,
        CancellationToken cancellationToken)
    {
        var app = await VisibleToCaller(user).Include(a => a.History)
            .FirstOrDefaultAsync(a => a.Id == id, cancellationToken);
        if (app is null)
            return new(Failure: TransitionFailure.NotFound);

        var role = user.AppRole();
        if (role is null)
            return new(Failure: TransitionFailure.Forbidden);

        switch (StatusTransitions.Check(app.Status, request.To, role))
        {
            case TransitionCheck.WrongRole:
                return new(Failure: TransitionFailure.Forbidden);
            case TransitionCheck.NotAllowed:
                return new(Failure: TransitionFailure.Conflict, Title: "Transition not allowed", Detail: $"Cannot move an application from {app.Status} to {request.To}.");
        }

        var now = clock.GetUtcNow();

        if (db.Database.IsSqlServer())
        {
            // The stored procedure updates the status and writes the audit row in one transaction,
            // and only if the record is still in the status this request read.
            var applied = await SqlServerDatabase.RecordTransitionAsync(
                db, app.Id, app.Status, request.To, user.SubjectId(), request.Note, now, cancellationToken);
            if (!applied)
                return new(Failure: TransitionFailure.Conflict, Title: "Application changed", Detail: "Someone else changed this application. Reload it and try again.");

            db.ChangeTracker.Clear();
            var updated = await db.Applications.Include(a => a.History).FirstAsync(a => a.Id == id, cancellationToken);
            return new(ToDetail(updated, user));
        }

        app.History.Add(new StatusChange
        {
            From = app.Status,
            To = request.To,
            ChangedBy = user.SubjectId(),
            Note = request.Note,
            ChangedAt = now,
        });
        app.Status = request.To;

        if (request.To == ApplicationStatus.Submitted)
            app.SubmittedAt = now;
        if (request.To == ApplicationStatus.UnderReview)
            app.ReviewerId = user.SubjectId();
        if (request.To is ApplicationStatus.Approved or ApplicationStatus.Denied)
            app.DecidedAt = now;

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return new(Failure: TransitionFailure.Conflict, Title: "Application changed",
                Detail: "Someone else changed this application. Reload it and try again.");
        }
        return new(ToDetail(app, user));
    }

    private IQueryable<LicenseApplication> VisibleToCaller(ClaimsPrincipal user)
    {
        if (user.IsInRole(Roles.Reviewer))
            return db.Applications;

        var me = user.SubjectId();
        return db.Applications.Where(a => a.ApplicantId == me);
    }

    public static ApplicationDetail ToDetail(LicenseApplication a, ClaimsPrincipal user)
    {
        var role = user.AppRole();
        var next = role is null ? [] : StatusTransitions.NextFor(a.Status, role).ToList();
        var history = a.History
            .OrderBy(h => h.ChangedAt)
            .Select(h => new StatusChangeDto(h.From, h.To, h.ChangedBy, h.Note, h.ChangedAt))
            .ToList();
        return new ApplicationDetail(
            a.Id, a.ApplicantName, a.LicenseType, a.Status, a.CreatedAt, a.SubmittedAt, a.DecidedAt, next, history);
    }
}

public enum TransitionFailure
{
    NotFound,
    Forbidden,
    Conflict,
}

public record TransitionResult(
    ApplicationDetail? Application = null,
    TransitionFailure? Failure = null,
    string? Title = null,
    string? Detail = null);
