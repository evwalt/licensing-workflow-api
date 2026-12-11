// Azure deployment for the Licensing Workflow API:
// App Service (Linux, .NET 10) -> zone-redundant Azure SQL Database, with the connection
// string in Key Vault and API Management (Consumption) in front. No passwords anywhere: the web app
// reaches Key Vault and SQL with its managed identity, and SQL accepts Microsoft Entra ID logins only.
// The SQL firewall admits only the web app's outbound addresses, and the API rejects requests that
// did not come through API Management (shared gateway key header), so the rate limit cannot be skipped.

@description('Short lowercase prefix for resource names, for example "lwapi".')
@minLength(3)
@maxLength(12)
param prefix string

param location string = resourceGroup().location

@description('Standard supports slots and two workers. Premium v3 adds zone redundancy on supported scale units.')
@allowed(['S1', 'P1v3'])
param appServiceSku string = 'P1v3'

@minValue(2)
param appServiceInstances int = 2

@description('Number of days to retain point-in-time restore backups.')
@minValue(7)
@maxValue(35)
param sqlBackupRetentionDays int = 14

@description('Use legacy for the first upgrade of an existing app, cutover to switch SQL identities while retaining rollback access, or shared for a fresh install or completed cutover.')
@allowed(['legacy', 'cutover', 'shared'])
param productionIdentityMode string = 'legacy'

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
@description('Shared gateway key. Reuse the same secret on infrastructure redeployments.')
param gatewayKey string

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

// Only production and staging App Service outbound addresses are allowed through the SQL firewall.
module sqlFirewall 'sql-firewall.bicep' = {
  name: 'sql-firewall'
  params: {
    sqlServerName: sqlServer.name
    ipAddresses: union(
      split(webApp.properties.possibleOutboundIpAddresses, ','),
      split(staging.properties.possibleOutboundIpAddresses, ',')
    )
  }
}

resource sqlDatabase 'Microsoft.Sql/servers/databases@2023-08-01-preview' = {
  parent: sqlServer
  name: sqlDatabaseName
  location: location
  sku: {
    name: 'GP_Gen5_2'
    tier: 'GeneralPurpose'
  }
  properties: {
    useFreeLimit: false
    zoneRedundant: true
    requestedBackupStorageRedundancy: 'Geo'
  }
}

resource shortTermRetention 'Microsoft.Sql/servers/databases/backupShortTermRetentionPolicies@2023-08-01-preview' = {
  parent: sqlDatabase
  name: 'default'
  properties: {
    retentionDays: sqlBackupRetentionDays
  }
}

resource plan 'Microsoft.Web/serverfarms@2023-12-01' = {
  name: '${prefix}-plan-${suffix}'
  location: location
  kind: 'linux'
  sku: {
    name: appServiceSku
    capacity: appServiceInstances
  }
  properties: {
    reserved: true // Linux
    zoneRedundant: appServiceSku == 'P1v3'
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

resource appIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: '${webAppName}-identity'
  location: location
}

// The connection string carries no password: the app signs in to SQL with its managed identity.
resource connectionStringSecret 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: keyVault
  name: 'sql-connection-string-user-assigned'
  properties: {
    value: 'Server=tcp:${sqlServer.properties.fullyQualifiedDomainName},1433;Database=${sqlDatabaseName};Authentication=Active Directory Managed Identity;User Id=${appIdentity.properties.clientId};Encrypt=True;'
  }
}

resource gatewayKeySecret 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: keyVault
  name: 'gateway-key'
  properties: {
    value: gatewayKey
  }
}

var useLegacyConnection = productionIdentityMode == 'legacy'
var healthPath = useLegacyConnection ? '/health' : '/health/ready'
var sharedConnectionSetting = {
  name: 'ConnectionStrings__Default'
  value: '@Microsoft.KeyVault(SecretUri=${connectionStringSecret.properties.secretUriWithVersion})'
}
var legacyConnectionSetting = {
  name: 'ConnectionStrings__Default'
  value: '@Microsoft.KeyVault(SecretUri=${keyVault.properties.vaultUri}secrets/sql-connection-string)'
}

var siteConfig = {
  linuxFxVersion: 'DOTNETCORE|10.0'
  minTlsVersion: '1.2'
  ftpsState: 'Disabled'
  healthCheckPath: healthPath
  alwaysOn: true
  appSettings: [
    { name: 'Database__Provider', value: 'SqlServer' }
    { name: 'Database__InitializeOnStartup', value: 'false' }
    { name: 'Auth__Authority', value: authAuthority }
    { name: 'Auth__Audience', value: authAudience }
    { name: 'Gateway__Key', value: '@Microsoft.KeyVault(SecretUri=${gatewayKeySecret.properties.secretUriWithVersion})' }
    { name: 'WEBSITE_WARMUP_PATH', value: healthPath }
    { name: 'WEBSITE_WARMUP_STATUSES', value: '200' }
    { name: 'WEBSITE_SWAP_WARMUP_PING_PATH', value: healthPath }
    { name: 'WEBSITE_SWAP_WARMUP_PING_STATUSES', value: '200' }
    { name: 'WEBSITE_HEALTHCHECK_MAXPINGFAILURES', value: '2' }
    { name: 'WEBSITES_CONTAINER_STOP_TIME_LIMIT', value: '40' }
  ]
}

var sharedIdentity = {
  type: 'UserAssigned'
  userAssignedIdentities: {
    '${appIdentity.id}': {}
  }
}

var productionIdentity = useLegacyConnection ? {
  type: 'SystemAssigned'
} : union(sharedIdentity, {
  type: productionIdentityMode == 'cutover' ? 'SystemAssigned, UserAssigned' : 'UserAssigned'
})

resource appReadsSecrets 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: keyVault
  name: guid(keyVault.id, appIdentity.id, keyVaultSecretsUserRoleId)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', keyVaultSecretsUserRoleId)
    principalId: appIdentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

resource webApp 'Microsoft.Web/sites@2023-12-01' = {
  name: webAppName
  location: location
  kind: 'app,linux'
  identity: productionIdentity
  properties: {
    serverFarmId: plan.id
    keyVaultReferenceIdentity: useLegacyConnection ? 'SystemAssigned' : appIdentity.id
    httpsOnly: true
    siteConfig: union(siteConfig, {
      appSettings: concat(siteConfig.appSettings, [useLegacyConnection ? legacyConnectionSetting : sharedConnectionSetting])
    })
  }
  dependsOn: [appReadsSecrets]
}

resource staging 'Microsoft.Web/sites/slots@2023-12-01' = {
  parent: webApp
  name: 'staging'
  location: location
  kind: 'app,linux'
  identity: sharedIdentity
  properties: {
    serverFarmId: plan.id
    keyVaultReferenceIdentity: appIdentity.id
    httpsOnly: true
    siteConfig: union(siteConfig, {
      appSettings: concat(siteConfig.appSettings, [sharedConnectionSetting])
    })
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
output webAppPrincipalName string = appIdentity.name
output stagingUrl string = 'https://${staging.properties.defaultHostName}'
output sqlServerFqdn string = sqlServer.properties.fullyQualifiedDomainName
output sqlDatabaseName string = sqlDatabaseName
output apimGatewayUrl string = '${apim.properties.gatewayUrl}/licensing'
