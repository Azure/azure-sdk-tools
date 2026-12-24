import { enforceProvisionGuard } from "./lib/provision-guard.js";
import { preserveAppState } from "./lib/preserve-app-state.js";

try {
  enforceProvisionGuard();
  const layer = process.argv[2];
  if (layer === "frontend" || layer === "agent-server") preserveAppState(process.env, layer);
} catch (error) {
  console.error(`[layer:preprovision] FAILED: ${error instanceof Error ? error.message : error}`);
  process.exit(1);
}