# Licensing Workflow API

An ASP.NET Core Web API for a license or permit application workflow: applicants create and submit applications, reviewers move them through review to a decision, and every status change is recorded with who made it and why.

Built with C# 13 on .NET 10, ASP.NET Core MVC controllers, Entity Framework Core (SQLite locally, SQL Server / Azure SQL in production), T-SQL, and OpenID Connect bearer tokens. Azure infrastructure is defined in Bicep: App Service, Azure SQL Database, Key Vault, and API Management.

## What it shows

- **OpenID Connect authentication.** The API accepts access tokens from any OIDC provider (Microsoft Entra ID, Auth0, Keycloak, Okta). It reads the provider's discovery document from `Auth:Authority` to get the signing keys, then checks issuer, audience, lifetime, and signature on every request. Claim names stay as issued (`sub`, `name`, `roles`).
- **Role-based and record-level authorization.** Policies separate applicants from reviewers. Applicants can only see and change their own records, enforced in the query itself, and other people's records return 404 rather than 403, so record ids are not confirmed.
- **A workflow with explicit rules.** `StatusTransitions` is the single table of allowed status changes and the role allowed to make each one. Anything else returns 409 (wrong step) or 403 (wrong role).
- **Entity Framework Core and LINQ.** Filtering, paging, and the workload report's group-by and count run as SQL. Enums are stored as strings, and the tables are indexed on owner and status.
- **SQL Server objects in T-SQL.** On SQL Server, each status change runs through the stored procedure `dbo.usp_RecordTransition`, which updates the record and writes its audit row in one transaction, and only if the record is still in the status the request read. Two reviewers acting at once get one success and one 409, not a lost update. The workload report averages days to decision in the database through the `dbo.vw_DecisionTimes` view. The scripts are in `src/LicensingWorkflow.Api/Data/SqlServer/`.
- **Azure deployment as code.** `infra/main.bicep` provisions App Service (Linux, managed identity, HTTPS only, health check), Azure SQL Database (serverless, Entra ID logins only), Key Vault (connection string as a Key Vault reference), and API Management (subscription keys, rate limit). There are no passwords: the app reaches Key Vault and SQL with its managed identity. The API refuses requests that skip API Management, and the SQL firewall admits only the web app's outbound addresses. See [docs/azure.md](docs/azure.md#network-exposure-fixes) for how those two exposures were found and fixed.
- **CI/CD.** GitHub Actions runs the tests on SQLite and again against a SQL Server container, checks that the Bicep compiles, and runs PSRule for Azure on it for the network-exposure rules. A manual Deploy workflow tests, waits for approval on the `production` environment, deploys with GitHub OIDC (no stored Azure secret), and smoke-tests `/health`.
- **Audit history.** Each transition stores the old and new status, the user's OIDC subject, an optional note, and a timestamp.
- **Tests.** xUnit unit tests for the transition rules, and integration tests that run the real app in memory (`WebApplicationFactory`) against a private database (SQLite, or SQL Server when `TEST_SQLSERVER` is set), with signed JWTs going through the same JwtBearer validation as production. SQL Server-only tests cover the stored procedure's stale-status check and the view.

## Endpoints

| Method | Path | Who | Purpose |
| --- | --- | --- | --- |
| POST | `/api/applications` | applicant | Create a draft |
| GET | `/api/applications?status=&page=&pageSize=` | both | List (applicants see their own) |
| GET | `/api/applications/{id}` | both | Detail, history, and the next allowed steps |
| POST | `/api/applications/{id}/transitions` | both | Move to a new status, with an optional note |
| GET | `/api/reports/workload` | reviewer | Counts by status and average days to decision |
| GET | `/health` | anyone | Health check, including database reachability |

Workflow: `Draft → Submitted → UnderReview → Approved | Denied`. Applicants can withdraw before review starts.

## Run it

```sh
dotnet test                         # SQLite; SQL Server-only tests are skipped
dotnet run --project src/LicensingWorkflow.Api
```

Set `Auth:Authority` and `Auth:Audience` in `appsettings.json` (or environment variables `Auth__Authority`, `Auth__Audience`) to your OIDC provider and API audience. Tokens need a `roles` claim of `applicant` or `reviewer`. In Development the OpenAPI document is at `/openapi/v1.json`.

The database is SQLite for easy local runs. To use SQL Server, set `Database__Provider=SqlServer` and `ConnectionStrings__Default`; the app creates the tables, view, and stored procedure on startup. To run the tests against SQL Server:

```sh
TEST_SQLSERVER="Server=localhost,1433;User Id=sa;Password=<password>;TrustServerCertificate=True" dotnet test
```

To deploy to Azure, follow [docs/azure.md](docs/azure.md).

## Not included

No user interface, no EF Core migrations (the schema is created on startup), and no file uploads. It is a focused example of the API, data, and security layers. The Azure infrastructure and Deploy workflow are ready to run but have not been deployed to a live Azure subscription yet, so there is no public endpoint.
