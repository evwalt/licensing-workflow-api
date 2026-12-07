namespace LicensingWorkflow.Api.Domain;

public enum ApplicationStatus
{
    Draft,
    Submitted,
    UnderReview,
    Approved,
    Denied,
    Withdrawn,
}

public class LicenseApplication
{
    public int Id { get; set; }

    // OIDC subject ("sub") of the applicant who owns this record.
    public required string ApplicantId { get; set; }
    public required string ApplicantName { get; set; }
    public required string LicenseType { get; set; }
    public ApplicationStatus Status { get; set; } = ApplicationStatus.Draft;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? SubmittedAt { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public string? ReviewerId { get; set; }
    public string? LegacyId { get; set; }
    public DateTimeOffset? LegacyUpdatedAt { get; set; }

    public List<StatusChange> History { get; set; } = [];
}

public class StatusChange
{
    public int Id { get; set; }
    public int LicenseApplicationId { get; set; }
    public ApplicationStatus From { get; set; }
    public ApplicationStatus To { get; set; }
    public required string ChangedBy { get; set; }
    public string? Note { get; set; }
    public DateTimeOffset ChangedAt { get; set; }
}
