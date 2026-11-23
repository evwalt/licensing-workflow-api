using LicensingWorkflow.Api.Auth;

namespace LicensingWorkflow.Api.Domain;

/// <summary>
/// The allowed status changes and which role may make each one.
/// Every transition goes through here, so the rules live in one place.
/// </summary>
public static class StatusTransitions
{
    private static readonly Dictionary<(ApplicationStatus From, ApplicationStatus To), string> Rules = new()
    {
        [(ApplicationStatus.Draft, ApplicationStatus.Submitted)] = Roles.Applicant,
        [(ApplicationStatus.Draft, ApplicationStatus.Withdrawn)] = Roles.Applicant,
        [(ApplicationStatus.Submitted, ApplicationStatus.Withdrawn)] = Roles.Applicant,
        [(ApplicationStatus.Submitted, ApplicationStatus.UnderReview)] = Roles.Reviewer,
        [(ApplicationStatus.UnderReview, ApplicationStatus.Approved)] = Roles.Reviewer,
        [(ApplicationStatus.UnderReview, ApplicationStatus.Denied)] = Roles.Reviewer,
    };

    public static TransitionCheck Check(ApplicationStatus from, ApplicationStatus to, string role) =>
        Rules.TryGetValue((from, to), out var required)
            ? required == role ? TransitionCheck.Allowed : TransitionCheck.WrongRole
            : TransitionCheck.NotAllowed;

    public static IEnumerable<ApplicationStatus> NextFor(ApplicationStatus from, string role) =>
        Rules.Where(r => r.Key.From == from && r.Value == role).Select(r => r.Key.To);
}

public enum TransitionCheck
{
    Allowed,
    NotAllowed,
    WrongRole,
}
