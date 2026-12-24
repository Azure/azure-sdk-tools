/**
 * seedAppConfiguration — populate the App Configuration store consumed by the
 * agent / backend with the two classes of values described in
 * the design notes (Azure/azure-sdk-pr#2628):
 *
 *   1. FIXED       — chosen by the project, not derived from provisioning
 *                    (model names, tuning params, feature flags, data-plane
 *                    search names, GitHub App references, blob container names).
 *                    Values come from the design-note table; per-environment
 *                    overrides are honored via matching environment variables.
 *
 *   2. AUTO-INJECTED — derived from the provision / deployment outputs that the
 *                      postprovision hook already persists into the azd
 *                      environment (resource names / endpoints).
 *
 * Only empty stores are initialized. Interrupted bootstrap resumes missing
 * keys; established stores retain all runtime choices and optional defaults.
 *
 * Requires the caller to be logged in via `az login` with data-plane access
 * (App Configuration Data Owner) on the target store; uses `--auth-mode login`.
 */

import { execFileSync } from "child_process";

export interface SeedAppConfigurationOptions {
  /** App Configuration store name (APP_CONFIG_NAME output). */
  appConfigName: string;
  /** Environment values — normally `process.env` after azd env is loaded. */
  env: NodeJS.ProcessEnv;
  log?: (msg: string) => void;
  runCommand?: (args: string[]) => string;
}

/** Azure DevOps global resource application ID — stable across every tenant. */
const ADO_RESOURCE_APP_ID = "499b84ac-1321-427f-aa17-267ca6975798";
const BOOTSTRAP_MARKER = "AZD_BOOTSTRAP_IN_PROGRESS";

// App Configuration returns a zero-byte 403 while a new data-plane role is
// propagating; Azure CLI masks that response as this JSON parsing error.
export function isRetryableAppConfigWriteError(error: unknown): boolean {
  const message = error instanceof Error ? error.message : String(error);
  return /Forbidden|AuthorizationfailedException|not authorized|403|Expecting value:\s*line 1 column 1/i.test(message);
}

/**
 * FIXED App Configuration values. Literals are taken from the design-note
 * table; where a value can legitimately differ per environment (search
 * data-plane names, GitHub App identifiers, the knowledge-base API template)
 * a same-named environment variable overrides the documented default.
 */
export function fixedAppConfigValues(env: NodeJS.ProcessEnv): Record<string, string> {
  const or = (key: string, fallback: string): string => env[key]?.trim() || fallback;
  return {
    // ── Azure DevOps ─────────────────────────────────────────────────────
    ADO_RESOURCE_SCOPE: `${ADO_RESOURCE_APP_ID}/.default`,

    // ── AI Foundry agent ─────────────────────────────────────────────────
    AI_FOUNDRY_AGENT_COMPLETION_MODEL: "gpt-5.6-sol",
    AI_FOUNDRY_AGENT_REASONING_EFFORT: "medium",
    AI_FOUNDRY_CHATBOT_EVOLUTION_AGENT_NAME: "azure-sdk-chatbot-evolution-agent",
    AI_FOUNDRY_RAI_POLICY_ID: or("AI_FOUNDRY_RAI_POLICY_ID", "Microsoft.DefaultV2"),
    CHATBOT_EVOLUTION_AGENT_ENABLED: or("CHATBOT_EVOLUTION_AGENT_ENABLED", "false"),

    // ── Azure OpenAI chat (model selection + tuning) ─────────────────────
    AOAI_CHAT_COMPLETIONS_MODEL: "gpt-5.1",
    AOAI_CHAT_COMPLETIONS_MODEL_REASONING_EFFORT: "medium",
    AOAI_CHAT_COMPLETIONS_TEMPERATURE: "0.1",
    AOAI_CHAT_COMPLETIONS_TOP_P: "0.8",
    AOAI_CHAT_CONTEXT_MAX_TOKENS: "100000",
    AOAI_CHAT_MAX_TOKENS: "10000",
    AOAI_CHAT_REASONING_MODEL: "gpt-5.1",
    AOAI_CHAT_REASONING_MODEL_REASONING_EFFORT: "high",
    AOAI_CHAT_REASONING_MODEL_TEMPERATURE: "0.1",

    // ── AI Search data-plane names (created by the indexing setup, not ARM;
    //    values taken from the reference store, override per env if needed) ──
    AI_SEARCH_AGENT: or("AI_SEARCH_AGENT", "azure-sdk-knowledgebase"),
    AI_SEARCH_EMBEDDING_MODEL: or("AI_SEARCH_EMBEDDING_MODEL", "text-embedding-3-small"),
    AI_SEARCH_INDEX: or("AI_SEARCH_INDEX", "azure-sdk-knowledge"),
    AI_SEARCH_INDEXER: or("AI_SEARCH_INDEXER", "azure-sdk-knowledge-indexer"),
    AI_SEARCH_KNOWLEDGE_BASE: or("AI_SEARCH_KNOWLEDGE_BASE", "azure-sdk-knowledgebase"),
    AI_SEARCH_KNOWLEDGE_SOURCE: or("AI_SEARCH_KNOWLEDGE_SOURCE", "azure-sdk-knowledge-source"),
    AI_SEARCH_WIKI_INDEXER: or("AI_SEARCH_WIKI_INDEXER", "azure-sdk-knowledge-wiki-indexer"),
    // Template resolved at runtime by the backend: {AI_SEARCH_BASE_URL} and
    // {AI_SEARCH_AGENT} placeholders are substituted before the request.
    AI_SEARCH_KNOWLEDGE_BASE_API: or(
      "AI_SEARCH_KNOWLEDGE_BASE_API",
      "{AI_SEARCH_BASE_URL}/knowledgebases/{AI_SEARCH_AGENT}/retrieve?api-version=2025-11-01-preview",
    ),
    AI_SEARCH_TOPK: "10",

    // ── Generated wiki knowledge layer ──────────────────────────────────
    WIKI_SYNTHESIS_DEPLOYMENT: or("WIKI_SYNTHESIS_DEPLOYMENT", "gpt-5.6-sol"),

    // ── Tenant / user memory ─────────────────────────────────────────────
    ENABLE_TENANT_MEMORY_SEARCH: "true",
    MEMORY_STORE_EMBEDDING_MODEL: "text-embedding-3-small",
    MEMORY_USER_STORE_NAME: "azure-sdk-qa-bot-user-memory-store",

    // ── GitHub App (external; not created by azd — override per env if the
    //    app registration / shared vault differ) ───────────────────────────
    GITHUB_APP_ID: or("GITHUB_APP_ID", "1086291"),
    GITHUB_APP_INSTALLATION_OWNER: or("GITHUB_APP_INSTALLATION_OWNER", "Azure"),
    GITHUB_APP_KEY_NAME: or("GITHUB_APP_KEY_NAME", "azure-sdk-automation"),
    GITHUB_APP_KEYVAULT_URL: or(
      "GITHUB_APP_KEYVAULT_URL",
      "https://azuresdkengkeyvault.vault.azure.net",
    ),

    // ── Blob container names ─────────────────────────────────────────────
    STORAGE_CONFIG_CONTAINER: "bot-configs",
    CHANNEL_CONFIG_BLOB: "channel.yaml",
    STORAGE_FEEDBACK_CONTAINER: "feedback",
    STORAGE_KNOWLEDGE_CONTAINER: "knowledge",
    STORAGE_RECORDS_CONTAINER: "records",
    STORAGE_WIKI_OUTPUT_CONTAINER: or("STORAGE_WIKI_OUTPUT_CONTAINER", "wiki"),
  };
}

/**
 * AUTO-INJECTED App Configuration values, derived from the provision /
 * deployment outputs the postprovision hook persists into the azd environment.
 * All endpoints are built from the current environment's resource names so they
 * always point at this environment's resources (never the reference store's).
 * Formats mirror the reference store (no trailing slashes; AOAI uses the
 * `openai.azure.com` custom-subdomain host; Cosmos omits the `:443` port).
 */
export function derivedAppConfigValues(env: NodeJS.ProcessEnv): Record<string, string> {
  const required = (key: string): string => {
    const v = env[key]?.trim();
    if (!v) throw new Error(`Cannot seed App Configuration: env ${key} is not set (expected from bicep outputs).`);
    return v;
  };

  const searchServiceName = required("SEARCH_SERVICE_NAME");
  const storageAccountName = required("STORAGE_ACCOUNT_NAME");
  const aiResourceName = required("AI_RESOURCE_NAME");
  const cosmosAccountName = required("COSMOS_DB_ACCOUNT_NAME");
  const additionalCallers: unknown = JSON.parse(env.AGENT_SERVER_ALLOWED_CLIENT_IDS || "[]");
  if (!Array.isArray(additionalCallers) || additionalCallers.some((id) => typeof id !== "string" || !id.trim())) {
    throw new Error("AGENT_SERVER_ALLOWED_CLIENT_IDS must be a JSON array of non-empty application IDs.");
  }

  return {
    ALLOWED_SERVICE_CALLER_APP_IDS: [...new Set([
      required("MANAGED_IDENTITY_CLIENT_ID"),
      required("BOT_ID"),
      ...additionalCallers,
    ])].join(","),
    ACR_LOGIN_SERVER:
      env.AZURE_CONTAINER_REGISTRY_ENDPOINT?.trim() ||
      `${required("CONTAINER_REGISTRY_NAME")}.azurecr.io`,
    AGENT_APPLICATIONINSIGHTS_RESOURCE_ID: required("AGENT_APPLICATIONINSIGHTS_RESOURCE_ID"),
    AI_FOUNDRY_PROJECT_ENDPOINT: required("FOUNDRY_PROJECT_ENDPOINT").replace(/\/+$/, ""),
    AI_SEARCH_SERVICE_NAME: searchServiceName,
    AI_SEARCH_BASE_URL: `https://${searchServiceName}.search.windows.net`,
    // Backend appends '/openai/v1/' to this, so no trailing slash.
    AOAI_CHAT_COMPLETIONS_ENDPOINT: `https://${aiResourceName}.openai.azure.com`,
    AZURE_OPENAI_ENDPOINT: `https://${aiResourceName}.openai.azure.com`,
    AZURE_COSMOSDB_ENDPOINT: `https://${cosmosAccountName}.documents.azure.com`,
    STORAGE_ACCOUNT_NAME: storageAccountName,
    STORAGE_ACCOUNT_RESOURCE_ID:
      `/subscriptions/${required("AZURE_SUBSCRIPTION_ID")}/resourceGroups/${required("AZURE_RESOURCE_GROUP")}` +
      `/providers/Microsoft.Storage/storageAccounts/${storageAccountName}`,
    STORAGE_BASE_URL: `https://${storageAccountName}.blob.core.windows.net`,
  };
}

/**
 * Seed the store with both the fixed and the auto-injected value sets.
 */
export function seedAppConfiguration(opts: SeedAppConfigurationOptions): void {
  const { appConfigName, env } = opts;
  const log = opts.log ?? ((m: string) => console.log(`[seed-app-config] ${m}`));

  if (!appConfigName) {
    log("APP_CONFIG_NAME not set — skipping App Configuration seeding.");
    return;
  }

  const run = opts.runCommand ?? ((args: string[]) =>
    execFileSync("az", args, { encoding: "utf8", stdio: ["ignore", "pipe", "pipe"] }).trim());
  const endpoint = env.AZURE_APPCONFIG_ENDPOINT?.trim() || `https://${appConfigName}.azconfig.io`;
  const keys: unknown = JSON.parse(run([
    "appconfig", "kv", "list", "--endpoint", endpoint, "--auth-mode", "login",
    "--label", "*", "--query", "[].key", "--output", "json",
  ]));
  if (!Array.isArray(keys) || keys.some(key => typeof key !== "string")) {
    throw new Error("App Configuration returned an invalid key list.");
  }
  if (keys.length > 0 && !keys.includes(BOOTSTRAP_MARKER)) {
    log(`Preserving existing App Configuration '${appConfigName}'; no runtime settings were changed.`);
    return;
  }

  // Operator-assigned roles can take time to propagate.
  const setKvOnce = (key: string, value: string): void => {
    run([
      "appconfig", "kv", "set", "--endpoint", endpoint, "--auth-mode", "login",
      "--key", key, "--value", value, "--yes", "--output", "none",
    ]);
  };

  const sleep = (seconds: number): void => {
    execFileSync("sleep", [String(seconds)], { stdio: "ignore" });
  };

  const setKvWithRetry = (key: string, value: string): void => {
    // App Configuration data-plane RBAC can take several minutes to propagate
    // after the role assignment is created, so allow a generous total window
    // (~8 min) before giving up.
    const delaysSeconds = [0, 15, 30, 30, 45, 60, 60, 60, 60, 60, 60];
    for (let attempt = 0; attempt < delaysSeconds.length; attempt++) {
      try {
        setKvOnce(key, value);
        return;
      } catch (err) {
        const isAuthDelay = isRetryableAppConfigWriteError(err);
        const isLast = attempt === delaysSeconds.length - 1;
        if (!isAuthDelay || isLast) throw err;
        const wait = delaysSeconds[attempt + 1];
        log(`  … write forbidden (RBAC still propagating); retrying in ${wait}s`);
        sleep(wait);
      }
    }
  };

  const fixed = fixedAppConfigValues(env);
  const derived = derivedAppConfigValues(env);
  const existingKeys = new Set(keys);
  if (!existingKeys.has(BOOTSTRAP_MARKER)) setKvWithRetry(BOOTSTRAP_MARKER, "true");

  // Route every write through the retry wrapper: it absorbs both the initial
  // RBAC propagation delay and the intermittent Forbidden responses the App
  // Configuration data plane occasionally returns mid-batch. The retry backoff
  // only kicks in on a Forbidden/authorization error, so once access is stable
  // each write returns on the first attempt.
  const write = (key: string, value: string): void => {
    if (existingKeys.has(key)) {
      log(`  preserved ${key}`);
    } else {
      setKvWithRetry(key, value);
      log(`  created ${key}`);
    }
  };

  log(`Writing ${Object.keys(fixed).length} fixed value(s)...`);
  for (const [key, value] of Object.entries(fixed)) {
    write(key, value);
  }

  log(`Writing ${Object.keys(derived).length} auto-injected value(s)...`);
  for (const [key, value] of Object.entries(derived)) {
    write(key, value);
  }

  run([
    "appconfig", "kv", "delete", "--endpoint", endpoint, "--auth-mode", "login",
    "--key", BOOTSTRAP_MARKER, "--yes", "--output", "none",
  ]);
  log(`App Configuration '${appConfigName}' initialized.`);
}
