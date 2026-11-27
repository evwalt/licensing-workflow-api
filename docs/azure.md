# Deploying to Azure

`infra/main.bicep` creates everything; `.github/workflows/deploy.yml` ships the app. Run the commands below in Azure Cloud Shell (Bash), which already has the Azure CLI and Bicep.

| Resource | Purpose |
| --- | --- |
| App Service (Linux, .NET 10, F1 by default) | Hosts the API. System-assigned managed identity, HTTPS only, TLS 1.2, FTPS off, health check on `/health`. |
| Azure SQL Database (serverless, free offer) | The data. Microsoft Entra ID logins only, so there is no SQL password. Pauses when the monthly free amount runs out. |
| Key Vault (RBAC) | Holds the connection string. The web app reads it through a Key Vault reference using its managed identity. |
| API Management (Consumption) | Public front door: subscription keys and a per-key rate limit. |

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

`/health` answers without a token, so `curl <apimGatewayUrl>/health -H "Ocp-Apim-Subscription-Key: <key>"` is a quick check.

## Clean up

```sh
az group delete --name lwapi-rg
```

Key Vault soft delete keeps the vault name reserved for 7 days.
