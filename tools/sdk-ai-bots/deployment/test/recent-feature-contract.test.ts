import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { existsSync, readFileSync } from "node:fs";
import test from "node:test";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { parse } from "yaml";

const deploymentRoot = resolve(dirname(fileURLToPath(import.meta.url)), "..");

function read(relativePath: string): string {
  return readFileSync(resolve(deploymentRoot, relativePath), "utf8");
}

function compileLayerParameters(layer: string, env: NodeJS.ProcessEnv) {
  const compiled = JSON.parse(execFileSync("az", [
    "bicep", "build-params", "--file", resolve(deploymentRoot, `infra/layers/${layer}/main.bicepparam`), "--stdout",
  ], {
    encoding: "utf8",
    env: {
      PATH: process.env.PATH, HOME: process.env.HOME, AZURE_CONFIG_DIR: process.env.AZURE_CONFIG_DIR,
      AZURE_BICEP_CHECK_VERSION: "false", ...env,
    },
  }));
  return JSON.parse(compiled.parametersJson).parameters;
}

test("provisions the chatbot evolution and feedback containers", () => {
  const bicep = read("infra/layers/shared-resources/main.bicep");

  assert.match(bicep, /name: 'qa-records'/);
  assert.match(bicep, /name: 'feedback-records'/);
  assert.equal((bicep.match(/paths:\s*\[\s*'\/tenant_id'/g) ?? []).length, 3);
  assert.match(bicep, /paths:\s*\[\s*'\/tenant_id'/);
});

test("adopts the existing dev infrastructure contract without losing live state", () => {
  const suite = parse(read("infra/environments/environment-suite.yaml"));
  const dev = suite.environments.dev.bicepOverrides;
  const prod = suite.environments.prod.bicepOverrides;
  const shared = read("infra/layers/shared-resources/main.bicep");
  const agent = read("infra/layers/agent/main.bicep");
  const frontendParameters = read("infra/layers/frontend/main.bicepparam");
  const agentServerParameters = read("infra/layers/agent-server/main.bicepparam");

  assert.equal(dev.SEARCH_KNOWLEDGE_RETRIEVAL, "standard");
  assert.deepEqual(JSON.parse(dev.COSMOS_CAPABILITIES), [
    { name: "EnableServerless" },
    { name: "EnableNoSQLVectorSearch" },
  ]);
  assert.equal(Object.keys(JSON.parse(dev.CONTAINER_REGISTRY_USER_ASSIGNED_IDENTITIES)).length, 2);
  assert.equal(dev.CONTAINER_REGISTRY_IS_EXISTING, "true");
  assert.equal(Object.keys(JSON.parse(dev.SEARCH_USER_ASSIGNED_IDENTITIES)).length, 1);
  assert.equal(Object.keys(JSON.parse(dev.AI_RESOURCE_USER_ASSIGNED_IDENTITIES)).length, 1);
  assert.equal(dev.GPT_4_1_SKU_NAME, "Standard");
  assert.equal(dev.GPT_4_1_CAPACITY, "400");
  assert.equal(dev.GPT_5_1_CAPACITY, "2000");
  assert.equal(dev.GPT_5_MINI_CAPACITY, "150");
  assert.equal(dev.TEXT_EMBEDDING_3_SMALL_CAPACITY, "120");
  assert.equal(dev.AGENT_LOG_RETENTION_IN_DAYS, "365");
  assert.equal(prod.AGENT_LOG_WORKSPACE_NAME, "azuresdkqabot-log");
  assert.equal(prod.GPT_4_1_CAPACITY, "200");

  assert.match(shared, /capabilities: cosmosCapabilities/);
  assert.match(shared, /knowledgeRetrieval: searchKnowledgeRetrieval/);
  assert.match(shared, /type: empty\(searchUserAssignedIdentities\) \? 'SystemAssigned'/);
  assert.match(shared, /type: empty\(containerRegistryUserAssignedIdentities\) \? 'None'/);
  assert.match(shared, /resource existingRegistry .* existing = if \(containerRegistryIsExisting\)/);
  for (const partitionKey of [
    "/mapping_key",
    "/conversation_partition",
    "/tenant_id",
    "/sourceChannelId",
  ]) {
    assert.match(shared, new RegExp(`'${partitionKey}'`));
  }
  assert.match(shared, /vectorEmbeddingPolicy/);
  assert.match(agent, /userAssignedIdentities: aiResourceUserAssignedIdentities/);
  assert.match(agent, /raiPolicyName: modelRaiPolicyName/g);
  assert.match(agent, /capacity: gpt51Capacity/);
  assert.match(agent, /retentionInDays: agentLogRetentionInDays/);
  assert.match(agent, /resource appInsightsConnection[\s\S]*?name: component\.name/);
  for (const parameters of [frontendParameters, agentServerParameters]) {
    assert.match(parameters, /AZURE_CONTAINER_REGISTRY_ENDPOINT/);
  }
  assert.match(frontendParameters, /SERVICE_FRONTEND_IMAGE_NAME/);
  assert.match(agentServerParameters, /SERVICE_AGENT_SERVER_IMAGE_NAME/);
  assert.match(
    read("infra/layers/frontend/main.bicep"),
    /Microsoft\.Azure\.Monitor\.WebtestLocationAvailabilityCriteria/,
  );
});

test("deploys the Azure MCP Server agent and its Teams-group workflow", () => {
  const suite = parse(read("infra/environments/environment-suite.yaml"));
  const logicApp = read("infra/layers/logic-app/main.bicep");
  const frontendPostdeploy = read("hooks/frontend-postdeploy.ts");
  const grantAgentAccess = read("scripts/grant-agent-data-access.sh");
  const hostedAgent = read("pipelines/templates/hosted-agent-deploy-steps.yml");
  const fullStack = read("pipelines/templates/deploy-stage.yml");
  const azureMcpStage = read("pipelines/templates/azure-mcp-agent-deploy-stage.yml");
  const targeted = read("pipelines/templates/provision-and-deploy-component.yml");
  const devChannels = read("config/dev/channel.yaml");

  assert.match(hostedAgent, /values: \[chat_agent, azure_mcp_server_agent, chatbot_evolution_agent\]/);
  assert.match(hostedAgent, /AZURE_MCP_SERVER_AGENT_VERSION/);
  assert.doesNotMatch(hostedAgent, /grant-agent-data-access\.sh|reconcile-resource-roles\.ts/);
  assert.doesNotThrow(() => parse(azureMcpStage));
  assert.match(fullStack, /azure-mcp-agent-deploy-stage\.yml/);
  assert.ok(
    fullStack.indexOf("stageName: DeployAgent") <
      fullStack.indexOf("azure-mcp-agent-deploy-stage.yml"),
  );
  assert.match(
    fullStack,
    /stageName: DeployAgentServer[\s\S]*?dependsOn: DeployAzureMcpServerAgent/,
  );
  assert.match(
    targeted,
    /eq\(parameters\.component, 'agent'\)[\s\S]*?azure-mcp-agent-deploy-stage\.yml/,
  );
  assert.match(logicApp, /resource azureMcpWorkflow /);
  assert.match(logicApp, /resource azureMcpMetricAlert /);
  assert.match(logicApp, /azureMcpTeamsGroupId/);
  assert.match(frontendPostdeploy, /AZURE_MCP_TEAMS_GROUP_ID/);
  assert.match(grantAgentAccess, /properties\.enableRbacAuthorization/);
  assert.match(grantAgentAccess, /permissions\.keys\[\]/);
  assert.equal(
    suite.environments.prod.azureMcpTeamsGroupId,
    "256e3336-e328-4683-a24a-7a36c8a123fc",
  );
  assert.deepEqual(suite.environments.prod.azureMcpTeamsChannelIds, [
    "19:Jwo_T5Rls-7KVRFup69ij9R4CoBCqtVuV3_TC7JwfRM1@thread.tacv2",
  ]);
  assert.match(devChannels, /tenant: azure_mcp_server/);
});

test("uses each environment's frontend identity as the Logic App token audience", () => {
  for (const [environment, upstream] of [["dev", "dev"], ["preview", "test"], ["prod", "prod"]]) {
    const expected = JSON.parse(read(
      `../azure-sdk-qa-bot-agent/pipelines/logicapp/parameters.azure_sdk.${upstream}.json`,
    )).parameters.botAudience.value;
    const parameters = compileLayerParameters("logic-app", { BOT_ID: expected });
    assert.equal(parameters.botAudience.value, expected, environment);
  }
});

test("reprovisioning keeps running images even when their registry differs from the build registry", () => {
  for (const [layer, key] of [
    ["frontend", "SERVICE_FRONTEND_IMAGE_NAME"],
    ["agent-server", "SERVICE_AGENT_SERVER_IMAGE_NAME"],
  ]) {
    const image = `shared.azurecr.io/${layer}:running`;
    const parameters = compileLayerParameters(layer, {
      AZURE_CONTAINER_REGISTRY_ENDPOINT: "build.azurecr.io",
      [key]: image,
    });
    assert.equal(parameters.containerImage.value, image, layer);
  }
});

test("keeps all environment listener subscriptions aligned with the upstream Logic Apps", () => {
  const suite = parse(read("infra/environments/environment-suite.yaml"));
  assert.match(read("infra/layers/logic-app/main.bicepparam"), /param azureMcpTeamsChannelIds = empty\(azureMcpChannelIds\) \? \[\] : split\(azureMcpChannelIds, ','\)/);
  for (const [environment, upstream] of [["dev", "dev"], ["preview", "prod"], ["prod", "prod"]]) {
    const parameters = JSON.parse(read(
      `../azure-sdk-qa-bot-agent/pipelines/logicapp/parameters.azure_sdk.${upstream}.json`,
    )).parameters;
    assert.equal(suite.environments[environment].teamsGroupId, parameters.teamsGroupId.value);
    assert.deepEqual(suite.environments[environment].teamsChannelIds, parameters.teamsChannelIds.value);
    if (environment === "dev") {
      assert.equal(suite.environments[environment].azureMcpTeamsGroupId, "");
      assert.deepEqual(suite.environments[environment].azureMcpTeamsChannelIds, []);
    } else {
      const mcpParameters = JSON.parse(read(
        "../azure-sdk-qa-bot-agent/pipelines/logicapp/parameters.azure_mcp_server.prod.json",
      )).parameters;
      assert.equal(suite.environments[environment].azureMcpTeamsGroupId, mcpParameters.teamsGroupId.value);
      assert.deepEqual(suite.environments[environment].azureMcpTeamsChannelIds, mcpParameters.teamsChannelIds.value);
    }
  }
});

test("mirrors SDK and MCP production routes in preview without adopting production backend resources", () => {
  const prodChannels = parse(read("config/prod/channel.yaml"));
  const prodTenants = parse(read("config/prod/tenant.yaml"));
  const isPreviewRoute = ({ tenant }: { tenant: string }) => tenant !== "api_stewardship_board_qa_bot";
  assert.deepEqual(parse(read("config/preview/channel.yaml")), {
    ...prodChannels, channels: prodChannels.channels.filter(isPreviewRoute),
  });
  assert.deepEqual(parse(read("config/preview/tenant.yaml")), {
    tenants: prodTenants.tenants.filter(isPreviewRoute),
  });
  const suite = parse(read("infra/environments/environment-suite.yaml"));
  const preview = suite.environments.preview;
  assert.notEqual(preview.resourceGroupPrefix, suite.environments.prod.resourceGroupPrefix);
  assert.notEqual(preview.bicepOverrides.SERVER_BASE_URL, suite.environments.prod.bicepOverrides.SERVER_BASE_URL);
  assert.equal(preview.bicepOverrides.SERVER_BASE_URL, "https://azuresdkqabot-test-server-cbdbh2gva6h7hrfr.westus2-01.azurewebsites.net");
  assert.equal(preview.bicepOverrides.TEAMS_CONNECTION_NAME, "teams-preview");
});

test("keeps Stewardship on the dev SDK listener and a consent-gated production listener", () => {
  const suite = parse(read("infra/environments/environment-suite.yaml"));
  const upstream = JSON.parse(read(
    "../azure-sdk-qa-bot-agent/pipelines/logicapp/parameters.api_stewardship_board.prod.json",
  )).parameters;
  const tenant = "api_stewardship_board_qa_bot";
  const devChannel = "19:17b23ff1d5d54cc293dcf673d32a5b7f@thread.tacv2";
  assert.ok(suite.environments.dev.teamsChannelIds.includes(devChannel));
  for (const env of ["dev", "preview"]) {
    assert.equal(suite.environments[env].apiStewardshipTeamsGroupId, "");
    assert.deepEqual(suite.environments[env].apiStewardshipTeamsChannelIds, []);
  }
  const prod = suite.environments.prod;
  assert.equal(prod.apiStewardshipTeamsGroupId, upstream.teamsGroupId.value);
  assert.deepEqual(prod.apiStewardshipTeamsChannelIds, upstream.teamsChannelIds.value);
  assert.equal(prod.bicepOverrides.API_STEWARDSHIP_LOGIC_APP_WORKFLOW_NAME, upstream.logicAppName.value);
  for (const [env, expected] of [["dev", [devChannel]], ["prod", upstream.teamsChannelIds.value]]) {
    const config = parse(read(`config/${env}/channel.yaml`));
    const routes = config.channels.filter((route: { tenant: string }) => route.tenant === tenant);
    assert.deepEqual(routes.map((route: { id: string }) => route.id), expected);
    assert.ok(routes.every((route: { endpoint: string }) => route.endpoint === "${SERVER_BASE_URL}"));
  }
  const logicApp = read("infra/layers/logic-app/main.bicep");
  assert.match(logicApp, /resource apiStewardshipWorkflow [^\n]+if \(deployApiStewardshipWorkflow\) \{[\s\S]*?state: workflowEnabled \? 'Enabled' : 'Disabled'/);
  assert.match(logicApp, /resource apiStewardshipMetricAlert [^\n]+if \(deployApiStewardshipWorkflow\) \{[\s\S]*?scopes: \[apiStewardshipWorkflow!\.id\]/);
  assert.match(read("hooks/frontend-postdeploy.ts"), /\[primaryTeamId, azureMcpTeamId, apiStewardshipTeamId\]/);
});

test("enables branch routing only for dev and tags native and standalone agent deployments", () => {
  const suite = parse(read("infra/environments/environment-suite.yaml"));
  for (const environment of ["dev", "preview", "prod"]) {
    assert.equal(
      suite.environments[environment].bicepOverrides.ENABLE_AI_FOUNDRY_AGENT_ROUTING,
      environment === "dev" ? "true" : "false",
    );
  }
  assert.match(read("infra/layers/agent-server/main.bicep"), /name: 'ENABLE_AI_FOUNDRY_AGENT_ROUTING'\s+value: string\(enableAgentRouting\)/);
  assert.match(read("infra/layers/agent-server/main.bicepparam"), /param enableAgentRouting = readEnvironmentVariable\('ENABLE_AI_FOUNDRY_AGENT_ROUTING', 'false'\) == 'true'/);
  assert.match(read("pipelines/templates/hosted-agent-deploy-steps.yml"), /ENABLE_AI_FOUNDRY_AGENT_ROUTING: \$\(ENABLE_AI_FOUNDRY_AGENT_ROUTING\)/);
  const nativeHook = read("hooks/agent-postdeploy.ts");
  assert.match(nativeHook, /agentVersionMetadata\(process\.env, latest\.metadata\)/);
  assert.match(nativeHook, /latest\.metadata\?\.branchname === metadata\.branchname/);
  assert.match(nativeHook, /metadata: \{\s+\.\.\.metadata,/);
});

test("deploys application services according to runtime dependencies", () => {
  const orchestrator = read("pipelines/orchestrators/qa-bot-deploy.yml");
  const stages = read("pipelines/templates/deploy-stage.yml");
  assert.doesNotThrow(() => parse(stages));

  const stageInvocation = (stageName: string): string => {
    const start = stages.indexOf(`stageName: ${stageName}`);
    assert.notEqual(start, -1, `${stageName} stage is missing`);
    const next = stages.indexOf("\n    - ", start);
    return stages.slice(start, next === -1 ? undefined : next);
  };

  const agent = stageInvocation("DeployAgent");
  const agentServer = stageInvocation("DeployAgentServer");
  const frontend = stageInvocation("DeployFrontend");

  assert.match(agent, /dependsOn: \$\{\{ parameters\.dependsOn \}\}/);
  assert.match(agentServer, /dependsOn: DeployAzureMcpServerAgent/);
  assert.match(stages, /stage: VerifyAgentServer[\s\S]*?dependsOn: DeployAgentServer/);
  assert.match(stages, /template: .*\/smoke-test\.yml/);
  assert.match(stages, /appName: '\$\(AGENT_SERVER_SITE_NAME\)'/);
  assert.match(stages, /healthPath: '\$\(AGENT_SERVER_HEALTH_PATH\)'/);
  assert.match(stages, /easyAuthAudience: '\$\(SERVER_APPLICATION_ID_URI\)'/);
  assert.match(stages, /evolution-agent-deploy-stage\.yml[\s\S]*?dependsOn: DeployAgent/);
  assert.doesNotMatch(stages, /DeployKnowledgeSync|knowledge-sync-deploy-stage/);
  assert.match(frontend, /dependsOn: VerifyAgentServer/);
  assert.doesNotMatch(frontend, /dependsOn: DeployEvolutionAgent/);
  assert.doesNotMatch(`${orchestrator}\n${stages}`, /function-app|DeployFunctionApp/);
  assert.doesNotMatch(`${orchestrator}\n${stages}`, /stabilizationSeconds|\bsleep\b/);
});

test("uses one approved provisioning sequence for full-stack and infrastructure-only runs", () => {
  const orchestrator = parse(read("pipelines/orchestrators/qa-bot-deploy.yml"));
  const branches = orchestrator.extends.parameters.stages;
  for (const layer of ["shared-resources", "logic-app"]) {
    const branch = branches.find((entry: Record<string, unknown>) =>
      Object.hasOwn(entry, `\${{ if eq(parameters.component, '${layer}') }}`),
    );
    const invocations = branch[`\${{ if eq(parameters.component, '${layer}') }}`];
    assert.equal(invocations.length, 1);
    assert.match(invocations[0].template, /\/provision-with-approval\.yml$/);
    assert.equal(invocations[0].parameters.layer, layer);
    assert.equal(invocations[0].parameters.scope, `${layer} layer`);
    if (layer === "logic-app") {
      assert.equal(invocations[0].parameters.dependencyLayers, "shared-resources,frontend,agent-server");
    }
  }
  const sequence = parse(read("pipelines/templates/provision-with-approval.yml")).stages;
  assert.equal(sequence.length, 3);
  assert.equal(sequence[0].parameters.runValidateAndPreview, true);
  assert.equal(sequence[0].parameters.runProvision, false);
  assert.equal(sequence[1].parameters.dependsOn, "Preflight");
  assert.equal(sequence[2].parameters.dependsOn, "ApproveProvisioning");
  assert.equal(sequence[2].parameters.runProvision, true);
  const stage = read("pipelines/templates/provision-stage.yml");
  assert.match(stage, /parameters\.runProvision, or\(eq\(parameters\.layer, ''\), eq\(parameters\.layer, 'logic-app'\)\)/);
  assert.match(stage, /logic-app-consent-jobs\.yml/);
  assert.match(read("pipelines/templates/approval-stage.yml"), /\.AzdProvision\.outputs\['PublishPreflightResult\.previewResult'\]/);
});

test("exports the deployment principal for targeted layer provisioning", () => {
  const auth = read("pipelines/templates/azd-auth.yml");

  assert.match(auth, /variable=DEPLOYMENT_PRINCIPAL_ID/);
  assert.match(auth, /variable=DEPLOYMENT_PRINCIPAL_TYPE]ServicePrincipal/);
});

test("keeps dev developer roles separate from the deployment principal", () => {
  const suite = read("infra/environments/environment-suite.yaml");
  const preprovision = read("hooks/preprovision.ts");
  const seedAppConfig = read("hooks/lib/seed-app-config.ts");
  const dev = suite.match(/\n    dev:\n([\s\S]*?)\n    preview:/)?.[1] ?? "";

  assert.match(dev, /DEVELOPER_PRINCIPAL_ID: '2efb50ed-0ca9-4cf1-b43b-9b31a87e08f5'/);
  assert.match(dev, /DEVELOPER_PRINCIPAL_TYPE: 'Group'/);
  assert.doesNotMatch(preprovision, /"env", "set", "DEVELOPER_PRINCIPAL_ID"/);
  assert.doesNotMatch(seedAppConfig, /DEPLOYMENT_PRINCIPAL_ID.*\|\|.*DEVELOPER_PRINCIPAL_ID/s);
  assert.doesNotMatch(read("hooks/lib/resource-roles.ts"), /DEPLOYMENT_PRINCIPAL_ID[^\n]*\|\|[^\n]*DEVELOPER_PRINCIPAL_ID/);
});

test("targets the existing shared dev environment", () => {
  const suite = parse(read("infra/environments/environment-suite.yaml"));
  const dev = suite.environments.dev;
  const serviceConnections = read("pipelines/templates/service-connection.yml");

  assert.equal(dev.subscriptionId, "a18897a6-7e44-457d-9260-f2854c0aca42");
  assert.equal(dev.resourceGroupPrefix, "azure-sdk-qa-bot-dev");
  assert.equal(dev.location, "westus2");
  assert.equal(dev.aiLocation, "swedencentral");
  assert.equal(dev.appConfigName, "azuresdkqabot-dev-config");
  assert.equal(dev.containerRegistryName, "azuresdkqabotdevcontainer");
  assert.equal(dev.frontendSiteName, "azsdkqabotdev");
  assert.equal(dev.agentServerSiteName, "azuresdkqabot-dev-server");
  assert.equal(dev.bicepOverrides.MANAGED_IDENTITY_NAME, "azuresdkqabot-dev-identity");
  assert.equal(dev.bicepOverrides.AI_RESOURCE_NAME, "azuresdkqabot-dev-ai-resource");
  assert.equal(dev.bicepOverrides.AI_PROJECT_NAME, "azuresdkqabot-ai");
  assert.match(
    serviceConnections,
    /eq\(parameters\.environment, 'dev'\)\s*\}\}:\s*\n\s*value: azuresdkqabot-dev/,
  );
});

test("selects environment service connections at template expansion time", () => {
  const template = parse(read("pipelines/templates/service-connection.yml"));

  assert.deepEqual(template.parameters[0].values, ["dev", "preview", "prod"]);
  assert.deepEqual(template.variables, [
    {
      name: "AZURE_SERVICE_CONNECTION",
      "${{ if eq(parameters.environment, 'dev') }}": { value: "azuresdkqabot-dev" },
      "${{ elseif eq(parameters.environment, 'prod') }}": { value: "azuresdkqabot" },
      "${{ else }}": { value: "azuresdkqabot-preview" },
    },
    {
      "${{ if eq(parameters.environment, 'prod') }}": [
        { name: "CANDIDATE_AZURE_SERVICE_CONNECTION", value: "azuresdkqabot-dev" },
      ],
    },
  ]);
});

test("keeps backend authentication pipeline-owned without the deselected qa-bot-dev identity", () => {
  const suite = parse(read("infra/environments/environment-suite.yaml"));
  const backend = read("infra/layers/agent-server/main.bicep");
  const adapter = read("infra/layers/agent-server/main.bicepparam");

  assert.equal(suite.environments.dev.bicepOverrides.AGENT_SERVER_ALLOWED_CLIENT_IDS, undefined);
  assert.equal(suite.environments.prod.bicepOverrides.AGENT_SERVER_ALLOWED_CLIENT_IDS, undefined);
  assert.equal(suite.environments.preview.bicepOverrides.AGENT_SERVER_ALLOWED_CLIENT_IDS, undefined);
  assert.match(backend, /allowedApplications: union\(\[[\s\S]*?managedIdentityClientId[\s\S]*?frontendIdentityClientId[\s\S]*?azureCliClientId[\s\S]*?\], allowedCallerApplicationIds\)/);
  assert.match(adapter, /json\(readEnvironmentVariable\('AGENT_SERVER_ALLOWED_CLIENT_IDS', '\[\]'\)\)/);
  assert.equal(existsSync(resolve(deploymentRoot, "scripts/qa-bot-dev-bootstrap.sh")), false);
});

test("reports the selected image version before each azd deployment", () => {
  const orchestrator = read("pipelines/orchestrators/qa-bot-deploy.yml");
  const fullStack = read("pipelines/templates/deploy-stage.yml");
  const targeted = read("pipelines/templates/provision-and-deploy-component.yml");
  const component = read("pipelines/templates/component-deploy-stage.yml");
  const deploy = read("pipelines/templates/azd-deploy.yml");
  const evolution = read("pipelines/templates/evolution-agent-deploy-stage.yml");
  const hostedAgent = read("pipelines/templates/hosted-agent-deploy-steps.yml");
  const showVersionPosition = deploy.indexOf("displayName: 'Show image version'");
  const deployPosition = deploy.indexOf("displayName: 'azd deploy");

  assert.notEqual(showVersionPosition, -1);
  assert.notEqual(deployPosition, -1);
  assert.ok(showVersionPosition < deployPosition);
  assert.match(orchestrator, /- name: imageTag/);
  assert.match(orchestrator, /displayName: Image tag override \(optional\)/);
  assert.match(orchestrator, /default: auto/);
  for (const template of [orchestrator, fullStack, targeted, component, evolution, deploy, hostedAgent]) {
    assert.match(template, /- name: imageTag[\s\S]*?default: auto/);
  }
  for (const template of [orchestrator, fullStack, targeted, component, evolution]) {
    assert.match(template, /imageTag: \$\{\{ parameters\.imageTag \}\}/);
  }
  assert.match(deploy, /REQUESTED_IMAGE_TAG/);
  assert.match(deploy, /REQUESTED_IMAGE_TAG" = "auto"/);
  assert.match(deploy, /variable=AZD_IMAGE_TAG/);
  assert.match(deploy, /azd env set AZD_IMAGE_TAG/);
  assert.match(hostedAgent, /REQUESTED_IMAGE_TAG" = "auto"/);
  assert.match(hostedAgent, /--tag '\$\(AZD_IMAGE_TAG\)'/);
});

test("deploys the image tag selected by the pipeline", () => {
  const project = read("../azure.yaml");
  const localSync = read("scripts/sync-env-suite.ts");
  const frontend = project.match(/\n    frontend:\n([\s\S]*?)\ninfra:/)?.[1] ?? "";
  const agentServer = project.match(/\n    agent-server:\n([\s\S]*?)\n    frontend:/)?.[1] ?? "";

  assert.equal((project.match(/tag: \$\{AZD_IMAGE_TAG\}/g) ?? []).length, 3);
  assert.doesNotMatch(agentServer, /resourceName:/);
  assert.match(frontend, /language: docker/);
  assert.match(frontend, /image: azure-sdk-qa-bot/);
  assert.match(frontend, /remoteBuild: true/);
  assert.doesNotMatch(frontend, /predeploy:/);
  assert.doesNotMatch(project, /function-app|azure-sdk-qa-bot-function/);
  for (const path of ["Dockerfile", "src/services/StorageService.ts", "tsconfig.json", "scripts/tsconfig.json"]) {
    assert.equal(existsSync(resolve(deploymentRoot, "../azure-sdk-qa-bot-function", path)), false);
  }
  assert.match(localSync, /buildAzdEnvironmentValues/);
});

test("pins the CLI and every required stable extension", () => {
  const project = parse(read("../azure.yaml"));

  assert.equal(project.requiredVersions.azd, "=1.37.3");
  const installer = read("scripts/install-azd-extensions.sh");
  for (const dependency of ["azure.ai.agents", "azure.ai.inspector", "azure.ai.projects", "azure.ai.connections", "azure.ai.toolboxes"]) {
    assert.equal(project.requiredVersions.extensions[dependency], "=1.0.0");
    assert.match(installer, new RegExp(dependency.replaceAll(".", "\\.")));
  }
});

test("uses a direct GA hosted-agent definition without the legacy config block", () => {
  const agent = parse(read("../azure.yaml")).services.agent;

  assert.equal(Object.hasOwn(agent, "config"), false);
  assert.equal(agent.kind, "hosted");
  assert.deepEqual(agent.container.resources, { cpu: "1", memory: "2Gi" });
});

test("pipeline tooling uses a job-local pinned CLI and shares its extension profile", () => {
  const template = parse(read("pipelines/templates/azd-auth.yml"));
  const install = template.steps[0];
  assert.equal(install.env.AZD_INSTALL_DIRECTORY, "$(Agent.TempDirectory)/sdk-ai-bots-azd-bin");
  assert.equal(install.env.AZD_CONFIG_DIR, "$(Agent.TempDirectory)/sdk-ai-bots-azd-profile");
  assert.match(install.bash, /install-pipeline-azd\.sh/);
  assert.match(install.bash, /export PATH="\$AZD_INSTALL_DIRECTORY:\$PATH"/);
  assert.match(install.bash, /task\.setvariable variable=AZD_CONFIG_DIR/);
  assert.match(install.bash, /install-azd-extensions\.sh" "\$PROJECT"/);
  assert.doesNotMatch(install.bash, /command -v azd|install-azd\.sh \| bash/);
});
test("exports the Foundry project ID required by the agent extension", () => {
  const agent = read("infra/layers/agent/main.bicep");

  assert.match(agent, /output AZURE_AI_PROJECT_ID string = project\.id/);
});

test("runs hooks with the package-local TypeScript runtime", () => {
  const project = read("../azure.yaml");

  assert.doesNotMatch(project, /npx(?: --yes)? tsx/);
  assert.equal(
    (project.match(/\.\/node_modules\/\.bin\/tsx/g) ?? []).length,
    10,
  );
});

test("requires existing resource groups and deploys only resource-group-scoped layers", () => {
  const project = parse(read("../azure.yaml"));
  const names = ["shared-resources", "agent", "frontend", "agent-server", "logic-app"];
  assert.deepEqual(project.infra.layers.map((layer: { name: string }) => layer.name), names);
  assert.match(project.infra.layers[0].hooks.preprovision.run, /hooks\/preprovision\.ts/);
  for (const layer of project.infra.layers) {
    assert.ok((layer.dependsOn ?? []).every((name: string) => names.includes(name)));
    assert.match(read(`infra/layers/${layer.name}/main.bicep`), /targetScope = 'resourceGroup'/);
  }
  assert.equal(existsSync(resolve(deploymentRoot, "infra/layers/resource-group/main.bicep")), false);
  const pipeline = read("pipelines/templates/azd-provision.yml");
  const orchestrator = read("pipelines/orchestrators/qa-bot-deploy.yml");
  assert.equal(existsSync(resolve(deploymentRoot, "pipelines/templates/layer-provision-stage.yml")), false);
  assert.doesNotMatch(`${pipeline}\n${orchestrator}`, /resource-group|provisionResourceGroup/);
  const guard = pipeline.indexOf("./node_modules/.bin/tsx hooks/layer-preprovision.ts");
  assert.notEqual(guard, -1);
  assert.ok(guard < pipeline.indexOf("azd env select"));
  assert.ok(guard < pipeline.indexOf('azd provision "$TARGET_LAYER"'));
});

test("builds frontend TypeScript inside the native container context", () => {
  const dockerfile = read("../azure-sdk-qa-bot/Dockerfile");
  const dockerignore = read("../azure-sdk-qa-bot/.dockerignore");

  const stages = dockerfile.split(/^FROM /m).slice(1);
  assert.equal(stages.length, 2);
  assert.match(stages[0], /nodejs:24 AS build/);
  assert.match(stages[0], /RUN npm ci\s/);
  assert.match(stages[0], /RUN npm run build/);
  assert.match(stages[1], /nodejs:24/);
  assert.match(stages[1], /COPY --from=build --chown=appuser:appuser \/app\/lib \.\/lib/);
  assert.match(stages[1], /RUN npm ci --omit=dev/);
  assert.doesNotMatch(stages[1], /COPY --from=build .*node_modules/);
  assert.doesNotMatch(dockerignore, /^src$/m);
  assert.doesNotMatch(dockerignore, /^\*\.ts$/m);
  assert.doesNotMatch(dockerignore, /^tsconfig\.json$/m);
});

test("keeps every backend Docker COPY source in the explicit build-context allowlist", () => {
  const project = "../azure-sdk-qa-bot-agent";
  const dockerfile = read(`${project}/Dockerfile`);
  const inclusions = new Set(read(`${project}/.dockerignore`).split(/\r?\n/));
  const sources = [...dockerfile.matchAll(/^COPY\s+(\S+)\s+\S+\s*$/gm)].map(match => match[1]);
  assert.ok(sources.length > 0);
  for (const source of sources) {
    assert.ok(existsSync(resolve(deploymentRoot, project, source)), `Missing COPY source: ${source}`);
    assert.ok(inclusions.has(`!${source}`), `Docker context excludes COPY source: ${source}`);
  }
});

test("layer inputs consume only upstream outputs in the full provisioning graph", () => {
  const layers: Array<{ name: string; path: string; dependsOn?: string[] }> =
    parse(read("../azure.yaml")).infra.layers;
  const sources = layers.map(layer =>
    readFileSync(resolve(deploymentRoot, "..", layer.path, "main.bicep"), "utf8")
      .replace(/\/\/.*$/gm, ""),
  );
  const producers = new Map<string, number>();
  for (const [index, source] of sources.entries()) {
    for (const match of source.matchAll(/^\s*output\s+(\w+)\s+/gm)) {
      assert.equal(producers.has(match[1]), false, `Duplicate layer output ${match[1]}`);
      producers.set(match[1], index);
    }
  }
  for (const [index, layer] of layers.entries()) {
    const parameters = readFileSync(resolve(deploymentRoot, "..", layer.path, "main.bicepparam"), "utf8");
    const source = `${sources[index]}\n${parameters}`.replace(/\/\/.*$/gm, "");
    for (const match of source.matchAll(/readEnvironmentVariable\s*\(\s*'([^']+)'/g)) {
      const producer = producers.get(match[1]);
      if (producer !== undefined && producer !== index) {
        assert.ok(producer < index,
          `${layer.name} reads downstream output ${match[1]} from ${layers[producer].name}`);
      }
    }
    for (const dependency of layer.dependsOn ?? []) {
      const producer = layers.findIndex(candidate => candidate.name === dependency);
      assert.ok(producer >= 0 && producer < index, `${layer.name} depends on non-upstream layer ${dependency}`);
    }
  }
});

test("does not provision or access an application secret vault", () => {
  const shared = read("infra/layers/shared-resources/main.bicep");
  const project = read("../azure.yaml");
  const postprovision = read("hooks/lib/configure-environment.ts");
  const hostedAccess = read("scripts/grant-agent-data-access.sh");
  const agentPostdeploy = read("hooks/agent-postdeploy.ts");
  const stage = read("pipelines/templates/component-deploy-stage.yml");

  assert.doesNotMatch(shared, /Microsoft\.KeyVault|keyVault|KEY_VAULT/);
  assert.doesNotMatch(project, /postdown|notify/);
  assert.doesNotMatch(postprovision, /seedKeyVault|seed-key-vault/);
  assert.doesNotMatch(`${hostedAccess}\n${agentPostdeploy}`, /KEYVAULT_ENDPOINT|KEY_VAULT_NAME|Key Vault Secrets/);
  assert.doesNotMatch(stage, /notify\.yml|TeamsWebhookUrl/);
  assert.match(hostedAccess, /GITHUB_APP_KEYVAULT_URL/);
  assert.match(hostedAccess, /permissions\.keys\[\]/);
  for (const path of [
    "hooks/lib/seed-key-vault.ts",
    "hooks/postdown.ts",
    "pipelines/templates/notify.yml",
    "../azure-sdk-qa-bot-agent/utils/azure_keyvault.py",
  ]) {
    assert.equal(existsSync(resolve(deploymentRoot, path)), false, path);
  }
});

test("keeps rollout configuration limited to active behavior", () => {
  const suite = read("infra/environments/environment-suite.yaml");
  const loader = read("pipelines/templates/load-environment-suite.yml");
  const smokeTest = read("scripts/smoke-test.ts");

  assert.equal(existsSync(resolve(deploymentRoot, "pipelines/templates/swap-slot.yml")), false);
  assert.equal(existsSync(resolve(deploymentRoot, "hooks/lib/patch-workflow.ts")), false);
  assert.equal(existsSync(resolve(deploymentRoot, "scripts/deploy-logic-app.ts")), false);
  assert.equal(JSON.parse(read("package.json")).scripts["deploy:logic-app"], undefined);
  assert.doesNotMatch(read("pipelines/templates/smoke-test.yml"), /\bslot\b|\beval\b/);
  assert.doesNotMatch(read("pipelines/templates/azd-provision.yml"), /failOnDeleteOrModify/);
  assert.doesNotMatch(read("hooks/agent-postdeploy.ts"), /AGENT_BASE_URL/);
  assert.doesNotMatch(suite, /rolloutStrategy|slot-swap|slot: 'staging'/);
  assert.doesNotMatch(suite, /minSuccessRate|latencyP95Ms|stabilizationWindowMinutes/);
  assert.doesNotMatch(loader, /ROLLOUT_STRATEGY/);
  assert.match(loader, /AGENT_SERVER_HEALTH_PATH\s+'.components\."agent-server"\.healthPath'/);
  assert.match(smokeTest, /frontendSiteName/);
  assert.match(smokeTest, /resourceGroupPrefix/);
  assert.match(smokeTest, /healthPath/);
});

test("generates Teams environment values without assigning frontend roles", () => {
  const bicep = read("infra/layers/frontend/main.bicep");
  const hook = read("hooks/frontend-postprovision.ts");

  assert.doesNotMatch(bicep, /Microsoft\.Authorization\/roleAssignments/);
  assert.match(bicep, /output FRONTEND_IDENTITY_PRINCIPAL_ID string = userAssignedIdentity\.properties\.principalId/);
  assert.match(bicep, /output FRONTEND_APPLICATIONINSIGHTS_RESOURCE_ID string = component\.id/);
  assert.doesNotMatch(bicep, /17d1049b-9a84-46fb-8f53-869881c3d3ab/);
  assert.match(bicep, /enabled: true\s+emailReceivers:/);
  assert.doesNotMatch(hook, /reconcileResourceRoles/);
  assert.match(hook, /syncTeamsEnv\(\{/);
});

test("exposes the Foundry project identity for image-pull role reconciliation", () => {
  const bicep = read("infra/layers/agent/main.bicep");

  assert.match(
    bicep,
    /output FOUNDRY_PROJECT_PRINCIPAL_ID string = project\.identity\.principalId/,
  );
});

test("keeps provisioning independent of data-plane configuration and role assignments", () => {
  const suite = read("infra/environments/environment-suite.yaml");
  const configure = read("hooks/lib/configure-environment.ts");

  assert.doesNotMatch(suite, /manageAuthorizationResources/);
  for (const layer of ["shared-resources", "agent", "frontend"]) {
    const bicep = read(`infra/layers/${layer}/main.bicep`);
    assert.doesNotMatch(bicep, /manageAuthorizationResources|Microsoft\.Authorization\/roleAssignments/);
  }
  assert.match(configure, /uploadBotConfigs\([\s\S]*await reconcileSearchResources\([\s\S]*seedAppConfiguration\(/);
  assert.match(read("hooks/predeploy.ts"), /await configureEnvironment\(process\.env\)/);
  const project = parse(read("../azure.yaml"));
  for (const name of ["shared-resources", "agent", "logic-app"]) {
    assert.equal(project.infra.layers.find((layer: { name: string }) => layer.name === name).hooks.postprovision, undefined);
  }
  assert.doesNotMatch(read("hooks/lib/seed-app-config.ts"), /ensureRoleAssignment|ensureDataOwnerRole/);
});

test("uses BOT_ID as the single frontend identity client ID", () => {
  const frontend = read("infra/layers/frontend/main.bicep");
  const agentServerParameters = read("infra/layers/agent-server/main.bicepparam");
  const frontendConfig = read("../azure-sdk-qa-bot/src/config/config.ts");

  assert.doesNotMatch(frontend, /BOT_MANAGED_IDENTITY_CLIENT_ID/);
  assert.match(agentServerParameters, /frontendIdentityClientId = readEnvironmentVariable\('BOT_ID'/);
  assert.doesNotMatch(agentServerParameters, /BOT_MANAGED_IDENTITY_CLIENT_ID/);
  assert.match(frontendConfig, /const clientId = process\.env\.CLIENT_ID \|\| process\.env\.BOT_ID/);
});

test("uses suite-owned frontend identity name and tenant values", () => {
  const frontend = read("infra/layers/frontend/main.bicep");
  const agentServerParameters = read("infra/layers/agent-server/main.bicepparam");
  const logicAppParameters = read("infra/layers/logic-app/main.bicepparam");
  const teamsSync = read("hooks/lib/sync-teams-env.ts");

  assert.doesNotMatch(frontend, /output BOT_IDENTITY_NAME|output BOT_TENANT_ID/);
  assert.match(agentServerParameters, /frontendIdentityName = readEnvironmentVariable\('FRONTEND_SITE_NAME'/);
  assert.match(logicAppParameters, /botIdentityName = readEnvironmentVariable\('FRONTEND_SITE_NAME'/);
  assert.match(teamsSync, /target: "BOT_TENANT_ID", source: "AZURE_TENANT_ID"/);
});

test("aligns runtime app settings with application consumers", () => {
  const agentServer = read("infra/layers/agent-server/main.bicep");

  assert.match(agentServer, /name: 'APPLICATIONINSIGHTS_CONNECTION_STRING'/);
  assert.match(agentServer, /name: 'BOT_CLIENT_ID'\s+value: frontendIdentityClientId/);
  assert.doesNotMatch(agentServer, /APP_INSIGHTS_CONNECTION_STRING/);
  for (const unusedSetting of [
    "AI_PROJECT_NAME",
    "AZURE_AI_RESOURCE_NAME",
    "COSMOS_DB_ACCOUNT_NAME",
    "STORAGE_ACCOUNT_NAME",
  ]) {
    assert.doesNotMatch(agentServer, new RegExp(`name: '${unusedSetting}'`));
  }
  assert.doesNotMatch(agentServer, /KEY_VAULT_URL|ADO_RESOURCE_SCOPE/);
});

test("loads Logic App channel configuration through the authenticated backend", () => {
  const workflowText = read("infra/layers/logic-app/workflowDefinition.json");
  const workflow = JSON.parse(workflowText);
  const bicep = read("infra/layers/logic-app/main.bicep");
  const parameters = read("infra/layers/logic-app/main.bicepparam");
  const server = read("../azure-sdk-qa-bot-agent/server.py");
  const threadActions =
    workflow.actions.For_each.actions.Thread_Message_From_User.actions;
  const channelLookup = threadActions.Get_Channel_Config;
  const convertActivity =
    threadActions.Need_Reply.actions.Should_Reply.actions.convertActivity;

  assert.equal(channelLookup.type, "Http");
  assert.equal(channelLookup.inputs.authentication.type, "ManagedServiceIdentity");
  assert.equal(channelLookup.inputs.authentication.audience, "@parameters('serverApplicationIdUri')");
  assert.match(channelLookup.inputs.uri, /\/config\/channel\?channel_id=/);
  assert.equal(
    threadActions.Build_Conversation_Save_Request_Body.inputs.tenant_id,
    "@body('Get_Channel_Config')?['tenant_id']",
  );
  assert.equal(threadActions.Load_Channel_Config, undefined);
  assert.equal(threadActions.Decode_Channel_Config, undefined);
  assert.equal(threadActions.Get_Tenant_ID, undefined);
  assert.doesNotMatch(workflowText, /azureblob|blobStorageAccountName/);
  assert.doesNotMatch(bicep, /blobConnection|azureBlobConnection|documentdb/i);
  assert.doesNotMatch(
    parameters,
    /AZURE_BLOB_CONNECTION_NAME|blobStorageAccountName|DOCUMENT_DB_CONNECTION_NAME/,
  );
  assert.match(server, /@app\.get\(\s*["']\/config\/channel["']/);
  assert.match(server, /_bot_config_service\.get_channel_config\(channel_id\)/);
  assert.equal(convertActivity.type, "Http");
  assert.equal(convertActivity.inputs.method, "POST");
  assert.equal(
    convertActivity.inputs.authentication.audience,
    "@parameters('serverApplicationIdUri')",
  );
  assert.equal(
    convertActivity.inputs.uri,
    "@{parameters('serverBaseUrl')}/activity/convert",
  );
  assert.doesNotMatch(
    `${workflowText}\n${bicep}\n${parameters}`,
    /functionAppResourceId|FUNCTION_APP/,
  );
});

test("leaves package-owned knowledge sync deployment outside the chatbot deployment graph", () => {
  const fullStack = read("pipelines/templates/deploy-stage.yml");
  const targeted = read("pipelines/templates/provision-and-deploy-component.yml");

  assert.doesNotThrow(() => parse(fullStack));
  assert.doesNotThrow(() => parse(targeted));
  assert.doesNotMatch(
    `${fullStack}\n${targeted}`,
    /knowledge-sync|DeployKnowledgeSync|build:webjob|SSH_KEY_FILE|WEBJOB_NAME/,
  );
  for (const removed of [
    "pipelines/templates/knowledge-sync-deploy-stage.yml",
    "scripts/configure-knowledge-sync-ssh.mjs",
  ]) {
    assert.equal(existsSync(resolve(deploymentRoot, removed)), false);
  }
});

test("subscribes the additional dev .NET channel", () => {
  const suite = parse(read("infra/environments/environment-suite.yaml"));
  const channels = read("config/dev/channel.yaml");
  const channelId =
    "19:de16cb01a8a140678f02c3c1c8999756@thread.tacv2";

  assert.ok(suite.environments.dev.teamsChannelIds.includes(channelId));
  assert.match(
    channels,
    new RegExp(channelId.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")),
  );
  assert.match(
    channels,
    /name: Code Generation - \.NET[\s\S]*?tenant: dotnet_channel_qa_bot/,
  );
});

test("resolves forwarded Teams messages through the authenticated backend", () => {
  const workflow = JSON.parse(
    read("infra/layers/logic-app/workflowDefinition.json"),
  );
  const actions = workflow.actions.For_each.actions;
  const resolution = actions.Get_and_resolve_message_details;
  const threadActions = actions.Thread_Message_From_User.actions;
  const upstream = JSON.parse(read(
    "../azure-sdk-qa-bot-agent/pipelines/logicapp/template.json",
  )).resources.find((resource: { type: string }) =>
    resource.type === "Microsoft.Logic/workflows",
  ).properties.definition.actions.For_each.actions;

  assert.deepEqual(
    actions.Thread_Message_From_User.expression,
    upstream.Thread_Message_From_User.expression,
  );
  assert.deepEqual(
    actions.Filter_messages_mentioned_bot.inputs,
    upstream.Filter_messages_mentioned_bot.inputs,
  );

  assert.equal(resolution.type, "Scope");
  const resolveMessage = resolution.actions.Resolve_message_details;
  assert.equal(resolveMessage.type, "Http");
  assert.equal(resolveMessage.inputs.method, "POST");
  assert.equal(resolveMessage.inputs.uri, "@{parameters('serverBaseUrl')}/message/resolve");
  assert.equal(resolveMessage.inputs.authentication.type, "ManagedServiceIdentity");
  assert.equal(resolveMessage.inputs.authentication.audience, "@parameters('serverApplicationIdUri')");
  assert.equal(
    resolution.actions.Resolved_message_details.inputs,
    "@body('Resolve_message_details')",
  );
  assert.equal(
    actions.Filter_messages_mentioned_bot.inputs.from,
    "@outputs('Resolved_message_details')?['mentions']",
  );
  assert.equal(
    threadActions.Build_Conversation_Save_Request_Body.inputs.content,
    "@outputs('Resolved_message_details')?['body']?['content']",
  );
  assert.equal(
    threadActions.Need_Reply.actions.Should_Reply.actions.convertActivity.inputs.body,
    "@outputs('Resolved_message_details')",
  );
});

test("keeps Teams image downloads aligned with the upstream workflow", () => {
  const workflow = JSON.parse(read("infra/layers/logic-app/workflowDefinition.json"));
  const upstream = JSON.parse(read(
    "../azure-sdk-qa-bot-agent/pipelines/logicapp/template.json",
  )).resources.find((resource: { type: string }) =>
    resource.type === "Microsoft.Logic/workflows",
  ).properties.definition;
  const actions = workflow.actions.For_each.actions
    .Thread_Message_From_User.actions.Need_Reply.actions.Should_Reply.actions;
  const upstreamActions = upstream.actions.For_each.actions
    .Thread_Message_From_User.actions.Need_Reply.actions.Should_Reply.actions;
  const parameterizedImages = JSON.parse(JSON.stringify(upstreamActions.Has_image_attachments)
    .replaceAll("[parameters('botAudience')]", "@parameters('botAudience')")
    .replaceAll("[parameters('botIdentityResourceId')]", "@parameters('botIdentityResourceId')")
    .replaceAll(
      "[concat(parameters('botBaseUrl'), '/api/messages')]",
      "@{parameters('botBaseUrl')}/api/messages",
    )
    .replaceAll("[parameters('serverAudience')]", "@parameters('serverApplicationIdUri')")
    .replaceAll("[parameters('serverIdentityResourceId')]", "@parameters('serverIdentityResourceId')")
    .replaceAll(
      "[concat(parameters('serverBaseUrl'), '/activity/convert')]",
      "@{parameters('serverBaseUrl')}/activity/convert",
    ));

  assert.deepEqual(workflow.parameters.maxImageBytes, upstream.parameters.maxImageBytes);
  assert.equal(workflow.parameters.maxImageBytes.defaultValue, 5 * 1024 * 1024);
  assert.deepEqual(workflow.actions.Initialize_downloaded_images, upstream.actions.Initialize_downloaded_images);
  assert.equal(workflow.actions.For_each.operationOptions, "Sequential");
  assert.deepEqual(workflow.actions.For_each.runAfter, upstream.actions.For_each.runAfter);
  assert.deepEqual(actions.Filter_image_attachments, upstreamActions.Filter_image_attachments);
  assert.deepEqual(actions.Has_image_attachments, parameterizedImages);
  assert.equal(actions.Scope, undefined);

  const bicep = read("infra/layers/logic-app/main.bicep");
  assert.equal((bicep.match(/definition: workflowDefinition/g) ?? []).length, 3);
  const manifest = JSON.parse(read("../azure-sdk-qa-bot/appPackage/manifest.json"));
  assert.equal(manifest.manifestVersion, "1.29");
  assert.match(manifest.$schema, /\/v1\.29\/MicrosoftTeams\.schema\.json$/);
  assert.equal(manifest.supportsChannelFeatures, "tier1");
  assert.equal(manifest.version, "1.0.5");
  assert.match(read("../azure-sdk-qa-bot/src/index.ts"), /express\.json\(\{ limit: '30mb' \}\)/);
});

test("removes inline JavaScript and verifies trusted membership before saving conversations", () => {
  const workflow = JSON.parse(read("infra/layers/logic-app/workflowDefinition.json"));
  const prepare = workflow.actions.For_each.actions.Thread_Message_From_User
    .actions.Need_Reply.actions.Should_Reply.actions.Has_image_attachments
    .actions.Resolve_image_bytes.actions.Prepare_activity_images;
  assert.equal(prepare.type, "Http");
  assert.equal(prepare.inputs.uri, "@{parameters('serverBaseUrl')}/activity/convert");
  assert.equal(prepare.inputs.authentication.audience, "@parameters('serverApplicationIdUri')");
  assert.deepEqual(prepare.inputs.body, {
    activity: "@body('convertActivity')",
    images: "@outputs('Image_download_results')",
  });
  const threadActions = workflow.actions.For_each.actions.Thread_Message_From_User.actions;
  assert.ok(threadActions.Check_Trusted_Team_Member);
  assert.match(
    threadActions.Build_Conversation_Save_Request_Body.inputs.is_trusted_team_member,
    /Filter_Trusted_Team_Member/,
  );
  assert.doesNotMatch(JSON.stringify(workflow), /JavaScriptCode/);
  assert.doesNotMatch(read("infra/layers/logic-app/main.bicep"), /integrationAccount/);
  assert.match(read("infra/layers/logic-app/main.bicep"), /office365groups/);
});