using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using LicensingWorkflow.Api.Data;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace LicensingWorkflow.Api.Tests;

/// <summary>
/// Runs the real app in memory with a private SQLite database. Tokens are signed with a test key
/// instead of fetched from an OIDC provider, but the API validates them through the same JwtBearer pipeline.
/// </summary>
public class ApiFactory : WebApplicationFactory<Program>
{
    private const string Issuer = "https://test-issuer.local/";
    private const string Audience = "licensing-workflow-api";
    private static readonly SymmetricSecurityKey SigningKey =
        new(Encoding.UTF8.GetBytes("test-only-signing-key-that-is-at-least-256-bits-long"));

    /// <summary>
    /// Set TEST_SQLSERVER to a SQL Server connection string (no database name) to run the suite against
    /// SQL Server instead of SQLite. CI does this with a SQL Server container.
    /// </summary>
    public static readonly string? SqlServer = Environment.GetEnvironmentVariable("TEST_SQLSERVER");

    public static bool UsesSqlServer => !string.IsNullOrWhiteSpace(SqlServer);

    private readonly string _connectionString;
    private readonly SqliteConnection? _keepAlive;

    public ApiFactory()
    {
        if (UsesSqlServer)
        {
            // A fresh database per factory, created by EnsureCreated on startup and dropped on dispose.
            _connectionString = $"{SqlServer!.TrimEnd(';')};Database=lw_tests_{Guid.NewGuid():N}";
            return;
        }

        // A shared in-memory SQLite database lives only while a connection is open.
        _connectionString = $"Data Source=file:tests-{Guid.NewGuid():N}?mode=memory&cache=shared";
        _keepAlive = new SqliteConnection(_connectionString);
        _keepAlive.Open();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:Default", _connectionString);
        builder.UseSetting("Database:Provider", UsesSqlServer ? "SqlServer" : "Sqlite");
        builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o =>
            {
                o.Authority = null;
                o.Audience = null;
                o.TokenValidationParameters.ValidIssuer = Issuer;
                o.TokenValidationParameters.ValidAudience = Audience;
                o.TokenValidationParameters.IssuerSigningKey = SigningKey;
            });
        });
    }

    public HttpClient ClientFor(string sub, string name, params string[] roles)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", CreateToken(sub, name, roles));
        return client;
    }

    public static string CreateToken(string sub, string name, string[] roles, string issuer = Issuer, DateTime? expires = null)
    {
        var claims = new List<Claim> { new("sub", sub), new("name", name) };
        claims.AddRange(roles.Select(r => new Claim("roles", r)));

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = Audience,
            Subject = new ClaimsIdentity(claims),
            NotBefore = DateTime.UtcNow.AddMinutes(-5),
            Expires = expires ?? DateTime.UtcNow.AddMinutes(30),
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256),
        });
    }

    // Dispose() runs DisposeAsync(), which tears down the app's services, so drop the database before that.
    public override async ValueTask DisposeAsync()
    {
        if (UsesSqlServer && !_dropped)
        {
            _dropped = true;
            await using var scope = Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureDeletedAsync();
        }

        await base.DisposeAsync();
    }

    private bool _dropped;

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
            _keepAlive?.Dispose();
    }
}
