// The running part of the reference deployment: the container app, the upgrade job and the alerts. Deploy infrastructure.bicep first and
// put the secrets that the settings name into the vault. README.md has the steps.
targetScope = 'resourceGroup'

param location string = resourceGroup().location

@description('The name that infrastructure.bicep got.')
@minLength(3)
@maxLength(12)
param name string

@description('Image of your host, built with deploy/Dockerfile, such as yourregistry.azurecr.io/portaqor-host:1.0.')
param image string

@description('Image of the upgrade job. A new version is first given to the job alone, run there, and then to the app.')
param upgradeImage string = image

@description('Image with psql for the first step of the upgrade job.')
param psqlImage string = 'docker.io/library/postgres:18-alpine'

@description('Registry that needs a sign-in, such as yourregistry.azurecr.io. The host identity needs the role AcrPull there. Empty for a public one.')
param registryServer string = ''

@description('Settings of your installation, as environment variables: Portaqor__Sites__portal__Origin and so on. No secrets.')
param settings object = {}

@description('Settings that are secrets: name of the environment variable to name of the secret in the vault, in small letters and hyphens.')
param settingsFromVault object = {}

@description('Files that are secrets or keys, such as the public keys of the portals: file name under /keys to name of the secret in the vault.')
param keyFiles object = {}

@description('Networks of the ingress, whose X-Forwarded-For is believed. These are the ranges of a workload profile environment and its subnet.')
param proxyNetworks array = ['100.100.0.0/16', '10.40.0.0/24']

param databaseName string = 'portaqor'

@description('The databaseServiceName that infrastructure.bicep got.')
param serviceRole string = 'portaqor_service'

@description('At least one instance is always on: jobs, webhooks and retention run in it.')
@minValue(1)
param minReplicas int = 1

@minValue(1)
param maxReplicas int = 3

@description('Requests at the same time for one instance before another starts. Every open live stream counts as one.')
param concurrentRequests int = 500

param cpu string = '0.5'
param memory string = '1Gi'

@description('Live streams that one instance takes. It holds connections by its memory, and 1 GiB leaves 3,072 to streams beside its calls.')
param streamsPerInstance int = 3000

@description('Where alerts go. Empty: the alerts are made, but tell nobody.')
param alertEmail string = ''

var suffix = take(uniqueString(resourceGroup().id, name), 6)

resource vault 'Microsoft.KeyVault/vaults@2023-07-01' existing = {
  name: '${name}-kv-${suffix}'
}

resource environment 'Microsoft.App/managedEnvironments@2026-07-01' existing = {
  name: '${name}-environment'
}

resource insights 'Microsoft.Insights/components@2020-02-02' existing = {
  name: '${name}-insights'
}

resource postgres 'Microsoft.DBforPostgreSQL/flexibleServers@2025-08-01' existing = {
  name: '${name}-db-${suffix}'
}

resource pagesIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' existing = {
  name: '${name}-pages'
}

resource jobsIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' existing = {
  name: '${name}-jobs'
}

resource hostIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' existing = {
  name: '${name}-host'
}

// What the template itself decides. A setting of the same name in "settings" makes the deployment fail.
var fixedSettings = concat([
  { name: 'Sample__SignIn__Method', value: 'ManagedIdentity' }
  { name: 'Sample__SignIn__Pages__ClientId', value: pagesIdentity.properties.clientId }
  { name: 'Sample__SignIn__Jobs__ClientId', value: jobsIdentity.properties.clientId }
  { name: 'OTEL_SERVICE_NAME', value: name }
  { name: 'Portaqor__Live__StreamsPerInstance', value: string(streamsPerInstance) }
], map(range(0, length(proxyNetworks)), i => { name: 'Portaqor__Proxy__KnownNetworks__${i}', value: proxyNetworks[i] }))

var ownSettings = map(items(settings), item => { name: item.key, value: string(item.value) })
var vaultEnvironment = map(items(settingsFromVault), item => { name: item.key, secretRef: item.value })
var sharedEnvironment = concat(fixedSettings, ownSettings, vaultEnvironment)

// Every secret of the vault once, read by the platform with the host identity.
var sharedSecretNames = union(map(items(settingsFromVault), item => item.value), map(items(keyFiles), item => item.value))
var keyVolumeFiles = map(items(keyFiles), item => { secretRef: item.value, path: item.key })
var volumes = empty(keyFiles) ? [] : [{ name: 'keys', storageType: 'Secret', secrets: keyVolumeFiles }]
var mounts = empty(keyFiles) ? [] : [{ volumeName: 'keys', mountPath: '/keys' }]
var registries = empty(registryServer) ? [] : [{ server: registryServer, identity: hostIdentity.id }]
var resources = { cpu: json(cpu), memory: memory }

resource app 'Microsoft.App/containerApps@2025-07-01' = {
  name: '${name}-host'
  location: location
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${hostIdentity.id}': {}
      '${pagesIdentity.id}': {}
      '${jobsIdentity.id}': {}
    }
  }
  properties: {
    environmentId: environment.id
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      // The containers can sign in as the application users of Dataverse, and as nothing else.
      identitySettings: [
        { identity: hostIdentity.id, lifecycle: 'None' }
        { identity: pagesIdentity.id, lifecycle: 'Main' }
        { identity: jobsIdentity.id, lifecycle: 'Main' }
      ]
      registries: registries
      secrets: [for secret in union(sharedSecretNames, ['db-service-connection']): {
        name: secret
        keyVaultUrl: '${vault.properties.vaultUri}secrets/${secret}'
        identity: hostIdentity.id
      }]
      // HTTPS only. The ingress ends every request after 240 seconds; live streams end by themselves before that
      // (Portaqor:Live:StreamDuration, 200 seconds), and the browser opens the next one.
      ingress: {
        external: true
        targetPort: 8080
        transport: 'auto'
        allowInsecure: false
        traffic: [{ latestRevision: true, weight: 100 }]
      }
    }
    template: {
      terminationGracePeriodSeconds: 60
      containers: [
        {
          name: 'host'
          image: image
          resources: resources
          env: concat([{ name: 'ConnectionStrings__Portaqor', secretRef: 'db-service-connection' }], sharedEnvironment)
          volumeMounts: mounts
          probes: [
            { type: 'Startup', httpGet: { path: '/health/live', port: 8080 }, periodSeconds: 3, failureThreshold: 30 }
            // A busy instance answers slowly and is left alone; a dead one is restarted after about a minute.
            { type: 'Liveness', httpGet: { path: '/health/live', port: 8080 }, periodSeconds: 10, timeoutSeconds: 10, failureThreshold: 6 }
            { type: 'Readiness', httpGet: { path: '/health/ready', port: 8080 }, periodSeconds: 10, timeoutSeconds: 10, failureThreshold: 6 }
          ]
        }
      ]
      volumes: volumes
      scale: {
        minReplicas: minReplicas
        maxReplicas: maxReplicas
        rules: [{ name: 'requests', http: { metadata: { concurrentRequests: string(concurrentRequests) } } }]
      }
    }
  }
}

// The only thing that changes the schema, with the role that owns it. Start it by hand after each deployment of a new version.
resource upgrade 'Microsoft.App/jobs@2025-07-01' = {
  name: '${name}-upgrade'
  location: location
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${hostIdentity.id}': {}
    }
  }
  properties: {
    environmentId: environment.id
    workloadProfileName: 'Consumption'
    configuration: {
      triggerType: 'Manual'
      manualTriggerConfig: { parallelism: 1, replicaCompletionCount: 1 }
      replicaRetryLimit: 0
      // Building an index on a large table can take long.
      replicaTimeout: 14400
      identitySettings: [{ identity: hostIdentity.id, lifecycle: 'None' }]
      registries: registries
      secrets: [for secret in union(sharedSecretNames, ['db-owner-connection', 'db-owner-password', 'db-service-password']): {
        name: secret
        keyVaultUrl: '${vault.properties.vaultUri}secrets/${secret}'
        identity: hostIdentity.id
      }]
    }
    template: {
      initContainers: [
        {
          name: 'service-role'
          image: psqlImage
          resources: resources
          command: ['sh', '-c', loadTextContent('service-role.sh')]
          env: [
            { name: 'PGHOST', value: postgres.properties.fullyQualifiedDomainName }
            { name: 'PGDATABASE', value: databaseName }
            { name: 'PGUSER', value: postgres.properties.administratorLogin }
            { name: 'PGPASSWORD', secretRef: 'db-owner-password' }
            { name: 'PGSSLMODE', value: 'verify-full' }
            { name: 'PGSSLROOTCERT', value: 'system' }
            { name: 'SERVICE_ROLE', value: serviceRole }
            { name: 'SERVICE_PASSWORD', secretRef: 'db-service-password' }
          ]
        }
      ]
      containers: [
        {
          name: 'upgrade'
          image: upgradeImage
          resources: resources
          args: ['upgrade', '--service-role', serviceRole]
          env: concat([{ name: 'ConnectionStrings__Portaqor', secretRef: 'db-owner-connection' }], sharedEnvironment)
          volumeMounts: mounts
        }
      ]
      volumes: volumes
    }
  }
}

module alerts 'alerts.bicep' = {
  name: '${name}-alerts'
  params: {
    location: location
    name: name
    email: alertEmail
    appId: app.id
    databaseId: postgres.id
    insightsId: insights.id
  }
}

@description('Address of the service. Put it, or your own domain, into the portals and into Portaqor__Admin__PublicUrl.')
output url string = 'https://${app.properties.configuration.ingress.fqdn}'
output upgradeJobName string = upgrade.name
