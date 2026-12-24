import assert from "node:assert/strict";
import test from "node:test";

import { preserveAppState } from "../hooks/lib/preserve-app-state.js";

const environment = {
  AZURE_SUBSCRIPTION_ID: "subscription",
  AZURE_RESOURCE_GROUP: "resource-group",
  AZURE_ENV_NAME: "dev",
  FRONTEND_SITE_NAME: "frontend",
  AGENT_SERVER_SITE_NAME: "backend",
};

test("infrastructure provisioning preserves the running image, including a different registry", () => {
  const env = { ...environment, SERVICE_FRONTEND_IMAGE_NAME: "wrong.azurecr.io/frontend:dev" };
  const calls: string[][] = [];
  preserveAppState(env, "frontend", (command, args) => {
    calls.push([command, ...args]);
    return command === "az" ? "DOCKER|shared.azurecr.io/frontend:running" : "";
  });
  assert.equal(env.SERVICE_FRONTEND_IMAGE_NAME, "shared.azurecr.io/frontend:running");
  assert.deepEqual(calls[1].slice(0, 7), [
    "azd", "env", "set", "SERVICE_FRONTEND_IMAGE_NAME",
    "shared.azurecr.io/frontend:running", "--environment", "dev",
  ]);
  assert.equal(calls[1][7], "--cwd");
  assert.ok(calls[1][8].endsWith("/tools/sdk-ai-bots"));
});

test("backend provisioning preserves Easy Auth and the exact non-secret WebJob settings", () => {
  const env: NodeJS.ProcessEnv = { ...environment };
  const settings = { WEBSITES_ENABLE_APP_SERVICE_STORAGE: "true", WEBJOBS_IDLE_TIMEOUT: "7200" };
  preserveAppState(env, "agent-server", (command, args) => {
    if (command === "azd") return "";
    if (args[0] === "resource") return "Return401";
    if (args.includes("appsettings")) {
      return JSON.stringify(Object.entries(settings).map(([name, value]) => ({ name, value })));
    }
    return "DOCKER|shared.azurecr.io/backend:running";
  });
  assert.equal(env.AGENT_SERVER_UNAUTHENTICATED_CLIENT_ACTION, "Return401");
  assert.deepEqual(JSON.parse(env.AGENT_SERVER_WEBJOB_APP_SETTINGS!), settings);
  assert.equal(env.SERVICE_AGENT_SERVER_IMAGE_NAME, "shared.azurecr.io/backend:running");
});

test("an unreadable backend configuration stops before persisting a partial local snapshot", () => {
  const env = { ...environment };
  const writes: string[][] = [];
  assert.throws(() => preserveAppState(env, "agent-server", (command, args) => {
    if (command === "azd") { writes.push(args); return ""; }
    if (args[0] === "resource") throw new Error("AuthorizationFailed");
    return "DOCKER|shared.azurecr.io/backend:running";
  }), /AuthorizationFailed/);
  assert.deepEqual(writes, []);
});

test("only a missing site permits first-provision image inputs", () => {
  const writes: string[][] = [];
  preserveAppState({ ...environment }, "frontend", (command, args) => {
    if (command === "azd") { writes.push(args); return ""; }
    throw new Error("ResourceNotFound");
  });
  assert.deepEqual(writes, []);
  assert.throws(() => preserveAppState({ ...environment }, "frontend", () => {
    throw new Error("AuthorizationFailed");
  }), /AuthorizationFailed/);
});

test("unrecognized image formats are not replaced with a default tag", () => {
  assert.throws(() => preserveAppState({ ...environment }, "frontend", () => "COMPOSE|configuration"),
    /expected an existing Docker image reference/);
});
