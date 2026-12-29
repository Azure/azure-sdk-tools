import { afterEach, assert, describe, expect, it, vi } from "vitest";
import { Logger } from "../src/log.ts";
import {
  compileTsp,
  discoverEntrypointFile,
  tryParseEmitterOptionAsObject,
} from "../src/typespec.js";
import { joinPaths, resolvePath } from "@typespec/compiler";

describe("Check diagnostic reporting", () => {
  afterEach(() => vi.restoreAllMocks());

  it.skip("Check diagnostic format", async () => {
    const mainFile = await discoverEntrypointFile(
      resolvePath(process.cwd(), "test", "examples", "specification", "diagnostics"),
    );
    const resolvedMainFilePath = resolvePath(
      process.cwd(),
      "test",
      "examples",
      "specification",
      "diagnostics",
      mainFile,
    );
    try {
      const [succeeded, _] = await compileTsp({
        emitterPackage: "@azure-tools/typespec-ts",
        outputPath: joinPaths(process.cwd(), "examples"),
        resolvedMainFilePath: resolvedMainFilePath,
        additionalEmitterOptions: "",
        saveInputs: false,
      });

      // False is returned if diagnostics are reported.
      // TODO: add more checks for specific diagnostics reported.
      assert.isFalse(succeeded);
    } catch (e) {
      assert.fail(`Unexpected failure: ${e}`);
    }
  });

  it("finds explicitly specified entrypoints", async () => {
    let entrypointFile = await discoverEntrypointFile(
      joinPaths(process.cwd(), "test", "examples", "specification", "convert"),
      "Catalog.tsp",
    );
    assert.equal(entrypointFile, "Catalog.tsp");
    // Verify that entrypoint files specified with a forward-slash path in a
    // sub-directory are found, even on Windows where readdir returns paths
    // with back-slash separators.
    entrypointFile = await discoverEntrypointFile(
      joinPaths(process.cwd(), "test", "examples", "specification", "convert"),
      "batch/batch-client.tsp",
    );
    assert.equal(entrypointFile, "batch/batch-client.tsp");
    // Same file, specified with a back-slash separator.
    entrypointFile = await discoverEntrypointFile(
      joinPaths(process.cwd(), "test", "examples", "specification", "convert"),
      "batch\\batch-client.tsp",
    );
    assert.equal(entrypointFile, "batch/batch-client.tsp");
  });

  it.each(["convert", "client-only"])("uses client.tsp and warns for %s", async (project) => {
    const warn = vi.spyOn(Logger, "warn").mockImplementation(() => {});
    const srcDir = joinPaths(process.cwd(), "test", "examples", "specification", project);

    expect(await discoverEntrypointFile(srcDir)).toBe("client.tsp");
    expect(warn).toHaveBeenCalledWith(
      expect.stringContaining("Migrate this TypeSpec project to use main.tsp"),
    );
  });

  it("uses main.tsp without warning when client.tsp is absent", async () => {
    const warn = vi.spyOn(Logger, "warn").mockImplementation(() => {});
    const srcDir = joinPaths(process.cwd(), "test", "examples", "specification", "diagnostics");

    expect(await discoverEntrypointFile(srcDir)).toBe("main.tsp");
    expect(warn).not.toHaveBeenCalled();
  });

  it("Check discoverEntrypointFile() with unexpected entrypoint name", async () => {
    try {
      await discoverEntrypointFile(
        joinPaths(process.cwd(), "test", "examples", "specification", "unexpected-entrypoint-name"),
      );
    } catch (e) {
      assert.equal(e.message, "No main.tsp or client.tsp found");
    }
  });

  describe("tryParseEmitterOptionAsObject", () => {
    it("returns object for JSON object string", () => {
      const str = `{"name":"@azure/eventgrid-namespaces-2","version":"1.0.3"}`;
      const result = tryParseEmitterOptionAsObject(str);

      assert.isObject(result);
      assert.deepEqual(result, {
        name: "@azure/eventgrid-namespaces-2",
        version: "1.0.3",
      });
    });

    it("returns string for string 'true'", () => {
      const str = "true";
      const result = tryParseEmitterOptionAsObject(str);

      assert.isString(result);
      assert.strictEqual(result, "true");
    });

    it("returns string for string 'null'", () => {
      const str = "null";
      const result = tryParseEmitterOptionAsObject(str);

      assert.isString(result);
      assert.strictEqual(result, "null");
    });

    it("returns string for string '[]'", () => {
      const str = "[]";
      const result = tryParseEmitterOptionAsObject(str);

      assert.isString(result);
      assert.strictEqual(result, "[]");
    });

    it("returns string for a normal string", () => {
      const str = "azure";
      const result = tryParseEmitterOptionAsObject(str);

      assert.isString(result);
      assert.strictEqual(result, "azure");
    });

    it("returns string for a path string", () => {
      const str = "sdk/some/path/src/generated";
      const result = tryParseEmitterOptionAsObject(str);

      assert.isString(result);
      assert.strictEqual(result, "sdk/some/path/src/generated");
    });
  });
});
