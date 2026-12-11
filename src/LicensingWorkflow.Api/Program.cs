using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using LicensingWorkflow.Api.Auth;
using LicensingWorkflow.Api.Data;
using LicensingWorkflow.Api.Import;
using LicensingWorkflow.Api.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

var importOnce = args.Contains("--import-once", StringComparer.Ordinal);
var initializeDatabase = args.Contains("--initialize-database", StringComparer.Ordinal);
var builder = WebApplication.CreateBuilder(args.Where(arg => arg is not ("--import-once" or "--initialize-database")).ToArray());
var isDevelopment = builder.Environment.IsDevelopment();

builder.Services
    .AddControllersWithViews()
    .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<BatchImporter>();
if (!importOnce && !initializeDatabase)
    builder.Services.AddHostedService<ImportWorker>();
builder.Services.AddScoped<ApplicationWorkflow>();

// Database:Provider picks the engine: SQLite (default, for local runs and tests) or SQL Server (Azure SQL).
var provider = builder.Configuration["Database:Provider"] ?? "Sqlite";
var connectionString = builder.Configuration.GetConnectionString("Default");
builder.Services.AddDbContext<AppDbContext>(o =>
{
    if (provider.Equals("SqlServer", StringComparison.OrdinalIgnoreCase))
    {
        var sqlConnection = new SqlConnectionStringBuilder(connectionString ?? "")
        {
            ConnectTimeout = 5,
            ConnectRetryCount = 0, // EF owns the retry budget.
        };
        o.UseSqlServer(sqlConnection.ConnectionString, sql => sql
            .CommandTimeout(10)
            .EnableRetryOnFailure(maxRetryCount: 2, maxRetryDelay: TimeSpan.FromSeconds(2), errorNumbersToAdd: null));
    }
    else
        o.UseSqlite(connectionString ?? "Data Source=licensing.db");
});

builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(30));
builder.Services.AddHealthChecks().AddCheck<DatabaseReadiness>(
    "database", tags: ["ready"], timeout: TimeSpan.FromSeconds(3));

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

if (initializeDatabase || app.Configuration.GetValue("Database:InitializeOnStartup", true))
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();
    ImportSchema.Upgrade(db);
    DecisionReceipt.Upgrade(db);
    if (db.Database.IsSqlServer())
        SqlServerDatabase.ApplyObjects(db);
}

if (initializeDatabase)
{
    await app.DisposeAsync();
    return 0;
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
// App Service hostname cannot skip API Management's subscription key and rate limit.
var gatewayKey = app.Configuration["Gateway:Key"];
if (!string.IsNullOrEmpty(gatewayKey))
{
    var expected = Encoding.UTF8.GetBytes(gatewayKey);
    app.Use(async (context, next) =>
    {
        var sent = Encoding.UTF8.GetBytes(context.Request.Headers["X-Gateway-Key"].ToString());
        if (!IsHealthPath(context.Request.Path) && !CryptographicOperations.FixedTimeEquals(sent, expected))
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
var readinessOptions = new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") };
app.MapHealthChecks("/health/ready", readinessOptions);
app.MapHealthChecks("/health", readinessOptions);
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });

await app.RunAsync();
return 0;

static bool IsHealthPath(PathString path) =>
    path == "/health" || path == "/health/ready" || path == "/health/live";

public partial class Program;
