using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace LicensingWorkflow.Api.Tests;

/// <summary>
/// In Azure, Gateway:Key is set and API Management adds it as X-Gateway-Key, so callers who skip
/// API Management (and its rate limit) by using the App Service hostname are refused.
/// </summary>
public class GatewayKeyTests : IDisposable
{
    private const string Key = "test-gateway-key";
    private readonly ApiFactory _factory = new();
    private readonly WebApplicationFactory<Program> _app;

    public GatewayKeyTests() =>
        _app = _factory.WithWebHostBuilder(b => b.UseSetting("Gateway:Key", Key));

    public void Dispose()
    {
        _app.Dispose();
        _factory.Dispose();
    }

    private HttpClient Reviewer(string? gatewayKey)
    {
        var client = _app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", ApiFactory.CreateToken("rita-sub", "Rita", ["reviewer"]));
        if (gatewayKey is not null)
            client.DefaultRequestHeaders.Add("X-Gateway-Key", gatewayKey);
        return client;
    }

    [Fact]
    public async Task Valid_token_without_the_gateway_key_is_refused()
    {
        var response = await Reviewer(null).GetAsync("/api/applications");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Wrong_gateway_key_is_refused()
    {
        var response = await Reviewer("not-the-key").GetAsync("/api/applications");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Request_through_the_gateway_is_served()
    {
        var response = await Reviewer(Key).GetAsync("/api/applications");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Health_check_does_not_need_the_gateway_key()
    {
        var response = await _app.CreateClient().GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
