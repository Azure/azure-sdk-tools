import { spawnSync } from "node:child_process";
import { fileURLToPath } from "node:url";
import { expect, it } from "vitest";

const entrypoint = fileURLToPath(new URL("../src/index.ts", import.meta.url));

function runCli(...args: string[]) {
  const result = spawnSync(process.execPath, [entrypoint, ...args], { encoding: "utf8" });
  if (result.error) {
    throw result.error;
  }
  return result;
}

it("shows command help without requiring the command's input", () => {
  const result = runCli("init", "--help");
  expect(result.status).toBe(0);
  expect(result.stdout).toContain("Usage: tsp-client init");
  expect(result.stdout).toMatch(/-c, --tsp-config <value> +Path to tspconfig.yaml \(required\)/);
});

it.each([
  [["init"], "Missing required argument: tsp-config"],
  [["generate", "--skip-instal"], "Unknown option '--skip-instal'"],
  [["udpate"], "Unknown command: udpate"],
  [["sync", "--tsp-config", "x"], "Option '--tsp-config' is not supported by 'sync'"],
])("reports invalid CLI arguments %j", (args, message) => {
  const result = runCli(...args);
  expect(result.status).toBe(1);
  expect(result.stderr).toContain(message);
});

it("accepts repeated trace flags with global options before the command", () => {
  const result = runCli("-y", "generate", "--trace", "one", "--trace=two", "-o", "src");
  expect(result.status).toBe(1);
  expect(result.stdout).toMatch(/Using output directory '.*[\\/]src'/);
  expect(result.stderr).toContain("Could not read tsp-location.yaml");
});

it("keeps retired commands out of help but passes their positional arguments to the guidance", () => {
  expect(runCli("--help").stdout).not.toContain("sort-swagger");
  const result = runCli("sort-swagger", "--", "-swagger.json");
  expect(result.status).toBe(1);
  expect(result.stderr).toContain('sort-swagger "-swagger.json"');
});
