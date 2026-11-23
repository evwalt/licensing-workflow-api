# Licensing Workflow API

An ASP.NET Core Web API for a license or permit application workflow: applicants create and submit applications, reviewers move them through review to a decision, and every status change is recorded with who made it and why.

Built with C# 13 on .NET 10, ASP.NET Core MVC controllers, Entity Framework Core (SQLite), and OpenID Connect bearer tokens.

## What it shows

- **OpenID Connect authentication.** The API accepts access tokens from any OIDC provider (Microsoft Entra ID, Auth0, Keycloak, Okta). It reads the provider's discovery document from `Auth:Authority` to get the signing keys, then checks issuer, audience, lifetime, and signature on every request. Claim names stay as issued (`sub`, `name`, `roles`).
- **Role-based and record-level authorization.** Policies separate applicants from reviewers. Applicants can only see and change their own records, enforced in the query itself, and other people's records return 404 rather than 403, so record ids are not confirmed.
- **A workflow with explicit rules.** `StatusTransitions` is the single table of allowed status changes and the role allowed to make each one. Anything else returns 409 (wrong step) or 403 (wrong role).
- **Entity Framework Core and LINQ.** Filtering, paging, and the workload report's group-by and count run as SQL. Enums are stored as strings, and the tables are indexed on owner and status.
- **Audit history.** Each transition stores the old and new status, the user's OIDC subject, an optional note, and a timestamp.
- **Tests.** 27 xUnit tests: unit tests for the transition rules, and integration tests that run the real app in memory (`WebApplicationFactory`) against a private SQLite database, with signed JWTs going through the same JwtBearer validation as production.

## Endpoints

| Method | Path | Who | Purpose |
| --- | --- | --- | --- |
| POST | `/api/applications` | applicant | Create a draft |
| GET | `/api/applications?status=&page=&pageSize=` | both | List (applicants see their own) |
| GET | `/api/applications/{id}` | both | Detail, history, and the next allowed steps |
| POST | `/api/applications/{id}/transitions` | both | Move to a new status, with an optional note |
| GET | `/api/reports/workload` | reviewer | Counts by status and average days to decision |

Workflow: `Draft → Submitted → UnderReview → Approved | Denied`. Applicants can withdraw before review starts.

## Run it

```sh
dotnet test                         # 27 tests
dotnet run --project src/LicensingWorkflow.Api
```

Set `Auth:Authority` and `Auth:Audience` in `appsettings.json` (or environment variables `Auth__Authority`, `Auth__Audience`) to your OIDC provider and API audience. Tokens need a `roles` claim of `applicant` or `reviewer`. In Development the OpenAPI document is at `/openapi/v1.json`.

The database is SQLite for easy local runs. Moving to SQL Server is a provider change (`UseSqlServer`) plus migrations.

## Not included

No user interface, no migrations (the schema is created on startup), and no file uploads. It is a focused example of the API, data, and security layers.
