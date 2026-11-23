using LicensingWorkflow.Api.Auth;
using LicensingWorkflow.Api.Domain;

namespace LicensingWorkflow.Api.Tests;

public class StatusTransitionsTests
{
    [Theory]
    [InlineData(ApplicationStatus.Draft, ApplicationStatus.Submitted, Roles.Applicant)]
    [InlineData(ApplicationStatus.Submitted, ApplicationStatus.Withdrawn, Roles.Applicant)]
    [InlineData(ApplicationStatus.Submitted, ApplicationStatus.UnderReview, Roles.Reviewer)]
    [InlineData(ApplicationStatus.UnderReview, ApplicationStatus.Denied, Roles.Reviewer)]
    public void Allowed_transitions(ApplicationStatus from, ApplicationStatus to, string role) =>
        Assert.Equal(TransitionCheck.Allowed, StatusTransitions.Check(from, to, role));

    [Theory]
    [InlineData(ApplicationStatus.Submitted, ApplicationStatus.UnderReview, Roles.Applicant)]
    [InlineData(ApplicationStatus.UnderReview, ApplicationStatus.Approved, Roles.Applicant)]
    [InlineData(ApplicationStatus.Draft, ApplicationStatus.Submitted, Roles.Reviewer)]
    public void Right_transition_wrong_role(ApplicationStatus from, ApplicationStatus to, string role) =>
        Assert.Equal(TransitionCheck.WrongRole, StatusTransitions.Check(from, to, role));

    [Theory]
    [InlineData(ApplicationStatus.Draft, ApplicationStatus.Approved)]
    [InlineData(ApplicationStatus.Approved, ApplicationStatus.Denied)]
    [InlineData(ApplicationStatus.Withdrawn, ApplicationStatus.Submitted)]
    [InlineData(ApplicationStatus.UnderReview, ApplicationStatus.Withdrawn)]
    public void Disallowed_transitions(ApplicationStatus from, ApplicationStatus to)
    {
        Assert.Equal(TransitionCheck.NotAllowed, StatusTransitions.Check(from, to, Roles.Applicant));
        Assert.Equal(TransitionCheck.NotAllowed, StatusTransitions.Check(from, to, Roles.Reviewer));
    }

    [Theory]
    [InlineData(ApplicationStatus.Approved)]
    [InlineData(ApplicationStatus.Denied)]
    [InlineData(ApplicationStatus.Withdrawn)]
    public void Final_states_have_no_next_step(ApplicationStatus final)
    {
        Assert.Empty(StatusTransitions.NextFor(final, Roles.Applicant));
        Assert.Empty(StatusTransitions.NextFor(final, Roles.Reviewer));
    }
}
