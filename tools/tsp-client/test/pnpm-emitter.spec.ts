import { lstat, mkdir, mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { joinPaths, resolvePath } from "@typespec/compiler";
import { afterEach, describe, expect, it, vi } from "vitest";
import {
  generateCommand,
  generateConfigFilesCommand,
  generateLockFileCommand,
  installDependencies,
  syncCommand,
} from "../src/commands.js";
import { getRepoRoot } from "../src/git.js";
import * as npm from "../src/npm.js";
import * as typespec from "../src/typespec.js";

vi.mock("../src/git.js", async (importOriginal) => ({
  ...(await importOriginal<typeof import("../src/git.js")>()),
  getRepoRoot: vi.fn(),
}));

let root: string | undefined;

async function setupFixture() {
  root = await mkdtemp(join(tmpdir(), "tsp-pnpm-"));
  const eng = join(root, "eng");
  const output = join(root, "sdk");
  const spec = join(root, "spec");
  await Promise.all([eng, output, spec].map((dir) => mkdir(dir, { recursive: true })));
  await writeFile(
    join(eng, "emitter-package.json"),
    JSON.stringify({ dependencies: { "@azure-tools/typespec-csharp": "1.0.0" } }),
  );
  await writeFile(join(spec, "main.tsp"), "namespace Example;\n");
  await writeFile(join(spec, "tspconfig.yaml"), "emit:\n  - '@azure-tools/typespec-csharp'\n");
  await writeFile(
    join(output, "tsp-location.yaml"),
    "directory: spec\ncommit: test\nrepo: Azure/test\nadditionalDirectories: []\n",
  );
  vi.mocked(getRepoRoot).mockResolvedValue(root);
  return { root, eng, output, spec };
}

afterEach(async () => {
  if (root) await rm(root, { recursive: true, force: true });
  root = undefined;
  vi.restoreAllMocks();
  vi.unstubAllEnvs();
  vi.clearAllMocks();
});

describe("pnpm emitter dependencies", () => {
  it("stages pnpm lockfile and default workspace on sync, and cleans up when switching back to npm", async () => {
    const { eng, output, spec } = await setupFixture();
    await writeFile(join(eng, "emitter-package-pnpm-lock.yaml"), "lockfileVersion: '9.0'\n");

    await syncCommand({ "output-dir": output, "local-spec-repo": spec });

    const tempRoot = join(output, "TempTypeSpecFiles");
    expect(await readFile(join(tempRoot, "pnpm-lock.yaml"), "utf8")).toBe(
      "lockfileVersion: '9.0'\n",
    );
    expect(await readFile(join(tempRoot, "pnpm-workspace.yaml"), "utf8")).toBe("packages: []\n");

    // Switching back to npm removes stale pnpm files and stages package-lock.json
    await rm(join(eng, "emitter-package-pnpm-lock.yaml"));
    await writeFile(join(eng, "emitter-package-lock.json"), '{"lockfileVersion":3}');

    await syncCommand({ "output-dir": output, "local-spec-repo": spec });

    await expect(lstat(join(tempRoot, "pnpm-lock.yaml"))).rejects.toMatchObject({ code: "ENOENT" });
    await expect(lstat(join(tempRoot, "pnpm-workspace.yaml"))).rejects.toMatchObject({
      code: "ENOENT",
    });
    expect(await readFile(join(tempRoot, "package-lock.json"), "utf8")).toBe(
      '{"lockfileVersion":3}',
    );
  });

  it("copies an existing pnpm workspace sidecar verbatim on sync", async () => {
    const { eng, output, spec } = await setupFixture();
    const sidecar = "packages: []\nonlyBuiltDependencies:\n  - esbuild\n";
    await writeFile(join(eng, "emitter-package-pnpm-lock.yaml"), "lockfileVersion: '9.0'\n");
    await writeFile(join(eng, "emitter-package-pnpm-workspace.yaml"), sidecar);

    await syncCommand({ "output-dir": output, "local-spec-repo": spec });

    expect(await readFile(join(output, "TempTypeSpecFiles", "pnpm-workspace.yaml"), "utf8")).toBe(
      sidecar,
    );
  });

  it("runs pnpm install --frozen-lockfile during generate when pnpm lock exists", async () => {
    const { eng, output, spec } = await setupFixture();
    await writeFile(join(eng, "emitter-package-pnpm-lock.yaml"), "lockfileVersion: '9.0'\n");
    await syncCommand({ "output-dir": output, "local-spec-repo": spec });

    const pnpmSpy = vi.spyOn(npm, "pnpmCommand").mockResolvedValue();
    const npmSpy = vi.spyOn(npm, "npmCommand").mockResolvedValue();
    vi.spyOn(typespec, "compileTsp").mockResolvedValue({ success: true, output: "" });

    vi.stubEnv("TSPCLIENT_FORCE_INSTALL", "true");
    await generateCommand({ "output-dir": output, "save-inputs": true });

    expect(npmSpy).not.toHaveBeenCalled();
    expect(pnpmSpy).toHaveBeenCalledWith(joinPaths(output, "TempTypeSpecFiles"), [
      "install",
      "--frozen-lockfile",
      "--force",
    ]);
  });

  it("keeps npm install path unchanged when no pnpm lock exists", async () => {
    const { eng, output, spec } = await setupFixture();
    await writeFile(join(eng, "emitter-package-lock.json"), '{"lockfileVersion":3}');
    await syncCommand({ "output-dir": output, "local-spec-repo": spec });

    const pnpmSpy = vi.spyOn(npm, "pnpmCommand").mockResolvedValue();
    const npmSpy = vi.spyOn(npm, "npmCommand").mockResolvedValue();
    vi.spyOn(typespec, "compileTsp").mockResolvedValue({ success: true, output: "" });

    await generateCommand({ "output-dir": output, "save-inputs": true });

    expect(pnpmSpy).not.toHaveBeenCalled();
    expect(npmSpy).toHaveBeenCalledWith(joinPaths(output, "TempTypeSpecFiles", "spec"), ["ci"]);
  });

  it("generates pnpm lockfile via pnpm install --lockfile-only and cleans up temp dir", async () => {
    const { eng, output } = await setupFixture();
    const sidecar = "packages: []\noverrides:\n  foo: 1.0.0\n";
    await writeFile(join(eng, "emitter-package-pnpm-workspace.yaml"), sidecar);

    const pnpmSpy = vi.spyOn(npm, "pnpmCommand").mockImplementation(async (dir) => {
      expect(await readFile(join(dir, "pnpm-workspace.yaml"), "utf8")).toBe(sidecar);
      await writeFile(join(dir, "pnpm-lock.yaml"), "lockfileVersion: '9.0'\n");
    });

    await generateLockFileCommand({ "output-dir": output, "package-manager": "pnpm" });

    expect(pnpmSpy).toHaveBeenCalledWith(joinPaths(output, "TempTypeSpecFiles"), [
      "install",
      "--lockfile-only",
      "--no-frozen-lockfile",
    ]);
    expect(await readFile(join(eng, "emitter-package-pnpm-lock.yaml"), "utf8")).toBe(
      "lockfileVersion: '9.0'\n",
    );
    await expect(lstat(join(output, "TempTypeSpecFiles"))).rejects.toMatchObject({
      code: "ENOENT",
    });
  });

  it("validates package-manager selection and incompatible npm flags", async () => {
    const { eng, output, root: repoRoot } = await setupFixture();
    await writeFile(join(eng, "emitter-package-pnpm-lock.yaml"), "lockfileVersion: '9.0'\n");

    await expect(
      generateLockFileCommand({ "output-dir": output, "package-manager": "npm" }),
    ).rejects.toThrow("Remove the emitter pnpm lock before switching to npm");

    await expect(
      generateLockFileCommand({ "output-dir": output, "npm-args": "--legacy-peer-deps" }),
    ).rejects.toThrow("--npm-args cannot be used with pnpm");

    const emitterSrcPkg = join(repoRoot, "emitter-src-package.json");
    const overridesPath = join(repoRoot, "overrides.json");
    await writeFile(
      emitterSrcPkg,
      JSON.stringify({ name: "@azure-tools/typespec-csharp", version: "1.0.0" }),
    );
    await writeFile(overridesPath, JSON.stringify({ foo: "1.0.0" }));

    await expect(
      generateConfigFilesCommand({
        "output-dir": output,
        "package-json": emitterSrcPkg,
        overrides: overridesPath,
        "package-manager": "pnpm",
      }),
    ).rejects.toThrow("--overrides uses npm override semantics");
  });

  it("installs dependencies with pnpm and refuses to overwrite unrelated pnpm files", async () => {
    const { eng, root: repoRoot } = await setupFixture();
    await writeFile(join(eng, "emitter-package-pnpm-lock.yaml"), "lockfileVersion: '9.0'\n");
    const dest = join(repoRoot, "install-dest");
    await mkdir(dest, { recursive: true });

    const pnpmSpy = vi.spyOn(npm, "pnpmCommand").mockResolvedValue();

    await installDependencies({ path: dest });

    expect(await readFile(join(dest, "pnpm-lock.yaml"), "utf8")).toBe("lockfileVersion: '9.0'\n");
    expect(await readFile(join(dest, "pnpm-workspace.yaml"), "utf8")).toBe("packages: []\n");
    expect(pnpmSpy).toHaveBeenCalledWith(resolvePath(dest), ["install", "--frozen-lockfile"]);

    // Unrelated workspace file must not be overwritten
    await writeFile(join(dest, "pnpm-workspace.yaml"), "packages:\n  - sdk/*\n");
    await expect(installDependencies({ path: dest })).rejects.toThrow("Refusing to overwrite");
  });

  it("generates and installs an empty pnpm lockfile end-to-end with real pnpm", async () => {
    const { eng, output, root: repoRoot } = await setupFixture();
    await writeFile(join(eng, "emitter-package.json"), JSON.stringify({ dependencies: {} }));

    await generateLockFileCommand({ "output-dir": output, "package-manager": "pnpm" });

    const lock = await readFile(join(eng, "emitter-package-pnpm-lock.yaml"), "utf8");
    expect(lock).toContain("lockfileVersion:");

    const dest = join(repoRoot, "e2e-install");
    await mkdir(dest, { recursive: true });
    await installDependencies({ path: dest });
    expect(await readFile(join(dest, "pnpm-lock.yaml"), "utf8")).toBe(lock);
  });
});
