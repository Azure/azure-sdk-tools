import assert from "node:assert/strict";
import test from "node:test";

import {
  derivedAppConfigValues,
  fixedAppConfigValues,
  isRetryableAppConfigWriteError,
} from "../hooks/lib/seed-app-config.js";

test("disables the chatbot evolution agent by default", () => {
  assert.equal(
    fixedAppConfigValues({}).CHATBOT_EVOLUTION_AGENT_ENABLED,
    "false",
  );
});

test("honors the environment-specific chatbot evolution agent setting", () => {
  assert.equal(
    fixedAppConfigValues({ CHATBOT_EVOLUTION_AGENT_ENABLED: " true " })
      .CHATBOT_EVOLUTION_AGENT_ENABLED,
    "true",
  );
});

test("seeds hosted-agent deployment settings", () => {
  const values = fixedAppConfigValues({});

  assert.equal(
    values.AI_FOUNDRY_CHATBOT_EVOLUTION_AGENT_NAME,
    "azure-sdk-chatbot-evolution-agent",
  );
  assert.equal(values.AI_FOUNDRY_RAI_POLICY_ID, "Microsoft.DefaultV2");
});

test("seeds the routing blob required by the daily feedback job", () => {
  const values = fixedAppConfigValues({});

  assert.equal(values.STORAGE_CONFIG_CONTAINER, "bot-configs");
  assert.equal(values.CHANNEL_CONFIG_BLOB, "channel.yaml");
});

test("points the legacy Search agent key at the configured knowledge base", () => {
  const values = fixedAppConfigValues({});

  assert.equal(values.AI_SEARCH_AGENT, values.AI_SEARCH_KNOWLEDGE_BASE);
});

test("seeds the generated wiki defaults", () => {
  const values = fixedAppConfigValues({});

  assert.equal(values.AI_SEARCH_WIKI_INDEXER, "azure-sdk-knowledge-wiki-indexer");
  assert.equal(values.WIKI_SYNTHESIS_DEPLOYMENT, "gpt-5.6-sol");
  assert.equal(values.STORAGE_WIKI_OUTPUT_CONTAINER, "wiki");
});

test("injects runtime endpoints and all authorized service identities", () => {
  const resourceId =
    "/subscriptions/sub/resourceGroups/rg/providers/microsoft.insights/components/agent-insights";
  const env = {
    MANAGED_IDENTITY_CLIENT_ID: "shared-client-id",
    BOT_ID: "bot-client-id",
    AGENT_SERVER_ALLOWED_CLIENT_IDS: '["evaluation-client-id","bot-client-id"]',
    AGENT_APPLICATIONINSIGHTS_RESOURCE_ID: resourceId,
    AI_RESOURCE_NAME: "ai-resource",
    APP_CONFIG_NAME: "app-config",
    AZURE_RESOURCE_GROUP: "resource-group",
    AZURE_SUBSCRIPTION_ID: "00000000-0000-0000-0000-000000000000",
    CONTAINER_REGISTRY_NAME: "registry",
    COSMOS_DB_ACCOUNT_NAME: "cosmos",
    FOUNDRY_PROJECT_ENDPOINT: "https://example.services.ai.azure.com/api/projects/project/",
    SEARCH_SERVICE_NAME: "search",
    STORAGE_ACCOUNT_NAME: "storage",
  };
  const values = derivedAppConfigValues(env);

  assert.equal(values.ALLOWED_SERVICE_CALLER_APP_IDS, "shared-client-id,bot-client-id,evaluation-client-id");
  assert.throws(() => derivedAppConfigValues({ ...env, BOT_ID: "" }), /BOT_ID is not set/);
  for (const invalid of ['{"caller":"id"}', '[""]', '[42]']) {
    assert.throws(
      () => derivedAppConfigValues({ ...env, AGENT_SERVER_ALLOWED_CLIENT_IDS: invalid }),
      /must be a JSON array/,
    );
  }
  assert.equal(values.AGENT_APPLICATIONINSIGHTS_RESOURCE_ID, resourceId);
  assert.equal(values.AZURE_OPENAI_ENDPOINT, "https://ai-resource.openai.azure.com");
  assert.equal(values.KEYVAULT_ENDPOINT, undefined);
  assert.equal(
    values.STORAGE_ACCOUNT_RESOURCE_ID,
    "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/resource-group/providers/Microsoft.Storage/storageAccounts/storage",
  );
});

test("retains only the externally managed GitHub signing vault configuration", () => {
  const values = fixedAppConfigValues({});

  assert.equal(values.GITHUB_APP_KEYVAULT_URL, "https://azuresdkengkeyvault.vault.azure.net");
  assert.equal(values.GITHUB_APP_KEY_NAME, "azure-sdk-automation");
  assert.equal(values.KEYVAULT_ENDPOINT, undefined);
});

test("retries the opaque App Configuration RBAC propagation error", () => {
  assert.equal(
    isRetryableAppConfigWriteError(
      new Error("Failed to set the key-value due to an exception: Expecting value: line 1 column 1 (char 0)"),
    ),
    true,
  );
  assert.equal(isRetryableAppConfigWriteError(new Error("Invalid key")), false);
});