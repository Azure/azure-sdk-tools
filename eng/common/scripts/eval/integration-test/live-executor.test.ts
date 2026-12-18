import assert from "node:assert/strict";
import { existsSync, readFileSync } from "node:fs";
import { it } from "node:test";
import { fileURLToPath } from "node:url";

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
