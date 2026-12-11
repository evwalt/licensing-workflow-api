using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using LicensingWorkflow.Api.Contracts;
using LicensingWorkflow.Api.Domain;

namespace LicensingWorkflow.Api.Tests;

public class ApplicationsApiTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly ApiFactory _factory = new();
    private readonly HttpClient _alice;
    private readonly HttpClient _bob;
    private readonly HttpClient _reviewer;

    public ApplicationsApiTests()
    {
        _alice = _factory.ClientFor("alice-sub", "Alice Applicant", "applicant");
        _bob = _factory.ClientFor("bob-sub", "Bob Applicant", "applicant");
        _reviewer = _factory.ClientFor("rita-sub", "Rita Reviewer", "reviewer");
    }

    public void Dispose() => _factory.Dispose();

    private async Task<ApplicationDetail> CreateAs(HttpClient client, string licenseType = "Teaching Credential")
    {
        var response = await client.PostAsJsonAsync("/api/applications", new { licenseType });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ApplicationDetail>(Json))!;
    }

    private static Task<HttpResponseMessage> Move(HttpClient client, int id, ApplicationStatus to, string? note = null) =>
        client.PostAsJsonAsync($"/api/applications/{id}/transitions", new TransitionRequest(to, note), Json);

    [Fact]
    public async Task Requests_without_a_token_are_rejected()
    {
        var response = await _factory.CreateClient().GetAsync("/api/applications");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Tokens_from_an_unknown_issuer_are_rejected()
    {
        var client = _factory.CreateClient();
        var token = ApiFactory.CreateToken("eve-sub", "Eve", ["reviewer"], issuer: "https://evil.example/");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.GetAsync("/api/applications");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Expired_tokens_are_rejected()
    {
        var client = _factory.CreateClient();
        var token = ApiFactory.CreateToken("alice-sub", "Alice", ["applicant"], expires: DateTime.UtcNow.AddMinutes(-10));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.GetAsync("/api/applications");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Applicant_creates_a_draft_owned_by_their_token_subject()
    {
        var created = await CreateAs(_alice);

        Assert.Equal(ApplicationStatus.Draft, created.Status);
        Assert.Equal("Alice Applicant", created.ApplicantName);
        Assert.Equal([ApplicationStatus.Submitted, ApplicationStatus.Withdrawn], created.AllowedNext.Order());
    }

    [Fact]
    public async Task Invalid_input_returns_400()
    {
        var response = await _alice.PostAsJsonAsync("/api/applications", new { licenseType = "" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Reviewers_cannot_create_applications()
    {
        var response = await _reviewer.PostAsJsonAsync("/api/applications", new { licenseType = "Permit" });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Applicants_only_list_their_own_records_and_reviewers_see_all()
    {
        await CreateAs(_alice);
        await CreateAs(_alice);
        await CreateAs(_bob);

        var alices = await _alice.GetFromJsonAsync<PagedResult<ApplicationSummary>>("/api/applications", Json);
        var all = await _reviewer.GetFromJsonAsync<PagedResult<ApplicationSummary>>("/api/applications", Json);

        Assert.Equal(2, alices!.Total);
        Assert.All(alices.Items, a => Assert.Equal("Alice Applicant", a.ApplicantName));
        Assert.Equal(3, all!.Total);
    }

    [Fact]
    public async Task Another_applicants_record_returns_404_not_403()
    {
        var bobs = await CreateAs(_bob);

        var read = await _alice.GetAsync($"/api/applications/{bobs.Id}");
        var write = await Move(_alice, bobs.Id, ApplicationStatus.Withdrawn);

        Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, write.StatusCode);
    }

    [Fact]
    public async Task Full_workflow_records_who_changed_what()
    {
        var app = await CreateAs(_alice);

        Assert.Equal(HttpStatusCode.OK, (await Move(_alice, app.Id, ApplicationStatus.Submitted)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Move(_reviewer, app.Id, ApplicationStatus.UnderReview)).StatusCode);
        var approved = await Move(_reviewer, app.Id, ApplicationStatus.Approved, "All documents verified.");

        var detail = (await approved.Content.ReadFromJsonAsync<ApplicationDetail>(Json))!;
        Assert.Equal(ApplicationStatus.Approved, detail.Status);
        Assert.NotNull(detail.SubmittedAt);
        Assert.NotNull(detail.DecidedAt);
        Assert.Empty(detail.AllowedNext);
        Assert.Equal(
            [ApplicationStatus.Submitted, ApplicationStatus.UnderReview, ApplicationStatus.Approved],
            detail.History.Select(h => h.To));
        Assert.Equal("rita-sub", detail.History[^1].ChangedBy);
        Assert.Equal("All documents verified.", detail.History[^1].Note);
    }

    [Fact]
    public async Task Concurrent_retries_replay_the_same_decision_and_write_one_audit_row()
    {
        var app = await CreateAs(_alice);
        await Move(_alice, app.Id, ApplicationStatus.Submitted);
        await Move(_reviewer, app.Id, ApplicationStatus.UnderReview);

        var outcomes = await Task.WhenAll(
            Decide(app.Id, ApplicationStatus.Approved, "Checked", "decision-1"),
            Decide(app.Id, ApplicationStatus.Approved, "Checked", "decision-1"));

        Assert.All(outcomes, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        var original = await outcomes[0].Content.ReadAsStringAsync();
        Assert.Equal(original, await outcomes[1].Content.ReadAsStringAsync());
        var replay = await Decide(app.Id, ApplicationStatus.Approved, "Checked", "decision-1");
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(original, await replay.Content.ReadAsStringAsync());

        var detail = await _reviewer.GetFromJsonAsync<ApplicationDetail>($"/api/applications/{app.Id}", Json);
        Assert.Single(detail!.History, change => change.To == ApplicationStatus.Approved);
    }

    [Fact]
    public async Task A_decision_key_cannot_be_reused_for_a_different_payload()
    {
        var app = await CreateAs(_alice);
        await Move(_alice, app.Id, ApplicationStatus.Submitted);
        await Move(_reviewer, app.Id, ApplicationStatus.UnderReview);

        var invalid = await Decide(app.Id, ApplicationStatus.Approved, null, "one,two");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var denied = await Decide(app.Id, ApplicationStatus.Denied, "Incomplete", "decision-2");
        Assert.Equal(HttpStatusCode.OK, denied.StatusCode);

        var changedStatus = await Decide(app.Id, ApplicationStatus.Approved, "Incomplete", "decision-2");
        var changedNote = await Decide(app.Id, ApplicationStatus.Denied, "Different", "decision-2");
        Assert.Equal(HttpStatusCode.Conflict, changedStatus.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, changedNote.StatusCode);
        Assert.Contains("Idempotency key already used", await changedStatus.Content.ReadAsStringAsync());

        using var anotherReviewer = _factory.ClientFor("another-reviewer", "Another Reviewer", "reviewer");
        var otherReviewer = await Decide(app.Id, ApplicationStatus.Denied, "Incomplete", "decision-2", anotherReviewer);
        Assert.Equal(HttpStatusCode.Conflict, otherReviewer.StatusCode);
        Assert.Contains("Transition not allowed", await otherReviewer.Content.ReadAsStringAsync());
    }

    private async Task<HttpResponseMessage> Decide(int id, ApplicationStatus status, string? note, string key,
        HttpClient? client = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/applications/{id}/transitions")
        {
            Content = JsonContent.Create(new TransitionRequest(status, note), options: Json),
        };
        request.Headers.Add("Idempotency-Key", key);
        return await (client ?? _reviewer).SendAsync(request);
    }

    [Fact]
    public async Task Skipping_a_step_returns_409()
    {
        var app = await CreateAs(_alice);
        await Move(_alice, app.Id, ApplicationStatus.Submitted);

        var response = await Move(_reviewer, app.Id, ApplicationStatus.Approved);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Applicant_cannot_approve_their_own_application()
    {
        var app = await CreateAs(_alice);
        await Move(_alice, app.Id, ApplicationStatus.Submitted);
        await Move(_reviewer, app.Id, ApplicationStatus.UnderReview);

        var response = await Move(_alice, app.Id, ApplicationStatus.Approved);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Reviewers_can_filter_by_status_and_page()
    {
        for (var i = 0; i < 5; i++)
        {
            var app = await CreateAs(_alice, $"Permit {i}");
            if (i < 3)
                await Move(_alice, app.Id, ApplicationStatus.Submitted);
        }

        var page = await _reviewer.GetFromJsonAsync<PagedResult<ApplicationSummary>>(
            "/api/applications?status=Submitted&page=2&pageSize=2", Json);

        Assert.Equal(3, page!.Total);
        Assert.Single(page.Items);
        Assert.Equal(ApplicationStatus.Submitted, page.Items[0].Status);
    }

    [Fact]
    public async Task Workload_report_counts_by_status_and_is_reviewer_only()
    {
        var approved = await CreateAs(_alice);
        await Move(_alice, approved.Id, ApplicationStatus.Submitted);
        await Move(_reviewer, approved.Id, ApplicationStatus.UnderReview);
        await Move(_reviewer, approved.Id, ApplicationStatus.Approved);
        await CreateAs(_bob);

        var forbidden = await _alice.GetAsync("/api/reports/workload");
        var report = await _reviewer.GetFromJsonAsync<WorkloadReport>("/api/reports/workload", Json);

        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal(1, report!.DecidedCount);
        Assert.NotNull(report.AverageDaysToDecision);
        Assert.Contains(new StatusCount(ApplicationStatus.Approved, 1), report.ByStatus);
        Assert.Contains(new StatusCount(ApplicationStatus.Draft, 1), report.ByStatus);
    }
}
