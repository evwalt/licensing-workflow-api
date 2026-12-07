using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using LicensingWorkflow.Api.Auth;
using LicensingWorkflow.Api.Data;
using LicensingWorkflow.Api.Import;
using LicensingWorkflow.Api.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;

var importOnce = args.Contains("--import-once", StringComparer.Ordinal);
var builder = WebApplication.CreateBuilder(args.Where(arg => arg != "--import-once").ToArray());
var isDevelopment = builder.Environment.IsDevelopment();

builder.Services
    .AddControllersWithViews()
    .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<BatchImporter>();
if (!importOnce)
    builder.Services.AddHostedService<ImportWorker>();
builder.Services.AddScoped<ApplicationWorkflow>();

// Database:Provider picks the engine: SQLite (default, for local runs and tests) or SQL Server (Azure SQL).
var provider = builder.Configuration["Database:Provider"] ?? "Sqlite";
var connectionString = builder.Configuration.GetConnectionString("Default");
builder.Services.AddDbContext<AppDbContext>(o =>
{
    if (provider.Equals("SqlServer", StringComparison.OrdinalIgnoreCase))
        o.UseSqlServer(connectionString, sql => sql.EnableRetryOnFailure()); // ride out transient Azure SQL faults
    else
        o.UseSqlite(connectionString ?? "Data Source=licensing.db");
});

builder.Services.AddHealthChecks().AddDbContextCheck<AppDbContext>();

// OpenID Connect: tokens come from any OIDC provider (Entra ID, Auth0, Keycloak, Okta).
// The API reads the provider's discovery document from Auth:Authority to get signing keys,
// and checks issuer, audience, lifetime, and signature on every request.
builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.Authority = builder.Configuration["Auth:Authority"];
        o.Audience = builder.Configuration["Auth:Audience"];
        o.MapInboundClaims = false; // keep OIDC claim names ("sub", "roles") as issued
        o.TokenValidationParameters.NameClaimType = "name";
        o.TokenValidationParameters.RoleClaimType = "roles";
    })
    .AddCookie(ReviewerUiAuth.Scheme, o =>
    {
        o.LoginPath = "/review/sign-in";
        o.Events.OnValidatePrincipal = context =>
        {
            if (!isDevelopment)
                context.RejectPrincipal();
            return Task.CompletedTask;
        };
        o.Events.OnRedirectToLogin = context =>
        {
            if (isDevelopment && HttpMethods.IsGet(context.Request.Method))
                context.Response.Redirect(context.RedirectUri);
            else
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
    });

builder.Services.AddAuthorizationBuilder()
    .AddPolicy(Policies.Applicant, p => p.RequireRole(Roles.Applicant))
    .AddPolicy(Policies.Reviewer, p => p.RequireRole(Roles.Reviewer));

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();
    ImportSchema.Upgrade(db);
    if (db.Database.IsSqlServer())
        SqlServerDatabase.ApplyObjects(db);
}

if (importOnce)
{
    await using var importApp = app;
    try
    {
        return await app.Services.GetRequiredService<BatchImporter>().RunOnceAsync(CancellationToken.None);
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Could not scan the legacy import inbox");
        return 1;
    }
}

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseExceptionHandler();

// When Gateway:Key is set (in Azure), only API Management knows it, so a request straight to the
// App Service hostname cannot skip API Management's subscription key and rate limit. /health stays
// open for App Service's own health check.
var gatewayKey = app.Configuration["Gateway:Key"];
if (!string.IsNullOrEmpty(gatewayKey))
{
    var expected = Encoding.UTF8.GetBytes(gatewayKey);
    app.Use(async (context, next) =>
    {
        var sent = Encoding.UTF8.GetBytes(context.Request.Headers["X-Gateway-Key"].ToString());
        if (!context.Request.Path.StartsWithSegments("/health") && !CryptographicOperations.FixedTimeEquals(sent, expected))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        await next();
    });
}

app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapStaticAssets();
app.MapHealthChecks("/health"); // App Service health checks; reports database reachability

await app.RunAsync();
return 0;

public partial class Program;
