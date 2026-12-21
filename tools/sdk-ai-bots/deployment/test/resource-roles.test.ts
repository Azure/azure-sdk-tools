import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { parse } from "yaml";

import {
  ensureCosmosRoleAssignment,
  ensureRoleAssignment,
  getCurrentPrincipal,
} from "../hooks/lib/ensure-role-assignment.js";
import {
  buildResourceRolePlan,
  reconcileResourceRoles,
  ROLE_IDS,
} from "../hooks/lib/resource-roles.js";
import type { CommandRunner } from "../scripts/lib/cli.js";
import { assignRoles } from "../scripts/reconcile-resource-roles.js";
import { buildAzdEnvironmentValues, loadEnvironmentSuite } from "../hooks/lib/env-suite.js";

const env = {
  AZURE_SUBSCRIPTION_ID: "test-sub",
  AZURE_RESOURCE_GROUP: "test-rg",
  APP_CONFIG_NAME: "test-config",
  CONTAINER_REGISTRY_NAME: "testregistry",
  STORAGE_ACCOUNT_NAME: "teststorage",
  SEARCH_SERVICE_NAME: "test-search",
  COSMOS_DB_ACCOUNT_NAME: "test-cosmos",
  AI_RESOURCE_NAME: "test-ai",
  MANAGED_IDENTITY_PRINCIPAL_ID: "runtime-principal",
  SEARCH_SERVICE_PRINCIPAL_ID: "search-principal",
  FOUNDRY_PROJECT_PRINCIPAL_ID: "project-principal",
  FRONTEND_IDENTITY_PRINCIPAL_ID: "frontend-principal",
  FRONTEND_APPLICATIONINSIGHTS_RESOURCE_ID: "/subscriptions/test-sub/resourceGroups/test-rg/providers/Microsoft.Insights/components/frontend",
  DEPLOYMENT_PRINCIPAL_ID: "deployment-principal",
  DEPLOYMENT_PRINCIPAL_TYPE: "ServicePrincipal",
  DEVELOPER_PRINCIPAL_ID: "developer-group",
  DEVELOPER_PRINCIPAL_TYPE: "Group",
};
const prefix = "/subscriptions/test-sub/resourceGroups/test-rg/providers/";
const token = `fixture.${Buffer.from(JSON.stringify({ oid: env.DEPLOYMENT_PRINCIPAL_ID, idtyp: "app" })).toString("base64url")}.fixture`;

function fixture() {
  const calls: string[][] = [];
  const grants = new Map<string, object[]>();
  const cosmos: object[] = [];
  const state: { failList: boolean; failCreate: boolean; race: boolean; malformed: boolean } = {
    failList: false, failCreate: false, race: false, malformed: false,
  };
  const run: CommandRunner = (command, args) => {
    assert.equal(command, "az");
    calls.push([...args]);
    const value = (key: string) => args[args.indexOf(key) + 1];
    if (args[0] === "account") {
      return args[1] === "get-access-token" ? token : "servicePrincipal";
    }
    if (args[0] === "role") {
      const key = `${value("--assignee-object-id")}::${value("--scope")}`;
      if (args[2] === "list") {
        assert.ok(args.includes("--include-inherited"));
        assert.equal(value("--fill-principal-name"), "false");
        if (state.failList) throw new Error("AuthorizationFailed: cannot list roles");
        return JSON.stringify(state.malformed ? {} : (grants.get(key) ?? []));
      }
      assert.equal(args[2], "create");
      if (state.failCreate) throw new Error("AuthorizationFailed: roleAssignments/write denied");
      if (state.race) throw new Error("RoleAssignmentExists");
      grants.set(key, [
        ...(grants.get(key) ?? []),
        { roleDefinitionId: value("--role") },
      ]);
      return "{}";
    }
    if (args[0] === "cosmosdb") {
      if (state.failList) throw new Error("AuthorizationFailed: cannot list Cosmos roles");
      if (args[4] === "list") return JSON.stringify(state.malformed ? {} : cosmos);
      assert.equal(args[4], "create");
      if (state.failCreate) throw new Error("AuthorizationFailed: Cosmos role write denied");
      cosmos.push({
        principalId: value("--principal-id"),
        roleDefinitionId: value("--role-definition-id"),
        scope: value("--scope"),
      });
      return "{}";
    }
    assert.fail(`Unexpected Azure call: ${args.join(" ")}`);
  };
  return {
    run, calls, grants, cosmos, state,
    azureCreates: () => calls.filter(args => args[0] === "role" && args[2] === "create"),
    cosmosCreates: () => calls.filter(args => args[0] === "cosmosdb" && args[4] === "create"),
  };
}

test("shared layer assigns roles only to provisioned runtime identities", () => {
  const plan = buildResourceRolePlan("shared-resources", env);
  assert.ok(plan.every(grant =>
    [env.MANAGED_IDENTITY_PRINCIPAL_ID, env.SEARCH_SERVICE_PRINCIPAL_ID].includes(grant.principalId)));
  for (const role of [
    ROLE_IDS.blobOwner, ROLE_IDS.tableContributor, ROLE_IDS.queueContributor,
    ROLE_IDS.configReader, ROLE_IDS.searchIndexReader, ROLE_IDS.acrPull,
  ]) {
    assert.ok(plan.some(grant =>
      grant.principalId === env.MANAGED_IDENTITY_PRINCIPAL_ID && grant.roleDefinitionId === role), role);
  }
  assert.ok(plan.some(grant =>
    grant.principalId === env.SEARCH_SERVICE_PRINCIPAL_ID &&
    grant.roleDefinitionId === ROLE_IDS.blobReader));
});

test("adopted Search reuses the shared identity's existing Blob access", () => {
  const identityId = `${prefix}Microsoft.ManagedIdentity/userAssignedIdentities/runtime`;
  const plan = buildResourceRolePlan("shared-resources", {
    ...env,
    MANAGED_IDENTITY_RESOURCE_ID: identityId,
    SEARCH_USER_ASSIGNED_IDENTITIES: JSON.stringify({ [identityId.toUpperCase()]: {} }),
  });

  assert.ok(plan.some(grant =>
    grant.principalId === env.MANAGED_IDENTITY_PRINCIPAL_ID &&
    grant.roleDefinitionId === ROLE_IDS.blobOwner));
  assert.ok(plan.every(grant =>
    grant.principalId !== env.SEARCH_SERVICE_PRINCIPAL_ID ||
    grant.roleDefinitionId !== ROLE_IDS.blobReader));
});

test("manual reconciliation creates missing roles; repeating it skips every assignment", () => {
  const azure = fixture();
  for (const layer of ["shared-resources", "agent", "frontend"] as const) {
    reconcileResourceRoles(layer, env, azure.run, () => {});
  }
  const created = azure.azureCreates().length;
  assert.deepEqual(new Set(azure.azureCreates().map(args => args[args.indexOf("--assignee-object-id") + 1])), new Set([
    env.MANAGED_IDENTITY_PRINCIPAL_ID, env.SEARCH_SERVICE_PRINCIPAL_ID,
    env.FOUNDRY_PROJECT_PRINCIPAL_ID, env.FRONTEND_IDENTITY_PRINCIPAL_ID,
  ]));
  assert.deepEqual(azure.cosmos.map(grant => Reflect.get(grant, "principalId")), [env.MANAGED_IDENTITY_PRINCIPAL_ID]);
  for (const layer of ["shared-resources", "agent", "frontend"] as const) {
    reconcileResourceRoles(layer, env, azure.run, () => {});
  }
  assert.equal(azure.azureCreates().length, created);
  assert.equal(azure.cosmosCreates().length, 1);
});

test("existing differently named and inherited assignments are reused without writes", () => {
  const azure = fixture();
  const scope = `${prefix}Microsoft.AppConfiguration/configurationStores/test-config`;
  azure.grants.set(`${env.DEPLOYMENT_PRINCIPAL_ID}::${scope}`, [{
    id: "manually-created-guid",
    roleDefinitionId: `/subscriptions/test-sub/providers/Microsoft.Authorization/roleDefinitions/${ROLE_IDS.configOwner}`,
    scope: "/subscriptions/test-sub",
  }]);
  assert.equal(ensureRoleAssignment({
    principalId: env.DEPLOYMENT_PRINCIPAL_ID, scope, roleDefinitionId: ROLE_IDS.configOwner,
  }, azure.run), true);
  assert.deepEqual(azure.azureCreates(), []);
});

test("known broader role grants satisfy narrower requirements without redundant creation", () => {
  const azure = fixture();
  const scope = `${prefix}Microsoft.Search/searchServices/test-search`;
  azure.grants.set(`${env.DEPLOYMENT_PRINCIPAL_ID}::${scope}`, [{
    roleDefinitionId: ROLE_IDS.contributor,
    scope: "/subscriptions/test-sub/resourceGroups/test-rg",
  }]);
  const grant = buildResourceRolePlan("deployment", env)
    .find(item => item.principalId === env.DEPLOYMENT_PRINCIPAL_ID && item.scope === scope);
  assert.ok(grant);
  assert.equal(ensureRoleAssignment(grant, azure.run), true);
  assert.deepEqual(azure.azureCreates(), []);
});

test("a management Contributor grant does not substitute for data-plane access", () => {
  const azure = fixture();
  const scope = `${prefix}Microsoft.AppConfiguration/configurationStores/test-config`;
  azure.grants.set(`${env.DEPLOYMENT_PRINCIPAL_ID}::${scope}`, [{ roleDefinitionId: ROLE_IDS.contributor }]);
  assert.equal(ensureRoleAssignment({
    principalId: env.DEPLOYMENT_PRINCIPAL_ID, scope, roleDefinitionId: ROLE_IDS.configOwner,
  }, azure.run), true);
  assert.equal(azure.azureCreates().length, 1);
});

test("shared runtime Search grants are query-only and preserve existing document access", () => {
  const azure = fixture();
  const scope = `${prefix}Microsoft.Search/searchServices/test-search`;
  const plan = buildResourceRolePlan("shared-resources", env);
  const runtimeGrants = plan.filter(grant =>
    grant.principalId === env.MANAGED_IDENTITY_PRINCIPAL_ID && grant.scope === scope);

  assert.deepEqual(runtimeGrants.map(grant => grant.roleDefinitionId), [ROLE_IDS.searchIndexReader]);
  azure.grants.set(`${env.MANAGED_IDENTITY_PRINCIPAL_ID}::${scope}`, [{
    roleDefinitionId: ROLE_IDS.searchIndexContributor,
    scope: "/subscriptions/test-sub/resourceGroups/test-rg",
  }]);
  assert.equal(ensureRoleAssignment(runtimeGrants[0], azure.run), true);
  assert.deepEqual(azure.azureCreates(), []);
});

test("missing privilege and unreadable assignment lists fail explicitly", () => {
  const azure = fixture();
  azure.state.failList = true;
  assert.throws(() => reconcileResourceRoles("shared-resources", env, azure.run, () => {}), /permission to read and create role assignments/);
  assert.deepEqual(azure.azureCreates(), []);
  azure.state.failList = false;
  azure.state.failCreate = true;
  assert.throws(() => reconcileResourceRoles("shared-resources", env, azure.run, () => {}), /Cannot ensure role/);
  assert.equal(azure.azureCreates().length, 1);
});

test("malformed assignment responses do not cause blind role creation", () => {
  const azure = fixture();
  azure.state.malformed = true;
  assert.throws(() => reconcileResourceRoles("shared-resources", env, azure.run, () => {}), /Cannot ensure role/);
  assert.deepEqual(azure.azureCreates(), []);
});

test("role creation handles a concurrent existing-assignment response", () => {
  const azure = fixture();
  azure.state.race = true;
  assert.equal(ensureRoleAssignment({
    principalId: env.DEPLOYMENT_PRINCIPAL_ID, scope: "/subscriptions/test-sub", roleDefinitionId: ROLE_IDS.configOwner,
  }, azure.run), true);
  assert.equal(azure.azureCreates().length, 1);
});

test("agent layer grants access only to runtime, Search, and project identities", () => {
  const plan = buildResourceRolePlan("agent", env);
  assert.ok(plan.some(grant =>
    grant.principalId === env.MANAGED_IDENTITY_PRINCIPAL_ID && grant.roleDefinitionId === ROLE_IDS.foundryUser));
  assert.ok(plan.every(grant =>
    grant.principalId !== env.DEPLOYMENT_PRINCIPAL_ID && grant.principalId !== env.DEVELOPER_PRINCIPAL_ID));
  assert.ok(plan.some(grant =>
    grant.principalId === env.FOUNDRY_PROJECT_PRINCIPAL_ID &&
    grant.roleDefinitionId === ROLE_IDS.acrPull));
  assert.deepEqual(
    plan.filter(grant => grant.principalId === env.SEARCH_SERVICE_PRINCIPAL_ID)
      .map(grant => grant.roleDefinitionId),
    [ROLE_IDS.openAiUser],
  );
});

test("frontend grants use the provisioned principal, not the client ID", () => {
  const plan = buildResourceRolePlan("frontend", { ...env, BOT_ID: "client-id" });
  assert.equal(plan.length, 4);
  assert.ok(plan.every(grant => grant.principalId === env.FRONTEND_IDENTITY_PRINCIPAL_ID));
  assert.deepEqual(plan.map(grant => grant.roleDefinitionId), [
    ROLE_IDS.metricsPublisher, ROLE_IDS.acrPull, ROLE_IDS.blobReader, ROLE_IDS.tableContributor,
  ]);
});

test("externally managed registries still get required image-pull grants", () => {
  const plan = buildResourceRolePlan("shared-resources", { ...env, CONTAINER_REGISTRY_IS_EXISTING: "true" });
  const registryGrants = plan.filter(grant => grant.scope.includes("/registries/"));
  assert.ok(registryGrants.some(grant => grant.roleDefinitionId === ROLE_IDS.acrPull));
  assert.ok(registryGrants.every(grant => grant.roleDefinitionId !== ROLE_IDS.contributor));
});

test("runtime role bindings are independent of deployment and developer identity settings", () => {
  const values: NodeJS.ProcessEnv = { ...env };
  delete values.DEPLOYMENT_PRINCIPAL_ID;
  delete values.DEPLOYMENT_PRINCIPAL_TYPE;
  delete values.DEVELOPER_PRINCIPAL_ID;
  delete values.DEVELOPER_PRINCIPAL_TYPE;
  for (const layer of ["shared-resources", "agent", "frontend"] as const) {
    assert.deepEqual(buildResourceRolePlan(layer, values), buildResourceRolePlan(layer, env));
    assert.deepEqual(buildResourceRolePlan(layer, {
      ...values, DEPLOYMENT_PRINCIPAL_ID: "another-operator",
      DEPLOYMENT_PRINCIPAL_TYPE: "invalid-unused-type", DEVELOPER_PRINCIPAL_ID: "another-group",
    }), buildResourceRolePlan(layer, env));
  }
});

test("missing required outputs and malformed principal types fail before any role writes", () => {
  const azure = fixture();
  assert.throws(() => reconcileResourceRoles("agent", {
    ...env, FOUNDRY_PROJECT_PRINCIPAL_ID: undefined,
  }, azure.run, () => {}), /FOUNDRY_PROJECT_PRINCIPAL_ID is required/);
  assert.throws(() => reconcileResourceRoles("shared-resources", {
    ...env, COSMOS_DB_ACCOUNT_NAME: undefined,
  }, azure.run, () => {}), /COSMOS_DB_ACCOUNT_NAME is required/);
  assert.throws(() => reconcileResourceRoles("deployment", {
    ...env, DEPLOYMENT_PRINCIPAL_TYPE: "unexpected",
  }, azure.run, () => {}), /Invalid principal type/);
  assert.deepEqual(azure.azureCreates(), []);
});

test("inspecting the CLI identity never supplies a missing role recipient", () => {
  const azure = fixture();
  assert.deepEqual(getCurrentPrincipal(azure.run), {
    principalId: "deployment-principal", principalType: "ServicePrincipal",
  });
  const inspected = azure.calls.length;
  assert.throws(() => reconcileResourceRoles("deployment", {
    ...env, DEPLOYMENT_PRINCIPAL_ID: undefined, DEPLOYMENT_PRINCIPAL_TYPE: undefined,
  }, azure.run, () => {}), /DEPLOYMENT_PRINCIPAL_ID is required/);
  assert.equal(azure.calls.length, inspected);
  assert.deepEqual(azure.azureCreates(), []);
});

test("explicit deployment and developer operations assign only their selected recipients", () => {
  for (const layer of ["deployment", "developer"] as const) {
    const principal = layer === "deployment" ? env.DEPLOYMENT_PRINCIPAL_ID : env.DEVELOPER_PRINCIPAL_ID;
    const plan = buildResourceRolePlan(layer, env);
    assert.ok(plan.every(grant => grant.principalId === principal));
    assert.deepEqual(plan.map(grant => grant.roleDefinitionId), [
      layer === "deployment" ? ROLE_IDS.configOwner : ROLE_IDS.configReader,
      ROLE_IDS.blobContributor, ROLE_IDS.searchServiceContributor, ROLE_IDS.contributor,
      layer === "deployment" ? ROLE_IDS.foundryUser : ROLE_IDS.foundryManager, ROLE_IDS.openAiUser,
    ]);
    const azure = fixture();
    reconcileResourceRoles(layer, env, azure.run, () => {});
    assert.ok(azure.azureCreates().every(args => args[args.indexOf("--assignee-object-id") + 1] === principal));
    assert.deepEqual(azure.cosmos.map(grant => Reflect.get(grant, "principalId")), [principal]);
  }
});

test("Cosmos reuses account-root data grants and adds missing grants without duplicate GUIDs", () => {
  const azure = fixture();
  const options = { subscriptionId: "test-sub", resourceGroup: "test-rg", accountName: "test-cosmos", principalId: "deployment-principal" };
  ensureCosmosRoleAssignment(options, azure.run, () => {});
  ensureCosmosRoleAssignment(options, azure.run, () => {});
  assert.equal(azure.cosmosCreates().length, 1);
  azure.cosmos.length = 0;
  azure.cosmos.push({
    principalId: options.principalId,
    roleDefinitionId: `${prefix}Microsoft.DocumentDB/databaseAccounts/test-cosmos/sqlRoleDefinitions/00000000-0000-0000-0000-000000000002`,
    scope: "/",
  });
  ensureCosmosRoleAssignment(options, azure.run, () => {});
  assert.equal(azure.cosmosCreates().length, 1);
});

test("a Cosmos grant scoped to one database does not substitute for account-root access", () => {
  const azure = fixture();
  azure.cosmos.push({
    principalId: "deployment-principal",
    roleDefinitionId: `${prefix}Microsoft.DocumentDB/databaseAccounts/test-cosmos/sqlRoleDefinitions/00000000-0000-0000-0000-000000000002`,
    scope: "/dbs/one-database",
  });
  ensureCosmosRoleAssignment({
    subscriptionId: "test-sub", resourceGroup: "test-rg", accountName: "test-cosmos", principalId: "deployment-principal",
  }, azure.run, () => {});
  assert.equal(azure.cosmosCreates().length, 1);
});

test("Cosmos query failures and malformed records fail rather than returning success", () => {
  const azure = fixture();
  const options = { subscriptionId: "test-sub", resourceGroup: "test-rg", accountName: "test-cosmos", principalId: "deployment-principal" };
  azure.state.failList = true;
  assert.throws(() => ensureCosmosRoleAssignment(options, azure.run, () => {}), /cannot list Cosmos roles/);
  assert.deepEqual(azure.cosmosCreates(), []);
  azure.state.failList = false;
  azure.cosmos.push({ invalid: true });
  assert.throws(() => ensureCosmosRoleAssignment(options, azure.run, () => {}), /invalid Cosmos role assignment/);
  assert.deepEqual(azure.cosmosCreates(), []);
});

test("provisioning and deployment never invoke role-assignment commands", () => {
  const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");
  const project = parse(readFileSync(resolve(root, "../azure.yaml"), "utf8"));
  for (const layer of ["shared-resources", "agent", "frontend"]) {
    const bicep = readFileSync(resolve(root, `infra/layers/${layer}/main.bicep`), "utf8");
    assert.doesNotMatch(bicep, /manageAuthorizationResources|Microsoft\.Authorization\/roleAssignments|Microsoft\.DocumentDB\/databaseAccounts\/sqlRoleAssignments/);
  }
  const hosted = readFileSync(resolve(root, "pipelines/templates/hosted-agent-deploy-steps.yml"), "utf8");
  assert.doesNotMatch(hosted, /reconcile-resource-roles|grant-agent-data-access/);
  assert.doesNotMatch(JSON.stringify(project), /assign-roles|shared-postprovision|agent-postprovision|hooks\/postprovision\.ts/);
  for (const file of ["frontend-postprovision.ts", "agent-postdeploy.ts", "lib/seed-app-config.ts", "lib/configure-environment.ts"]) {
    assert.doesNotMatch(readFileSync(resolve(root, "hooks", file), "utf8"), /reconcileResourceRoles|ensureRoleAssignment|ensureCosmosRoleAssignment/);
  }
  assert.match(readFileSync(resolve(root, "infra/layers/frontend/main.bicep"), "utf8"), /resource lock 'Microsoft\.Authorization\/locks@2020-05-01' = \{/);
});

test("manual role command loads the selected environment and assigns resource or hosted-agent roles", () => {
  const defaults = buildAzdEnvironmentValues(loadEnvironmentSuite(), "dev");
  const stored: NodeJS.ProcessEnv = { ...env, AZURE_SUBSCRIPTION_ID: defaults.AZURE_SUBSCRIPTION_ID, AZURE_RESOURCE_GROUP: defaults.AZURE_RESOURCE_GROUP };
  delete stored.DEPLOYMENT_PRINCIPAL_ID;
  delete stored.DEPLOYMENT_PRINCIPAL_TYPE;
  delete stored.DEVELOPER_PRINCIPAL_ID;
  delete stored.DEVELOPER_PRINCIPAL_TYPE;
  for (const hosted of [false, true]) {
    const azure = fixture();
    const run: CommandRunner = (command, args, options) => {
      if (command === "azd") {
        assert.ok(args.includes("dev"));
        assert.ok(!args.includes("--output"));
        return Object.entries(stored).map(([key, value]) => `${key}=${JSON.stringify(value)}`).join("\n");
      }
      if (args[0] === "account") {
        assert.deepEqual(args, ["account", "show", "--query", "id", "--output", "tsv"]);
        return defaults.AZURE_SUBSCRIPTION_ID;
      }
      return azure.run(command, args, options);
    };
    assignRoles(["--environment", "dev", ...(hosted ? ["--agent-principal-id", "hosted-principal"] : [])], run);
    if (hosted) {
      assert.equal(azure.azureCreates().length, 6);
      assert.equal(azure.calls.filter(args => args[0] === "role" && args[2] === "list").length, 7);
      assert.ok(azure.azureCreates().every(args => args.includes("hosted-principal")));
    } else {
      assert.ok(azure.azureCreates().some(args => args.includes(env.MANAGED_IDENTITY_PRINCIPAL_ID)));
      assert.ok(azure.azureCreates().some(args => args.includes(env.FRONTEND_IDENTITY_PRINCIPAL_ID)));
      assert.deepEqual(azure.cosmos.map(grant => Reflect.get(grant, "principalId")), [env.MANAGED_IDENTITY_PRINCIPAL_ID]);
      assert.ok(azure.azureCreates().every(args => !args.includes(env.DEPLOYMENT_PRINCIPAL_ID) && !args.includes(env.DEVELOPER_PRINCIPAL_ID)));
    }
  }
});

test("manual role command refuses cross-environment state before writing assignments", () => {
  const calls: string[] = [];
  const run: CommandRunner = (command) => {
    calls.push(command);
    if (command === "azd") return 'AZURE_SUBSCRIPTION_ID="another-subscription"\nAZURE_RESOURCE_GROUP="another-group"';
    throw new Error("No Azure calls expected");
  };
  assert.throws(() => assignRoles(["--environment", "dev"], run), /does not match/);
  assert.deepEqual(calls, ["azd"]);
  const defaults = buildAzdEnvironmentValues(loadEnvironmentSuite(), "dev");
  assert.throws(() => assignRoles(["--environment", "dev"], (command) => {
    if (command === "azd") {
      return Object.entries(defaults).map(([key, value]) => `${key}=${JSON.stringify(value)}`).join("\n");
    }
    return "another-subscription";
  }), /Select Azure subscription/);
});

test("deployment CLI grants require an explicit operation and recipient rather than cached operator state", () => {
  const defaults = buildAzdEnvironmentValues(loadEnvironmentSuite(), "dev");
  const azure = fixture();
  const stored = { ...env, AZURE_SUBSCRIPTION_ID: defaults.AZURE_SUBSCRIPTION_ID, AZURE_RESOURCE_GROUP: defaults.AZURE_RESOURCE_GROUP };
  const run: CommandRunner = (command, args, options) => {
    if (command === "azd") return Object.entries(stored).map(([key, value]) => `${key}=${JSON.stringify(value)}`).join("\n");
    if (args[0] === "account") return defaults.AZURE_SUBSCRIPTION_ID;
    return azure.run(command, args, options);
  };
  assert.throws(() => assignRoles(["--environment", "dev", "--deployment-principal-id", "explicit-pipeline"], run), /require --layer deployment/);
  assert.throws(() => assignRoles(["--environment", "dev", "--layer", "deployment"], run), /requires --deployment-principal-id/);
  assert.deepEqual(azure.calls, []);
  assignRoles(["--environment", "dev", "--layer", "deployment", "--deployment-principal-id", "explicit-pipeline"], run);
  assert.ok(azure.azureCreates().every(args => args[args.indexOf("--assignee-object-id") + 1] === "explicit-pipeline"));
  assert.deepEqual(azure.cosmos.map(grant => Reflect.get(grant, "principalId")), ["explicit-pipeline"]);
});

test("manual hosted-agent profiles receive only the selected environment and principal", () => {
  const defaults = buildAzdEnvironmentValues(loadEnvironmentSuite(), "dev");
  for (const profile of ["primary", "candidate"]) {
    let dispatched = false;
    assignRoles(["--environment", "dev", "--agent-principal-id", "hosted-principal", "--profile", profile], (command, args, options) => {
      if (command === "azd") return Object.entries(defaults).map(([key, value]) => `${key}=${JSON.stringify(value)}`).join("\n");
      if (command === "az") {
        assert.deepEqual(args, ["account", "show", "--query", "id", "--output", "tsv"]);
        return defaults.AZURE_SUBSCRIPTION_ID;
      }
      assert.equal(command, "bash");
      assert.ok(args[0].endsWith("/grant-agent-data-access.sh"));
      assert.equal(args[1], profile);
      assert.equal(options?.env?.AGENT_PRINCIPAL_ID, "hosted-principal");
      assert.equal(options?.env?.APP_CONFIG_NAME, defaults.APP_CONFIG_NAME);
      assert.equal(options?.env?.AZURE_RESOURCE_GROUP, defaults.AZURE_RESOURCE_GROUP);
      dispatched = true;
      return "";
    });
    assert.ok(dispatched);
  }
});

test("provision-only mode omits application stages for full-stack and component runs", () => {
  const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");
  const orchestrator = parse(readFileSync(resolve(root, "pipelines/orchestrators/qa-bot-deploy.yml"), "utf8"));
  const full = orchestrator.extends.parameters.stages[0]["${{ if eq(parameters.component, 'all') }}"];
  assert.ok(full[0].template.endsWith("/provision-with-approval.yml"));
  assert.ok(full[1]["${{ if not(parameters.provisionOnly) }}"][0].template.endsWith("/deploy-stage.yml"));
  const targeted = parse(readFileSync(resolve(root, "pipelines/templates/provision-and-deploy-component.yml"), "utf8"));
  assert.ok(targeted.stages[0].template.endsWith("/provision-with-approval.yml"));
  assert.ok(targeted.stages[1]["${{ if not(parameters.provisionOnly) }}"]);
});
