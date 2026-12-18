import { execFileSync } from "node:child_process";
import { mkdir, mkdtemp, readFile, realpath, rm, writeFile } from "node:fs/promises";
import { createRequire } from "node:module";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { joinPaths } from "@typespec/compiler";
import { parse as parseYaml } from "yaml";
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
    expect(pnpmSpy).toHaveBeenCalledWith(tempRoot, ["install", "--no-lockfile", "--force"]);
    expect(npmSpy).not.toHaveBeenCalled();

    const workspaceYaml = parseYaml(await readFile(join(tempRoot, "pnpm-workspace.yaml"), "utf8"));
    expect(workspaceYaml).toEqual({
      packages: [],
      overrides: { "@azure-tools/generator-foo": "1.2.3" },
    });
  });

  it("applies flat npm overrides via pnpm-workspace.yaml during real pnpm install", async () => {
    const work = await mkdtemp(join(tmpdir(), "tsp-pnpm-override-e2e-"));
    tempDirs.push(work);

    const leafV1Dir = join(work, "leaf-v1");
    const leafV2Dir = join(work, "leaf-v2");
    const parentDir = join(work, "parent");
    await mkdir(leafV1Dir, { recursive: true });
    await mkdir(leafV2Dir, { recursive: true });
    await mkdir(parentDir, { recursive: true });

    await writeFile(
      join(leafV1Dir, "package.json"),
      JSON.stringify({ name: "override-leaf", version: "1.0.0" }),
    );
    await writeFile(
      join(leafV2Dir, "package.json"),
      JSON.stringify({ name: "override-leaf", version: "2.0.0" }),
    );
    execFileSync("npm", ["pack", "-s"], { cwd: leafV1Dir, shell: true });
    execFileSync("npm", ["pack", "-s"], { cwd: leafV2Dir, shell: true });

    const leafV1Tgz = joinPaths(leafV1Dir, "override-leaf-1.0.0.tgz");
    const leafV2Tgz = joinPaths(leafV2Dir, "override-leaf-2.0.0.tgz");
    await writeFile(
      join(parentDir, "package.json"),
      JSON.stringify({
        name: "override-parent",
        version: "1.0.0",
        dependencies: { "override-leaf": `file:${leafV1Tgz}` },
      }),
    );
    execFileSync("npm", ["pack", "-s"], { cwd: parentDir, shell: true });
    const parentTgz = joinPaths(parentDir, "override-parent-1.0.0.tgz");

    const repo = await createTempRepo("tsp-pnpm-override-repo-");
    tempDirs.push(repo);
    await writeFile(join(repo, "pnpm-workspace.yaml"), "packages:\n  - sdk/*/*\n");
    await writeFile(join(repo, "eng", "tsp-client-config.yaml"), "packageManager: pnpm\n");
    await writeFile(
      join(repo, "eng", "emitter-package.json"),
      JSON.stringify({
        name: "emitter-override-test",
        version: "0.0.0",
        dependencies: { "override-parent": `file:${parentTgz}` },
        overrides: { "override-leaf": `file:${leafV2Tgz}` },
      }),
    );

    const installDir = join(repo, "sdk", "svc", "pkg", "TempTypeSpecFiles");
    await mkdir(installDir, { recursive: true });

    process.chdir(repo);
    process.env["CI"] = "true";
    await installDependencies({ path: installDir });

    const parentRealPkg = await realpath(
      join(installDir, "node_modules", "override-parent", "package.json"),
    );
    const parentRequire = createRequire(parentRealPkg);
    expect(parentRequire("override-leaf/package.json").version).toBe("2.0.0");
    expect(await doesFileExist(join(repo, "pnpm-lock.yaml"))).toBe(false);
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
