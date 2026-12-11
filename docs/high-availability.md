# High Availability

Azure App Service runs two or more Linux workers on Premium v3 by default and distributes them across availability zones on supported scale units. Standard supports two workers and staging slots in one zone. Both slots use the same zone-redundant Azure SQL database and managed identity. Workers keep workflow state in the database. Slot swaps wait for readiness before switching production traffic. [App Service reliability](https://learn.microsoft.com/en-us/azure/reliability/reliability-app-service) · [Deployment slots](https://learn.microsoft.com/en-us/azure/app-service/deploy-staging-slots) · [Azure SQL zone redundancy](https://learn.microsoft.com/en-us/azure/azure-sql/database/high-availability-sla-local-zone-redundancy?view=azuresql)

- `/health/live` checks that the HTTP process responds. On SQL Server, `/health/ready` checks read access to `dbo.Applications`, `dbo.StatusChanges`, `dbo.ImportRuns`, `dbo.DecisionReceipts`, and `dbo.vw_DecisionTimes`, and checks execute permission on `dbo.usp_RecordTransition` without invoking it. The SQLite check reads the receipts table. The check has a two-second query timeout and a three-second cancellation budget and returns 503 if it fails or the host is stopping. `/health` is a compatibility alias for readiness. App Service uses readiness for worker health and deploy warm-up.
- For a planned restart, take the worker out of rotation before signaling it. On SIGTERM, Kestrel stops accepting new connections and ASP.NET Core gives in-flight requests up to 30 seconds to complete. The Linux container stop limit is 40 seconds. A forced stop can interrupt work.
- SQL Server uses a five-second connection timeout. Runtime queries use a ten-second command timeout and up to two Entity Framework Core (EF Core) retries for recognized transient errors, with at most two seconds of delay between attempts. The readiness probe uses a single SQL batch.
- Decision callers send a unique `Idempotency-Key` when approving or denying an application. A key is scoped to the application and reviewer. A successful retry with the same status and note returns the original response even if the client lost it. An attempt to change the decision or note with that key returns 409. The transition, audit row, and saved response commit together. Keys are optional for existing clients and receipts are retained with their applications. Use the original key on retries of an uncertain result.

## Service-Level Objective (SLO)

Target 99.9% availability over a rolling 30-day window for valid requests to application endpoints at the gateway. Measure completed responses without server errors within 10 seconds, divided by eligible requests. Count gateway and application 5xx responses, timeouts, and connection failures, including during releases. Exclude invalid client requests and client quota errors. Use a synthetic authenticated read through the gateway to detect outages without user traffic.

The error budget is 0.1%, or 100 failures per 100,000 eligible requests. A fixed-rate synthetic check has the equivalent of 43 minutes and 12 seconds of downtime over 30 days. Alert when half the budget is spent or a burst threatens to exhaust it, and pause routine releases once the budget is exhausted.

## Failure Modes

| Failure | Behavior | Recovery |
| --- | --- | --- |
| Database down | Liveness stays up, readiness returns 503, and database-backed operations can fail after bounded retries. App Service can keep routing when all workers fail health checks. | Check SQL availability, identity, and firewall access. Wait for failover or restore service, verify readiness and an authenticated request, and have clients reuse their decision keys. |
| One instance down | App Service removes the unhealthy worker after the configured failed probes. The other worker serves traffic. Requests can fail before detection or during abrupt termination. | Allow App Service to recover the worker. Verify readiness per instance and confirm the healthy workers have enough capacity. [App Service Health Check](https://learn.microsoft.com/en-us/azure/app-service/monitor-instances-health-check) |
| Bad deploy | Staging readiness or swap warm-up failure leaves production on the current build. A logic error can still pass readiness. | Stop the rollout on warm-up failure. If production checks deteriorate after a swap, swap back to the known-good slot while the schema still supports both builds. |
| Transient faults | EF Core retries supported SQL failures. A keyed decision transaction can reread its receipt after an uncertain commit. | Inspect SQL and application logs if failures persist. Retry an uncertain decision with its original key and payload. |

## Zero-Downtime Migration Runbook

Use the same schema for production and staging during an expand-and-contract rollout. Run schema changes once from an operator account with data definition language (DDL) permission and keep that permission off the worker identity.

1. **Expand.** Rehearse against a restored database and verify both versions with the expanded schema. Apply additive changes to production with a bounded lock wait. Watch blocking, error rate, and latency. Stop and investigate if the migration cannot acquire its locks in the planned window.
2. **Release.** Deploy to staging. Check readiness, authenticated reads, and approved test writes. Swap into production and keep the previous slot available. Check gateway traffic and compare errors and latency with the pre-deploy baseline. If the release regresses, swap back and leave the additive schema in place.
3. **Contract.** Once the rollback window closes and no old workers or scheduled jobs use the old contract, retire the previous build and remove obsolete schema or compatibility paths in a separate release. Rehearse destructive changes independently and confirm backup recovery before applying them.

### Worked Example: Add Decision Receipts

On an existing database that already has the application and import schema, run [001-add-decision-receipts.sql](../db/migrations/001-add-decision-receipts.sql) as the database operator. It creates a separate, empty receipts table in one transaction. Existing applications and audit entries need no backfill. The prior API keeps using the same tables and stored procedure, and the new API's readiness check reads the new table before the slot accepts traffic.

Check that production still reads and records status changes. In staging, send a decision with a key and replay it against a second worker or after a restart. Confirm both responses match, exactly one decision audit row exists, and a modified note with the same key returns 409. Use a designated test application because both slots write to the shared database. Swap and observe. If a rollback is needed, keep the receipt table so that retries can replay after redeployment. After the observation window, retire the previous build. This expansion has no obsolete column to drop, and legacy clients can continue to omit the header.

For a fresh database, use the published app's `--initialize-database` command once before deploying. For a database older than the import schema, run the same command once so that it installs the prerequisite upgrade and SQL objects. See the [Azure setup](azure.md).

### Cut Over the Production Identity

Use this sequence for a production app that still uses its system-assigned identity. Do the infrastructure updates and first production release in an approved maintenance window because plan changes, direct deployment, and app settings updates can restart workers.

1. Complete the [SQL free-tier exit](azure.md#exit-the-sql-free-tier), and then apply Bicep in incremental mode with `productionIdentityMode=legacy`. Production keeps its system-assigned principal, its existing `sql-connection-string` secret, and its database grants. Staging uses the new user-assigned identity and a separate `sql-connection-string-user-assigned` secret. Verify production `/health` and an authenticated request.
2. Apply the database expansion and [grant SQL access to the staging identity](azure.md#2-initialize-the-database-and-grant-runtime-access). Keep the existing production grants, including startup DDL, while the old release is running. Deploy the release that honors `Database__InitializeOnStartup=false` to staging. Verify `/health/ready`, an authenticated read, and a decision on a designated test application so that the new identity's SQL access is exercised.
3. Deploy the same validated package directly to production once so that it starts with the existing system-assigned identity and SQL connection. For a ZIP with the published files at its root, run `az webapp deploy --resource-group "$RESOURCE_GROUP" --name "$APP_NAME" --src-path "$RELEASE_ZIP" --type zip`. Verify the production release, `Database__InitializeOnStartup=false`, `/health/ready`, and an authenticated request through the gateway. Retain the prior package for direct redeployment. Begin slot swaps after the identity cutover because managed identities stay with their slots. [App Service slot swap behavior](https://learn.microsoft.com/en-us/azure/app-service/deploy-staging-slots#which-settings-are-swapped)
4. Redeploy Bicep with `productionIdentityMode=cutover`. Both slots now resolve Key Vault references and connect to SQL with the tested user-assigned identity. Production keeps its old principal for rollback. Verify readiness in both slots and validate an authenticated request through the gateway. If the identity switch fails, reapply `productionIdentityMode=legacy` and verify production using the retained principal and secret.
5. After the rollback window, reapply with `productionIdentityMode=shared` to remove the system-assigned identity, and then retire its SQL user and Key Vault role assignment. Use `shared` on subsequent infrastructure updates.

## Point-in-Time Restore Drill

Run quarterly against an approved drill database or an isolated restore with production data controls. The default point-in-time restore (PITR) retention is 14 days. Use a working recovery point objective (RPO) of five minutes and a recovery time objective (RTO) of 60 minutes. Measure both on each drill.

1. Create a timestamped test application and decision before the selected restore point and another after it. Record both in Coordinated Universal Time (UTC). For an incident, choose a timestamp just before the damaging write and record the newest known committed write.
2. Restore into a new database on the same logical server. Record the request time and when the copy becomes available.

   ```sh
   az sql db restore --resource-group "$RESOURCE_GROUP" --server "$SQL_SERVER" \
     --name "$SOURCE_DB" --dest-name "$RESTORE_DB" --time "$RESTORE_UTC"
   ```

3. Use an isolated app or local test host with `Database__InitializeOnStartup=false` and a connection string targeting the restored database. Verify SQL permissions, readiness, an authenticated application read, and the pre-restore decision and receipt. Verify that the post-restore marker is absent. Against the isolated copy, replay the retained key and record a new test decision.
4. Compare the newest recovered commit with the intended recovery point and record the time to validated service. Record any work needed to reconcile missing decisions, requests, and imports. For an incident, pause writes before cutover, approve reconciliation with the data owner, write the new connection secret version, update both slots to reference it, and then recheck readiness and gateway traffic before resuming writes.
5. For a drill, leave production routing and settings in place. Remove the restored copy and test credentials after collecting timing, validation results, and follow-up actions.

[Azure SQL recovery guidance](https://learn.microsoft.com/en-us/azure/azure-sql/database/recovery-using-backups?view=azuresql)
