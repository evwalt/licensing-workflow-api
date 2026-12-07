using LicensingWorkflow.Api.Auth;
using LicensingWorkflow.Api.Contracts;
using LicensingWorkflow.Api.Domain;
using LicensingWorkflow.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LicensingWorkflow.Api.Controllers;

[Authorize(AuthenticationSchemes = ReviewerUiAuth.Scheme)]
[ApiExplorerSettings(IgnoreApi = true)]
[Route("review/applications")]
public class ReviewController(ApplicationWorkflow workflow) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(
        [FromQuery] ApplicationStatus? status, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        if (!ModelState.IsValid)
            return BadRequest();

        var applications = await workflow.ListAsync(User, status, page, pageSize);
        return View(new ReviewList(applications, status));
    }

    [HttpGet("{id:int}")]
    public async Task<IActionResult> Detail(int id)
    {
        var application = await workflow.GetAsync(User, id);
        return application is null ? NotFound() : View(application);
    }

    [HttpPost("{id:int}/transitions")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Transition(int id, [FromBody] TransitionRequest request)
    {
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        var result = await workflow.TransitionAsync(User, id, request);
        return result.Failure switch
        {
            TransitionFailure.NotFound => NotFound(),
            TransitionFailure.Forbidden => StatusCode(StatusCodes.Status403Forbidden),
            TransitionFailure.Conflict => Problem(statusCode: StatusCodes.Status409Conflict,
                title: result.Title, detail: result.Detail),
            _ => PartialView("_ApplicationStatus", result.Application),
        };
    }
}

public record ReviewList(PagedResult<ApplicationSummary> Applications, ApplicationStatus? Status);
