import { createDefaultExecutorRegistry } from "@microsoft/vally";
import { createLiveExecutor } from "./lib/live-executor.js";

export function registerExecutors(registry) {
  registry.register(createLiveExecutor(createDefaultExecutorRegistry().get("copilot-sdk")));
}
