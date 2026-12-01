import {
  chmod,
  cp,
  mkdir,
  mkdtemp,
  readFile,
  readdir,
  realpath,
  rm,
  stat,
  symlink,
  writeFile,
} from "node:fs/promises";
import { tmpdir } from "node:os";
import { delimiter, dirname, join } from "node:path";
import { afterEach, expect, it, vi } from "vitest";
import { pnpmCommand } from "../src/pnpm.js";
import { generateLockFileCommand, installDependencies } from "../src/commands.js";
import { getRepoRoot } from "../src/git.js";

vi.mock("../src/git.js", async (importOriginal) => ({
  ...(await importOriginal<typeof import("../src/git.js")>()),
  getRepoRoot: vi.fn(),
}));

let root: string | undefined;
afterEach(async () => {
  vi.unstubAllEnvs();
  vi.clearAllMocks();
  if (root) await rm(root, { recursive: true, force: true });
  root = undefined;
});

async function fixture(version: string) {
  root = await realpath(await mkdtemp(join(tmpdir(), "tsp external & pnpm-")));
  const bin = join(root, "bin");
  await mkdir(bin);
  const log = join(root, "events.jsonl");
  const script = join(bin, "fixture.mjs");
  await writeFile(
    script,
    `import { appendFileSync } from 'node:fs';\n` +
      `appendFileSync(${JSON.stringify(log)}, JSON.stringify({args:process.argv.slice(2),network:process.env.COREPACK_ENABLE_NETWORK,networkKeys:Object.keys(process.env).filter(k=>k.toUpperCase()==='COREPACK_ENABLE_NETWORK').sort()})+'\\n');\n` +
      `if (process.argv.includes('--version')) console.log(${JSON.stringify(version)});\n`,
  );
  if (process.platform === "win32") {
    await writeFile(
      join(bin, "pnpm.cmd"),
      `@echo off\r\n"${process.execPath}" "%~dp0fixture.mjs" %*\r\n`,
    );
  } else {
    await writeFile(
      join(bin, "pnpm"),
      `#!${process.execPath}\nimport(${JSON.stringify(script)});\n`,
    );
    await chmod(join(bin, "pnpm"), 0o755);
  }
  vi.stubEnv("PATH", [bin, dirname(process.execPath)].join(delimiter));
  return { dir: root, log, bin, script };
}

it("reports a missing externally provisioned pnpm without downloading it", async () => {
  root = await mkdtemp(join(tmpdir(), "tsp-external-pnpm-missing-"));
  vi.stubEnv("PATH", root);
  await expect(pnpmCommand(root, ["--help"])).rejects.toThrow(
    /pnpm.*(not found|install|provision)/i,
  );
});

it("does not run a pnpm executable from the working directory when it is absent from PATH", async () => {
  root = await mkdtemp(join(tmpdir(), "tsp-pnpm-untrusted-cwd-"));
  const bin = join(root, "empty-bin");
  await mkdir(bin);
  const marker = join(root, "invoked");
  if (process.platform === "win32") {
    await writeFile(
      join(root, "pnpm.cmd"),
      `@echo off\r\necho invoked > "${marker}"\r\necho 12.6.0\r\n`,
    );
  } else {
    await writeFile(
      join(root, "pnpm"),
      `#!${process.execPath}\nrequire('node:fs').writeFileSync(${JSON.stringify(marker)},'invoked');console.log('12.6.0');\n`,
    );
    await chmod(join(root, "pnpm"), 0o755);
  }
  vi.stubEnv("PATH", bin);
  await expect(pnpmCommand(root, ["--help"])).rejects.toThrow(
    /pnpm.*(not found|install|provision)/i,
  );
  await expect(readFile(marker)).rejects.toMatchObject({ code: "ENOENT" });
});

it.runIf(process.platform === "win32")(
  "prefers the PATH pnpm over an untrusted working-directory shim",
  async () => {
    const { dir, log } = await fixture("12.6.0");
    const marker = join(dir, "untrusted-invoked");
    await writeFile(
      join(dir, "pnpm.cmd"),
      `@echo off\r\necho invoked > "${marker}"\r\necho 12.6.0\r\n`,
    );
    await pnpmCommand(dir, ["--help"]);
    const events = (await readFile(log, "utf8")).trim().split("\n");
    expect(events).toHaveLength(2);
    await expect(readFile(marker)).rejects.toMatchObject({ code: "ENOENT" });
  },
);

it("keeps npm-only lock generation working without pnpm on PATH", async () => {
  root = await mkdtemp(join(tmpdir(), "tsp-npm-only-"));
  const bin = join(root, "bin");
  await mkdir(bin);
  const script = join(bin, "npm-fixture.mjs");
  await writeFile(
    script,
    `import { writeFileSync } from 'node:fs';\n` +
      `writeFileSync('package-lock.json', JSON.stringify({ lockfileVersion: 3 }));\n`,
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
  vi.stubEnv("PATH", bin);
  vi.stubEnv("TSPCLIENT_FORCE_INSTALL", undefined);
  const manifest = join(root, "emitter.json");
  await writeFile(manifest, JSON.stringify({ dependencies: {} }));
  await generateLockFileCommand({ "output-dir": root, "emitter-package-json-path": manifest });
  expect(JSON.parse(await readFile(join(root, "emitter-lock.json"), "utf8"))).toMatchObject({
    lockfileVersion: 3,
  });
});

it.each(["missing", "wrong version"])(
  "does not modify standalone destination files when pnpm is %s",
  async (scenario) => {
    if (scenario === "missing") {
      root = await mkdtemp(join(tmpdir(), "tsp-pnpm-preflight-"));
      const bin = join(root, "empty-bin");
      await mkdir(bin);
      vi.stubEnv("PATH", bin);
    } else {
      await fixture("1.0.0");
    }
    const dir = root!;
    const eng = join(dir, "eng");
    const destination = join(dir, "destination");
    await mkdir(eng);
    await mkdir(destination);
    await writeFile(join(eng, "emitter-package.json"), '{"dependencies":{}}');
    await writeFile(join(eng, "emitter-package-pnpm-lock.yaml"), "lockfileVersion: '9.0'\n");
    const original = '{"name":"user-project"}';
    await writeFile(join(destination, "package.json"), original);
    vi.mocked(getRepoRoot).mockResolvedValue(dir);
    await expect(installDependencies({ path: destination })).rejects.toThrow(/pnpm/i);
    expect(await readFile(join(destination, "package.json"), "utf8")).toBe(original);
    await expect(readFile(join(destination, "pnpm-lock.yaml"))).rejects.toMatchObject({
      code: "ENOENT",
    });
    await expect(readFile(join(destination, "pnpm-workspace.yaml"))).rejects.toMatchObject({
      code: "ENOENT",
    });
    expect(await readdir(destination)).toEqual(["package.json"]);
  },
);

it.each(["12.6.0", "1.0.0"])(
  "preflights the intended manifest against the final ancestor pin %s",
  async (ancestorVersion) => {
    const { dir, bin } = await fixture("12.6.0");
    const eng = join(dir, "eng"),
      destination = join(dir, "destination");
    await mkdir(eng);
    await mkdir(destination);
    await writeFile(
      join(dir, "package.json"),
      JSON.stringify({ packageManager: `pnpm@${ancestorVersion}` }),
    );
    const intended = '{"dependencies":{}}';
    const original = JSON.stringify({ name: "user-project", packageManager: "npm@10.0.0" });
    await writeFile(join(eng, "emitter-package.json"), intended);
    await writeFile(join(eng, "emitter-package-pnpm-lock.yaml"), "lockfileVersion: '9.0'\n");
    await writeFile(join(destination, "package.json"), original);
    const marker = join(dir, "installed");
    await writeFile(
      join(bin, "fixture.mjs"),
      `import { readFileSync,writeFileSync } from 'node:fs'; import { join,dirname } from 'node:path';\n` +
        `if(process.argv.includes('--version')) {let dir=process.cwd(); for(;;) {let p; try {p=JSON.parse(readFileSync(join(dir,'package.json'),'utf8'));} catch(e) {if(e.code!=='ENOENT')throw e;} if(p?.packageManager) {const [name,version]=p.packageManager.split('@'); if(name!=='pnpm'){console.error('Corepack selected '+name);process.exit(1);} console.log(version);process.exit(0);} const parent=dirname(dir);if(parent===dir)break;dir=parent;} console.log('12.6.0');}\n` +
        `else if(process.argv.includes('install')) writeFileSync(${JSON.stringify(marker)},'installed');\n`,
    );
    await writeFile(join(dir, "user.npmrc"), "audit=false\n");
    vi.stubEnv("NPM_CONFIG_USERCONFIG", join(dir, "user.npmrc"));
    vi.stubEnv("npm_config_audit", undefined);
    vi.stubEnv("NPM_CONFIG_AUDIT", undefined);
    vi.mocked(getRepoRoot).mockResolvedValue(dir);
    if (ancestorVersion === "12.6.0") {
      await installDependencies({ path: destination });
      expect(await readFile(marker, "utf8")).toBe("installed");
      expect(await readFile(join(destination, "package.json"), "utf8")).toBe(intended);
    } else {
      await expect(installDependencies({ path: destination })).rejects.toThrow(
        /pnpm.*12\.6\.0.*1\.0\.0/i,
      );
      expect(await readFile(join(destination, "package.json"), "utf8")).toBe(original);
      await expect(readFile(marker)).rejects.toMatchObject({ code: "ENOENT" });
      await expect(readFile(join(destination, "pnpm-lock.yaml"))).rejects.toMatchObject({
        code: "ENOENT",
      });
    }
  },
);

it("resolves relative PATH entries against the destination during sibling preflight", async () => {
  const { dir, bin, log } = await fixture("12.6.0");
  const eng = join(dir, "eng"),
    destination = join(dir, "destination"),
    destinationBin = join(destination, "bin");
  await mkdir(eng);
  await mkdir(destinationBin, { recursive: true });
  const shim = process.platform === "win32" ? "pnpm.cmd" : "pnpm";
  await cp(join(bin, shim), join(destinationBin, shim));
  await cp(join(bin, "fixture.mjs"), join(destinationBin, "fixture.mjs"));
  await writeFile(join(eng, "emitter-package.json"), '{"dependencies":{}}');
  await writeFile(join(eng, "emitter-package-pnpm-lock.yaml"), "lockfileVersion: '9.0'\n");
  await writeFile(join(destination, "package.json"), '{"name":"old"}');
  await writeFile(join(dir, "user.npmrc"), "audit=false\n");
  vi.stubEnv("NPM_CONFIG_USERCONFIG", join(dir, "user.npmrc"));
  vi.stubEnv("npm_config_audit", undefined);
  vi.stubEnv("NPM_CONFIG_AUDIT", undefined);
  vi.stubEnv("PATH", ["bin", dirname(process.execPath)].join(delimiter));
  vi.mocked(getRepoRoot).mockResolvedValue(dir);
  await installDependencies({ path: destination });
  const events = (await readFile(log, "utf8"))
    .trim()
    .split("\n")
    .map((line) => JSON.parse(line));
  expect(events.filter((event) => event.args.includes("--version"))).toHaveLength(2);
  expect(events.some((event) => event.args.includes("install"))).toBe(true);
});

it.skipIf(process.platform === "win32")(
  "preflights against the physical ancestors of a symlinked destination",
  async () => {
    const { dir, bin } = await fixture("12.6.0");
    const eng = join(dir, "eng"),
      physical = join(dir, "physical"),
      aliases = join(dir, "aliases");
    const target = join(physical, "destination"),
      destination = join(aliases, "destination");
    await Promise.all([eng, target, aliases].map((path) => mkdir(path, { recursive: true })));
    await symlink(target, destination, "dir");
    await writeFile(
      join(physical, "package.json"),
      JSON.stringify({ packageManager: "pnpm@12.6.0" }),
    );
    await writeFile(
      join(aliases, "package.json"),
      JSON.stringify({ packageManager: "pnpm@1.0.0" }),
    );
    await writeFile(join(target, "package.json"), JSON.stringify({ packageManager: "npm@10.0.0" }));
    await writeFile(join(eng, "emitter-package.json"), '{"dependencies":{}}');
    await writeFile(join(eng, "emitter-package-pnpm-lock.yaml"), "lockfileVersion: '9.0'\n");
    const marker = join(dir, "installed");
    await writeFile(
      join(bin, "fixture.mjs"),
      `import { readFileSync,writeFileSync } from 'node:fs'; import { join,dirname } from 'node:path';\n` +
        `if(process.argv.includes('--version')) {let dir=process.cwd(); for(;;) {let p; try {p=JSON.parse(readFileSync(join(dir,'package.json'),'utf8'));} catch(e) {if(e.code!=='ENOENT')throw e;} if(p?.packageManager) {const [name,version]=p.packageManager.split('@'); if(name!=='pnpm')process.exit(1);console.log(version);process.exit(0);} const parent=dirname(dir);if(parent===dir)break;dir=parent;} console.log('12.6.0');}\n` +
        `else if(process.argv.includes('install')) writeFileSync(${JSON.stringify(marker)},'installed');\n`,
    );
    await writeFile(join(dir, "user.npmrc"), "audit=false\n");
    vi.stubEnv("NPM_CONFIG_USERCONFIG", join(dir, "user.npmrc"));
    vi.stubEnv("npm_config_audit", undefined);
    vi.stubEnv("NPM_CONFIG_AUDIT", undefined);
    vi.mocked(getRepoRoot).mockResolvedValue(dir);
    await installDependencies({ path: destination });
    expect(await readFile(marker, "utf8")).toBe("installed");
    expect(await readFile(join(target, "package.json"), "utf8")).toBe('{"dependencies":{}}');
  },
);

it.skipIf(process.platform === "win32" || process.getuid?.() === 0)(
  "retains child preflight when the destination parent is not writable",
  async () => {
    const { dir, log } = await fixture("12.6.0");
    const eng = join(dir, "eng"),
      parent = join(dir, "parent"),
      destination = join(parent, "destination");
    await mkdir(eng);
    await mkdir(destination, { recursive: true });
    await writeFile(join(eng, "emitter-package.json"), '{"dependencies":{}}');
    await writeFile(join(eng, "emitter-package-pnpm-lock.yaml"), "lockfileVersion: '9.0'\n");
    await writeFile(join(destination, "package.json"), '{"name":"old"}');
    await writeFile(join(dir, "user.npmrc"), "audit=false\n");
    vi.stubEnv("NPM_CONFIG_USERCONFIG", join(dir, "user.npmrc"));
    vi.stubEnv("npm_config_audit", undefined);
    vi.stubEnv("NPM_CONFIG_AUDIT", undefined);
    vi.mocked(getRepoRoot).mockResolvedValue(dir);
    await chmod(parent, 0o500);
    try {
      await installDependencies({ path: destination });
    } finally {
      await chmod(parent, 0o700);
    }
    const events = (await readFile(log, "utf8"))
      .trim()
      .split("\n")
      .map((line) => JSON.parse(line));
    expect(events.some((event) => event.args.includes("install"))).toBe(true);
    expect(await readFile(join(destination, "package.json"), "utf8")).toBe('{"dependencies":{}}');
  },
);

it("does not alter the destination when staged inputs select a wrong pnpm version", async () => {
  const { dir, bin } = await fixture("12.6.0");
  const eng = join(dir, "eng");
  const destination = join(dir, "destination");
  await mkdir(eng);
  await mkdir(destination);
  await writeFile(join(eng, "emitter-package.json"), '{"dependencies":{}}');
  await writeFile(join(eng, "emitter-package-pnpm-lock.yaml"), "lockfileVersion: '9.0'\n");
  const original = '{"name":"user-project"}';
  await writeFile(join(destination, "package.json"), original);
  const commandMarker = join(dir, "installed");
  await writeFile(
    join(bin, "fixture.mjs"),
    `import { readFileSync,writeFileSync } from 'node:fs';\n` +
      `if (process.argv.includes('--version')) {const p=JSON.parse(readFileSync('package.json','utf8'));console.log(p.name==='user-project'?'12.6.0':'1.0.0');}\n` +
      `else writeFileSync(${JSON.stringify(commandMarker)},'unexpected install');\n`,
  );
  vi.mocked(getRepoRoot).mockResolvedValue(dir);
  await expect(installDependencies({ path: destination })).rejects.toThrow(
    /pnpm.*12\.6\.0.*1\.0\.0/i,
  );
  expect(await readFile(join(destination, "package.json"), "utf8")).toBe(original);
  await expect(readFile(join(destination, "pnpm-lock.yaml"))).rejects.toMatchObject({
    code: "ENOENT",
  });
  await expect(readFile(join(destination, "pnpm-workspace.yaml"))).rejects.toMatchObject({
    code: "ENOENT",
  });
  await expect(readFile(commandMarker)).rejects.toMatchObject({ code: "ENOENT" });
});

it("restores staged files if pnpm reports a different version in the final directory", async () => {
  const { dir, bin } = await fixture("12.6.0");
  const eng = join(dir, "eng");
  const destination = join(dir, "destination");
  await mkdir(eng);
  await mkdir(destination);
  await writeFile(join(eng, "emitter-package.json"), '{"dependencies":{}}');
  await writeFile(join(eng, "emitter-package-pnpm-lock.yaml"), "lockfileVersion: '9.0'\n");
  const original = '{"name":"user-project"}';
  await writeFile(join(destination, "package.json"), original);
  if (process.platform !== "win32") await chmod(join(destination, "package.json"), 0o600);
  const commandMarker = join(dir, "installed");
  const trace = join(dir, "version-contexts");
  await writeFile(
    join(bin, "fixture.mjs"),
    `import { appendFileSync,writeFileSync } from 'node:fs';\n` +
      `if (process.argv.includes('--version')) {appendFileSync(${JSON.stringify(trace)},process.cwd()+'\\n');console.log(process.cwd()===${JSON.stringify(destination)}?'1.0.0':'12.6.0');}\n` +
      `else writeFileSync(${JSON.stringify(commandMarker)},'unexpected install');\n`,
  );
  vi.mocked(getRepoRoot).mockResolvedValue(dir);
  await expect(installDependencies({ path: destination })).rejects.toThrow(
    /pnpm.*12\.6\.0.*1\.0\.0/i,
  );
  const contexts = (await readFile(trace, "utf8")).trim().split("\n");
  expect(contexts).toHaveLength(2);
  expect(contexts[0]).not.toBe(destination);
  expect(contexts[1]).toBe(destination);
  expect(await readFile(join(destination, "package.json"), "utf8")).toBe(original);
  if (process.platform !== "win32") {
    expect((await stat(join(destination, "package.json"))).mode & 0o777).toBe(0o600);
  }
  await expect(readFile(join(destination, "pnpm-lock.yaml"))).rejects.toMatchObject({
    code: "ENOENT",
  });
  await expect(readFile(join(destination, "pnpm-workspace.yaml"))).rejects.toMatchObject({
    code: "ENOENT",
  });
  await expect(readFile(commandMarker)).rejects.toMatchObject({ code: "ENOENT" });
  expect(await readdir(destination)).toEqual(["package.json"]);
});

it("uses the staged pnpm version when the original destination has another version", async () => {
  const { dir, bin } = await fixture("12.6.0");
  const eng = join(dir, "eng");
  const destination = join(dir, "destination");
  await mkdir(eng);
  await mkdir(destination);
  await writeFile(join(eng, "emitter-package.json"), '{"dependencies":{}}');
  await writeFile(join(eng, "emitter-package-pnpm-lock.yaml"), "lockfileVersion: '9.0'\n");
  await writeFile(join(destination, "package.json"), '{"name":"user-project"}');
  const commandMarker = join(dir, "installed");
  await writeFile(
    join(bin, "fixture.mjs"),
    `import { readFileSync,writeFileSync } from 'node:fs';\n` +
      `if (process.argv.includes('--version')) {const p=JSON.parse(readFileSync('package.json','utf8'));console.log(p.name==='user-project'?'1.0.0':'12.6.0');}\n` +
      `else if (process.argv.includes('install')) writeFileSync(${JSON.stringify(commandMarker)},'installed');\n`,
  );
  vi.mocked(getRepoRoot).mockResolvedValue(dir);
  await installDependencies({ path: destination });
  expect(await readFile(commandMarker, "utf8")).toBe("installed");
  expect(await readFile(join(destination, "package.json"), "utf8")).toBe('{"dependencies":{}}');
});

it("rejects an external pnpm with the wrong version before running the command", async () => {
  const { dir, log } = await fixture("1.0.0");
  await expect(pnpmCommand(dir, ["--help"])).rejects.toThrow(/pnpm.*12\.6\.0.*1\.0\.0/i);
  const events = (await readFile(log, "utf8"))
    .trim()
    .split("\n")
    .map((line) => JSON.parse(line));
  expect(events).toHaveLength(1);
  expect(events[0].args).toEqual(["--version"]);
});

it("fails before installation when a provisioned wrapper needs a binary download", async () => {
  const { dir, log } = await fixture("12.6.0");
  const script = join(dir, "bin", "fixture.mjs");
  await writeFile(
    script,
    `import { appendFileSync } from 'node:fs';\n` +
      `appendFileSync(${JSON.stringify(log)}, JSON.stringify({args:process.argv.slice(2),network:process.env.COREPACK_ENABLE_NETWORK})+'\\n');\n` +
      `console.error('Network access is disabled; pnpm binary is unavailable'); process.exit(1);\n`,
  );
  vi.stubEnv("COREPACK_ENABLE_NETWORK", "1");
  await expect(pnpmCommand(dir, ["--help"])).rejects.toThrow(/pnpm.*(install|provision|PATH)/i);
  const events = (await readFile(log, "utf8"))
    .trim()
    .split("\n")
    .map((line) => JSON.parse(line));
  expect(events).toHaveLength(1);
  expect(events[0]).toMatchObject({ args: ["--version"], network: "0" });
});

it.skipIf(process.platform === "win32")(
  "runs a provisioned pnpm shell shim without a shebang",
  async () => {
    const { dir, log, bin, script } = await fixture("12.6.0");
    await writeFile(join(bin, "pnpm"), `exec "${process.execPath}" "${script}" "$@"\n`);
    await chmod(join(bin, "pnpm"), 0o755);
    vi.stubEnv("COREPACK_ENABLE_NETWORK", "1");
    const injected = join(dir, "injected");
    const argument = `value $(touch "${injected}") & more`;
    await pnpmCommand(dir, ["--help", argument]);
    await expect(readFile(injected)).rejects.toMatchObject({ code: "ENOENT" });
    const events = (await readFile(log, "utf8"))
      .trim()
      .split("\n")
      .map((line) => JSON.parse(line));
    expect(events).toHaveLength(2);
    expect(events[0]).toMatchObject({ args: ["--version"], network: "0" });
    expect(events[1]).toMatchObject({ args: ["--dir", dir, "--help", argument], network: "0" });
  },
);

it("passes only the disabled network variable when differently cased variants exist", async () => {
  const { dir, log } = await fixture("12.6.0");
  vi.stubEnv("corepack_enable_network", "1");
  vi.stubEnv("COREPACK_ENABLE_NETWORK", "1");
  await pnpmCommand(dir, ["--help"]);
  const events = (await readFile(log, "utf8"))
    .trim()
    .split("\n")
    .map((line) => JSON.parse(line));
  expect(events).toHaveLength(2);
  for (const event of events) {
    expect(event.network).toBe("0");
    expect(event.networkKeys).toEqual(["COREPACK_ENABLE_NETWORK"]);
  }
});

it("disables Corepack auto-pinning during version checks and commands", async () => {
  const { dir, bin, log } = await fixture("12.6.0");
  await writeFile(
    join(bin, "fixture.mjs"),
    `import { appendFileSync } from 'node:fs';\n` +
      `appendFileSync(${JSON.stringify(log)}, JSON.stringify({autoPin:process.env.COREPACK_ENABLE_AUTO_PIN,keys:Object.keys(process.env).filter(k=>k.toUpperCase()==='COREPACK_ENABLE_AUTO_PIN')})+'\\n');\n` +
      `if(process.argv.includes('--version'))console.log('12.6.0');\n`,
  );
  vi.stubEnv("corepack_enable_auto_pin", "1");
  vi.stubEnv("COREPACK_ENABLE_AUTO_PIN", "1");
  await pnpmCommand(dir, ["--help"]);
  const events = (await readFile(log, "utf8"))
    .trim()
    .split("\n")
    .map((line) => JSON.parse(line));
  expect(events).toHaveLength(2);
  for (const event of events) {
    expect(event.autoPin).toBe("0");
    expect(event.keys).toEqual(["COREPACK_ENABLE_AUTO_PIN"]);
  }
  expect(process.env["COREPACK_ENABLE_AUTO_PIN"]).toBe("1");
});

it("disables binary-download fallback for both the version check and the command", async () => {
  const { dir, log } = await fixture("12.6.0");
  vi.stubEnv("COREPACK_ENABLE_NETWORK", "1");
  const injected = join(dir, "injected");
  vi.stubEnv("PNPM_INJECTION_VAR", "expanded");
  const argument =
    process.platform === "win32"
      ? `value %PNPM_INJECTION_VAR% & echo injected > "${injected}" & rem`
      : `value $(touch "${injected}") & more`;
  await pnpmCommand(dir, ["--help", argument]);
  await expect(readFile(injected)).rejects.toMatchObject({ code: "ENOENT" });
  const events = (await readFile(log, "utf8"))
    .trim()
    .split("\n")
    .map((line) => JSON.parse(line));
  expect(events).toHaveLength(2);
  expect(events[0]).toMatchObject({ args: ["--version"], network: "0" });
  expect(events[1]).toMatchObject({ args: ["--dir", dir, "--help", argument], network: "0" });
  expect(process.env["COREPACK_ENABLE_NETWORK"]).toBe("1");
});
