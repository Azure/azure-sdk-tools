import { execFile } from "node:child_process";
import { createServer, type Server } from "node:http";
import { createRequire } from "node:module";
import {
  chmod,
  lstat,
  mkdir,
  mkdtemp,
  readFile,
  rm,
  stat,
  symlink,
  writeFile,
} from "node:fs/promises";
import { tmpdir } from "node:os";
import { delimiter, dirname, join, resolve } from "node:path";
import { pathToFileURL } from "node:url";
import { promisify } from "node:util";
import { afterEach, expect, it, vi } from "vitest";
import { Logger } from "../src/log.js";
import { auditPnpmDependencies, publishEmitterFile } from "../src/pnpm.js";

const exec = promisify(execFile);
const require = createRequire(import.meta.url);
let root: string | undefined;
let server: Server | undefined;
afterEach(async () => {
  if (server)
    await new Promise<void>((resolveClose, reject) =>
      server!.close((error) => (error ? reject(error) : resolveClose())),
    );
  server = undefined;
  vi.restoreAllMocks();
  vi.unstubAllEnvs();
  if (root) await rm(root, { recursive: true, force: true });
  root = undefined;
});

async function auditFixture() {
  root = await mkdtemp(join(tmpdir(), "tsp-pnpm-audit-policy-"));
  const bin = join(root, "bin");
  await mkdir(bin);
  const marker = join(root, "audit-requested");
  const script = join(bin, "pnpm-fixture.mjs");
  await writeFile(
    script,
    `import {writeFileSync} from 'node:fs';\n` +
      `if (process.argv.includes('--version')) console.log('12.6.0');\n` +
      `else if (process.argv.includes('audit')) writeFileSync(${JSON.stringify(marker)},'audit');\n`,
  );
  if (process.platform === "win32") {
    await writeFile(
      join(bin, "pnpm.cmd"),
      `@echo off\r\n"${process.execPath}" "%~dp0pnpm-fixture.mjs" %*\r\n`,
    );
  } else {
    await writeFile(
      join(bin, "pnpm"),
      `#!${process.execPath}\nimport(${JSON.stringify(script)});\n`,
    );
    await chmod(join(bin, "pnpm"), 0o755);
  }
  vi.stubEnv("PATH", [bin, dirname(process.execPath)].join(delimiter));
  vi.stubEnv("npm_config_audit", undefined);
  vi.stubEnv("NPM_CONFIG_AUDIT", undefined);
  const config = join(root, "user.npmrc");
  await writeFile(config, "audit=false\n");
  vi.stubEnv("NPM_CONFIG_USERCONFIG", config);
  return { dir: root, marker };
}

async function expectKnownAuditDisabled(workingDir: string, marker: string) {
  const warnings = vi.spyOn(Logger, "warn").mockImplementation(() => {});
  await auditPnpmDependencies(workingDir);
  await expect(readFile(marker)).rejects.toMatchObject({ code: "ENOENT" });
  expect(warnings).not.toHaveBeenCalled();
}

it("loads the pnpm module through tsx in an ESM process", async () => {
  const source = pathToFileURL(resolve("src/pnpm.ts")).href;
  const result = await exec(process.execPath, [
    "--import",
    pathToFileURL(require.resolve("tsx")).href,
    "--input-type=module",
    "-e",
    `await import(${JSON.stringify(source)}); console.log('loaded');`,
  ]);
  expect(result.stdout.trim()).toBe("loaded");
});

it("does not run automatic pnpm audit when the effective npm audit policy is disabled", async () => {
  const { dir, marker } = await auditFixture();
  await expectKnownAuditDisabled(dir, marker);
});

it.skipIf(process.platform === "win32")(
  "uses the working directory for npm configuration interpolation",
  async () => {
    const { dir, marker } = await auditFixture();
    const physical = join(dir, "physical");
    const alias = join(dir, "alias");
    await mkdir(physical);
    await symlink(physical, alias, "dir");
    await writeFile(join(physical, "user.npmrc"), "audit=false\n");
    vi.stubEnv("PWD", join(dir, "unrelated"));
    vi.stubEnv("NPM_CONFIG_USERCONFIG", "${PWD}/user.npmrc");
    await expectKnownAuditDisabled(alias, marker);
  },
);

it.skipIf(process.platform === "win32")(
  "preserves a valid logical PWD for npm configuration interpolation",
  async () => {
    const { dir, marker } = await auditFixture();
    const physical = join(dir, "physical");
    const elsewhere = join(dir, "elsewhere");
    const alias = join(elsewhere, "alias");
    await mkdir(physical);
    await mkdir(elsewhere);
    await symlink(physical, alias, "dir");
    await writeFile(join(dir, "user.npmrc"), "audit=true\n");
    await writeFile(join(elsewhere, "user.npmrc"), "audit=false\n");
    vi.stubEnv("PWD", alias);
    vi.stubEnv("NPM_CONFIG_USERCONFIG", "${PWD}/../user.npmrc");
    await expectKnownAuditDisabled(alias, marker);
  },
);

it("honors a project audit opt-out over the user setting", async () => {
  const { dir, marker } = await auditFixture();
  await writeFile(join(dir, "package.json"), "{}");
  await writeFile(join(dir, "user.npmrc"), "audit=true\n");
  await writeFile(join(dir, ".npmrc"), "audit=false\n");
  await expectKnownAuditDisabled(dir, marker);
});

it("honors an environment audit opt-out over the project setting", async () => {
  const { dir, marker } = await auditFixture();
  await writeFile(join(dir, "package.json"), "{}");
  await writeFile(join(dir, ".npmrc"), "audit=true\n");
  vi.stubEnv("npm_config_audit", "false");
  await expectKnownAuditDisabled(dir, marker);
});

it("warns and skips audit if npm cannot query an explicit workspace selector", async () => {
  const { dir, marker } = await auditFixture();
  const repo = join(dir, "workspace"),
    member = join(repo, "packages", "member");
  await mkdir(member, { recursive: true });
  await writeFile(
    join(repo, "package.json"),
    JSON.stringify({ private: true, workspaces: ["packages/*"] }),
  );
  await writeFile(
    join(member, "package.json"),
    JSON.stringify({ name: "member", version: "1.0.0" }),
  );
  await writeFile(join(repo, ".npmrc"), "audit=false\n");
  await writeFile(join(member, ".npmrc"), "audit=true\n");
  vi.stubEnv("NPM_CONFIG_WORKSPACE", undefined);
  vi.stubEnv("npm_config_workspace", "member");
  const warnings = vi.spyOn(Logger, "warn").mockImplementation(() => {});
  await expect(auditPnpmDependencies(member)).resolves.toBeUndefined();
  expect(warnings).toHaveBeenCalledWith(
    expect.stringMatching(/could not determine.*audit.*not run/i),
  );
  await expect(readFile(marker)).rejects.toMatchObject({ code: "ENOENT" });
});

it("runs pnpm audit when the effective npm audit policy is enabled", async () => {
  const { dir, marker } = await auditFixture();
  vi.stubEnv("npm_config_audit", "true");
  await auditPnpmDependencies(dir);
  expect(await readFile(marker, "utf8")).toBe("audit");
});

it("sends no audit request when disabled and sends one when enabled", async () => {
  root = await mkdtemp(join(tmpdir(), "tsp-pnpm-loopback-audit-"));
  const requests: string[] = [];
  server = createServer((request, response) => {
    request.resume();
    request.on("end", () => {
      if (request.method === "POST") requests.push(request.url ?? "");
      response.writeHead(200, { "content-type": "application/json" });
      response.end("{}");
    });
  });
  await new Promise<void>((resolveListen) => server!.listen(0, "127.0.0.1", resolveListen));
  const address = server.address();
  if (!address || typeof address === "string") throw new Error("Expected a TCP listener");
  for (const key of Object.keys(process.env)) {
    if (/^npm_config_/i.test(key) || /^(https?_proxy|all_proxy|no_proxy)$/i.test(key)) {
      vi.stubEnv(key, undefined);
    }
  }
  const userConfig = join(root, "user.npmrc"),
    globalConfig = join(root, "global.npmrc");
  await writeFile(userConfig, `registry=http://127.0.0.1:${address.port}/\naudit=false\n`);
  await writeFile(globalConfig, "");
  await writeFile(join(root, "pnpm-workspace.yaml"), "packages: []\n");
  const fixture = resolve("test/utils");
  const { cp } = await import("node:fs/promises");
  await cp(join(fixture, "emitter-package.json"), join(root, "package.json"));
  await cp(join(fixture, "emitter-package-pnpm-lock.yaml"), join(root, "pnpm-lock.yaml"));
  vi.stubEnv("HOME", root);
  vi.stubEnv("NPM_CONFIG_USERCONFIG", userConfig);
  vi.stubEnv("NPM_CONFIG_GLOBALCONFIG", globalConfig);
  vi.stubEnv("npm_config_cache", join(root, "npm-cache"));
  vi.stubEnv("NO_PROXY", "127.0.0.1,localhost");
  await auditPnpmDependencies(root);
  expect(requests).toEqual([]);
  vi.stubEnv("npm_config_audit", "true");
  await auditPnpmDependencies(root);
  expect(requests).toEqual(["/-/npm/v1/security/advisories/bulk"]);
}, 30_000);

it("warns and skips audit when npm is unavailable", async () => {
  const { dir, marker } = await auditFixture();
  vi.stubEnv("PATH", join(dir, "bin"));
  const warnings = vi.spyOn(Logger, "warn").mockImplementation(() => {});
  await expect(auditPnpmDependencies(dir)).resolves.toBeUndefined();
  expect(warnings).toHaveBeenCalledWith(
    expect.stringMatching(/could not determine.*audit.*not run/i),
  );
  await expect(readFile(marker)).rejects.toMatchObject({ code: "ENOENT" });
});

it.each(["malformed", "failure", "oversized"])(
  "warns and skips audit on %s npm audit-policy output",
  async (scenario) => {
    const { dir, marker } = await auditFixture();
    const bin = join(dir, "bin");
    const script = join(bin, "npm-fixture.mjs");
    const body =
      scenario === "failure"
        ? "process.stderr.write('private diagnostic'); process.exit(1);"
        : scenario === "oversized"
          ? "console.log('x'.repeat(5000));"
          : "console.log('not-a-boolean');";
    await writeFile(script, body);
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
    expect(warnings.mock.calls.flat().join("\n")).not.toContain("private diagnostic");
    expect(warnings.mock.calls.flat().join("\n")).not.toContain("not-a-boolean");
    expect(warnings.mock.calls.flat().join("\n")).not.toContain(dir);
    await expect(readFile(marker)).rejects.toMatchObject({ code: "ENOENT" });
  },
);

it("never audits when a workspace lookup may hide a global opt-out", async () => {
  const { dir, marker } = await auditFixture();
  const bin = join(dir, "bin");
  const script = join(bin, "npm-fixture.mjs");
  await writeFile(
    script,
    `const args=process.argv.slice(2);\n` +
      `if(args[0]==='prefix')console.log(${JSON.stringify(dir)});\n` +
      `else if(args.some(x=>x.startsWith('--prefix=')))console.log('true');\n` +
      `else {console.log(JSON.stringify({error:{code:'ENOWORKSPACES'}}));process.exitCode=1;}\n`,
  );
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
  await expect(readFile(marker)).rejects.toMatchObject({ code: "ENOENT" });
});

it("drains oversized npm output until the policy subprocess exits", async () => {
  const { dir, marker } = await auditFixture();
  const bin = join(dir, "bin");
  const script = join(bin, "npm-fixture.mjs");
  const completed = join(dir, "npm-completed");
  await writeFile(
    script,
    `import { writeFileSync } from 'node:fs'; console.log('x'.repeat(5000)); setTimeout(() => writeFileSync(${JSON.stringify(completed)}, 'done'), 200);\n`,
  );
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
  expect(await readFile(completed, "utf8")).toBe("done");
  await expect(readFile(marker)).rejects.toMatchObject({ code: "ENOENT" });
});

it.skipIf(process.platform === "win32")(
  "times out, warns, and skips audit if npm policy lookup hangs",
  async () => {
    const { dir, marker } = await auditFixture();
    const bin = join(dir, "bin");
    const script = join(bin, "npm-fixture.mjs");
    await writeFile(script, "setInterval(() => {}, 1000);\n");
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
    await expect(readFile(marker)).rejects.toMatchObject({ code: "ENOENT" });
  },
  15_000,
);

it.skipIf(process.platform === "win32")(
  "preserves existing file permissions during publication",
  async () => {
    root = await mkdtemp(join(tmpdir(), "tsp-pnpm-publication-mode-"));
    const file = join(root, "emitter.json");
    const mode = (0o666 & ~process.umask()) === 0o600 ? 0o400 : 0o600;
    await writeFile(file, "original");
    await chmod(file, mode);
    await publishEmitterFile(file, "updated");
    expect(await readFile(file, "utf8")).toBe("updated");
    expect((await stat(file)).mode & 0o777).toBe(mode);
  },
);

it.skipIf(process.platform === "win32").each([0o400, 0o600, 0o640, 0o755])(
  "preserves mode %s on an existing emitter file",
  async (mode) => {
    root = await mkdtemp(join(tmpdir(), "tsp-pnpm-publication-modes-"));
    const file = join(root, "emitter.json");
    await writeFile(file, "original");
    await chmod(file, mode);
    await publishEmitterFile(file, "updated");
    expect(await readFile(file, "utf8")).toBe("updated");
    expect((await stat(file)).mode & 0o777).toBe(mode);
  },
);

it.skipIf(process.platform === "win32")(
  "uses ordinary creation permissions for a new file",
  async () => {
    root = await mkdtemp(join(tmpdir(), "tsp-pnpm-publication-new-"));
    const control = join(root, "control"),
      published = join(root, "published");
    await writeFile(control, "control");
    await publishEmitterFile(published, "updated");
    expect((await stat(published)).mode & 0o777).toBe((await stat(control)).mode & 0o777);
  },
);

it.skipIf(process.platform === "win32").each([false, true])(
  "refuses to replace a symlink during publication (dangling: %s)",
  async (dangling) => {
    root = await mkdtemp(join(tmpdir(), "tsp-pnpm-publication-link-"));
    const target = join(root, "target"),
      link = join(root, "link");
    if (!dangling) await writeFile(target, "untouched");
    await symlink(target, link);
    await expect(publishEmitterFile(link, "updated")).rejects.toThrow(/regular emitter file/);
    expect((await lstat(link)).isSymbolicLink()).toBe(true);
    if (!dangling) expect(await readFile(target, "utf8")).toBe("untouched");
  },
);
