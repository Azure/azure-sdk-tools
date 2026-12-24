import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { parseArgs } from "node:util";
import { buildAzdEnvironmentValues, loadEnvironmentSuite, parseAzdEnvironmentValues } from "../hooks/lib/env-suite.js";
import { reconcileHostedAgentRoles, reconcileResourceRoles } from "../hooks/lib/resource-roles.js";
import { isDirectExecution, parseEnvironmentName, runCli, runCommand, type CommandRunner } from "./lib/cli.js";

export function assignRoles(args: string[], run: CommandRunner = runCommand): void {
  const { values } = parseArgs({
    args,
    options: {
      environment: { type: "string" },
      layer: { type: "string", default: "all" },
      "agent-principal-id": { type: "string" },
      profile: { type: "string", default: "chat" },
      "deployment-principal-id": { type: "string" },
      "deployment-principal-type": { type: "string" },
    },
  });
  if (!values.environment) throw new Error("--environment is required.");
  const environment = parseEnvironmentName(values.environment);
  const layers = ["shared-resources", "agent", "frontend", "deployment", "developer"] as const;
  const layer = layers.find(layer => layer === values.layer);
  if (values.layer !== "all" && !layer) throw new Error(`Unknown role layer '${values.layer}'.`);
  if (!["chat", "primary", "candidate"].includes(values.profile)) throw new Error("Unknown hosted-agent access profile.");
  if (values.profile !== "chat" && !values["agent-principal-id"]) {
    throw new Error("--profile requires --agent-principal-id.");
  }
  if (values["agent-principal-id"] && values.layer !== "all") {
    throw new Error("Choose a resource layer or a hosted-agent principal, not both.");
  }
  if (values.layer === "deployment" && !values["deployment-principal-id"]?.trim()) {
    throw new Error("--layer deployment requires --deployment-principal-id.");
  }
  if (values.layer !== "deployment" && (values["deployment-principal-id"] !== undefined || values["deployment-principal-type"] !== undefined)) {
    throw new Error("Deployment principal options require --layer deployment; runtime assignments use provisioned identities.");
  }
  const directory = dirname(fileURLToPath(import.meta.url));
  const defaults = buildAzdEnvironmentValues(loadEnvironmentSuite(), environment);
  const stored = parseAzdEnvironmentValues(run("azd", [
    "env", "get-values", "--environment", environment,
  ], { cwd: resolve(directory, "../.."), capture: true }));
  if (!stored.AZURE_SUBSCRIPTION_ID || !stored.AZURE_RESOURCE_GROUP) {
    throw new Error("Saved azd environment must identify its subscription and resource group.");
  }
  const env: NodeJS.ProcessEnv = { ...process.env, ...defaults, ...stored, AZURE_ENV_NAME: environment };
  if (values["deployment-principal-id"]) {
    env.DEPLOYMENT_PRINCIPAL_ID = values["deployment-principal-id"];
    env.DEPLOYMENT_PRINCIPAL_TYPE = values["deployment-principal-type"] ?? "ServicePrincipal";
  }
  for (const key of ["AZURE_SUBSCRIPTION_ID", "AZURE_RESOURCE_GROUP"]) {
    if (env[key] !== defaults[key]) throw new Error(`Saved ${key} does not match the selected environment.`);
  }
  const subscription = run("az", ["account", "show", "--query", "id", "--output", "tsv"], { capture: true });
  if (subscription !== env.AZURE_SUBSCRIPTION_ID) {
    throw new Error(`Select Azure subscription '${env.AZURE_SUBSCRIPTION_ID}' before assigning roles.`);
  }
  if (values["agent-principal-id"]) {
    env.AGENT_PRINCIPAL_ID = values["agent-principal-id"];
    if (values.profile === "chat") reconcileHostedAgentRoles(env, run);
    else run("bash", [resolve(directory, "grant-agent-data-access.sh"), values.profile], { env });
    return;
  }
  for (const selected of layer ? [layer] : layers.slice(0, 3)) {
    reconcileResourceRoles(selected, env, run);
  }
}

if (isDirectExecution(import.meta.url)) runCli(() => assignRoles(process.argv.slice(2)));
