import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";

import { isManagedApiConnection } from "../hooks/lib/managed-api-connection.js";

test("ignores missing API IDs from generic resource listings", () => {
  assert.equal(isManagedApiConnection(null, "teams"), false);
  assert.equal(isManagedApiConnection(undefined, "teams"), false);
});

test("preserves authorized connectors and enables workflows only after both consents", () => {
  const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");
  const temporary = mkdtempSync(join(tmpdir(), "qabot-connections-"));
  const calls = join(temporary, "calls.jsonl");
  const fakeCli = `#!/usr/bin/env node
const fs = require("node:fs");
const args = process.argv.slice(2);
const command = require("node:path").basename(process.argv[1]);
if (command === "azd") {
  fs.appendFileSync(process.env.CALL_LOG, JSON.stringify(args) + "\\n");
} else if (args[0] === "group") {
  console.log("/subscriptions/sub/resourceGroups/rg");
} else if (args[0] === "resource" && args[1] === "list") {
  console.log(JSON.stringify(["teams", "office365groups"]));
} else if (args[0] === "resource" && args[1] === "show") {
  if (args.includes("properties.api.id")) {
    console.log("/subscriptions/sub/providers/Microsoft.Web/locations/westus2/managedApis/" +
      (args.includes("office365groups") ? "office365groups" : "teams"));
  } else {
    console.log(args.includes("office365groups") ? process.env.GROUPS_STATUS : "Connected");
  }
} else {
  throw new Error("Unexpected Azure command: " + args.join(" "));
}
`;
  for (const command of ["az", "azd"]) {
    writeFileSync(join(temporary, command), fakeCli, { mode: 0o700 });
  }
  try {
    for (const { status, discover } of [
      { status: "Connected", discover: false },
      { status: "Error", discover: false },
      { status: "Connected", discover: true },
    ]) {
      writeFileSync(calls, "");
      const result = spawnSync(process.execPath, ["--import", "tsx", "hooks/logic-app-preprovision.ts"], {
        cwd: root,
        encoding: "utf8",
        env: {
          PATH: `${temporary}:${process.env.PATH}`,
          AZURE_SUBSCRIPTION_ID: "sub",
          AZURE_RESOURCE_GROUP: "rg",
          TEAMS_CONNECTION_NAME: discover ? "" : "teams",
          OFFICE365_GROUPS_CONNECTION_NAME: discover ? "" : "office365groups",
          CALL_LOG: calls,
          GROUPS_STATUS: status,
        },
      });
      assert.equal(result.status, 0, result.stderr);
      const updates = readFileSync(calls, "utf8").trim().split("\n")
        .map(line => JSON.parse(line) as string[]);
      assert.ok(updates.some(args => args[2] === "CREATE_TEAMS_CONNECTION" && args[3] === "false"));
      assert.ok(updates.some(args =>
        args[2] === "CREATE_OFFICE365_GROUPS_CONNECTION" && args[3] === String(status !== "Connected")));
      assert.ok(updates.some(args =>
        args[2] === "LOGIC_APP_WORKFLOW_ENABLED" && args[3] === String(status === "Connected")));
      if (discover) {
        assert.ok(updates.some(args =>
          args[2] === "OFFICE365_GROUPS_CONNECTION_NAME_OVERRIDE" && args[3] === "office365groups"));
      }
    }
  } finally {
    rmSync(temporary, { recursive: true, force: true });
  }
});

test("matches a detailed managed API resource ID", () => {
  assert.equal(
    isManagedApiConnection(
      "/subscriptions/sub/providers/Microsoft.Web/locations/centralus/managedApis/teams",
      "teams",
    ),
    true,
  );
  assert.equal(
    isManagedApiConnection(
      "/subscriptions/sub/providers/Microsoft.Web/locations/centralus/managedApis/azureblob",
      "teams",
    ),
    false,
  );
});