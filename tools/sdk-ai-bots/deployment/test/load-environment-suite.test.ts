import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { parse } from "yaml";

import { buildAzdEnvironmentValues, loadEnvironmentSuite } from "../hooks/lib/env-suite.js";
import { resolveAgentTargetImage } from "../hooks/lib/resolve-agent-image.js";

const deploymentRoot = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const suite = loadEnvironmentSuite();
const template = parse(
  readFileSync(
    resolve(deploymentRoot, "pipelines/templates/load-environment-suite.yml"),
    "utf8",
  ),
);

function runLoader(environment: string, overrides: NodeJS.ProcessEnv = {}) {
  const script: string = template.steps[0].bash;
  const result = spawnSync(
    "bash",
    [
      "-c",
      script
        .replaceAll("${{ parameters.environment }}", environment)
        .replaceAll(
          "${{ parameters.suitePath }}",
          resolve(deploymentRoot, "infra/environments/environment-suite.yaml"),
        )
        .replaceAll(
          "${{ parameters.projectPath }}",
          resolve(deploymentRoot, "../azure.yaml"),
        ),
    ],
    {
      encoding: "utf8",
      env: { PATH: process.env.PATH, HOME: process.env.HOME, ...overrides },
    },
  );
  if (result.error) throw result.error;

  const escapes: Record<string, string> = {
    "%AZP25": "%",
    "%0A": "\n",
    "%0D": "\r",
  };
  const values = Object.fromEntries(
    [...result.stdout.matchAll(/^##vso\[task\.setvariable variable=([A-Z_0-9]+)\](.*)$/gm)]
      .map((match) => [
        match[1],
        match[2].replace(/%AZP25|%0A|%0D/g, (escape) => escapes[escape]),
      ]),
  );
  return { ...result, values };
}

function runHostedDeployment(environment: string, values: Record<string, string>) {
  const hosted = parse(readFileSync(
    resolve(deploymentRoot, "pipelines/templates/hosted-agent-deploy-steps.yml"), "utf8",
  ));
  const task = hosted.steps.find((step: { displayName?: string }) =>
    step.displayName === "Build, push, and deploy ${{ parameters.agentName }}");
  assert.ok(task);
  const directory = mkdtempSync(join(tmpdir(), "qabot-hosted-policy-"));
  const callsPath = join(directory, "calls.jsonl");
  writeFileSync(callsPath, "");
  const fakeCli = `#!${process.execPath}
const { appendFileSync } = require("node:fs");
const { basename } = require("node:path");
appendFileSync(process.env.AUDIT_CALLS, JSON.stringify({
  command: basename(process.argv[1]),
  args: process.argv.slice(2),
  policy: process.env.AI_FOUNDRY_RAI_POLICY_ID,
}) + "\\n");
`;
  for (const command of ["az", "python", "pip"]) {
    writeFileSync(join(directory, command), fakeCli, { mode: 0o700 });
  }
  const expand = (value: string): string => value
    .replaceAll("${{ parameters.agentName }}", "azure_mcp_server_agent")
    .replaceAll("${{ parameters.environment }}", environment)
    .replace(/\$\(([A-Z_0-9]+)\)/g, (macro, name: string) => values[name] ?? macro);
  const taskEnv = Object.fromEntries(Object.entries(task.env).map(([name, value]) => {
    assert.equal(typeof value, "string");
    return [name, expand(String(value))];
  }));
  try {
    const result = spawnSync("bash", ["-c", expand(task.inputs.inlineScript)], {
      cwd: directory,
      encoding: "utf8",
      env: {
        PATH: `${directory}:${process.env.PATH}`,
        HOME: process.env.HOME,
        AUDIT_CALLS: callsPath,
        PIP_INDEX_URL: "https://packages.example.test/simple",
        ...taskEnv,
      },
    });
    if (result.error) throw result.error;
    const calls: Array<{ command: string; args: string[]; policy?: string }> =
      readFileSync(callsPath, "utf8").trim().split("\n").filter(Boolean).map(line => JSON.parse(line));
    return { ...result, calls };
  } finally {
    rmSync(directory, { recursive: true, force: true });
  }
}

test("standalone hosted-agent deployment receives the environment's custom guardrail without seeding App Configuration", () => {
  for (const environment of ["dev", "prod"]) {
    const loaded = runLoader(environment);
    assert.equal(loaded.status, 0, loaded.stderr || loaded.stdout);
    assert.equal(loaded.values.AI_FOUNDRY_RAI_POLICY_ID, "azure-sdk-qa-bot-guardrail", environment);
    const deployed = runHostedDeployment(environment, loaded.values);
    assert.equal(deployed.status, 0, deployed.stderr || deployed.stdout);
    const call = deployed.calls.find(call =>
      call.command === "python" && call.args[0] === "scripts/deploy_hosted_agent.py");
    assert.ok(call);
    assert.equal(call.policy, loaded.values.AI_FOUNDRY_RAI_POLICY_ID, environment);
  }
});

test("missing or unresolved hosted-agent guardrails stop before installation and image deployment", () => {
  for (const policy of ["", "   ", "$(AI_FOUNDRY_RAI_POLICY_ID)"]) {
    const result = runHostedDeployment("dev", { AI_FOUNDRY_RAI_POLICY_ID: policy });
    assert.notEqual(result.status, 0, policy);
    assert.match(result.stdout, /AI_FOUNDRY_RAI_POLICY_ID/);
    assert.deepEqual(result.calls, []);
  }
});

test("pipeline guardrail overrides reach hosted-agent deployment unchanged", () => {
  const policy = "/subscriptions/test/resourceGroups/rg/providers/Microsoft.CognitiveServices/accounts/ai/raiPolicies/approved";
  const loaded = runLoader("dev", { AI_FOUNDRY_RAI_POLICY_ID: policy });
  assert.equal(loaded.status, 0, loaded.stderr || loaded.stdout);
  const result = runHostedDeployment("dev", loaded.values);
  assert.equal(result.status, 0, result.stderr || result.stdout);
  assert.equal(result.calls.find(call =>
    call.command === "python" && call.args[0] === "scripts/deploy_hosted_agent.py")?.policy, policy);
});

test("pipeline agent repositories resolve the same single-tag images as local deployment inputs", () => {
  for (const environment of ["dev", "preview", "prod"]) {
    const result = runLoader(environment);
    assert.equal(result.status, 0, result.stderr || result.stdout);
    const local = buildAzdEnvironmentValues(suite, environment);
    assert.equal(result.values.AGENT_IMAGE_REPOSITORY, local.AGENT_IMAGE_REPOSITORY, environment);
    assert.equal(resolveAgentTargetImage({
      ...result.values,
      AZURE_CONTAINER_REGISTRY_ENDPOINT: "registry.azurecr.io",
      AZD_IMAGE_TAG: "azd-deploy-7207299",
    }), `registry.azurecr.io/${local.AGENT_IMAGE_REPOSITORY}:azd-deploy-7207299`, environment);
    if (environment === "dev") {
      assert.equal(result.values.FRONTEND_IMAGE_REPOSITORY, local.FRONTEND_IMAGE_REPOSITORY);
      assert.equal(result.values.AGENT_SERVER_IMAGE_REPOSITORY, local.AGENT_SERVER_IMAGE_REPOSITORY);
    }
  }
});

test("preserves every JSON-valued dev Bicep override through pipeline logging", () => {
  const result = runLoader("dev");
  assert.equal(result.status, 0, result.stderr || result.stdout);
  const overrides = suite.environments.dev.bicepOverrides;
  assert.ok(overrides);

  for (const [name, value] of Object.entries(overrides)) {
    if (value.startsWith("{") || value.startsWith("[")) {
      assert.equal(result.values[name], value, name);
      assert.deepEqual(JSON.parse(result.values[name]), JSON.parse(value), name);
    }
  }
});

test("preserves scalar configuration in production", () => {
  const result = runLoader("prod");
  assert.equal(result.status, 0, result.stderr || result.stdout);
  assert.equal(result.values.MANAGE_AUTHORIZATION_RESOURCES, undefined);
  assert.equal(result.values.GPT_4_1_CAPACITY, "200");
  assert.equal(result.values.ALLOWED_BACKEND_HOSTS,
    new URL(suite.environments.prod.bicepOverrides!.SERVER_BASE_URL).hostname);
  const prod = suite.environments.prod;
  assert.equal(result.values.API_STEWARDSHIP_TEAMS_GROUP_ID, prod.apiStewardshipTeamsGroupId);
  assert.equal(result.values.API_STEWARDSHIP_TEAMS_CHANNEL_IDS, prod.apiStewardshipTeamsChannelIds.join(","));
  assert.equal(result.values.API_STEWARDSHIP_LOGIC_APP_WORKFLOW_NAME_OVERRIDE,
    prod.bicepOverrides?.API_STEWARDSHIP_LOGIC_APP_WORKFLOW_NAME);
});

test("loads preview's adopted resource names and backend registration into pipeline variables", () => {
  const result = runLoader("preview");
  assert.equal(result.status, 0, result.stderr || result.stdout);
  assert.equal(result.values.AZURE_SUBSCRIPTION_ID, "a18897a6-7e44-457d-9260-f2854c0aca42");
  assert.equal(result.values.AZURE_RESOURCE_GROUP, "azure-sdk-qa-bot-test");
  assert.equal(result.values.SERVER_APPLICATION_CLIENT_ID, "674414e1-152b-41ac-b0d2-763535edea6c");
  assert.equal(result.values.SERVER_APPLICATION_ID_URI, "api://azure-sdk-qa-bot-test");
  assert.equal(result.values.CONTAINER_REGISTRY_NAME_OVERRIDE, "azsdkqabottest");
  assert.equal(result.values.APP_CONFIG_NAME_OVERRIDE, "azuresdkqabot-preview-config");
  assert.equal(result.values.AGENT_SERVER_SITE_NAME_OVERRIDE, "azuresdkqabot-test-server");
  assert.equal(result.values.LOGIC_APP_WORKFLOW_NAME_OVERRIDE, "azuresdkqabot-test-logicapp");
  assert.equal(result.values.TEAMS_CONNECTION_NAME_OVERRIDE, "teams-preview");
  assert.equal(result.values.STORAGE_ACCOUNT_NAME_OVERRIDE, "azuresdkqabotteststorage");
  assert.equal(result.values.TEAMS_GROUP_ID, suite.environments.prod.teamsGroupId);
  assert.equal(result.values.TEAMS_CHANNEL_IDS, suite.environments.prod.teamsChannelIds.join(","));
  assert.equal(result.values.AZURE_MCP_TEAMS_GROUP_ID, suite.environments.prod.azureMcpTeamsGroupId);
  assert.equal(result.values.AZURE_MCP_TEAMS_CHANNEL_IDS, suite.environments.prod.azureMcpTeamsChannelIds.join(","));
  assert.equal(result.values.API_STEWARDSHIP_TEAMS_GROUP_ID, "");
  assert.equal(result.values.API_STEWARDSHIP_TEAMS_CHANNEL_IDS, "");
});

test("preserves multiline JSON and literal logging escape sequences in pipeline overrides", () => {
  const overrides = suite.environments.dev.bicepOverrides;
  assert.ok(overrides);
  const identities = JSON.stringify(
    JSON.parse(overrides.AI_RESOURCE_USER_ASSIGNED_IDENTITIES),
    null,
    "\t",
  ).replaceAll("\n", "\r\n");
  const policy = "policy%0A%0D%AZP25";
  const result = runLoader("dev", {
    AI_RESOURCE_USER_ASSIGNED_IDENTITIES: identities,
    MODEL_RAI_POLICY_NAME: policy,
  });

  assert.equal(result.status, 0, result.stderr || result.stdout);
  assert.equal(result.values.AI_RESOURCE_USER_ASSIGNED_IDENTITIES, identities);
  assert.equal(result.values.MODEL_RAI_POLICY_NAME, policy);
  assert.deepEqual(JSON.parse(result.values.AI_RESOURCE_USER_ASSIGNED_IDENTITIES), JSON.parse(identities));
});

test("still rejects conflicting canonical and alias pipeline overrides", () => {
  const result = runLoader("dev", {
    AI_RESOURCE_NAME: "first-resource",
    AI_RESOURCE_NAME_OVERRIDE: "second-resource",
  });

  assert.notEqual(result.status, 0);
  assert.match(result.stdout, /Conflicting pipeline overrides/);
});
