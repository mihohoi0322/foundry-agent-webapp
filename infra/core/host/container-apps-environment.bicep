param name string
param location string
param tags object
param logAnalyticsWorkspaceId string

@description('Subnet ID for Container Apps Environment VNet integration (optional)')
param infrastructureSubnetId string = ''

resource containerAppsEnvironment 'Microsoft.App/managedEnvironments@2023-05-01' = {
  name: name
  location: location
  tags: tags
  properties: {
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: reference(logAnalyticsWorkspaceId, '2022-10-01').customerId
        sharedKey: listKeys(logAnalyticsWorkspaceId, '2022-10-01').primarySharedKey
      }
    }
    vnetConfiguration: !empty(infrastructureSubnetId) ? {
      internal: false
      infrastructureSubnetId: infrastructureSubnetId
    } : null
  }
}

output id string = containerAppsEnvironment.id
output name string = containerAppsEnvironment.name
