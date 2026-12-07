# Licensing Workflow API

Licensing Workflow API is an ASP.NET Core Web API that manages license or permit applications from draft to decision. Applicants create and submit applications, reviewers evaluate them and record decisions, and the API keeps an audit history of who changed each status and why.

## Overview

The workflow follows `Draft → Submitted → UnderReview → Approved | Denied`. Applicants can withdraw before review starts. Each transition records the previous and new statuses, the user's OpenID Connect (OIDC) subject, an optional note, and a timestamp.

### Endpoints

| Method | Path | Who | Purpose |
| --- | --- | --- | --- |
| POST | `/api/applications` | applicant | Create a draft |
| GET | `/api/applications?status=&page=&pageSize=` | both | List (applicants see their own) |
| GET | `/api/applications/{id}` | both | Detail, history, and the next allowed steps |
| POST | `/api/applications/{id}/transitions` | both | Move to a new status, with an optional note |
| GET | `/api/reports/workload` | reviewer | Counts by status and average days to decision |
| GET | `/health` | anyone | Health check, including database reachability |

## Architecture

- **Application and data.** The API uses C# 13 on .NET 10, ASP.NET Core MVC controllers, Entity Framework Core, T-SQL, and OIDC bearer tokens. It uses SQLite locally and SQL Server or Azure SQL in production.
- **Azure infrastructure.** Bicep provisions Linux App Service with managed identity, HTTPS-only access, and a health check. It also provisions serverless Azure SQL Database restricted to Microsoft Entra ID logins, Key Vault, and API Management with subscription keys and rate limiting. The app gets its connection string through a Key Vault reference and authenticates to Key Vault and SQL with its managed identity without passwords.
- **CI/CD.** GitHub Actions runs the tests on SQLite and in a SQL Server container, checks that the Bicep compiles, and runs PSRule for Azure against the network exposure rules. The manual Deploy workflow runs tests, waits for approval in the `production` environment, deploys using GitHub OIDC without a stored Azure secret, and smoke-tests `/health`.

## Design Decisions

- **Token validation.** The API accepts access tokens from any OIDC provider, including Microsoft Entra ID, Auth0, Keycloak, and Okta. It retrieves signing keys from the discovery document at `Auth:Authority` and validates the issuer, audience, lifetime, and signature on every request. It preserves the original claim names (`sub`, `name`, and `roles`).
- **Role and record access.** Authorization policies distinguish applicants from reviewers. Queries restrict applicants' read and write access to their own records. A request for another applicant's record returns 404 in place of 403 to avoid revealing whether the record exists.
- **Explicit status transitions.** `StatusTransitions` defines all permitted status changes and the role required for each one. The API returns 409 for an invalid transition from the current status and 403 when the caller lacks the required role.
- **Atomic updates and audit history.** On SQL Server, the `dbo.usp_RecordTransition` stored procedure checks that the record still has the status the request read, then updates the record and writes its audit row in one transaction. If two reviewers act on the same status concurrently, one succeeds and the other receives 409, preventing a lost update.
- **Database-side queries.** Entity Framework Core translates LINQ filtering, paging, grouping, and counts into SQL. The workload report uses the `dbo.vw_DecisionTimes` view on SQL Server to calculate average days to decision in the database. The schema stores enums as strings and indexes records by owner and status.
- **Network access.** The API rejects requests that bypass API Management, and the SQL firewall restricts access to the web app's outbound addresses. The Azure deployment guide explains how both exposures were identified and addressed. [Network exposure fixes](docs/azure.md#network-exposure-fixes)

## Getting Started

### Prerequisites

Use the .NET 10 SDK to run the API and tests. To call authenticated endpoints, configure an OIDC provider and API audience.

### Configuration

Set `Auth:Authority` to your OIDC provider's authority and `Auth:Audience` to your API audience in `appsettings.json`. You can also set the equivalent environment variables `Auth__Authority` and `Auth__Audience`. Access tokens must include a `roles` claim with `applicant` or `reviewer`. In Development, the OpenAPI document is available at `/openapi/v1.json`.

The API defaults to SQLite for local development. To use SQL Server, set `Database__Provider=SqlServer` and `ConnectionStrings__Default`. The app creates the tables, view, and stored procedure on startup.

### Run and Test Locally

```sh
dotnet test                         # SQLite; SQL Server-only tests are skipped
dotnet run --project src/LicensingWorkflow.Api
```

The xUnit suite includes unit tests for the transition rules and integration tests that run the API in memory with `WebApplicationFactory` against a private database. Integration tests use SQLite by default or SQL Server when `TEST_SQLSERVER` is set. Signed JWTs pass through the same JwtBearer validation as in production. SQL Server-specific tests cover the stored procedure's stale-status check and the decision times view.

Set `TEST_SQLSERVER` to run the suite against SQL Server.

```sh
TEST_SQLSERVER="Server=localhost,1433;User Id=sa;Password=<password>;TrustServerCertificate=True" dotnet test
```

### Deploy to Azure

Follow the deployment guide to run the Bicep infrastructure and Deploy workflow against an Azure subscription for a public endpoint. [Azure deployment guide](docs/azure.md)

## Reviewer UI (MVC and jQuery)

In Development, open `/review/applications` and sign in as the development reviewer. Create and submit applications through the API with an applicant token to populate the review queue. The list supports status filtering and paging. The detail page shows the status history and the next steps allowed for the signed-in role.

The detail form generates an antiforgery token. jQuery sends it in the `RequestVerificationToken` header, and MVC validates it against the antiforgery cookie before processing the POST. A successful request updates the status and history in place.

The MVC and API controllers use the same application workflow service for record access, status rules, and audit history. Development sign-in and its session cookie are disabled outside Development. The API continues to require validated bearer tokens.

## Roadmap

- Manage schema changes with EF Core migrations. The app currently creates the schema on startup.
- Support file uploads.

## Repository Structure

- `src/LicensingWorkflow.Api/Data/SqlServer/` contains the T-SQL scripts.
- `infra/main.bicep` defines the Azure infrastructure.
