using System.Security.Claims;
using LicensingWorkflow.Api.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LicensingWorkflow.Api.Controllers;

[AllowAnonymous]
[ApiExplorerSettings(IgnoreApi = true)]
[Route("review/sign-in")]
public class DevelopmentSignInController(IWebHostEnvironment environment) : Controller
{
    [HttpGet]
    public IActionResult Index([FromQuery] string? returnUrl) =>
        environment.IsDevelopment() ? View(model: returnUrl) : NotFound();

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Index([FromForm] string role, [FromForm] string? returnUrl)
    {
        if (!environment.IsDevelopment())
            return NotFound();

        var name = role switch
        {
            Roles.Reviewer => "Development reviewer",
            Roles.Applicant => "Development applicant",
            _ => null,
        };
        if (name is null)
            return BadRequest();

        var identity = new ClaimsIdentity(
            [new("sub", $"dev-{role}"), new("name", name), new("roles", role)],
            ReviewerUiAuth.Scheme, "name", "roles");
        await HttpContext.SignInAsync(ReviewerUiAuth.Scheme, new ClaimsPrincipal(identity));
        if (Url.IsLocalUrl(returnUrl))
            return LocalRedirect(returnUrl);

        return RedirectToAction(nameof(ReviewController.Index), "Review");
    }
}
