import { uploadBotConfigs } from "./upload-bot-configs.js";
import { seedAppConfiguration } from "./seed-app-config.js";
import { reconcileSearchResources } from "./setup-search.js";

export async function configureEnvironment(env: NodeJS.ProcessEnv): Promise<void> {
  const required = (key: string): string => {
    const value = env[key]?.trim();
    if (!value) throw new Error(`${key} is required to configure the deployed environment.`);
    return value;
  };
  const storageAccountName = required("STORAGE_ACCOUNT_NAME");
  uploadBotConfigs({
    envName: required("AZURE_ENV_NAME"),
    storageAccountName,
    env,
  });
  await reconcileSearchResources({
    subscriptionId: required("AZURE_SUBSCRIPTION_ID"),
    resourceGroup: required("AZURE_RESOURCE_GROUP"),
    searchServiceName: required("SEARCH_SERVICE_NAME"),
    storageAccountName,
    aiResourceName: required("AI_RESOURCE_NAME"),
    env,
    dryRun: false,
  });
  seedAppConfiguration({ appConfigName: required("APP_CONFIG_NAME"), env });
}
