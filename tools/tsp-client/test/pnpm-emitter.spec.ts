import { execFileSync } from "node:child_process";
import { mkdir, mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { joinPaths } from "@typespec/compiler";
import { afterEach, describe, expect, it, vi } from "vitest";
import { doesFileExist } from "../src/network.ts";
import { getConfiguredPackageManager } from "../src/utils.ts";
import * as npmModule from "../src/npm.ts";
import * as typespecModule from "../src/typespec.ts";
import { generateCommand, installDependencies } from "../src/commands.ts";

async function createTempRepo(prefix: string): Promise<string> {
  const dir = await mkdtemp(join(tmpdir(), prefix));
  execFileSync("git", ["init", "-q", dir]);
  await mkdir(join(dir, "eng"), { recursive: true });
  return dir;
}

describe.sequential("pnpm emitter support", () => {
  const tempDirs: string[] = [];
  const originalCwd = process.cwd();
  const originalForceInstall = process.env["TSPCLIENT_FORCE_INSTALL"];
  const originalCi = process.env["CI"];

  afterEach(async () => {
    vi.restoreAllMocks();
    process.chdir(originalCwd);
    if (originalForceInstall === undefined) {
      delete process.env["TSPCLIENT_FORCE_INSTALL"];
    } else {
      process.env["TSPCLIENT_FORCE_INSTALL"] = originalForceInstall;
    }
    if (originalCi === undefined) {
      delete process.env["CI"];
    } else {
      process.env["CI"] = originalCi;
    }
    while (tempDirs.length > 0) {
      const dir = tempDirs.pop()!;
      await rm(dir, { recursive: true, force: true });
    }
  });

  it("defaults to npm and validates packageManager in eng/tsp-client-config.yaml", async () => {
    const repo = await createTempRepo("tsp-pnpm-config-");
    tempDirs.push(repo);

    expect(await getConfiguredPackageManager(repo)).toBe("npm");

    await writeFile(join(repo, "eng", "tsp-client-config.yaml"), "packageManager: pnpm\n");
    expect(await getConfiguredPackageManager(repo)).toBe("pnpm");

    await writeFile(join(repo, "eng", "tsp-client-config.yaml"), "packageManager: npm\n");
    expect(await getConfiguredPackageManager(repo)).toBe("npm");

    await writeFile(join(repo, "eng", "tsp-client-config.yaml"), "packageManager: yarn\n");
    await expect(getConfiguredPackageManager(repo)).rejects.toThrow(
      'Unsupported packageManager "yarn"',
    );
  });

  it("runs isolated pnpm install during generate when configured", async () => {
    const repo = await createTempRepo("tsp-pnpm-generate-");
    tempDirs.push(repo);

    await writeFile(join(repo, "eng", "tsp-client-config.yaml"), "packageManager: pnpm\n");
    await writeFile(
      join(repo, "eng", "emitter-package.json"),
      JSON.stringify({
        main: "dist/src/index.js",
        dependencies: { "@azure-tools/typespec-csharp": "0.1.0" },
      }),
    );

    const outputDir = join(repo, "sdk", "svc", "pkg");
    const tempRoot = joinPaths(outputDir, "TempTypeSpecFiles");
    const srcDir = joinPaths(tempRoot, "SpecProj");
    await mkdir(srcDir, { recursive: true });
    await writeFile(
      join(outputDir, "tsp-location.yaml"),
      "directory: specification/svc/SpecProj\ncommit: 0123456789abcdef0123456789abcdef01234567\nrepo: Azure/azure-rest-api-specs\n",
    );
    await writeFile(join(srcDir, "main.tsp"), "namespace Test;\n");
    await writeFile(join(srcDir, "tspconfig.yaml"), "emit: []\n");
    await writeFile(
      join(tempRoot, "package.json"),
      JSON.stringify({
        dependencies: {},
        overrides: { "@azure-tools/generator-foo": "1.2.3" },
      }),
    );

    const pnpmSpy = vi.spyOn(npmModule, "pnpmCommand").mockResolvedValue(undefined);
    const npmSpy = vi.spyOn(npmModule, "npmCommand").mockResolvedValue(undefined);
    vi.spyOn(typespecModule, "compileTsp").mockResolvedValue({
      success: true,
      exampleCmd: "npx tsp compile",
    });

    process.env["TSPCLIENT_FORCE_INSTALL"] = "true";
    await generateCommand({ "output-dir": outputDir, "save-inputs": true });

    expect(pnpmSpy).toHaveBeenCalledTimes(1);
    expect(pnpmSpy).toHaveBeenCalledWith(tempRoot, [
      "install",
      "--ignore-workspace",
      "--no-lockfile",
      "--force",
    ]);
    expect(npmSpy).not.toHaveBeenCalled();

    const stagedPkg = JSON.parse(await readFile(join(tempRoot, "package.json"), "utf8"));
    expect(stagedPkg.pnpm?.overrides).toEqual({ "@azure-tools/generator-foo": "1.2.3" });
  });

  it("rejects nested npm overrides when packageManager is pnpm", async () => {
    const repo = await createTempRepo("tsp-pnpm-nested-overrides-");
    tempDirs.push(repo);

    await writeFile(join(repo, "eng", "tsp-client-config.yaml"), "packageManager: pnpm\n");
    await writeFile(
      join(repo, "eng", "emitter-package.json"),
      JSON.stringify({
        main: "dist/src/index.js",
        dependencies: { "@azure-tools/typespec-csharp": "0.1.0" },
        overrides: { "@azure-tools/typespec-csharp": { "@typespec/compiler": "1.0.0" } },
      }),
    );

    const installDir = join(repo, "install-target");
    await mkdir(installDir, { recursive: true });
    const pnpmSpy = vi.spyOn(npmModule, "pnpmCommand").mockResolvedValue(undefined);

    process.chdir(repo);
    await expect(installDependencies({ path: installDir })).rejects.toThrow(
      'Nested npm "overrides" entry "@azure-tools/typespec-csharp"',
    );
    expect(pnpmSpy).not.toHaveBeenCalled();
  });

  it("uses npm by default during generate when packageManager is not set", async () => {
    const repo = await createTempRepo("tsp-npm-generate-");
    tempDirs.push(repo);

    await writeFile(
      join(repo, "eng", "emitter-package.json"),
      JSON.stringify({
        main: "dist/src/index.js",
        dependencies: { "@azure-tools/typespec-csharp": "0.1.0" },
      }),
    );

    const outputDir = join(repo, "sdk", "svc", "pkg");
    const tempRoot = joinPaths(outputDir, "TempTypeSpecFiles");
    const srcDir = joinPaths(tempRoot, "SpecProj");
    await mkdir(srcDir, { recursive: true });
    await writeFile(
      join(outputDir, "tsp-location.yaml"),
      "directory: specification/svc/SpecProj\ncommit: 0123456789abcdef0123456789abcdef01234567\nrepo: Azure/azure-rest-api-specs\n",
    );
    await writeFile(join(srcDir, "main.tsp"), "namespace Test;\n");
    await writeFile(join(srcDir, "tspconfig.yaml"), "emit: []\n");
    await writeFile(join(tempRoot, "package.json"), JSON.stringify({ dependencies: {} }));
    await writeFile(join(tempRoot, "package-lock.json"), "{}");

    const pnpmSpy = vi.spyOn(npmModule, "pnpmCommand").mockResolvedValue(undefined);
    const npmSpy = vi.spyOn(npmModule, "npmCommand").mockResolvedValue(undefined);
    vi.spyOn(typespecModule, "compileTsp").mockResolvedValue({
      success: true,
      exampleCmd: "npx tsp compile",
    });

    await generateCommand({ "output-dir": outputDir, "save-inputs": true });

    expect(pnpmSpy).not.toHaveBeenCalled();
    expect(npmSpy).toHaveBeenCalledWith(srcDir, ["ci"]);
  });

  it("runs isolated pnpm install in install-dependencies without modifying ancestor workspaces", async () => {
    const repo = await createTempRepo("tsp-pnpm-install-deps-");
    tempDirs.push(repo);

    await writeFile(join(repo, "pnpm-workspace.yaml"), "packages:\n  - sdk/*/*\n");
    await writeFile(join(repo, "eng", "tsp-client-config.yaml"), "packageManager: pnpm\n");
    await writeFile(
      join(repo, "eng", "emitter-package.json"),
      JSON.stringify({ name: "emitter-test", version: "0.0.0", dependencies: {} }),
    );

    const installDir = join(repo, "sdk", "svc", "pkg", "TempTypeSpecFiles");
    await mkdir(installDir, { recursive: true });

    process.chdir(repo);
    process.env["CI"] = "true";
    await installDependencies({ path: installDir });

    expect(await doesFileExist(join(installDir, "package.json"))).toBe(true);
    expect(await doesFileExist(join(installDir, "pnpm-lock.yaml"))).toBe(false);
    expect(await doesFileExist(join(repo, "pnpm-lock.yaml"))).toBe(false);
  });
});
