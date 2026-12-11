// Placeholder parameters so PSRule for Azure can expand main.bicep in CI. Not for deployment.
module main 'main.bicep' = {
  name: 'main'
  params: {
    prefix: 'lwapi'
    productionIdentityMode: 'shared'
    gatewayKey: 'test-placeholder'
    sqlAdminLogin: 'sql-admins'
    sqlAdminObjectId: '00000000-0000-0000-0000-000000000000'
    authAuthority: 'https://idp.example.com/'
    apimPublisherEmail: 'publisher@example.com'
  }
}
