using System.Security.Claims;

namespace LicensingWorkflow.Api.Auth;

public static class Roles
{
    public const string Applicant = "applicant";
    public const string Reviewer = "reviewer";
}

public static class Policies
{
    public const string Applicant = "ApplicantOnly";
    public const string Reviewer = "ReviewerOnly";
}

public static class ClaimsPrincipalExtensions
{
    // Claim names follow OIDC: "sub" for the user id, "name" for display, "roles" for app roles.
    public static string SubjectId(this ClaimsPrincipal user) =>
        user.FindFirstValue("sub") ?? throw new InvalidOperationException("Token has no sub claim.");

    public static string DisplayName(this ClaimsPrincipal user) =>
        user.FindFirstValue("name") ?? user.SubjectId();

    public static string? AppRole(this ClaimsPrincipal user) =>
        user.IsInRole(Roles.Reviewer) ? Roles.Reviewer
        : user.IsInRole(Roles.Applicant) ? Roles.Applicant
        : null;
}
