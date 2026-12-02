// One SQL firewall rule per App Service outbound address. A module, because Bicep cannot loop over
// a value (the web app's outbound addresses) that is only known once the deployment runs.

param sqlServerName string

@description('The web app\'s possibleOutboundIpAddresses, split into a list.')
param ipAddresses array

resource sqlServer 'Microsoft.Sql/servers@2023-08-01-preview' existing = {
  name: sqlServerName
}

resource rules 'Microsoft.Sql/servers/firewallRules@2023-08-01-preview' = [for (ip, i) in ipAddresses: {
  parent: sqlServer
  name: 'app-outbound-${i}'
  properties: {
    startIpAddress: ip
    endIpAddress: ip
  }
}]
