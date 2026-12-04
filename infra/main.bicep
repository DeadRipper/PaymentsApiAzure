// PaymentsApi on Azure: Container Apps + Azure SQL + Service Bus + Key Vault + Application Insights.
// One resource group, no passwords: the app reaches SQL, Service Bus and Key Vault with a managed identity.

targetScope = 'resourceGroup'

@description('Azure region.')
param location string = resourceGroup().location

@description('Short prefix used in resource names.')
@minLength(3)
@maxLength(12)
param prefix string = 'payapi'

@description('Full image reference to run, for example ghcr.io/deadripper/paymentsapiazure:<sha>.')
param image string

@description('Entra ID authority, for example https://login.microsoftonline.com/<tenant-id>/v2.0')
param authAuthority string

@description('Client id of the PaymentsApi app registration (the expected token audience).')
param authAudience string

@description('Shared secret that verifies bank webhook signatures. Stored in Key Vault.')
@secure()
param webhookSecret string

@description('Sign-in name (UPN) of the person who becomes the Entra admin of the SQL server.')
param sqlAdminLogin string

@description('Object id of that person.')
param sqlAdminObjectId string

@description('0 lets the app scale to zero (cheapest, but the outbox only runs while a replica is awake). 1 keeps it always running.')
@minValue(0)
@maxValue(2)
param minReplicas int = 0

var suffix = take(uniqueString(resourceGroup().id), 6)
var kvName = 'kv-${prefix}-${suffix}'
var sbName = 'sb-${prefix}-${suffix}'
var sqlName = 'sql-${prefix}-${suffix}'
var queueName = 'payment-events'
var dbName = 'Payments'

// Built-in role definition ids.
var keyVaultSecretsUser = '4633458b-17de-408a-b874-0445c86b69e6'
var serviceBusDataSender = '69a216fc-b8fb-44d8-bc22-1f3c2cd27a39'
var serviceBusDataReceiver = '4f6d3b9b-027b-4f4c-9142-0e5a2a2247e0'

// ---------- Identity used by the app ----------

resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'id-${prefix}'
  location: location
}

// ---------- Monitoring ----------

resource logs 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: 'log-${prefix}'
  location: location
  properties: {
    sku: { name: 'PerGB2018' }
    retentionInDays: 30
    workspaceCapping: { dailyQuotaGb: json('0.2') } // a hard cap keeps the bill predictable
  }
}

resource appInsights 'Microsoft.Insights/components@2020-02-02' = {
  name: 'appi-${prefix}'
  location: location
  kind: 'web'
  properties: {
    Application_Type: 'web'
    WorkspaceResourceId: logs.id
  }
}

// ---------- Key Vault ----------

resource vault 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: kvName
  location: location
  properties: {
    tenantId: tenant().tenantId
    sku: { family: 'A', name: 'standard' }
    enableRbacAuthorization: true
    enableSoftDelete: true
    softDeleteRetentionInDays: 7
  }
}

resource webhookSecretEntry 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: vault
  name: 'webhook-secret'
  properties: { value: webhookSecret }
}

resource vaultRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: vault
  name: guid(vault.id, identity.id, keyVaultSecretsUser)
  properties: {
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', keyVaultSecretsUser)
  }
}

// ---------- Service Bus (Basic: queues only) ----------

resource bus 'Microsoft.ServiceBus/namespaces@2021-11-01' = {
  name: sbName
  location: location
  sku: { name: 'Basic', tier: 'Basic' }
  properties: {
    disableLocalAuth: true // no connection strings or keys, Entra ID only
  }
}

resource queue 'Microsoft.ServiceBus/namespaces/queues@2021-11-01' = {
  parent: bus
  name: queueName
  properties: {
    maxDeliveryCount: 10
    lockDuration: 'PT1M'
    deadLetteringOnMessageExpiration: true
    defaultMessageTimeToLive: 'P1D'
  }
}

resource busSenderRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: queue
  name: guid(queue.id, identity.id, serviceBusDataSender)
  properties: {
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', serviceBusDataSender)
  }
}

resource busReceiverRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: queue
  name: guid(queue.id, identity.id, serviceBusDataReceiver)
  properties: {
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', serviceBusDataReceiver)
  }
}

// ---------- Azure SQL (free offer, Entra-only authentication) ----------

resource sql 'Microsoft.Sql/servers@2023-08-01-preview' = {
  name: sqlName
  location: location
  properties: {
    minimalTlsVersion: '1.2'
    publicNetworkAccess: 'Enabled'
    administrators: {
      administratorType: 'ActiveDirectory'
      login: sqlAdminLogin
      sid: sqlAdminObjectId
      tenantId: tenant().tenantId
      principalType: 'User'
      azureADOnlyAuthentication: true // there is no SQL password to leak
    }
  }
}

// "Allow Azure services": simple, but any Azure customer's IP can reach the login endpoint.
// Access still needs a valid Entra identity. A private endpoint would remove this (see README, "production").
resource sqlAllowAzure 'Microsoft.Sql/servers/firewallRules@2023-08-01-preview' = {
  parent: sql
  name: 'AllowAzureServices'
  properties: { startIpAddress: '0.0.0.0', endIpAddress: '0.0.0.0' }
}

resource database 'Microsoft.Sql/servers/databases@2023-08-01-preview' = {
  parent: sql
  name: dbName
  location: location
  sku: { name: 'GP_S_Gen5', tier: 'GeneralPurpose', family: 'Gen5', capacity: 1 }
  properties: {
    useFreeLimit: true
    freeLimitExhaustionBehavior: 'AutoPause' // never bills: pauses until next month when the free allowance is used
    autoPauseDelay: 60
    minCapacity: json('0.5')
    maxSizeBytes: 34359738368
  }
}

// ---------- Container Apps ----------

resource environment 'Microsoft.App/managedEnvironments@2024-03-01' = {
  name: 'cae-${prefix}'
  location: location
  properties: {
    workloadProfiles: [
      { name: 'Consumption', workloadProfileType: 'Consumption' }
    ]
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: logs.properties.customerId
        sharedKey: logs.listKeys().primarySharedKey
      }
    }
  }
}

resource app 'Microsoft.App/containerApps@2024-03-01' = {
  name: 'ca-${prefix}'
  location: location
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${identity.id}': {} }
  }
  properties: {
    managedEnvironmentId: environment.id
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: {
        external: true
        targetPort: 8080
        transport: 'auto'
        allowInsecure: false
      }
      secrets: [
        {
          name: 'webhook-secret'
          keyVaultUrl: webhookSecretEntry.properties.secretUri
          identity: identity.id
        }
      ]
    }
    template: {
      containers: [
        {
          name: 'api'
          image: image
          resources: { cpu: json('0.25'), memory: '0.5Gi' }
          env: [
            { name: 'AZURE_CLIENT_ID', value: identity.properties.clientId } // tells DefaultAzureCredential which identity to use
            {
              name: 'ConnectionStrings__Payments'
              value: 'Server=tcp:${sql.properties.fullyQualifiedDomainName},1433;Database=${dbName};Authentication=Active Directory Managed Identity;User Id=${identity.properties.clientId};Encrypt=True;'
            }
            { name: 'Database__MigrateOnStartup', value: 'true' }
            { name: 'Messaging__Provider', value: 'ServiceBus' }
            { name: 'Messaging__ServiceBus__Namespace', value: '${bus.name}.servicebus.windows.net' }
            { name: 'Messaging__ServiceBus__Queue', value: queueName }
            { name: 'Outbox__PollInterval', value: '00:00:15' } // fewer polls let the free SQL database stay paused
            { name: 'ForwardedHeaders__Enabled', value: 'true' }
            { name: 'Auth__Authority', value: authAuthority }
            { name: 'Auth__Audience', value: authAudience }
            { name: 'Webhooks__Secret', secretRef: 'webhook-secret' }
            { name: 'APPLICATIONINSIGHTS_CONNECTION_STRING', value: appInsights.properties.ConnectionString }
          ]
          probes: [
            {
              type: 'Liveness'
              httpGet: { path: '/health', port: 8080 }
              initialDelaySeconds: 10
              periodSeconds: 30
            }
            {
              type: 'Readiness'
              httpGet: { path: '/health', port: 8080 }
              periodSeconds: 10
            }
          ]
        }
      ]
      scale: {
        minReplicas: minReplicas
        maxReplicas: 2
        rules: [
          { name: 'http', http: { metadata: { concurrentRequests: '50' } } }
        ]
      }
    }
  }
  dependsOn: [
    vaultRole // the app reads its secret from Key Vault at start, so the role must exist first
    busSenderRole
    busReceiverRole
  ]
}

output appFqdn string = app.properties.configuration.ingress.fqdn
output managedIdentityName string = identity.name
output sqlServerName string = sql.name
output databaseName string = dbName
output keyVaultName string = vault.name
output serviceBusNamespace string = bus.name
