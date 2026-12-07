using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using LicensingWorkflow.Api.Auth;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace LicensingWorkflow.Api.Tests;

public class ReviewerUiTests : IDisposable
{
    private const string SignInUrl = "/review/sign-in";
    private const string ListUrl = "/review/applications";
    private readonly ApiFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Reviewer_can_filter_and_page_the_rendered_application_list()
    {
        await CreateApplication("alice-sub", "Alice Applicant", "Teaching Credential", submit: true);
        await CreateApplication("bob-sub", "Bob Applicant", "Building Permit", submit: true);
        await CreateApplication("bob-sub", "Bob Applicant", "Draft Permit");
        using var reviewer = await SignIn(Roles.Reviewer);

        var html = await reviewer.GetStringAsync(ListUrl + "?status=Submitted&page=2&pageSize=1");

        Assert.Contains("<table>", html);
        Assert.Contains("Page 2 (2 applications)", html);
        Assert.Contains("Teaching Credential", html);
        Assert.Contains("Previous", html);
        Assert.DoesNotContain("Building Permit", html);
        Assert.DoesNotContain("Draft Permit", html);
    }

    [Fact]
    public async Task Transition_post_without_an_antiforgery_token_is_rejected()
    {
        var id = await CreateApplication("alice-sub", "Alice Applicant", "Teaching Credential", submit: true);
        using var reviewer = await SignIn(Roles.Reviewer);
        var detail = await reviewer.GetStringAsync(DetailUrl(id));
        Assert.NotEmpty(AntiforgeryToken(detail));

        using var response = await reviewer.PostAsJsonAsync(TransitionUrl(id), new { to = "UnderReview" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Status: Submitted", await reviewer.GetStringAsync(DetailUrl(id)));
    }

    [Fact]
    public async Task Detail_serves_local_jquery_and_shows_a_message_until_status_updates_are_ready()
    {
        var id = await CreateApplication("alice-sub", "Alice Applicant", "Teaching Credential", submit: true);
        using var reviewer = await SignIn(Roles.Reviewer);

        var html = await reviewer.GetStringAsync(DetailUrl(id));
        var script = Regex.Match(html, "<script src=\"(/lib/jquery-3\\.7\\.1\\.min\\.js[^\"]*)\"");

        Assert.True(script.Success, "The detail page should reference local jQuery.");
        var jquery = await reviewer.GetStringAsync(WebUtility.HtmlDecode(script.Groups[1].Value));
        Assert.StartsWith("/*! jQuery v3.7.1", jquery);
        Assert.Contains("Status updates are unavailable.", html);
        Assert.Contains("<button type=\"submit\" disabled>Update status</button>", html);
    }

    [Fact]
    public async Task Applicant_receives_404_for_another_applicants_record()
    {
        var ownId = await CreateApplication("dev-applicant", "Development applicant", "Teaching Credential");
        var otherId = await CreateApplication("bob-sub", "Bob Applicant", "Building Permit");
        using var applicant = await SignIn(Roles.Applicant);

        var ownDetail = await applicant.GetStringAsync(DetailUrl(ownId));
        Assert.Contains("Teaching Credential", ownDetail);
        using var response = await applicant.GetAsync(DetailUrl(otherId));
        using var transition = await PostTransition(applicant, otherId, "Submitted", AntiforgeryToken(ownDetail));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, transition.StatusCode);
        Assert.DoesNotContain("Building Permit", await applicant.GetStringAsync(ListUrl));
    }

    [Fact]
    public async Task Transition_returns_conflict_for_an_invalid_step_and_forbidden_for_the_wrong_role()
    {
        var id = await CreateApplication("alice-sub", "Alice Applicant", "Teaching Credential", submit: true);
        using var reviewer = await SignIn(Roles.Reviewer);
        var html = await reviewer.GetStringAsync(DetailUrl(id));
        var token = AntiforgeryToken(html);

        Assert.Contains("<option value=\"UnderReview\">", html);
        using var conflict = await PostTransition(reviewer, id, "Approved", token);
        using var forbidden = await PostTransition(reviewer, id, "Withdrawn", token);
        using var success = await PostTransition(reviewer, id, "UnderReview", token, "Documents received.");

        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal(HttpStatusCode.OK, success.StatusCode);
        var updated = await success.Content.ReadAsStringAsync();
        Assert.Contains("Status: UnderReview", updated);
        Assert.Contains("<option value=\"Approved\">", updated);
        Assert.Contains("dev-reviewer", updated);
        Assert.Contains("Documents received.", updated);
        Assert.DoesNotContain("<html", updated);
    }

    [Fact]
    public async Task Reviewer_cookie_does_not_authenticate_api_requests()
    {
        using var reviewer = await SignIn(Roles.Reviewer);

        using var response = await reviewer.GetAsync("/api/applications");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Development_sign_in_is_disabled_in_production()
    {
        using var production = _factory.WithWebHostBuilder(builder => builder.UseEnvironment("Production"));
        using var client = production.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var signIn = await client.GetAsync(SignInUrl);
        using var list = await client.GetAsync(ListUrl);

        Assert.Equal(HttpStatusCode.NotFound, signIn.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, list.StatusCode);
    }

    [Theory]
    [InlineData(ListUrl + "?status=Submitted&page=2", ListUrl + "?status=Submitted&page=2")]
    [InlineData("https://example.com/elsewhere", ListUrl)]
    [InlineData("//example.com/elsewhere", ListUrl)]
    public async Task Development_sign_in_preserves_return_url_and_redirects_only_to_local_urls(
        string returnUrl, string expectedLocation)
    {
        using var reviewer = await SignIn(Roles.Reviewer, returnUrl, expectedLocation);
    }

    private async Task<HttpClient> SignIn(string role, string? returnUrl = null, string expectedLocation = ListUrl)
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var signInPage = returnUrl is null ? SignInUrl : $"{SignInUrl}?ReturnUrl={Uri.EscapeDataString(returnUrl)}";
        var html = await client.GetStringAsync(signInPage);
        var fields = new Dictionary<string, string>
        {
            ["role"] = role,
            ["__RequestVerificationToken"] = AntiforgeryToken(html),
        };
        if (returnUrl is not null)
        {
            var input = Regex.Match(html, "name=\"ReturnUrl\"[^>]*value=\"([^\"]*)\"");
            Assert.True(input.Success, "The form should include the return URL.");
            fields["ReturnUrl"] = WebUtility.HtmlDecode(input.Groups[1].Value);
            Assert.Equal(returnUrl, fields["ReturnUrl"]);
        }

        using var form = new FormUrlEncodedContent(fields);
        using var response = await client.PostAsync(SignInUrl, form);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(expectedLocation, response.Headers.Location?.OriginalString);
        return client;
    }

    private async Task<int> CreateApplication(string sub, string name, string licenseType, bool submit = false)
    {
        using var applicant = _factory.ClientFor(sub, name, Roles.Applicant);
        using var response = await applicant.PostAsJsonAsync("/api/applications", new { licenseType });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = int.Parse(response.Headers.Location!.Segments[^1]);

        if (submit)
        {
            using var submitted = await applicant.PostAsJsonAsync($"/api/applications/{id}/transitions", new { to = "Submitted" });
            Assert.Equal(HttpStatusCode.OK, submitted.StatusCode);
        }

        return id;
    }

    private static async Task<HttpResponseMessage> PostTransition(
        HttpClient client, int id, string to, string token, string? note = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TransitionUrl(id))
        {
            Content = JsonContent.Create(new { to, note }),
        };
        request.Headers.Add("RequestVerificationToken", token);
        return await client.SendAsync(request);
    }

    private static string AntiforgeryToken(string html)
    {
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        Assert.True(token.Success, "The form should include an antiforgery token.");
        return WebUtility.HtmlDecode(token.Groups[1].Value);
    }

    private static string DetailUrl(int id) => $"{ListUrl}/{id}";
    private static string TransitionUrl(int id) => $"{DetailUrl(id)}/transitions";
}
