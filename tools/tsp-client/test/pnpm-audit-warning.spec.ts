import { chmod, mkdir, mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { delimiter, dirname, join } from "node:path";
import { afterEach, expect, it, vi } from "vitest";
import { generateLockFileCommandCore, installDependencies } from "../src/commands.js";
import { getRepoRoot } from "../src/git.js";
import { Logger } from "../src/log.js";
import { auditPnpmDependencies } from "../src/pnpm.js";

vi.mock("../src/git.js", async (importOriginal) => ({
  ...(await importOriginal<typeof import("../src/git.js")>()),
  getRepoRoot: vi.fn(),
}));

let root: string | undefined;
afterEach(async () => {
  vi.restoreAllMocks();
  vi.unstubAllEnvs();
  if (root) await rm(root, { recursive: true, force: true });
  root = undefined;
});

async function fixture() {
  root = await mkdtemp(join(tmpdir(), "tsp-audit-warning-"));
  const bin = join(root, "bin");
  const marker = join(root, "pnpm-events");
  await mkdir(bin);
  await writeFile(
    join(bin, "pnpm-fixture.mjs"),
    `import {appendFileSync} from 'node:fs'; const a=process.argv.slice(2);` +
      `if(a.includes('--version'))console.log('12.6.0');` +
      `else if(a.includes('install'))appendFileSync(${JSON.stringify(marker)},'install\\n');` +
      `else if(a.includes('audit'))appendFileSync(${JSON.stringify(marker)},'audit\\n');\n`,
  );
  if (process.platform === "win32") {
    await writeFile(
      join(bin, "pnpm.cmd"),
      `@echo off\r\n"${process.execPath}" "%~dp0pnpm-fixture.mjs" %*\r\n`,
    );
  } else {
    await writeFile(
      join(bin, "pnpm"),
      `#!${process.execPath}\nimport(${JSON.stringify(join(bin, "pnpm-fixture.mjs"))});\n`,
    );
    await chmod(join(bin, "pnpm"), 0o755);
  }
  for (const key of Object.keys(process.env)) {
    if (/^npm_config_(audit|workspace|workspaces|userconfig|globalconfig|cache)$/i.test(key)) {
      vi.stubEnv(key, undefined);
    }
  }
  const userConfig = join(root, "default-user.npmrc"),
    globalConfig = join(root, "default-global.npmrc");
  await writeFile(userConfig, "");
  await writeFile(globalConfig, "");
  vi.stubEnv("HOME", root);
  vi.stubEnv("NPM_CONFIG_USERCONFIG", userConfig);
  vi.stubEnv("NPM_CONFIG_GLOBALCONFIG", globalConfig);
  vi.stubEnv("npm_config_cache", join(root, "npm-cache"));
  vi.stubEnv("PATH", [bin, dirname(process.execPath)].join(delimiter));
  return { dir: root, bin, marker };
}

it("warns and skips pnpm audit without exposing npm lookup diagnostics", async () => {
  const { dir, bin, marker } = await fixture();
  const script = join(bin, "npm-fixture.mjs");
  await writeFile(script, "process.stderr.write('private-token'); process.exit(1);\n");
  if (process.platform === "win32") {
    await writeFile(
      join(bin, "npm.cmd"),
      `@echo off\r\n"${process.execPath}" "%~dp0npm-fixture.mjs" %*\r\n`,
    );
  } else {
    await writeFile(
      join(bin, "npm"),
      `#!${process.execPath}\nimport(${JSON.stringify(script)});\n`,
    );
    await chmod(join(bin, "npm"), 0o755);
  }
  const warnings = vi.spyOn(Logger, "warn").mockImplementation(() => {});
  await expect(auditPnpmDependencies(dir)).resolves.toBeUndefined();
  expect(warnings).toHaveBeenCalledWith(
    expect.stringMatching(/could not determine.*audit.*not run/i),
  );
  expect(warnings.mock.calls.flat().join("\n")).not.toContain("private-token");
  await expect(readFile(marker)).rejects.toMatchObject({ code: "ENOENT" });
});

it("warns and skips pnpm audit if npm is unavailable", async () => {
  const { dir, bin, marker } = await fixture();
  vi.stubEnv("PATH", bin);
  const warnings = vi.spyOn(Logger, "warn").mockImplementation(() => {});
  await expect(auditPnpmDependencies(dir)).resolves.toBeUndefined();
  expect(warnings).toHaveBeenCalledWith(
    expect.stringMatching(/could not determine.*audit.*not run/i),
  );
  await expect(readFile(marker)).rejects.toMatchObject({ code: "ENOENT" });
});

it.each([false, true])(
  "preserves known npm audit policy without warnings (enabled: %s)",
  async (enabled) => {
    const { dir, marker } = await fixture();
    vi.stubEnv("npm_config_audit", String(enabled));
    const warnings = vi.spyOn(Logger, "warn").mockImplementation(() => {});
    await expect(auditPnpmDependencies(dir)).resolves.toBeUndefined();
    if (enabled) expect(await readFile(marker, "utf8")).toBe("audit\n");
    else await expect(readFile(marker)).rejects.toMatchObject({ code: "ENOENT" });
    expect(warnings).not.toHaveBeenCalled();
  },
);

it("runs enabled pnpm audit and keeps audit failures non-fatal", async () => {
  const { dir, bin, marker } = await fixture();
  await writeFile(
    join(bin, "pnpm-fixture.mjs"),
    `import {appendFileSync} from 'node:fs'; const a=process.argv.slice(2);` +
      `if(a.includes('--version'))console.log('12.6.0');` +
      `else if(a.includes('audit')){appendFileSync(${JSON.stringify(marker)},'audit\\n');process.exitCode=2;}\n`,
  );
  vi.stubEnv("npm_config_audit", "true");
  const warnings = vi.spyOn(Logger, "warn").mockImplementation(() => {});
  await expect(auditPnpmDependencies(dir)).resolves.toBeUndefined();
  expect(await readFile(marker, "utf8")).toBe("audit\n");
  expect(warnings).toHaveBeenCalledWith(
    expect.stringMatching(/pnpm audit reported findings or could not complete/i),
  );
});

it("generates an emitter lock when npm is unavailable, warning and skipping audit", async () => {
  const { dir, bin, marker } = await fixture();
  const manifest = join(dir, "emitter.json");
  await writeFile(manifest, JSON.stringify({ name: "emitter", version: "1.0.0" }));
  await writeFile(
    join(bin, "pnpm-fixture.mjs"),
    `import {appendFileSync,writeFileSync} from 'node:fs'; import {join} from 'node:path'; const a=process.argv.slice(2);` +
      `if(a.includes('--version'))console.log('12.6.0');` +
      `else if(a.includes('install')){appendFileSync(${JSON.stringify(marker)},'install\\n');writeFileSync(join(a[a.indexOf('--dir')+1],'pnpm-lock.yaml'),\"lockfileVersion: '9.0'\\n\");}` +
      `else if(a.includes('audit'))appendFileSync(${JSON.stringify(marker)},'audit\\n');\n`,
  );
  vi.stubEnv("PATH", bin);
  vi.mocked(getRepoRoot).mockResolvedValue(dir);
  const warnings = vi.spyOn(Logger, "warn").mockImplementation(() => {});
  await expect(generateLockFileCommandCore(dir, manifest, [], "pnpm")).resolves.toBeUndefined();
  expect(await readFile(marker, "utf8")).toBe("install\n");
  expect(await readFile(join(dir, "emitter-pnpm-lock.yaml"), "utf8")).toContain("lockfileVersion");
  expect(warnings).toHaveBeenCalledWith(
    expect.stringMatching(/could not determine.*audit.*not run/i),
  );
});

it("does not hide a pnpm installation failure", async () => {
  const { dir, bin, marker } = await fixture();
  const eng = join(dir, "eng"),
    destination = join(dir, "destination");
  await mkdir(eng);
  await mkdir(destination);
  await writeFile(join(eng, "emitter-package.json"), JSON.stringify({ name: "emitter" }));
  await writeFile(join(eng, "emitter-package-pnpm-lock.yaml"), "lockfileVersion: '9.0'\n");
  await writeFile(
    join(bin, "pnpm-fixture.mjs"),
    `import {appendFileSync} from 'node:fs'; const a=process.argv.slice(2);` +
      `if(a.includes('--version'))console.log('12.6.0');` +
      `else if(a.includes('install')){appendFileSync(${JSON.stringify(marker)},'install\\n');process.exitCode=2;}\n`,
  );
  vi.stubEnv("PATH", bin);
  vi.mocked(getRepoRoot).mockResolvedValue(dir);
  const warnings = vi.spyOn(Logger, "warn").mockImplementation(() => {});
  await expect(installDependencies({ path: destination })).rejects.toThrow(/pnpm install failed/i);
  expect(await readFile(marker, "utf8")).toBe("install\n");
  expect(warnings).not.toHaveBeenCalledWith(
    expect.stringMatching(/could not determine.*audit.*not run/i),
  );
});

it("completes a standalone install when npm is unavailable, warning and skipping audit", async () => {
  const { dir, bin, marker } = await fixture();
  const eng = join(dir, "eng"),
    destination = join(dir, "destination");
  await mkdir(eng);
  await mkdir(destination);
  await writeFile(join(eng, "emitter-package.json"), JSON.stringify({ name: "emitter" }));
  await writeFile(join(eng, "emitter-package-pnpm-lock.yaml"), "lockfileVersion: '9.0'\n");
  vi.stubEnv("PATH", bin);
  vi.mocked(getRepoRoot).mockResolvedValue(dir);
  const warnings = vi.spyOn(Logger, "warn").mockImplementation(() => {});
  await expect(installDependencies({ path: destination })).resolves.toBeUndefined();
  expect(await readFile(marker, "utf8")).toBe("install\n");
  expect(warnings).toHaveBeenCalledWith(
    expect.stringMatching(/could not determine.*audit.*not run/i),
  );
});

it.each(["project configuration", "environment"])(
  "warns and skips audit for an intact npm workspace root enabled by %s",
  async (source) => {
    const { dir, marker } = await fixture();
    const member = join(dir, "packages", "member");
    await mkdir(member, { recursive: true });
    const manifest = JSON.stringify({ private: true, workspaces: ["packages/*"] });
    await writeFile(join(dir, "package.json"), manifest);
    await writeFile(
      join(member, "package.json"),
      JSON.stringify({ name: "member", version: "1.0.0" }),
    );
    await writeFile(
      join(dir, ".npmrc"),
      source === "project configuration" ? "workspaces=true\naudit=false\n" : "audit=false\n",
    );
    if (source === "environment") vi.stubEnv("npm_config_workspaces", "true");
    const warnings = vi.spyOn(Logger, "warn").mockImplementation(() => {});
    await expect(auditPnpmDependencies(dir)).resolves.toBeUndefined();
    expect(await readFile(join(dir, "package.json"), "utf8")).toBe(manifest);
    expect(warnings).toHaveBeenCalledWith(
      expect.stringMatching(/could not determine.*audit.*not run/i),
    );
    await expect(readFile(marker)).rejects.toMatchObject({ code: "ENOENT" });
  },
);

it("completes an install with the npm workspace flag and global audit opt-out without sending an audit", async () => {
  const { dir, marker } = await fixture();
  const eng = join(dir, "eng"),
    globalConfig = join(dir, "global.npmrc"),
    userConfig = join(dir, "user.npmrc");
  await mkdir(eng);
  await writeFile(
    join(dir, "package.json"),
    JSON.stringify({ private: true, workspaces: ["packages/*"] }),
  );
  await writeFile(join(dir, ".npmrc"), "workspaces=true\n");
  await writeFile(globalConfig, "audit=false\n");
  await writeFile(userConfig, "");
  await writeFile(join(eng, "emitter-package.json"), JSON.stringify({ name: "emitter" }));
  await writeFile(join(eng, "emitter-package-pnpm-lock.yaml"), "lockfileVersion: '9.0'\n");
  vi.stubEnv("NPM_CONFIG_USERCONFIG", userConfig);
  vi.stubEnv("NPM_CONFIG_GLOBALCONFIG", globalConfig);
  vi.stubEnv("npm_config_audit", undefined);
  vi.stubEnv("NPM_CONFIG_AUDIT", undefined);
  vi.mocked(getRepoRoot).mockResolvedValue(dir);
  const warnings = vi.spyOn(Logger, "warn").mockImplementation(() => {});
  await expect(installDependencies({ path: dir })).resolves.toBeUndefined();
  expect(await readFile(marker, "utf8")).toBe("install\n");
  expect(warnings).toHaveBeenCalledWith(
    expect.stringMatching(/could not determine.*audit.*not run/i),
  );
});

it.each([false, true])(
  "completes a standalone workspace install and skips audit when its policy is unknown (root audit: %s)",
  async (enabled) => {
    const { dir, marker } = await fixture();
    const eng = join(dir, "eng"),
      destination = join(dir, "packages", "member");
    await mkdir(eng);
    await mkdir(destination, { recursive: true });
    await writeFile(
      join(dir, "package.json"),
      JSON.stringify({ private: true, workspaces: ["packages/*"] }),
    );
    await writeFile(join(dir, ".npmrc"), `workspaces=true\naudit=${enabled}\n`);
    await writeFile(join(destination, ".npmrc"), `audit=${!enabled}\n`);
    await writeFile(
      join(destination, "package.json"),
      JSON.stringify({ name: "old-member", version: "1.0.0" }),
    );
    await writeFile(
      join(eng, "emitter-package.json"),
      JSON.stringify({ name: "member", version: "1.0.0" }),
    );
    await writeFile(join(eng, "emitter-package-pnpm-lock.yaml"), "lockfileVersion: '9.0'\n");
    await writeFile(join(dir, "user.npmrc"), "audit=true\n");
    vi.stubEnv("NPM_CONFIG_USERCONFIG", join(dir, "user.npmrc"));
    vi.stubEnv("npm_config_audit", undefined);
    vi.stubEnv("NPM_CONFIG_AUDIT", undefined);
    vi.mocked(getRepoRoot).mockResolvedValue(dir);
    const warnings = vi.spyOn(Logger, "warn").mockImplementation(() => {});
    await expect(installDependencies({ path: destination })).resolves.toBeUndefined();
    expect(await readFile(marker, "utf8")).toBe("install\n");
    expect(warnings).toHaveBeenCalledWith(
      expect.stringMatching(/could not determine.*audit.*not run/i),
    );
  },
);
