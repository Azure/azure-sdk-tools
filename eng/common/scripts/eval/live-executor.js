import { createDefaultExecutorRegistry } from "@microsoft/vally";
import { createLiveExecutor } from "./lib/live-executor.js";

export function registerExecutors(registry) {
  const credentials = { GITHUB_PERSONAL_ACCESS_TOKEN: process.env.GITHUB_PERSONAL_ACCESS_TOKEN };
  // Vally loads this plugin before creating judges or preparing local trial workspaces.
  delete process.env.GITHUB_PERSONAL_ACCESS_TOKEN;
  registry.register(createLiveExecutor(createDefaultExecutorRegistry().get("copilot-sdk"), credentials));
}
