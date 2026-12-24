import assert from "node:assert/strict";
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";

import { uploadBotConfigs } from "../hooks/lib/upload-bot-configs.js";

for (const existing of [true, false]) {
  test(`routing upload ${existing ? "preserves the live blob" : "creates only missing blobs and cleans temporary files"}`, () => {
    const root = mkdtempSync(join(tmpdir(), "qabot-routing-"));
    mkdirSync(join(root, "dev"));
    writeFileSync(join(root, "dev/channel.yaml"), "endpoint: ${SERVER_BASE_URL}");
    const calls: string[][] = [];
    let uploadedPath: string | undefined;
    try {
      uploadBotConfigs({
        envName: "dev", storageAccountName: "storage", configRoot: root,
        env: existing ? {} : { SERVER_BASE_URL: "https://backend.example.test" },
        log: () => undefined,
        runCommand: args => {
          calls.push(args);
          if (args[2] === "exists") return String(existing);
          uploadedPath = args[args.indexOf("--file") + 1];
          assert.equal(readFileSync(uploadedPath, "utf8"), "endpoint: https://backend.example.test");
          assert.equal(args[args.indexOf("--overwrite") + 1], "false");
          return "";
        },
      });
      assert.equal(calls.length, existing ? 1 : 2);
      if (uploadedPath) assert.equal(existsSync(uploadedPath), false);
    } finally {
      rmSync(root, { recursive: true, force: true });
    }
  });
}
