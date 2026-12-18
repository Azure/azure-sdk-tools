import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { it } from "node:test";
import { fileURLToPath } from "node:url";
import { createDefaultExecutorRegistry, loadExecutorPlugin, resolveExecutorName } from "@microsoft/vally";
import { parse } from "yaml";

it("loads the configured plugin and resolves the live scenario executor without replacing the default", async () => {
  const config = parse(readFileSync(new URL("../../../../../evals/.vally.yaml", import.meta.url), "utf8"));
  const spec = parse(readFileSync(new URL("../../../../../evals/workflows/live/release-planner.eval.yaml", import.meta.url), "utf8"));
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
