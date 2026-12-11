# Deploying to Azure

`infra/main.bicep` creates everything; `.github/workflows/deploy.yml` ships the app. Run the infrastructure commands in Azure Cloud Shell (Bash), which includes the Azure command-line interface (CLI) and Bicep. Use a zone-capable region and App Service scale unit. The default compute tiers are billable.

| Resource | Purpose |
| --- | --- |
| App Service (Linux, .NET 10, Premium v3 by default) | Two workers, zone redundancy, a staging slot, and readiness at `/health/ready`. Standard (S1) supports two workers and staging without zone redundancy. |
| Azure SQL Database (provisioned General Purpose) | Zone redundancy, geo-redundant backup storage, and 14 days of point-in-time restore retention by default. Microsoft Entra ID logins only. |
| Key Vault (RBAC) | Holds the connection string and the gateway key. Both slots read them through Key Vault references using the same user-assigned managed identity. |
| API Management (Consumption) | Public front door: subscription keys, a per-key rate limit, and the gateway key header added to each request. |

## 1. Create the Resources

The command below is for a fresh deployment. For an existing app, complete the [SQL free-tier exit](#exit-the-sql-free-tier) before applying the template and follow the [production identity cutover](high-availability.md#cut-over-the-production-identity). Use `productionIdentityMode=legacy` for the first infrastructure update and reuse the existing resource group, prefix, and gateway key.

```sh
az group create --name lwapi-rg --location westus2

az deployment group create \
  --resource-group lwapi-rg \
  --template-file infra/main.bicep \
  --parameters prefix=lwapi productionIdentityMode=shared \
    sqlAdminLogin="$(az ad signed-in-user show --query userPrincipalName -o tsv)" \
    sqlAdminObjectId="$(az ad signed-in-user show --query id -o tsv)" \
    authAuthority="https://login.microsoftonline.com/<tenant-id>/v2.0" \
    authAudience="<api-client-id-or-app-id-uri>" \
    apimPublisherEmail="<your email>" gatewayKey="$GATEWAY_KEY"
```

Load `GATEWAY_KEY` from your secret store before running this command and reuse it on infrastructure redeployments so that requests continue to authenticate during rollout. The outputs include `webAppName`, `webAppPrincipalName`, `stagingUrl`, `sqlServerFqdn`, and `apimGatewayUrl`. API Management (Consumption) can take several minutes to create.

### Exit the SQL Free Tier

For an existing database, check the current settings before applying the paid SKU, geo-redundant backup storage, and 14-day retention. Set `SQL_SERVER` to the logical server name and `SQL_DATABASE` to the database name. If `useFreeLimit` is `true`, run the update below as its own operation. Leaving the free tier permanently removes the free allowance and starts paid billing.

```sh
az sql db show --resource-group "$RESOURCE_GROUP" --server "$SQL_SERVER" \
  --name "$SQL_DATABASE" --query '{useFreeLimit:useFreeLimit,status:status}' -o json

# Run only when useFreeLimit is true.
az sql db update --resource-group "$RESOURCE_GROUP" --server "$SQL_SERVER" \
  --name "$SQL_DATABASE" --use-free-limit false
```

After the update succeeds, rerun the show command and require `useFreeLimit: false` and `status: Online` before deploying Bicep. If the flag is missing, use a current Azure CLI release and verify again. Check an authenticated application read before proceeding. After applying Bicep, verify the SKU, backup storage redundancy, and short-term retention in Azure. [Microsoft free-tier exit procedure](https://learn.microsoft.com/en-us/azure/azure-sql/database/free-tier-upgrade-to-hyperscale?view=azuresql)

## 2. Initialize the Database and Grant Runtime Access

Temporarily allow the operator's client address on the SQL firewall. From a machine with the .NET 10 software development kit (SDK) and access to Azure SQL, sign in to Azure CLI as the configured Microsoft Entra SQL administrator. For a fresh database, run the initializer once with the administrator's connection. Set the database and server names from the deployment outputs.

```sh
Database__Provider=SqlServer \
  ConnectionStrings__Default="Server=tcp:$SQL_SERVER_FQDN,1433;Database=$SQL_DATABASE;Authentication=Active Directory Default;Encrypt=True;" \
  dotnet run --project src/LicensingWorkflow.Api -- --initialize-database
```

For an existing database, follow the [migration runbook](high-availability.md#zero-downtime-migration-runbook). Azure workers use `Database__InitializeOnStartup=false`. In the application database, use the `webAppPrincipalName` output for the shared slot identity:

```sql
CREATE USER [<webAppPrincipalName>] FROM EXTERNAL PROVIDER;
ALTER ROLE db_datareader ADD MEMBER [<webAppPrincipalName>];
ALTER ROLE db_datawriter ADD MEMBER [<webAppPrincipalName>];
GRANT EXECUTE ON OBJECT::dbo.usp_RecordTransition TO [<webAppPrincipalName>];
```

Remove the temporary operator firewall rule after setup. The worker identity uses data and execute permissions for both slots after cutover. During the first upgrade, `productionIdentityMode=legacy` uses `/health` for App Service health and warm-up so that production can still run the old build.

## 3. Connect GitHub Actions With OpenID Connect

```sh
APP_ID=$(az ad app create --display-name lwapi-github-deploy --query appId -o tsv)
az ad sp create --id "$APP_ID"
az role assignment create --assignee "$APP_ID" --role "Website Contributor" \
  --scope "$(az group show --name lwapi-rg --query id -o tsv)"
az ad app federated-credential create --id "$APP_ID" --parameters '{
  "name": "github-production",
  "issuer": "https://token.actions.githubusercontent.com",
  "subject": "repo:<owner>/licensing-workflow-api:environment:production",
  "audiences": ["api://AzureADTokenExchange"]
}'
```

In the GitHub repository:

- Secrets: `AZURE_CLIENT_ID` (the `APP_ID`), `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`.
- Variables: `AZURE_WEBAPP_NAME` (the `webAppName` output) and `AZURE_RESOURCE_GROUP` (for example, `lwapi-rg`).
- Environment `production`: add yourself as a required reviewer to get a manual approval before each deploy.

## 4. Deploy

Run the **Deploy** workflow from the Actions tab after applying any required expansion and completing the production identity cutover on an existing app. It runs tests, waits for approval, publishes to staging, checks readiness, swaps staging into production, and checks production readiness. Only one deploy job runs at a time from publish through the production check. Validate an authenticated request through the gateway. If a release degrades service after a swap, swap back while the previous build is still in staging and the schema supports both releases.

## 5. Call It Through API Management

Copy a subscription key from API Management (**Subscriptions**) and use it to call the API.

```sh
curl "<apimGatewayUrl>/api/applications" \
  -H "Ocp-Apim-Subscription-Key: <key>" \
  -H "Authorization: Bearer <access token from your OIDC provider>"
```

Direct application requests require the gateway key. To check readiness through the gateway, run `curl <apimGatewayUrl>/health/ready -H "Ocp-Apim-Subscription-Key: <key>"`.

## Network Exposure Fixes

A review of `infra/main.bicep` with [architecture-governance-kit](https://github.com/evwalt/architecture-governance-kit) (ARB-2026-002, conditions 1 and 2) found two exposures that the tests and the Bicep build did not catch:

1. **API Management could be bypassed.** The App Service default hostname (`*.azurewebsites.net`) is public, so a client with a valid token could call it directly and skip the subscription key and rate limit. Fix: API Management's policy adds an `X-Gateway-Key` header from a secret named value, the web app gets the same key as `Gateway__Key` through a Key Vault reference, and the API returns 403 to any request without it, except the health endpoints, which App Service calls directly. An access restriction on API Management's address is not possible here: the Consumption tier has no dedicated outbound IP.
2. **The SQL firewall admitted all of Azure.** The `AllowAllWindowsAzureIps` rule (`0.0.0.0`) allows any Azure-hosted address, including other customers' resources. Fix: one firewall rule per address in the production and staging slots' `possibleOutboundIpAddresses` (`infra/sql-firewall.bicep`). Those addresses are shared with other apps on the same App Service scale unit, so this is narrower, not private. Redeploy the Bicep after changing the plan's SKU, since outbound addresses can change.

Check: the CI `bicep` job runs [PSRule for Azure](https://azure.github.io/PSRule.Rules.Azure/) on `infra/main.tests.bicep` (`main.bicep` with placeholder parameters), gated on the rules in `ps-rule.yaml`: `Azure.SQL.AllowAzureAccess`, `Azure.SQL.FirewallIPRange`, and a local rule, `LWA.AppService.GatewayKey` (`.ps-rule/Gateway.Rule.yaml`), that requires the `Gateway__Key` app setting. On the Bicep before the fix, `Azure.SQL.AllowAzureAccess` and `LWA.AppService.GatewayKey` fail. `GatewayKeyTests` covers the API side: a valid token without the key gets 403.

To run the check locally (needs PowerShell and the Bicep CLI on `PATH`):

```sh
pwsh -Command "Install-Module PSRule.Rules.Azure -RequiredVersion 1.47.0 -Scope CurrentUser -Force; Assert-PSRule -InputPath infra/main.tests.bicep -Module PSRule.Rules.Azure"
```

## Clean Up

```sh
az group delete --name lwapi-rg
```

Key Vault soft delete keeps the vault name reserved for 7 days.
