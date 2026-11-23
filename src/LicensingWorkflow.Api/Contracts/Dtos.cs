using System.ComponentModel.DataAnnotations;
using LicensingWorkflow.Api.Domain;

namespace LicensingWorkflow.Api.Contracts;

public record CreateApplicationRequest(
    [Required, StringLength(100, MinimumLength = 2)] string LicenseType);

public record TransitionRequest(
    [Required] ApplicationStatus To,
    [StringLength(1000)] string? Note);

public record ApplicationSummary(
    int Id,
    string ApplicantName,
    string LicenseType,
    ApplicationStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? SubmittedAt);

public record StatusChangeDto(
    ApplicationStatus From,
    ApplicationStatus To,
    string ChangedBy,
    string? Note,
    DateTimeOffset ChangedAt);

public record ApplicationDetail(
    int Id,
    string ApplicantName,
    string LicenseType,
    ApplicationStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? SubmittedAt,
    DateTimeOffset? DecidedAt,
    IReadOnlyList<ApplicationStatus> AllowedNext,
    IReadOnlyList<StatusChangeDto> History);

public record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);

public record StatusCount(ApplicationStatus Status, int Count);

public record WorkloadReport(
    IReadOnlyList<StatusCount> ByStatus,
    int DecidedCount,
    double? AverageDaysToDecision);
