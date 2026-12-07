# Decision reporting

Status. The schema and load were written and checked against the EF model and SQL Server scripts. They were not run against SQL Server locally or deployed.

The API uses `dbo.Applications` for current state and `dbo.StatusChanges` for audit history. That layout supports updates, lookups by owner, and workflow checks. The `reporting` schema keeps a separate copy of the fields needed to group decisions and calculate time to decision. It lives in the application database for this design. See the [data model](data-model.md) for both layouts.

## Grain and measures

`reporting.FactApplicationDecision` has one row per recorded approval or denial transition, keyed by `StatusChanges.Id`. It joins to dimensions for the UTC decision date, decision status, and credential type from `Applications.LicenseType`. Count fact rows for decision totals. Use `AVG(CAST(ElapsedSeconds AS float)) / 86400.0` for average days from submission to decision. The load excludes applications with no approval or denial audit row. The fact contains application identifiers but omits applicant names, user identifiers, and audit notes.

## Load and schedule

Run [star-schema.sql](../db/reporting/star-schema.sql) in the application database after the app has created its tables. Each call to `reporting.usp_LoadApplicationDecisions` scans the decision history and loads rows whose `StatusChanges.Id` is missing from the fact table. Identity allocation and transaction commit can happen in different orders. A lower ID can commit after a higher ID has already been loaded, and the next run picks up the missing decision. A transaction-scoped application lock serializes loads. Dimension and fact inserts commit together, and rerunning the load skips facts already present.

The load assumes append-only audit history, unique and stable audit IDs, and stable submission dates and license types after decision. Coordinate a rebuild with the DBA if a restore, identity reseed, or source correction invalidates those assumptions. Run the initial load during a low-traffic window and reconcile counts by decision status against `dbo.StatusChanges`.

With SQL Server Agent running, apply [nightly-jobs.sql](../db/agent/nightly-jobs.sql) as a sysadmin so that the installer can read `msdb.dbo.sysjobs` and set the job owner. Provision a dedicated non-sysadmin login, map it to a user in the application database, and grant that user `EXECUTE` on `reporting.usp_LoadApplicationDecisions`. For example, run `sqlcmd -b -v LicensingDatabase=LicensingWorkflow ReportingJobOwner=LicensingReportingJob -i db/agent/nightly-jobs.sql`. Use trusted deployment values for both variables. The job runs daily at 02:00 in SQL Server Agent's local time. For an existing job, set the owner in Agent. Start the job once from SSMS and check Agent history and fact counts before relying on the schedule. CI installs as `sa` and checks registration and ownership in `msdb`. [SQL Server Agent job ownership](https://learn.microsoft.com/en-us/sql/relational-databases/system-stored-procedures/sp-add-job-transact-sql)

## Read from SSRS or Power BI

Grant the reporting identity read access to the fact and three dimensions, or to approved views over those tables. In SSRS, use a shared SQL Server data source and a dataset that joins the fact to the dimensions, with decision date and credential type as report parameters. In Power BI, use the same one-to-many relationships and schedule the dataset refresh after the nightly load. Use the on-premises data gateway if Power BI Service needs to reach the agency SQL Server.
