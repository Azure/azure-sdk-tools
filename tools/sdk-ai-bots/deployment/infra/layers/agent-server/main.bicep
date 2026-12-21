targetScope = 'resourceGroup'

@description('Azure region for all resources.')
param location string

@description('Full container image reference for the agent server (registry/repository:tag).')
param containerImage string

@description('Client ID of the qabot-identity managed identity; used by DefaultAzureCredential to select the identity.')
param managedIdentityClientId string

@description('Client ID of the frontend managed identity that calls the agent server.')
param frontendIdentityClientId string

@description('Client ID of the Entra app registration that fronts the agent server, used by App Service authentication (Easy Auth).')
param serverApplicationClientId string

@description('Additional client application IDs permitted to call the backend, such as the environment deployment identity.')
param allowedCallerApplicationIds array = []

@description('Allow dev requests to select a hosted agent by source branch.')
param enableAgentRouting bool = false

@description('Existing Easy Auth response behavior captured before provisioning.')
param unauthenticatedClientAction string = 'Return401'

@description('Existing non-secret WebJob storage, Kudu, and timeout settings.')
param webJobAppSettings {
  WEBSITES_ENABLE_APP_SERVICE_STORAGE: string?
  WEBSITE_SKIP_RUNNING_KUDUAGENT: string?
  WEBJOBS_IDLE_TIMEOUT: string?
  SCM_COMMAND_IDLE_TIMEOUT: string?
} = {}

@description('Name of the shared user-assigned managed identity attached to the site.')
param sharedIdentityName string

@description('Name of the frontend/bot user-assigned managed identity also attached to the site.')
param frontendIdentityName string

@description('App Configuration store name.')
param appConfigName string

@description('Name of the shared action group notified by the metric alerts.')
param actionGroupName string

// Resource-name overrides — see the shared-resources layer for
// the rationale (prod's manually-built RG has different naming).
@description('Name of the agent-server App Service plan.')
param agentServerAppServicePlanNameOverride string = ''

@description('Name of the Log Analytics workspace backing agent-server Application Insights.')
param agentServerLogWorkspaceNameOverride string = ''

@description('Existing Log Analytics workspace resource ID. When set, the layer reuses it instead of creating a workspace.')
param agentServerLogWorkspaceResourceId string = ''

@description('Name of the agent-server web app.')
param agentServerSiteNameOverride string = ''

@description('Name of the Application Insights component paired with the agent server (prod uses a timestamped legacy name).')
param agentServerAppInsightsNameOverride string = ''

@description('Name of the metric alert on the agent-server site.')
param agentServerAlertNameOverride string = ''

@description('Application Insights flow metadata retained for existing resources.')
param agentServerAppInsightsFlowType string = 'Bluefield'

@description('Application Insights request-source metadata retained for existing resources.')
param agentServerAppInsightsRequestSource string = 'rest'

var suffix = substring(uniqueString(resourceGroup().id), 0, 6)
var agentServerAppServicePlanName = !empty(agentServerAppServicePlanNameOverride) ? agentServerAppServicePlanNameOverride : 'azuresdkqabot-appserviceplan-${suffix}'
var agentServerLogWorkspaceName = !empty(agentServerLogWorkspaceNameOverride) ? agentServerLogWorkspaceNameOverride : 'azuresdkqabot-log-${suffix}'
var agentServerSiteName = !empty(agentServerSiteNameOverride) ? agentServerSiteNameOverride : 'azuresdkqabot-server-${suffix}'
var agentServerAppInsightsName = !empty(agentServerAppInsightsNameOverride) ? agentServerAppInsightsNameOverride : 'azuresdkqabot-server202510300250-${suffix}'
var agentServerAlertName = !empty(agentServerAlertNameOverride) ? agentServerAlertNameOverride : 'azuresdkqabot-alert-${suffix}'
var azureCliClientId = '04b07795-8ddb-461a-bbee-02f9e1bf7b46'
var createAgentServerLogWorkspace = empty(agentServerLogWorkspaceResourceId)
var webJobAppSettingsList = [for setting in filter(items(webJobAppSettings), setting => setting.value != null): {
  name: setting.key
  value: string(setting.value)
}]
var serviceCallerApplicationIds = union([
  managedIdentityClientId
  frontendIdentityClientId
], allowedCallerApplicationIds)

// User-assigned identities attached to the agent-server site.
var siteUserAssignedIdentities = {
  '${resourceId('Microsoft.ManagedIdentity/userAssignedIdentities', sharedIdentityName)}': {}
  '${resourceId('Microsoft.ManagedIdentity/userAssignedIdentities', frontendIdentityName)}': {}
}

resource serverfarm 'Microsoft.Web/serverfarms@2025-05-01' = {
  name: agentServerAppServicePlanName
  location: location
  properties: {
    reserved: true
  }
  sku: {
    name: 'P0v3'
    tier: 'Premium0V3'
    size: 'P0v3'
    family: 'Pv3'
    capacity: 1
  }
  kind: 'linux'
}

// Log Analytics workspace backing the agent-server Application Insights component.
resource workspace 'Microsoft.OperationalInsights/workspaces@2025-07-01' = if (createAgentServerLogWorkspace) {
  name: agentServerLogWorkspaceName
  location: location
  properties: {
    sku: {
      name: 'PerGB2018'
    }
    retentionInDays: 30
    publicNetworkAccessForIngestion: 'Enabled'
    publicNetworkAccessForQuery: 'Enabled'
  }
}

resource component 'Microsoft.Insights/components@2020-02-02' = {
  name: agentServerAppInsightsName
  location: location
  kind: 'web'
  properties: {
    Application_Type: 'web'
    Flow_Type: agentServerAppInsightsFlowType
    Request_Source: agentServerAppInsightsRequestSource
    RetentionInDays: 90
    WorkspaceResourceId: createAgentServerLogWorkspace ? workspace!.id : agentServerLogWorkspaceResourceId
  }
}

resource site 'Microsoft.Web/sites@2025-05-01' = {
  name: agentServerSiteName
  tags: {
    'hidden-link: /app-insights-resource-id': component.id
    'azd-service-name': 'agent-server'
  }
  location: location
  properties: {
    httpsOnly: true
    publicNetworkAccess: 'Enabled'
    serverFarmId: serverfarm.id
    siteConfig: {
      linuxFxVersion: 'DOCKER|${containerImage}'
      alwaysOn: true
      acrUseManagedIdentityCreds: true
      // Which user-assigned identity to use for the ACR pull. Required because
      // the site has multiple user-assigned identities — without this the
      // platform falls back to the (nonexistent) system-assigned identity and
      // the container image pull fails, leaving the site returning 503.
      acrUserManagedIdentityID: managedIdentityClientId
      ftpsState: 'FtpsOnly'
      httpLoggingEnabled: false
      minTlsVersion: '1.2'
      appSettings: concat([
        {
          // The agent-server container listens on :8089. App Service must be
          // told this port or it probes the default 8080 and returns 503.
          name: 'WEBSITES_PORT'
          value: '8089'
        }
        {
          name: 'AZURE_CLIENT_ID'
          value: managedIdentityClientId
        }
        {
          name: 'BOT_CLIENT_ID'
          value: frontendIdentityClientId
        }
        {
          name: 'ALLOWED_SERVICE_CALLER_APP_IDS'
          value: join(serviceCallerApplicationIds, ',')
        }
        {
          name: 'AZURE_TENANT_ID'
          value: tenant().tenantId
        }
        {
          name: 'AZURE_SUBSCRIPTION_ID'
          value: subscription().subscriptionId
        }
        {
          name: 'AZURE_RESOURCE_GROUP'
          value: resourceGroup().name
        }
        {
          name: 'APPLICATIONINSIGHTS_CONNECTION_STRING'
          value: component.properties.ConnectionString
        }
        {
          // The Python agent server loads all other settings from App
          // Configuration at this endpoint.
          name: 'AZURE_APPCONFIG_ENDPOINT'
          value: 'https://${appConfigName}.azconfig.io'
        }
        {
          name: 'ENABLE_AI_FOUNDRY_AGENT_ROUTING'
          value: string(enableAgentRouting)
        }
      ], webJobAppSettingsList)
    }
  }
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: siteUserAssignedIdentities
  }
  kind: 'app,linux,container'
}

resource config 'Microsoft.Web/sites/config@2025-05-01' = {
  name: 'authsettingsV2'
  parent: site
  properties: {
    platform: {
      enabled: true
      runtimeVersion: '~1'
    }
    globalValidation: {
      requireAuthentication: true
      unauthenticatedClientAction: unauthenticatedClientAction
    }
    identityProviders: {
      azureActiveDirectory: {
        enabled: true
        registration: {
          clientId: serverApplicationClientId
          openIdIssuer: '${environment().authentication.loginEndpoint}${tenant().tenantId}/v2.0'
        }
        validation: {
          defaultAuthorizationPolicy: {
            allowedApplications: union([
              managedIdentityClientId
              frontendIdentityClientId
              azureCliClientId
            ], allowedCallerApplicationIds)
          }
        }
        login: {
          loginParameters: []
        }
      }
    }
    login: {
      tokenStore: {
        enabled: true
      }
    }
  }
}

resource serverMetricAlert 'Microsoft.Insights/metricAlerts@2024-03-01-preview' = {
  name: agentServerAlertName
  location: 'global'
  properties: {
    severity: 3
    enabled: true
    scopes: [
      site.id
    ]
    evaluationFrequency: 'PT1M'
    autoMitigate: true
    targetResourceType: 'Microsoft.Web/sites'
    targetResourceRegion: location
    actions: [
      {
        actionGroupId: resourceId('Microsoft.Insights/actionGroups', actionGroupName)
        webHookProperties: {}
      }
    ]
    windowSize: 'PT5M'
    criteria: {
      allOf: [
        {
          operator: 'GreaterThan'
          threshold: 0
          name: 'Metric1'
          metricNamespace: 'Microsoft.Web/sites'
          metricName: 'Http5xx'
          dimensions: []
          timeAggregation: 'Total'
          skipMetricValidation: false
          criterionType: 'StaticThresholdCriterion'
        }
      ]
      'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
    }
  }
}

// Outputs consumed by azd services and hooks.
output SERVER_BASE_URL string = 'https://${site.properties.defaultHostName}'
output AGENT_SERVER_SITE_NAME string = site.name
