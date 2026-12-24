import { execSync } from "child_process";
import { isManagedApiConnection } from "./lib/managed-api-connection.js";
import { enforceProvisionGuard } from "./lib/provision-guard.js";

const subscriptionId = process.env.AZURE_SUBSCRIPTION_ID ?? "";
const resourceGroup = process.env.AZURE_RESOURCE_GROUP ?? "";

function log(message: string): void {
  console.log(`[logic-app:preprovision] ${message}`);
}

function errorText(error: unknown): string {
  if (error instanceof Error && "stderr" in error) {
    return String((error as Error & { stderr?: unknown }).stderr ?? error.message);
  }
  return error instanceof Error ? error.message : String(error);
}

function isMissingResource(error: unknown): boolean {
  return /ResourceGroupNotFound|ResourceNotFound|could not be found|was not found/i.test(errorText(error));
}

function setEnvironmentValue(name: string, value: boolean): void {
  const text = String(value);
  execSync(`azd env set ${name} ${text}`, { stdio: "inherit" });
  process.env[name] = text;
}

function preserveConnection(apiName: string, nameKey: string, createKey: string): boolean {
  let connectionName = process.env[nameKey]?.trim();
  if (!resourceGroup || !subscriptionId) {
    setEnvironmentValue(createKey, true);
    log(`${apiName} connection is not known yet; the first provision will create it.`);
    return false;
  }

  if (!connectionName) {
    try {
      const raw = execSync(
        `az resource list --resource-group "${resourceGroup}" ` +
          `--subscription "${subscriptionId}" --resource-type Microsoft.Web/connections ` +
          `--query "[].name" -o json`,
        { encoding: "utf8" },
      );
      const candidateNames = JSON.parse(raw) as string[];
      const names = candidateNames.filter((candidateName) => {
        try {
          const apiId = execSync(
            `az resource show --resource-type Microsoft.Web/connections ` +
              `--subscription "${subscriptionId}" -g "${resourceGroup}" ` +
              `-n "${candidateName}" --query "properties.api.id" -o tsv`,
            { encoding: "utf8", stdio: ["ignore", "pipe", "pipe"] },
          ).trim();
          return isManagedApiConnection(apiId, apiName);
        } catch (error) {
          if (!isMissingResource(error)) throw error;
          return false;
        }
      });
      if (names.length > 1) {
        throw new Error(`Multiple ${apiName} API connections found: ${names.join(", ")}`);
      }
      connectionName = names[0];
      if (connectionName) {
        execSync(`azd env set ${nameKey} "${connectionName}"`, { stdio: "inherit" });
        execSync(`azd env set ${nameKey}_OVERRIDE "${connectionName}"`, { stdio: "inherit" });
        process.env[nameKey] = connectionName;
        process.env[`${nameKey}_OVERRIDE`] = connectionName;
        log(`Discovered existing ${apiName} API connection '${connectionName}'.`);
      }
    } catch (error) {
      if (!isMissingResource(error)) throw error;
    }
  }

  if (!connectionName) {
    setEnvironmentValue(createKey, true);
    log(`No ${apiName} API connection exists; the first provision will create it.`);
    return false;
  }

  let status = "";
  try {
    status = execSync(
      `az resource show --resource-type Microsoft.Web/connections ` +
        `--subscription "${subscriptionId}" -g "${resourceGroup}" -n "${connectionName}" ` +
        `--query "properties.statuses[0].status" -o tsv`,
      { encoding: "utf8", stdio: ["ignore", "pipe", "pipe"] },
    ).trim();
  } catch (error) {
    if (!isMissingResource(error)) throw error;
  }

  const createConnection = status !== "Connected";
  setEnvironmentValue(createKey, createConnection);
  log(
    status === "Connected"
      ? `Preserving connected ${apiName} OAuth connection '${connectionName}'.`
      : `${apiName} connection status is '${status || "not-found"}'; Bicep will create or repair it.`,
  );
  return !createConnection;
}

try {
  enforceProvisionGuard();
  const teamsConnected = preserveConnection("teams", "TEAMS_CONNECTION_NAME", "CREATE_TEAMS_CONNECTION");
  const groupsConnected = preserveConnection(
    "office365groups", "OFFICE365_GROUPS_CONNECTION_NAME", "CREATE_OFFICE365_GROUPS_CONNECTION",
  );
  setEnvironmentValue("LOGIC_APP_WORKFLOW_ENABLED", teamsConnected && groupsConnected);
} catch (error) {
  console.error(`[logic-app:preprovision] FAILED: ${error instanceof Error ? error.message : error}`);
  process.exit(1);
}