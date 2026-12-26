// The part of the reference deployment that holds data and stays: network, PostgreSQL, Key Vault, identities, logs and the Container Apps
// environment. Deploy it once, then add the other secrets to the vault and deploy app.bicep. README.md has the steps.
targetScope = 'resourceGroup'

@description('Region of all resources.')
param location string = resourceGroup().location

@description('Short name of this installation. app.bicep needs the same.')
@minLength(3)
@maxLength(12)
param name string

@description('Name of the administrator of PostgreSQL. Only the upgrade job signs in with it.')
param databaseAdminName string = 'portaqor_owner'

@secure()
@minLength(16)
param databaseAdminPassword string

@description('Name of the role that the running service signs in with. It owns nothing.')
param databaseServiceName string = 'portaqor_service'

@secure()
@minLength(16)
param databaseServicePassword string

@allowed(['16', '17', '18'])
param postgresVersion string = '18'

@description('Compute size of PostgreSQL. Its tier must fit: Burstable for B sizes, GeneralPurpose for D sizes. max_connections grows with it.')
param postgresSku string = 'Standard_B2s'

@allowed(['Burstable', 'GeneralPurpose', 'MemoryOptimized'])
param postgresTier string = 'Burstable'

@minValue(32)
param postgresStorageGB int = 32

@description('Days that backups stay. Temporary files that passed through can be in them until then.')
@minValue(7)
@maxValue(35)
param backupRetentionDays int = 7

@description('A standby server in another zone. It needs the GeneralPurpose or MemoryOptimized tier.')
param highAvailability bool = false

@description('Days that logs and traces stay.')
@minValue(30)
@maxValue(730)
param logRetentionDays int = 30

@description('Address space of the virtual network. It must not overlap networks that are peered later.')
param addressPrefix string = '10.40.0.0/16'
param appsSubnetPrefix string = '10.40.0.0/24'
param databaseSubnetPrefix string = '10.40.1.0/28'

var suffix = take(uniqueString(resourceGroup().id, name), 6)
var databaseName = 'portaqor'
// Built-in role "Key Vault Secrets User": read the value of secrets.
var secretsUserRole = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '4633458b-17de-408a-b874-0445c86b69e6')

resource workspace 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: '${name}-logs'
  location: location
  properties: {
    sku: { name: 'PerGB2018' }
    retentionInDays: logRetentionDays
  }
}

resource insights 'Microsoft.Insights/components@2020-02-02' = {
  name: '${name}-insights'
  location: location
  kind: 'web'
  properties: {
    Application_Type: 'web'
    WorkspaceResourceId: workspace.id
  }
}

resource network 'Microsoft.Network/virtualNetworks@2024-05-01' = {
  name: '${name}-network'
  location: location
  properties: {
    addressSpace: { addressPrefixes: [addressPrefix] }
    subnets: [
      {
        name: 'apps'
        properties: {
          addressPrefix: appsSubnetPrefix
          delegations: [{ name: 'apps', properties: { serviceName: 'Microsoft.App/environments' } }]
        }
      }
      {
        name: 'database'
        properties: {
          addressPrefix: databaseSubnetPrefix
          delegations: [{ name: 'database', properties: { serviceName: 'Microsoft.DBforPostgreSQL/flexibleServers' } }]
        }
      }
    ]
  }

  resource appsSubnet 'subnets' existing = { name: 'apps' }
  resource databaseSubnet 'subnets' existing = { name: 'database' }
}

resource databaseZone 'Microsoft.Network/privateDnsZones@2024-06-01' = {
  name: '${name}-${suffix}.private.postgres.database.azure.com'
  location: 'global'

  resource link 'virtualNetworkLinks' = {
    name: 'apps'
    location: 'global'
    properties: {
      registrationEnabled: false
      virtualNetwork: { id: network.id }
    }
  }
}

// Private access only: the server has no public address and no firewall rule.
resource postgres 'Microsoft.DBforPostgreSQL/flexibleServers@2025-08-01' = {
  name: '${name}-db-${suffix}'
  location: location
  sku: { name: postgresSku, tier: postgresTier }
  properties: {
    version: postgresVersion
    administratorLogin: databaseAdminName
    administratorLoginPassword: databaseAdminPassword
    authConfig: { activeDirectoryAuth: 'Disabled', passwordAuth: 'Enabled' }
    storage: { storageSizeGB: postgresStorageGB, autoGrow: 'Enabled' }
    backup: { backupRetentionDays: backupRetentionDays, geoRedundantBackup: 'Disabled' }
    highAvailability: { mode: highAvailability ? 'ZoneRedundant' : 'Disabled' }
    network: {
      delegatedSubnetResourceId: network::databaseSubnet.id
      privateDnsZoneArmResourceId: databaseZone.id
    }
  }
  dependsOn: [databaseZone::link]

  resource database 'databases' = {
    name: databaseName
    properties: { charset: 'UTF8', collation: 'en_US.utf8' }
  }

  // The log of the server would else receive the values of statements, which are personal data. Portaqor warns when this is missing.
  resource logParameters 'configurations' = {
    name: 'log_parameter_max_length'
    properties: { value: '0', source: 'user-override' }
    dependsOn: [database]
  }

  resource logParametersOnError 'configurations' = {
    name: 'log_parameter_max_length_on_error'
    properties: { value: '0', source: 'user-override' }
    dependsOn: [logParameters]
  }
}

resource vault 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: '${name}-kv-${suffix}'
  location: location
  properties: {
    tenantId: subscription().tenantId
    sku: { family: 'A', name: 'standard' }
    enableRbacAuthorization: true
    enableSoftDelete: true
    softDeleteRetentionInDays: 90
    enablePurgeProtection: true
  }
}

// Connection strings with TLS and the check of the server's certificate. Quotes in a password are doubled inside the quoted value.
var server = 'Host=${postgres.properties.fullyQualifiedDomainName};Port=5432;Database=${databaseName};SSL Mode=VerifyFull'

resource ownerConnection 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: vault
  name: 'db-owner-connection'
  properties: { value: '${server};Username=${databaseAdminName};Password="${replace(databaseAdminPassword, '"', '""')}"' }
}

resource ownerPassword 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: vault
  name: 'db-owner-password'
  properties: { value: databaseAdminPassword }
}

resource serviceConnection 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: vault
  name: 'db-service-connection'
  properties: {
    value: '${server};Username=${databaseServiceName};Password="${replace(databaseServicePassword, '"', '""')}";Maximum Pool Size=50'
  }
}

resource servicePassword 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: vault
  name: 'db-service-password'
  properties: { value: databaseServicePassword }
}

// The application users of Dataverse: one for web requests, one for jobs.
resource pagesIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: '${name}-pages'
  location: location
}

resource jobsIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: '${name}-jobs'
  location: location
}

// Only the platform uses this one, to read secrets for the containers and to pull the image. The code in the containers cannot.
resource hostIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: '${name}-host'
  location: location
}

resource hostReadsSecrets 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(vault.id, hostIdentity.id, secretsUserRole)
  scope: vault
  properties: {
    roleDefinitionId: secretsUserRole
    principalId: hostIdentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

resource environment 'Microsoft.App/managedEnvironments@2026-07-01' = {
  name: '${name}-environment'
  location: location
  properties: {
    vnetConfiguration: { infrastructureSubnetId: network::appsSubnet.id, internal: false }
    workloadProfiles: [{ name: 'Consumption', workloadProfileType: 'Consumption' }]
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: workspace.properties.customerId
        sharedKey: workspace.listKeys().primarySharedKey
      }
    }
    // The managed OpenTelemetry agent gives the containers OTEL_EXPORTER_OTLP_ENDPOINT and sends their traces and logs on. It does not
    // send metrics to Application Insights.
    appInsightsConfiguration: { connectionString: insights.properties.ConnectionString }
    openTelemetryConfiguration: {
      tracesConfiguration: { destinations: ['appInsights'] }
      logsConfiguration: { destinations: ['appInsights'] }
    }
  }
}

output vaultName string = vault.name
output databaseServerName string = postgres.name
output databaseServiceName string = databaseServiceName
output databaseAdminName string = databaseAdminName
@description('Client ID of the application user for web requests in Dataverse.')
output pagesClientId string = pagesIdentity.properties.clientId
@description('Client ID of the application user for jobs in Dataverse.')
output jobsClientId string = jobsIdentity.properties.clientId
@description('Give this identity the role AcrPull on the registry when the image comes from a private registry.')
output hostPrincipalId string = hostIdentity.properties.principalId
