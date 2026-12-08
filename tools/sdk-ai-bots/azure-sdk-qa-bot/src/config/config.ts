// Storage account name
const storageAccountName = process.env.STORAGE_ACCOUNT_NAME;

const botClientId = process.env.CLIENT_ID || process.env.BOT_ID;

const config = {
  // Teams app
  clientId: botClientId,
  tenantId: process.env.TENANT_ID || process.env.BOT_TENANT_ID,
  clientSecret: process.env.CLIENT_SECRET || process.env.BOT_PASSWORD,
  // Entra caller app IDs allowed to POST inbound activities (e.g., Logic App managed identity)
  allowedEntraCallerAppIds: Array.from(
    new Set(
      [
        botClientId,
        ...(process.env.ALLOWED_ENTRA_CALLER_APP_IDS ?? '')
          .split(',')
          .map((id) => id.trim()),
      ]
        .filter((id): id is string => Boolean(id))
        .map((id) => id.toLowerCase())
    )
  ),
  // RAG
  ragApiKey: process.env.RAG_API_KEY,
  allowedBackendHosts: (process.env.ALLOWED_BACKEND_HOSTS ?? '')
    .split(',')
    .map((host) => host.trim().toLowerCase())
    .filter(Boolean),
  // auth
  userManagedIdentityClientID: botClientId,
  ragScope: process.env.RAG_SERVICE_SCOPE,
  // Computer Vision
  azureComputerVisionEndpoint: process.env.AZURE_COMPUTER_VISION_ENDPOINT,
  azureComputerVisionApiKey: process.env.AZURE_COMPUTER_VISION_API_KEY,
  // Azure Table Storage
  azureStorageUrl: storageAccountName ? `https://${storageAccountName}.table.core.windows.net/` : undefined,
  azureTableNameForConversation: process.env.AZURE_TABLE_NAME_FOR_CONVERSATION,
  // Azure Blob Storage
  azureBlobStorageUrl: storageAccountName ? `https://${storageAccountName}.blob.core.windows.net/` : undefined,
  blobContainerName: process.env.BLOB_CONTAINER_NAME,
  channelConfigBlobName: process.env.CHANNEL_CONFIG_BLOB_NAME,
  tenantConfigBlobName: process.env.TENANT_CONFIG_BLOB_NAME,
  // Local config
  isLocal: process.env.IS_LOCAL === 'true',
  // Local RAG config
  localBackendEndpoint: process.env.LOCAL_BACKEND_ENDPOINT,
  localRagTenant: process.env.LOCAL_RAG_TENANT,
  // GitHub App auth
  githubAppId: process.env.GITHUB_APP_ID,
  githubAppKeyVaultName: process.env.GITHUB_APP_KEY_VAULT_NAME,
  githubAppKeyName: process.env.GITHUB_APP_KEY_NAME,
  githubAppInstallOwner: process.env.GITHUB_APP_INSTALL_OWNER,
  // Bot display name
  botDisplayName: process.env.TEAMS_BOT_FULL_DISPLAY_NAME || 'Azure SDK QA bot',
};

// Validate required environment variables at startup
const requiredEnvVars = [
  { name: 'STORAGE_ACCOUNT_NAME', value: storageAccountName },
  { name: 'BLOB_CONTAINER_NAME', value: config.blobContainerName },
  { name: 'CHANNEL_CONFIG_BLOB_NAME', value: config.channelConfigBlobName },
  { name: 'TENANT_CONFIG_BLOB_NAME', value: config.tenantConfigBlobName },
];

const missingVars = requiredEnvVars.filter((v) => !v.value).map((v) => v.name);
if (missingVars.length > 0) {
  throw new Error(`Missing required environment variables: ${missingVars.join(', ')}`);
}

export const ragApiPaths = {
  completion: '/completion',
  feedback: '/feedback',
};

export const contactCardVersion = `1.0.0`;

export default config;
