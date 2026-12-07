using LicensingWorkflow.Api.Auth;
using LicensingWorkflow.Api.Contracts;
using LicensingWorkflow.Api.Data;
using LicensingWorkflow.Api.Domain;
using LicensingWorkflow.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LicensingWorkflow.Api.Controllers;

[ApiController]
[Route("api/applications")]
[Authorize]
public class ApplicationsController(AppDbContext db, TimeProvider clock, ApplicationWorkflow workflow) : ControllerBase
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
        return CreatedAtAction(nameof(Get), new { id = app.Id }, ApplicationWorkflow.ToDetail(app, User));
    }

    [HttpGet]
    public async Task<ActionResult<PagedResult<ApplicationSummary>>> List(
        [FromQuery] ApplicationStatus? status, [FromQuery] int page = 1, [FromQuery] int pageSize = 20) =>
        await workflow.ListAsync(User, status, page, pageSize);

    [HttpGet("{id:int}")]
    public async Task<ActionResult<ApplicationDetail>> Get(int id)
    {
        var application = await workflow.GetAsync(User, id);
        return application is null ? NotFound() : application;
    }

    [HttpPost("{id:int}/transitions")]
    public async Task<ActionResult<ApplicationDetail>> Transition(int id, TransitionRequest request)
    {
        var result = await workflow.TransitionAsync(User, id, request);
        return result.Failure switch
        {
            TransitionFailure.NotFound => NotFound(),
            TransitionFailure.Forbidden => Forbid(),
            TransitionFailure.Conflict => Problem(statusCode: StatusCodes.Status409Conflict,
                title: result.Title, detail: result.Detail),
            _ => result.Application!,
        };
    }
}
