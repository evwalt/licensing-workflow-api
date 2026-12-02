# Deploying to Azure

`infra/main.bicep` creates everything; `.github/workflows/deploy.yml` ships the app. Run the commands below in Azure Cloud Shell (Bash), which already has the Azure CLI and Bicep.

| Resource | Purpose |
| --- | --- |
| App Service (Linux, .NET 10, F1 by default) | Hosts the API. System-assigned managed identity, HTTPS only, TLS 1.2, FTPS off, health check on `/health`. Refuses requests without the API Management gateway key. |
| Azure SQL Database (serverless, free offer) | The data. Microsoft Entra ID logins only, so there is no SQL password. Firewall admits only the web app's outbound addresses. Pauses when the monthly free amount runs out. |
| Key Vault (RBAC) | Holds the connection string and the gateway key. The web app reads them through Key Vault references using its managed identity. |
| API Management (Consumption) | Public front door: subscription keys, a per-key rate limit, and the gateway key header added to each request. |

## 1. Create the resources

```sh
az group create --name lwapi-rg --location westus2

az deployment group create \
  --resource-group lwapi-rg \
  --template-file infra/main.bicep \
  --parameters prefix=lwapi \
    sqlAdminLogin="$(az ad signed-in-user show --query userPrincipalName -o tsv)" \
    sqlAdminObjectId="$(az ad signed-in-user show --query id -o tsv)" \
    authAuthority="https://login.microsoftonline.com/<tenant-id>/v2.0" \
    authAudience="<api-client-id-or-app-id-uri>" \
    apimPublisherEmail="<your email>"
```

The outputs include `webAppName`, `sqlServerFqdn`, and `apimGatewayUrl`. API Management (Consumption) can take several minutes to create.

## 2. Let the web app's identity use the database

In the portal, open the database's **Query editor**, sign in with Microsoft Entra ID (you are the server admin), and run this with the `webAppName` output:

```sql
CREATE USER [<webAppName>] FROM EXTERNAL PROVIDER;
ALTER ROLE db_datareader ADD MEMBER [<webAppName>];
ALTER ROLE db_datawriter ADD MEMBER [<webAppName>];
ALTER ROLE db_ddladmin ADD MEMBER [<webAppName>]; -- the app creates its tables, view, and procedure on startup
GRANT EXECUTE TO [<webAppName>];
```

The query editor needs your client IP allowed on the server firewall; the portal offers to add it.

## 3. Connect GitHub Actions with OIDC (no stored Azure secret)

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
- Variable: `AZURE_WEBAPP_NAME` (the `webAppName` output).
- Environment `production`: add yourself as a required reviewer to get a manual approval before each deploy.

## 4. Deploy

Run the **Deploy** workflow from the Actions tab. It runs the tests, waits for approval on `production`, publishes the app, deploys it to App Service, and smoke-tests `/health`.

## 5. Call it through API Management

Copy a subscription key from API Management (**Subscriptions**), then:

```sh
curl "<apimGatewayUrl>/api/applications" \
  -H "Ocp-Apim-Subscription-Key: <key>" \
  -H "Authorization: Bearer <access token from your OIDC provider>"
```

A request straight to the App Service hostname gets 403, because only API Management adds the gateway key. `/health` answers without a token, so `curl <apimGatewayUrl>/health -H "Ocp-Apim-Subscription-Key: <key>"` is a quick check.

## Network exposure fixes

A review of `infra/main.bicep` with [architecture-governance-kit](https://github.com/evwalt/architecture-governance-kit) (ARB-2026-002, conditions 1 and 2) found two exposures that the tests and the Bicep build did not catch:

1. **API Management could be bypassed.** The App Service default hostname (`*.azurewebsites.net`) is public, so a client with a valid token could call it directly and skip the subscription key and rate limit. Fix: API Management's policy adds an `X-Gateway-Key` header from a secret named value, the web app gets the same key as `Gateway__Key` through a Key Vault reference, and the API returns 403 to any request without it, except `/health`, which App Service's health check calls directly. An access restriction on API Management's address is not possible here: the Consumption tier has no dedicated outbound IP. The key is a new random value on every deployment, so requests can get 403 for a moment while the web app restarts with the new one.
2. **The SQL firewall admitted all of Azure.** The `AllowAllWindowsAzureIps` rule (`0.0.0.0`) allows any Azure-hosted address, including other customers' resources. Fix: one firewall rule per address in the web app's `possibleOutboundIpAddresses` (`infra/sql-firewall.bicep`). Those addresses are shared with other apps on the same App Service scale unit, so this is narrower, not private. A private endpoint would close it fully but needs VNet integration, which F1 does not support. Redeploy the Bicep after changing the plan's SKU, since outbound addresses can change.

Check: the CI `bicep` job runs [PSRule for Azure](https://azure.github.io/PSRule.Rules.Azure/) on `infra/main.tests.bicep` (`main.bicep` with placeholder parameters), gated on the rules in `ps-rule.yaml`: `Azure.SQL.AllowAzureAccess`, `Azure.SQL.FirewallIPRange`, and a local rule, `LWA.AppService.GatewayKey` (`.ps-rule/Gateway.Rule.yaml`), that requires the `Gateway__Key` app setting. On the Bicep before the fix, `Azure.SQL.AllowAzureAccess` and `LWA.AppService.GatewayKey` fail. `GatewayKeyTests` covers the API side: a valid token without the key gets 403.

To run the check locally (needs PowerShell and the Bicep CLI on `PATH`):

```sh
pwsh -Command "Install-Module PSRule.Rules.Azure -RequiredVersion 1.47.0 -Scope CurrentUser -Force; Assert-PSRule -InputPath infra/main.tests.bicep -Module PSRule.Rules.Azure"
```

## Clean up

```sh
az group delete --name lwapi-rg
```

Key Vault soft delete keeps the vault name reserved for 7 days.
