param name string
param location string
param tags object

@description('AI Foundry VNet resource ID for forward peering (optional). Reverse peering is done via postprovision.ps1.')
param aiFoundryVnetId string = ''

// VNet with two subnets:
//   /23 address space
//   container-apps-subnet: /23 - used by Container Apps Environment infrastructure
resource vnet 'Microsoft.Network/virtualNetworks@2023-05-01' = {
  name: name
  location: location
  tags: tags
  properties: {
    addressSpace: {
      addressPrefixes: ['10.0.0.0/23']
    }
    subnets: [
      {
        name: 'container-apps-subnet'
        properties: {
          addressPrefix: '10.0.0.0/23'
          delegations: [
            {
              name: 'Microsoft.App.environments'
              properties: {
                serviceName: 'Microsoft.App/environments'
              }
            }
          ]
        }
      }
    ]
  }
}

// Forward VNet peering: this app VNet → AI Foundry VNet
// Reverse peering (AI Foundry VNet → this VNet) is done via postprovision.ps1
resource vnetPeeringToFoundry 'Microsoft.Network/virtualNetworks/virtualNetworkPeerings@2023-05-01' = if (!empty(aiFoundryVnetId)) {
  name: 'peering-to-ai-foundry'
  parent: vnet
  properties: {
    remoteVirtualNetwork: {
      id: aiFoundryVnetId
    }
    allowVirtualNetworkAccess: true
    allowForwardedTraffic: true
    allowGatewayTransit: false
    useRemoteGateways: false
  }
}

output vnetId string = vnet.id
output containerAppsSubnetId string = vnet.properties.subnets[0].id
