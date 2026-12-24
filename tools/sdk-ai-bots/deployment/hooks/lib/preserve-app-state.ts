import { execFileSync } from "node:child_process";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";

type AppService = "frontend" | "agent-server";
type RunCommand = (command: string, args: string[]) => string;
const PROJECT_ROOT = resolve(dirname(fileURLToPath(import.meta.url)), "../../..");

const WEBJOB_KEYS = [
  "WEBSITES_ENABLE_APP_SERVICE_STORAGE",
  "WEBSITE_SKIP_RUNNING_KUDUAGENT",
  "WEBJOBS_IDLE_TIMEOUT",
  "SCM_COMMAND_IDLE_TIMEOUT",
];

export function preserveAppState(
  env: NodeJS.ProcessEnv,
  service: AppService,
  runCommand: RunCommand = (command, args) =>
    execFileSync(command, args, { encoding: "utf8", stdio: ["ignore", "pipe", "pipe"] }).trim(),
): void {
  const required = (key: string): string => {
    const value = env[key]?.trim();
    if (!value) throw new Error(`${key} is required to preserve existing ${service} configuration.`);
    return value;
  };
  const subscription = required("AZURE_SUBSCRIPTION_ID");
  const resourceGroup = required("AZURE_RESOURCE_GROUP");
  const environment = required("AZURE_ENV_NAME");
  const siteName = required(service === "frontend" ? "FRONTEND_SITE_NAME" : "AGENT_SERVER_SITE_NAME");
  const scope = ["--subscription", subscription, "--resource-group", resourceGroup, "--name", siteName];
  let linuxFxVersion: string;
  try {
    linuxFxVersion = runCommand("az", ["webapp", "config", "show", ...scope, "--query", "linuxFxVersion", "-o", "tsv"]);
  } catch (error) {
    const details = error instanceof Error && "stderr" in error
      ? String(error.stderr ?? error.message) : String(error);
    if (/\b(ResourceNotFound|ResourceGroupNotFound)\b/.test(details)) {
      console.log(`[preserve-app-state] ${siteName} does not exist; using first-provision inputs.`);
      return;
    }
    throw error;
  }
  if (!linuxFxVersion.startsWith("DOCKER|") || !linuxFxVersion.slice(7).trim()) {
    throw new Error(`Cannot preserve ${siteName}: expected an existing Docker image reference.`);
  }
  const values: Record<string, string> = {
    [service === "frontend" ? "SERVICE_FRONTEND_IMAGE_NAME" : "SERVICE_AGENT_SERVER_IMAGE_NAME"]:
      linuxFxVersion.slice(7).trim(),
  };
  if (service === "agent-server") {
    const siteId = `/subscriptions/${subscription}/resourceGroups/${resourceGroup}/providers/Microsoft.Web/sites/${siteName}`;
    const action = runCommand("az", [
      "resource", "show", "--ids", `${siteId}/config/authsettingsV2`, "--api-version", "2025-05-01",
      "--query", "properties.globalValidation.unauthenticatedClientAction", "-o", "tsv",
    ]);
    if (!["RedirectToLoginPage", "Return401", "Return403", "Return404", "AllowAnonymous"].includes(action)) {
      throw new Error(`Cannot preserve ${siteName}: invalid Easy Auth unauthenticated action.`);
    }
    const settings: unknown = JSON.parse(runCommand("az", [
      "webapp", "config", "appsettings", "list", ...scope, "--query",
      `[?${WEBJOB_KEYS.map(key => `name=='${key}'`).join(" || ")}].{name:name,value:value}`, "-o", "json",
    ]));
    if (!Array.isArray(settings)) throw new Error(`Invalid WebJob settings returned for ${siteName}.`);
    const webJobSettings: Record<string, string> = {};
    for (const setting of settings) {
      if (!setting || typeof setting !== "object" || typeof setting.name !== "string" ||
          !WEBJOB_KEYS.includes(setting.name) || typeof setting.value !== "string") {
        throw new Error(`Invalid WebJob setting returned for ${siteName}.`);
      }
      webJobSettings[setting.name] = setting.value;
    }
    values.AGENT_SERVER_UNAUTHENTICATED_CLIENT_ACTION = action;
    values.AGENT_SERVER_WEBJOB_APP_SETTINGS = JSON.stringify(webJobSettings);
  }
  for (const [key, value] of Object.entries(values)) {
    runCommand("azd", ["env", "set", key, value, "--environment", environment, "--cwd", PROJECT_ROOT]);
    env[key] = value;
    console.log(`[preserve-app-state] Preserved ${key} for ${siteName}.`);
  }
}
