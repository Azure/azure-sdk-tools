using './main.bicep'

var azureMcpChannelIds = readEnvironmentVariable('AZURE_MCP_TEAMS_CHANNEL_IDS', '')
var apiStewardshipChannelIds = readEnvironmentVariable('API_STEWARDSHIP_TEAMS_CHANNEL_IDS', '')

param location = readEnvironmentVariable('AZURE_LOCATION', 'westus2')
param teamsGroupId = readEnvironmentVariable('TEAMS_GROUP_ID', '3e17dcb0-4257-4a30-b843-77f47f1d4121')
param teamsChannelIds = split(readEnvironmentVariable('TEAMS_CHANNEL_IDS', '19:de3fce22c2994be18cac50502c55f717@thread.skype'), ',')
param azureMcpTeamsGroupId = readEnvironmentVariable('AZURE_MCP_TEAMS_GROUP_ID', '')
param azureMcpTeamsChannelIds = empty(azureMcpChannelIds) ? [] : split(azureMcpChannelIds, ',')
param apiStewardshipTeamsGroupId = readEnvironmentVariable('API_STEWARDSHIP_TEAMS_GROUP_ID', '')
param apiStewardshipTeamsChannelIds = empty(apiStewardshipChannelIds) ? [] : split(apiStewardshipChannelIds, ',')
param serverApplicationIdUri = readEnvironmentVariable('SERVER_APPLICATION_ID_URI', '')
param serverBaseUrl = readEnvironmentVariable('SERVER_BASE_URL', '')
param botBaseUrl = 'https://${readEnvironmentVariable('BOT_DOMAIN', '')}'
param botAudience = readEnvironmentVariable('BOT_ID', '')
param managedIdentityName = readEnvironmentVariable('MANAGED_IDENTITY_NAME', '')
param botIdentityName = readEnvironmentVariable('FRONTEND_SITE_NAME', '')
param workflowIdentityType = readEnvironmentVariable('LOGIC_APP_IDENTITY_TYPE', 'UserAssigned')
param azureMcpWorkflowIdentityType = readEnvironmentVariable('AZURE_MCP_LOGIC_APP_IDENTITY_TYPE', 'UserAssigned')
param apiStewardshipWorkflowIdentityType = readEnvironmentVariable('API_STEWARDSHIP_LOGIC_APP_IDENTITY_TYPE', 'UserAssigned')
param office365GroupsConnectionNameOverride = readEnvironmentVariable('OFFICE365_GROUPS_CONNECTION_NAME_OVERRIDE', '')
param trustedTeamGroupId = readEnvironmentVariable('TRUSTED_TEAM_GROUP_ID', '')
param teamsConnectionNameOverride = readEnvironmentVariable('TEAMS_CONNECTION_NAME_OVERRIDE', '')
param logicAppWorkflowNameOverride = readEnvironmentVariable('LOGIC_APP_WORKFLOW_NAME_OVERRIDE', '')
param azureMcpLogicAppWorkflowNameOverride = readEnvironmentVariable('AZURE_MCP_SERVER_LOGIC_APP_WORKFLOW_NAME_OVERRIDE', '')
param apiStewardshipLogicAppWorkflowNameOverride = readEnvironmentVariable('API_STEWARDSHIP_LOGIC_APP_WORKFLOW_NAME_OVERRIDE', '')
param logicAppAlertNameOverride = readEnvironmentVariable('LOGIC_APP_ALERT_NAME_OVERRIDE', '')
param azureMcpLogicAppAlertNameOverride = readEnvironmentVariable('AZURE_MCP_SERVER_LOGIC_APP_ALERT_NAME_OVERRIDE', '')
param actionGroupName = readEnvironmentVariable('ACTION_GROUP_NAME', '')
param workflowEnabled = readEnvironmentVariable('LOGIC_APP_WORKFLOW_ENABLED', 'false') == 'true'
param createTeamsConnection = readEnvironmentVariable('CREATE_TEAMS_CONNECTION', 'true') == 'true'
param createOffice365GroupsConnection = readEnvironmentVariable('CREATE_OFFICE365_GROUPS_CONNECTION', 'true') == 'true'
