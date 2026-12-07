# Feasibility study for legacy CRM imports

Status. This study was written and checked against the API endpoints and data model. An import was not built or deployed, and no export sample was evaluated.

## Problem

The licensing program needs to move eligible records from a legacy CRM, such as Siebel, into the application workflow. The import must preserve source identifiers for reconciliation, resolve each applicant to a valid identity, and account for records the target cannot accept.

## Options

Costs are relative estimates based on implementation and ongoing support. Confirm them after reviewing a sample export and source-system access.

| Option | Relative cost | Scope and risk |
| --- | --- | --- |
| Nightly file import | Low to medium | Use a scheduled export and SSIS to validate and stage each file. Supports replay and reconciliation. Records can be a day old, and the team must manage late files, changes to the layout, and sensitive data in transit and at rest. |
| Direct database link | Medium to high | Query a read-only CRM view over an approved database connection. Requires credentials, network access, and source DBA support. Source schema changes, query load, and connectivity failures can disrupt imports. |
| API integration | High | Read the CRM through a supported API and submit mapped records to the target workflow. Can reduce delay, with additional work for authentication, paging, rate limits, retries, and reconciliation. Feasibility depends on the legacy API and its support terms. |

## Recommendation

Pilot the nightly file import with a sample and a test database. Land the export in a restricted location. Use an SSIS package scheduled through SQL Server Agent to validate the layout, stage rows under a batch ID, and record row counts and rejects. Have a separate import executable call the API from staging. Retain a source-to-target crosswalk keyed by the stable CRM record ID and reconcile uncertain API outcomes before retrying. The current create endpoint takes the applicant identity from the caller's token and creates a draft. It has no external ID or idempotency key. Approve an import entry point and identity mapping before writing records for other applicants or importing historical decisions. [Scheduling SSIS packages](https://learn.microsoft.com/en-us/sql/integration-services/packages/sql-server-agent-jobs-for-packages?view=sql-server-ver17)

## Assumptions and pilot acceptance

Assume the CRM can produce a consistent nightly export with stable IDs, the program accepts next-day availability, and the data owner approves the transfer and staging retention. Confirm supported statuses, required fields, time zones, and which system owns updates during the pilot. Advance only after valid rows, rejects, and duplicates reconcile to the source count, replay has been tested, and operations can recover a missed batch.
