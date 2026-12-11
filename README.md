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
| GET | `/health/live` | anyone | Check whether the process responds |
| GET | `/health/ready` | anyone | Check database access and required decision schema |

## Architecture

- **Application and data.** The API uses C# 13 on .NET 10, ASP.NET Core MVC controllers, Entity Framework Core, T-SQL, and OIDC bearer tokens. It uses SQLite locally and SQL Server or Azure SQL in production.
- **Azure infrastructure.** Bicep provisions Linux App Service with managed identity, HTTPS-only access, and a health check. It also provisions serverless Azure SQL Database restricted to Microsoft Entra ID logins, Key Vault, and API Management with subscription keys and rate limiting. The app gets its connection string through a Key Vault reference and authenticates to Key Vault and SQL with its managed identity without passwords. Two App Service workers and a staging slot run on a zone-redundant Premium v3 plan, and the zone-redundant Azure SQL database retains 14 days of point-in-time backups. [High availability](docs/high-availability.md)
- **CI/CD.** GitHub Actions runs the tests on SQLite and in a SQL Server container, checks that the Bicep compiles, and runs PSRule for Azure against the network exposure rules. The manual Deploy workflow runs tests, waits for approval in the `production` environment, deploys using GitHub OIDC without a stored Azure secret, and smoke-tests `/health`. Deployments run one at a time: each publishes to the staging slot, checks readiness, swaps slots, and checks production.

## Design Decisions

- **Token validation.** The API accepts access tokens from any OIDC provider, including Microsoft Entra ID, Auth0, Keycloak, and Okta. It retrieves signing keys from the discovery document at `Auth:Authority` and validates the issuer, audience, lifetime, and signature on every request. It preserves the original claim names (`sub`, `name`, and `roles`).
- **Role and record access.** Authorization policies distinguish applicants from reviewers. Queries restrict applicants' read and write access to their own records. A request for another applicant's record returns 404 in place of 403 to avoid revealing whether the record exists.
- **Explicit status transitions.** `StatusTransitions` defines all permitted status changes and the role required for each one. The API returns 409 for an invalid transition from the current status and 403 when the caller lacks the required role.
- **Atomic updates and audit history.** On SQL Server, the `dbo.usp_RecordTransition` stored procedure checks that the record still has the status the request read, then updates the record and writes its audit row in one transaction. If two reviewers act on the same status concurrently, one succeeds and the other receives 409, preventing a lost update.
- **Safe Decision Retries.** A reviewer can send `Idempotency-Key` with an approval or denial. The transition, audit row, and original response commit together so that a retry after a lost response cannot record the decision twice. Reusing the key with a changed payload returns 409.
- **Readiness and Drain.** Database readiness gates worker admission and slot warm-up. On SIGTERM, the host stops accepting new connections and gives in-flight requests up to 30 seconds to finish. EF Core limits retries for transient SQL Server faults. [Availability design and runbooks](docs/high-availability.md)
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

## Batch Import (ETL)

The input format is modeled on a Siebel-style CRM export; this project does not connect to Siebel.

### Pipeline

1. **Claim and extract.** Each scan resumes files left in `processing/` and atomically moves new inbox `.csv` files into that folder before computing the SHA-256 of the original bytes and reading the nine columns below. Keep `processing/` on the same filesystem as the inbox. Use UTF-8 and one record per line. Quoted commas and escaped quotes are supported. Write incoming files under a temporary extension and rename them to `.csv` when complete.
2. **Validate.** All nine fields are required. Dates accept ISO 8601 timestamps or `MM/dd/yyyy HH:mm:ss`. Dates without an offset are treated as UTC. The loader checks the email address and field lengths against the application model and accepts the status codes listed below.
3. **Transform.** `ROW_ID` becomes the case-sensitive `LegacyId`, `CREATED` and `X_SUBMIT_DT` set the application timestamps, and `LAST_UPD` records the source version. The first and last names become the applicant name. The owner subject is `legacy:<trimmed, lowercase email>`, so applicants only see imported records if their OIDC subject matches. `X_CREDENTIAL_TYPE` sets the license type. `Pending`, `In Review`, `Approved`, and `Denied` map to `Submitted`, `UnderReview`, `Approved`, and `Denied`, respectively. The export supplies no reviewer, decision timestamp, or transition history. If an import changes the status of an existing record, it clears the previous reviewer and decision timestamp.
4. **Load.** One transaction upserts the valid rows and records the run. It records initial statuses and status changes in application history with actor `import:<runId>` and a note naming the file. A row with a different applicant for an existing `ROW_ID` is rejected for manual review. Other existing rows update only when `LAST_UPD` is newer. An equal or older timestamp counts as skipped. A previously loaded file hash skips the database writes, even under a different filename. On startup, the app adds the import schema to existing SQLite and SQL Server databases.
5. **Reject.** Invalid rows go into `<file>.rejects.csv` alongside the archived input. Each entry contains the original line as a CSV field and a reason. Reject files are owner-only on non-Windows systems. Keep the archive folder private because rejects contain applicant data. A missing or invalid header is a file-level failure.
6. **Archive.** After commit, the loader moves claimed files to `archive/<SHA-256>/<file>` by default. A load or archive failure leaves the claimed file in `processing/`. If archiving fails after a successful load, a later scan can finish archiving using the existing hash record.
7. **Log.** Structured logs report the run ID and row counts, or the prior run ID for a duplicate hash. `ImportRuns` stores one record per committed hash. Its fields are `Id` (the run ID), `FileName`, `Sha256`, `StartedAt`, `EndedAt`, `RowsRead`, `Inserted`, `Updated`, `Skipped`, and `Rejected`.

### Sample Export

[`applications_2026-12-06.csv`](samples/legacy-export/applications_2026-12-06.csv) contains twelve rows, including three invalid rows.

```csv
ROW_ID,CREATED,LAST_UPD,CON_LAST_NAME,CON_FST_NAME,CON_EMAIL_ADDR,X_CREDENTIAL_TYPE,STATUS_CD,X_SUBMIT_DT
1-1001,2026-12-01T09:00:00Z,2026-12-06T16:00:00Z,Rivera,Alex,alex.rivera@example.com,Contractor,Pending,2026-12-02T10:00:00Z
```

An invalid email produces this reject entry.

```csv
OriginalRow,Reason
"1-1003,2026-12-01T10:00:00Z,2026-12-06T16:10:00Z,Patel,Jordan,jordan.patel.example.com,Contractor,Pending,2026-12-02T10:20:00Z","CON_EMAIL_ADDR must be an email address of at most 193 characters."
```

On a fresh database, the sample creates an `ImportRuns` record for `applications_2026-12-06.csv` with its SHA-256, a generated run ID, UTC start and end timestamps, and these counts.

| RowsRead | Inserted | Updated | Skipped | Rejected |
| --- | --- | --- | --- | --- |
| 12 | 9 | 0 | 0 | 3 |

### Run Once or on a Schedule

```sh
mkdir -p /tmp/licensing-inbox
cp samples/legacy-export/applications_2026-12-06.csv /tmp/licensing-inbox/
dotnet run --project src/LicensingWorkflow.Api -- --import-once --Import:InboxPath=/tmp/licensing-inbox
```

The one-shot command exits with code `1` if any file fails to load or archive. Row rejects are counted in a successful run. Use `Import:ArchivePath` to override the archive directory.

Set `Import:InboxPath` when starting the API normally to enable the background worker. It scans on startup and polls every minute by default. Set `Import:PollInterval` to a time span such as `00:05:00` to change the interval. For Windows Task Scheduler or a SQL Server Agent CmdExec job, schedule `dotnet LicensingWorkflow.Api.dll --import-once --Import:InboxPath=C:/imports/inbox` from the published app directory. Use the same database configuration as the API and run under an account with access to the folders and database. Use either the worker or the scheduled command for a given inbox.

### SSIS Equivalent

An SSIS package would use a Flat File Source and data flow transformations to validate and map rows, with the error output writing rejected rows and their reasons to a separate flat file. An Execute SQL Task would upsert staged rows and record the file hash and counts in one transaction. Control flow tasks would check for duplicate hashes before loading and archive the files after commit. SQL Server Agent would schedule the package.

## Reviewer UI (MVC and jQuery)

In Development, open `/review/applications` and sign in as the development reviewer. Create and submit applications through the API with an applicant token to populate the review queue. The list supports status filtering and paging. The detail page shows the status history and the next steps allowed for the signed-in role.

The detail form generates an antiforgery token. jQuery sends it in the `RequestVerificationToken` header, and MVC validates it against the antiforgery cookie before processing the POST. A successful request updates the status and history in place.

The MVC and API controllers use the same application workflow service for record access, status rules, and audit history. Development sign-in and its session cookie are disabled outside Development. The API continues to require validated bearer tokens.

## Results

On an Intel MacBook Pro with a 2.3 GHz dual-core Core i5, 8 GB of memory, macOS 13.7.8, .NET SDK 10.0.400, and Node.js 24.21.0, the restart check sent 20 readiness requests per second to two processes backed by one SQLite database. The client drained one worker, restarted it, and admitted its replacement after readiness passed. Each measured request had one attempt.

```text
A readmitted after 3193 ms
Requests: 160; failed: 0; routed A/B: 49/111
During restart: 63; failed: 0
Latency (ms): p50 2.82, p95 23.70, p99 147.53, max 155.86
Drain check: in-flight readiness request completed with HTTP 200 after SIGTERM
```

Repeat with Node.js 22.13 or later.

```sh
dotnet build src/LicensingWorkflow.Api -c Release
node scripts/verify-availability.mjs
```

## Roadmap

- Manage schema changes with EF Core migrations. The app currently creates the schema on startup.
- Run a slot swap, zone failover exercise, and point-in-time restore drill in Azure.
- Wire gateway availability and error-budget alerts to the operations dashboard.
- Support file uploads.

## Repository Structure

- `src/LicensingWorkflow.Api/Data/SqlServer/` contains the T-SQL scripts.
- `infra/main.bicep` defines the Azure infrastructure.
- `db/migrations/` contains versioned schema migrations.
- `scripts/verify-availability.mjs` runs the local availability check.

## Operations and Data Docs

- [High availability](docs/high-availability.md)
- [IIS deployment](docs/iis.md)
- [Nightly SQL Server Agent job](db/agent/nightly-jobs.sql)
- [Reporting star schema and load SQL](db/reporting/star-schema.sql)
- [Decision reporting](docs/reporting.md)
- [Data model](docs/data-model.md)
- [Legacy CRM import feasibility study](docs/feasibility-legacy-import.md)
- [ASP.NET MVC 5 migration plan](docs/migration-framework-to-net.md)
