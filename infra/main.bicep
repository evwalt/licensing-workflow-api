// Azure deployment for the Licensing Workflow API:
// App Service (Linux, .NET 10) -> Azure SQL Database (serverless, free offer), with the connection
// string in Key Vault and API Management (Consumption) in front. No passwords anywhere: the web app
// reaches Key Vault and SQL with its managed identity, and SQL accepts Microsoft Entra ID logins only.
// The SQL firewall admits only the web app's outbound addresses, and the API rejects requests that
// did not come through API Management (shared gateway key header), so the rate limit cannot be skipped.

@description('Short lowercase prefix for resource names, for example "lwapi".')
@minLength(3)
@maxLength(12)
param prefix string

param location string = resourceGroup().location

@description('App Service plan SKU. F1 is free; B1 adds Always On.')
@allowed(['F1', 'B1'])
param appServiceSku string = 'F1'

@description('Microsoft Entra ID user or group that administers the SQL server (display name).')
param sqlAdminLogin string

@description('Object ID of that Entra ID user or group.')
param sqlAdminObjectId string

@description('OIDC authority the API trusts for access tokens, for example https://login.microsoftonline.com/<tenant>/v2.0.')
param authAuthority string

@description('Audience (application ID URI or client ID) the API expects in access tokens.')
param authAudience string = 'licensing-workflow-api'

@description('Contact email API Management requires for the publisher. Not stored in the repo.')
param apimPublisherEmail string

param apimPublisherName string = 'Licensing Workflow API'

@description('Requests allowed per subscription key per minute through API Management.')
param apimCallsPerMinute int = 60

@secure()
@description('Shared key API Management sends to the web app in X-Gateway-Key. Defaults to a new random value on each deployment.')
param gatewayKey string = newGuid()

var suffix = uniqueString(resourceGroup().id)
var webAppName = '${prefix}-api-${suffix}'
var sqlServerName = '${prefix}-sql-${suffix}'
var sqlDatabaseName = 'licensing'
var keyVaultName = take('${prefix}kv${suffix}', 24)
var apimName = '${prefix}-apim-${suffix}'

// Built-in role: Key Vault Secrets User (read secret values).
var keyVaultSecretsUserRoleId = '4633458b-17de-408a-b874-0445c86b69e6'

resource sqlServer 'Microsoft.Sql/servers@2023-08-01-preview' = {
  name: sqlServerName
  location: location
  properties: {
    minimalTlsVersion: '1.2'
    publicNetworkAccess: 'Enabled'
    administrators: {
      administratorType: 'ActiveDirectory'
      azureADOnlyAuthentication: true // no SQL logins or passwords
      login: sqlAdminLogin
      sid: sqlAdminObjectId
      tenantId: subscription().tenantId
      principalType: 'User'
    }
  }
}

// Only the web app's outbound addresses reach the server. Not AllowAllWindowsAzureIps (0.0.0.0), which
// admits every Azure-hosted address, including other customers' resources. A private endpoint would be
// tighter but needs VNet integration, which the F1 plan does not support.
module sqlFirewall 'sql-firewall.bicep' = {
  name: 'sql-firewall'
  params: {
    sqlServerName: sqlServer.name
    ipAddresses: split(webApp.properties.possibleOutboundIpAddresses, ',')
  }
}

resource sqlDatabase 'Microsoft.Sql/servers/databases@2023-08-01-preview' = {
  parent: sqlServer
  name: sqlDatabaseName
  location: location
  sku: {
    name: 'GP_S_Gen5_2'
    tier: 'GeneralPurpose'
  }
  properties: {
    useFreeLimit: true // Azure SQL Database free offer
    freeLimitExhaustionBehavior: 'AutoPause' // pause instead of billing when the monthly free amount runs out
    autoPauseDelay: 60
    minCapacity: json('0.5')
  }
}

resource plan 'Microsoft.Web/serverfarms@2023-12-01' = {
  name: '${prefix}-plan-${suffix}'
  location: location
  kind: 'linux'
  sku: {
    name: appServiceSku
  }
  properties: {
    reserved: true // Linux
  }
}

resource keyVault 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: keyVaultName
  location: location
  properties: {
    tenantId: subscription().tenantId
    sku: {
      family: 'A'
      name: 'standard'
    }
    enableRbacAuthorization: true
    enableSoftDelete: true
    softDeleteRetentionInDays: 7
  }
}

// The connection string carries no password: the app signs in to SQL with its managed identity.
resource connectionStringSecret 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: keyVault
  name: 'sql-connection-string'
  properties: {
    value: 'Server=tcp:${sqlServer.properties.fullyQualifiedDomainName},1433;Database=${sqlDatabaseName};Authentication=Active Directory Managed Identity;Encrypt=True;'
  }
}

resource gatewayKeySecret 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: keyVault
  name: 'gateway-key'
  properties: {
    value: gatewayKey
  }
}

resource webApp 'Microsoft.Web/sites@2023-12-01' = {
  name: webAppName
  location: location
  kind: 'app,linux'
  identity: {
    type: 'SystemAssigned'
  }
  properties: {
    serverFarmId: plan.id
    httpsOnly: true
    siteConfig: {
      linuxFxVersion: 'DOTNETCORE|10.0'
      minTlsVersion: '1.2'
      ftpsState: 'Disabled'
      healthCheckPath: '/health'
      alwaysOn: appServiceSku != 'F1' // F1 does not support Always On
      appSettings: [
        { name: 'Database__Provider', value: 'SqlServer' }
        // Key Vault reference: App Service resolves it with the managed identity at startup.
        { name: 'ConnectionStrings__Default', value: '@Microsoft.KeyVault(SecretUri=${connectionStringSecret.properties.secretUri})' }
        { name: 'Auth__Authority', value: authAuthority }
        { name: 'Auth__Audience', value: authAudience }
        // Requests without this key in X-Gateway-Key get 403, so callers must go through API Management.
        { name: 'Gateway__Key', value: '@Microsoft.KeyVault(SecretUri=${gatewayKeySecret.properties.secretUri})' }
      ]
    }
  }
}

resource webAppReadsSecrets 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: keyVault
  name: guid(keyVault.id, webApp.id, keyVaultSecretsUserRoleId)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', keyVaultSecretsUserRoleId)
    principalId: webApp.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

resource apim 'Microsoft.ApiManagement/service@2023-05-01-preview' = {
  name: apimName
  location: location
  sku: {
    name: 'Consumption'
    capacity: 0
  }
  properties: {
    publisherEmail: apimPublisherEmail
    publisherName: apimPublisherName
  }
}

resource gatewayKeyNamedValue 'Microsoft.ApiManagement/service/namedValues@2023-05-01-preview' = {
  parent: apim
  name: 'gateway-key'
  properties: {
    displayName: 'gateway-key'
    secret: true
    value: gatewayKey
  }
}

resource api 'Microsoft.ApiManagement/service/apis@2023-05-01-preview' = {
  parent: apim
  name: 'licensing-workflow'
  properties: {
    displayName: 'Licensing Workflow API'
    path: 'licensing'
    protocols: ['https']
    serviceUrl: 'https://${webApp.properties.defaultHostName}'
    subscriptionRequired: true
  }
}

resource getAll 'Microsoft.ApiManagement/service/apis/operations@2023-05-01-preview' = {
  parent: api
  name: 'get-all'
  properties: {
    displayName: 'GET'
    method: 'GET'
    urlTemplate: '/*'
  }
}

resource postAll 'Microsoft.ApiManagement/service/apis/operations@2023-05-01-preview' = {
  parent: api
  name: 'post-all'
  properties: {
    displayName: 'POST'
    method: 'POST'
    urlTemplate: '/*'
  }
}

// Rate limit per subscription key, then the gateway key the web app requires (overriding any value the
// caller sent). The caller's bearer token passes through to the API unchanged.
resource apiPolicy 'Microsoft.ApiManagement/service/apis/policies@2023-05-01-preview' = {
  parent: api
  name: 'policy'
  properties: {
    format: 'rawxml'
    value: '<policies><inbound><base /><rate-limit calls="${apimCallsPerMinute}" renewal-period="60" /><set-header name="X-Gateway-Key" exists-action="override"><value>{{gateway-key}}</value></set-header></inbound><backend><base /></backend><outbound><base /></outbound><on-error><base /></on-error></policies>'
  }
  dependsOn: [gatewayKeyNamedValue]
}

output webAppName string = webApp.name
output webAppUrl string = 'https://${webApp.properties.defaultHostName}'
output webAppPrincipalName string = webApp.name // the database user name for CREATE USER ... FROM EXTERNAL PROVIDER
output sqlServerFqdn string = sqlServer.properties.fullyQualifiedDomainName
output sqlDatabaseName string = sqlDatabaseName
output apimGatewayUrl string = '${apim.properties.gatewayUrl}/licensing'
