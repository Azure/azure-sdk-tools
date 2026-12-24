import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import test from "node:test";

const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const fakeCli = String.raw`#!/usr/bin/env node
require("node:fs").appendFileSync(process.env.AUDIT_CALLS, JSON.stringify({
  args: process.argv.slice(2),
  cwd: process.cwd(),
  ci: process.env.CI,
  tfBuild: process.env.TF_BUILD,
}) + "\n");
console.error("Simulated Toolkit sign-in failure");
process.exit(1);
`;

function runHook(mode) {
  const temporary = mkdtempSync(join(tmpdir(), "qabot-frontend-postdeploy-"));
  const calls = join(temporary, "calls.jsonl");
  mkdirSync(join(temporary, "env"));
  writeFileSync(join(temporary, "env/.env.azd"), "");
  writeFileSync(join(temporary, "npx"), fakeCli, { mode: 0o700 });
  writeFileSync(calls, "");
  try {
    const result = spawnSync(process.execPath, ["--import", "tsx", "hooks/frontend-postdeploy.ts"], {
      cwd: root,
      encoding: "utf8",
      env: {
        PATH: `${temporary}:${process.env.PATH}`,
        HOME: process.env.HOME,
        AUDIT_CALLS: calls,
        TEAMS_PROJECT_ROOT: temporary,
        CI: "true",
        TF_BUILD: "True",
        AZD_SKIP_TEAMS_PROVISION: mode === "skip" ? "1" : "0",
        TEAMS_PROVISION_STRICT: mode === "strict" ? "1" : "0",
      },
    });
    if (result.error) throw result.error;
    return {
      ...result,
      projectRoot: temporary,
      calls: readFileSync(calls, "utf8").trim().split("\n").filter(Boolean).map(line => JSON.parse(line)),
    };
  } finally {
    rmSync(temporary, { recursive: true, force: true });
  }
}

for (const mode of ["optional", "strict"]) {
  test(`frontend ${mode} Teams provisioning invokes ATK with the azd environment`, () => {
    const result = runHook(mode);
    assert.deepEqual(result.calls, [{
      args: ["--yes", "--package", "@microsoft/m365agentstoolkit-cli", "atk",
        "provision", "--env", "azd", "--interactive", "true"],
      cwd: result.projectRoot,
      ci: "",
      tfBuild: "",
    }]);
    assert.equal(result.status, mode === "strict" ? 1 : 0, result.stderr);
    if (mode === "strict") {
      assert.match(result.stderr, /FAILED:/);
    } else {
      assert.match(result.stdout, /Retry Agents Toolkit provisioning manually/);
      assert.match(result.stdout, /npx --yes --package @microsoft\/m365agentstoolkit-cli atk provision --env azd/);
    }
  });
}

test("frontend pipeline skip does not invoke ATK or prompt for Microsoft 365 sign-in", () => {
  const result = runHook("skip");
  assert.equal(result.status, 0, result.stderr);
  assert.deepEqual(result.calls, []);
});
