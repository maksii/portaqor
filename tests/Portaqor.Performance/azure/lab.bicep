// The performance lab on Azure for one measurement: made just before it and deleted right after it, see README.md.
// Everything has the prefix, so that nothing of a deployment of the product is touched.
targetScope = 'resourceGroup'

param location string = resourceGroup().location
param prefix string = 'portaqor-perf-'
@description('An environment of Container Apps in a virtual network, with the Consumption profile.')
param environmentName string
@description('The registry of the image of the lab, see build.sh.')
param registryName string
param image string
@description('An identity that may pull from the registry.')
param pullIdentityName string
@description('A subnet that is delegated to PostgreSQL flexible servers, and its private DNS zone.')
param databaseSubnetId string
param databaseZoneId string
@secure()
param databasePassword string
@description('Apps for load generators of live streams, for the setting clients=3 of the stream scenarios.')
param clients int = 0
@description('One line a second about every container and process of a run, to find what limits it (PERF_SAMPLE).')
param sample bool = false
@description('The fixed container of the lab has 2 cores: 2 vCores, general purpose, not burstable.')
param databaseSku string = 'Standard_D2ds_v5'
@description('The size sets the IOPS of the disk: 128 GB is P10, 500 IOPS.')
param databaseGb int = 128
@description('The runs, as the command run of the lab takes them, separated by ";".')
param runs string
param commit string

resource environment 'Microsoft.App/managedEnvironments@2025-01-01' existing = { name: environmentName }
resource pull 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' existing = { name: pullIdentityName }

resource database 'Microsoft.DBforPostgreSQL/flexibleServers@2025-08-01' = {
  name: '${prefix}db-${take(uniqueString(resourceGroup().id), 6)}'
  location: location
  sku: { name: databaseSku, tier: 'GeneralPurpose' }
  properties: {
    version: '18'
    administratorLogin: 'perfadmin'
    administratorLoginPassword: databasePassword
    storage: { storageSizeGB: databaseGb, autoGrow: 'Disabled' }
    backup: { backupRetentionDays: 7, geoRedundantBackup: 'Disabled' }
    highAvailability: { mode: 'Disabled' }
    network: { delegatedSubnetResourceId: databaseSubnetId, privateDnsZoneArmResourceId: databaseZoneId }
  }
}

// Static settings: the server restarts after them, see README.md.
var parameters = {
  max_connections: '200'
  track_commit_timestamp: 'on'
  shared_preload_libraries: 'pg_stat_statements'
  'azure.extensions': 'PG_STAT_STATEMENTS'
}

@batchSize(1)
resource configurations 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2025-08-01' = [
  for setting in items(parameters): {
    parent: database
    name: setting.key
    properties: { value: setting.value, source: 'user-override' }
  }
]

resource runner 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: '${prefix}runner'
  location: location
}

var registries = [{ server: '${registryName}.azurecr.io', identity: pull.id }]

// The fake Dataverse and three instances. They start as the idle role "slow"; the runner gives each its role, settings and certificates.
// The second port of an instance is the control port of a load generator beside it (clients=beside).
var instances = [
  { name: 'dv', ports: [8443, 9000], target: [8443, 9000] }
  { name: 'host-1', ports: [8181, 9101], target: [8080, 9000] }
  { name: 'host-2', ports: [8182, 9102], target: [8080, 9000] }
  { name: 'host-3', ports: [8183, 9103], target: [8080, 9000] }
]
var apps = concat(instances, map(range(1, clients), i => { name: 'client-${i}', ports: [9200 + i], target: [9000] }))

resource containerApps 'Microsoft.App/containerApps@2025-01-01' = [
  for app in apps: {
    name: '${prefix}${app.name}'
    location: location
    identity: { type: 'UserAssigned', userAssignedIdentities: { '${pull.id}': {} } }
    properties: {
      environmentId: environment.id
      workloadProfileName: 'Consumption'
      configuration: {
        activeRevisionsMode: 'Single'
        registries: registries
        ingress: {
          external: false
          transport: 'tcp'
          targetPort: app.target[0]
          exposedPort: app.ports[0]
          additionalPortMappings: length(app.ports) > 1 ? [{ external: false, targetPort: app.target[1], exposedPort: app.ports[1] }] : []
        }
      }
      template: {
        containers: [{ name: 'lab', image: image, args: ['slow'], resources: { cpu: 2, memory: '4Gi' } }]
        scale: { minReplicas: 1, maxReplicas: 1 }
      }
    }
  }
]

// Contributor on the lab apps, including any load generators.
resource mayChange 'Microsoft.Authorization/roleAssignments@2022-04-01' = [
  for (app, i) in apps: {
    name: guid(containerApps[i].id, runner.id)
    scope: containerApps[i]
    properties: {
      roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'b24988ac-6180-42a0-ab88-20f7382dd24c')
      principalId: runner.properties.principalId
      principalType: 'ServicePrincipal'
    }
  }
]

resource job 'Microsoft.App/jobs@2025-01-01' = {
  name: '${prefix}runner'
  location: location
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${pull.id}': {}, '${runner.id}': {} } }
  properties: {
    environmentId: environment.id
    workloadProfileName: 'Consumption'
    configuration: {
      triggerType: 'Manual'
      replicaTimeout: 21600
      replicaRetryLimit: 0
      registries: registries
      secrets: [{ name: 'database-password', value: databasePassword }]
    }
    template: {
      containers: [
        {
          name: 'lab'
          image: image
          args: ['azure']
          resources: { cpu: 4, memory: '8Gi' }
          env: [
            { name: 'PERF_RUNS', value: runs }
            { name: 'PERF_SAMPLE', value: sample ? '1' : '0' }
            { name: 'PERF_COMMIT', value: commit }
            { name: 'PERF_IMAGE', value: image }
            { name: 'PERF_AZURE_APPS', value: '${resourceGroup().id}/providers/Microsoft.App/containerApps/${prefix}' }
            { name: 'PERF_DATABASE_HOST', value: database.properties.fullyQualifiedDomainName }
            { name: 'PERF_DATABASE_PASSWORD', secretRef: 'database-password' }
            { name: 'AZURE_CLIENT_ID', value: runner.properties.clientId }
          ]
        }
      ]
    }
  }
  dependsOn: [configurations, mayChange]
}

output databaseServer string = database.name
output runnerJob string = job.name
