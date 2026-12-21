import assert from "node:assert/strict";
import { mkdirSync, mkdtempSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";

import { loadEnvironmentSuite } from "../hooks/lib/env-suite.js";
import { collectEnvironmentSuiteErrors } from "../scripts/validate-env-suite.js";

const configRoot = resolve(dirname(fileURLToPath(import.meta.url)), "../config");

test("validates the checked-in dev environment", () => {
  const errors = collectEnvironmentSuiteErrors({
    suite: loadEnvironmentSuite(),
    environments: ["dev"],
    configRoot,
  });

  test("validates preview's adopted environment and existing Teams routing", () => {
    assert.deepEqual(collectEnvironmentSuiteErrors({
      suite: loadEnvironmentSuite(),
      environments: ["preview"],
      configRoot,
    }), []);
  });

  assert.deepEqual(errors, []);
});

test("reports malformed identities, placeholders, and route drift", () => {
  const suite = structuredClone(loadEnvironmentSuite());
  suite.environments.dev.subscriptionId = "not-a-guid";
  suite.environments.dev.serverApplicationClientId = "REPLACE_WITH_CLIENT_ID";
  suite.environments.dev.localDeployAllowed = "false" as unknown as boolean;
  suite.environments.dev.teamsChannelIds.push("unmapped-channel");
  suite.components.frontend.healthPath = "";

  const errors = collectEnvironmentSuiteErrors({
    suite,
    environments: ["dev"],
    configRoot,
  });

  test("requires both MCP listener fields together and allows consolidated listeners", () => {
    const suite = structuredClone(loadEnvironmentSuite());
    assert.deepEqual(collectEnvironmentSuiteErrors({
      suite, environments: ["dev", "preview"], configRoot,
    }), []);
    suite.environments.dev.azureMcpTeamsGroupId = "group-without-channels";
    suite.environments.preview.azureMcpTeamsGroupId = "";
    suite.environments.preview.azureMcpTeamsChannelIds = ["channel-without-group"];
    const errors = collectEnvironmentSuiteErrors({
      suite, environments: ["dev", "preview"], configRoot,
    });
    assert.equal(errors.filter(error => error.includes("must both be set or both empty")).length, 2);
  });
  assert.ok(errors.some((error) => error.includes("subscriptionId 'not-a-guid'")));
  assert.ok(errors.some((error) => error.includes("REPLACE_WITH_CLIENT_ID")));
  assert.ok(errors.some((error) => error.includes("localDeployAllowed")));
  assert.ok(errors.some((error) => error.includes("unmapped-channel")));
  assert.ok(errors.some((error) => error.includes("components.frontend")));
});

test("rejects a partial Stewardship listener and accepts complete production routing", () => {
  const suite = loadEnvironmentSuite();
  assert.deepEqual(collectEnvironmentSuiteErrors({ suite, environments: ["prod"], configRoot }), []);
  suite.environments.prod.apiStewardshipTeamsGroupId = "";
  const errors = collectEnvironmentSuiteErrors({ suite, environments: ["prod"], configRoot });
  assert.ok(errors.some((error) => error.includes(
    "apiStewardshipTeamsGroupId and apiStewardshipTeamsChannelIds must both be set or both empty",
  )));
});

test("reports undefined tenants and Teams group mismatches", () => {
  const root = mkdtempSync(join(tmpdir(), "qabot-env-validation-"));
  const devRoot = join(root, "dev");
  const suite = structuredClone(loadEnvironmentSuite());
  const channelId = suite.environments.dev.teamsChannelIds[0];
  mkdirSync(devRoot, { recursive: true });
  writeFileSync(
    join(devRoot, "channel.yaml"),
    `default:\n  tenant: missing\nchannels:\n  - id: ${channelId}\n    tenant: missing\n`,
  );
  writeFileSync(
    join(devRoot, "tenant.yaml"),
    "tenants:\n  - tenant: defined\n    channel_link: https://teams.example/channel?groupId=wrong\n",
  );

  const errors = collectEnvironmentSuiteErrors({
    suite,
    environments: ["dev"],
    configRoot: root,
  });

  test("rejects missing trusted-member group and connector configuration", () => {
    const suite = structuredClone(loadEnvironmentSuite());
    delete suite.environments.dev.bicepOverrides!.TRUSTED_TEAM_GROUP_ID;
    delete suite.environments.dev.bicepOverrides!.OFFICE365_GROUPS_CONNECTION_NAME;
    const errors = collectEnvironmentSuiteErrors({ suite, environments: ["dev"], configRoot });

    assert.ok(errors.some(error => error.includes("TRUSTED_TEAM_GROUP_ID")));
    assert.ok(errors.some(error => error.includes("OFFICE365_GROUPS_CONNECTION_NAME")));
  });

  assert.ok(errors.some((error) => error.includes("route tenant 'missing'")));
  assert.ok(errors.some((error) => error.includes("different Teams group")));
});

test("rejects missing or empty frontend backend allowlists before provisioning", () => {
  for (const value of [undefined, "", " , "]) {
    const suite = structuredClone(loadEnvironmentSuite());
    if (value === undefined) delete suite.environments.dev.bicepOverrides!.ALLOWED_BACKEND_HOSTS;
    else suite.environments.dev.bicepOverrides!.ALLOWED_BACKEND_HOSTS = value;
    const errors = collectEnvironmentSuiteErrors({ suite, environments: ["dev"], configRoot });
    assert.ok(errors.some(error => error.includes("ALLOWED_BACKEND_HOSTS")));
  }
});