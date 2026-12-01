import { mkdtemp, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { afterEach, describe, expect, it } from "vitest";
import { loadRepoEnv } from "../src/commands.js";

describe("loadRepoEnv", () => {
  const testVar = "TSPCLIENT_TEST_LOAD_REPO_ENV_VAR";
  const originalValue = process.env[testVar];
  const tempDirs: string[] = [];

  async function makeTempDir(): Promise<string> {
    const dir = await mkdtemp(join(tmpdir(), "tsp-client-env-"));
    tempDirs.push(dir);
    return dir;
  }

  afterEach(async () => {
    if (originalValue === undefined) {
      delete process.env[testVar];
    } else {
      process.env[testVar] = originalValue;
    }

    while (tempDirs.length > 0) {
      await rm(tempDirs.pop()!, { recursive: true, force: true });
    }
  });

  it("populates unset environment variables from .env", async () => {
    delete process.env[testVar];
    const dir = await makeTempDir();
    await writeFile(join(dir, ".env"), `${testVar}=from-file\n`, "utf8");

    loadRepoEnv(dir);

    expect(process.env[testVar]).toBe("from-file");
  });

  it("preserves already-set environment variables", async () => {
    process.env[testVar] = "already-set";
    const dir = await makeTempDir();
    await writeFile(join(dir, ".env"), `${testVar}=from-file\n`, "utf8");

    loadRepoEnv(dir);

    expect(process.env[testVar]).toBe("already-set");
  });

  it("silently ignores a missing .env file", async () => {
    delete process.env[testVar];
    const dir = await makeTempDir();

    expect(() => loadRepoEnv(dir)).not.toThrow();
    expect(process.env[testVar]).toBeUndefined();
  });
});
