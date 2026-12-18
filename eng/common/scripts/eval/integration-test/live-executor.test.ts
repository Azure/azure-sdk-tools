import assert from "node:assert/strict";
import { existsSync, readFileSync } from "node:fs";
import { it } from "node:test";
import { fileURLToPath } from "node:url";
import { createLiveExecutor } from "../lib/live-executor.js";

const configPath = new URL("../../../../../evals/.vally.yaml", import.meta.url);
const specPath = new URL("../../../../../evals/workflows/live/release-planner.eval.yaml", import.meta.url);
const present = existsSync(configPath) && existsSync(specPath);

it("loads the configured plugin and resolves the live scenario executor without replacing the default",
  { skip: !present }, async () => {
  const { createDefaultExecutorRegistry, loadExecutorPlugin, resolveExecutorName } = await import("@microsoft/vally");
  const { parse } = await import("yaml");
  const config = parse(readFileSync(configPath, "utf8"));
  const spec = parse(readFileSync(specPath, "utf8"));
  const registry = createDefaultExecutorRegistry();
  const defaultExecutor = registry.get("copilot-sdk");
  for (const plugin of config.plugins.executor) {
    await loadExecutorPlugin(plugin, registry, {
      cwd: fileURLToPath(new URL("../../../../../evals/", import.meta.url)),
    });
  }
  assert.equal(resolveExecutorName(spec.defaults.executor), "azsdk-live");
  assert.ok(registry.get("azsdk-live")?.supportsMultiTurn);
  assert.equal(registry.get("copilot-sdk"), defaultExecutor);
  assert.equal(defaultExecutor?.name, "copilot-sdk");
});

it("masks inherited repository credentials in the actual Vally runtime environment",
  { skip: !present }, async () => {
  const { CopilotSdkExecutor } = await import("@microsoft/vally/executor");
  const token = "dummy-installation-credential-1234567890";
  const saved = {
    GITHUB_TOKEN: process.env.GITHUB_TOKEN,
    GITHUB_PERSONAL_ACCESS_TOKEN: process.env.GITHUB_PERSONAL_ACCESS_TOKEN,
  };
  let created = false;
  const executor = createLiveExecutor(new CopilotSdkExecutor({
    createEnvClient(env) {
      created = true;
      assert.equal(env.GITHUB_TOKEN, "");
      assert.equal(env.GITHUB_PERSONAL_ACCESS_TOKEN, "");
      assert.equal(env.KEEP, "preserved");
      throw new Error(`startup ${token}`);
    },
  }), { GITHUB_PERSONAL_ACCESS_TOKEN: token });
  try {
    process.env.GITHUB_TOKEN = token;
    process.env.GITHUB_PERSONAL_ACCESS_TOKEN = token;
    await assert.rejects(executor.execute({ name: "startup", prompt: "test" }, {
      workDir: process.cwd(),
      timeout: 1000,
      env: { KEEP: "preserved" },
      mcpServers: {
        "azure-sdk-mcp": {
          type: "stdio",
          command: "unused",
          env: { AZSDKTOOLS_AGENT_TESTING: "true" },
        },
      },
    }), { message: "startup [REDACTED]" });
    assert.ok(created);
  } finally {
    for (const [key, value] of Object.entries(saved)) {
      if (value === undefined) delete process.env[key];
      else process.env[key] = value;
    }
    await executor.shutdown();
  }
});
