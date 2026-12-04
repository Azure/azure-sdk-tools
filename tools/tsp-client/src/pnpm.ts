import spawn from "cross-spawn";
import type { SpawnOptions } from "node:child_process";
import { constants } from "node:fs";
import {
  access,
  chmod,
  lstat,
  mkdtemp,
  readFile,
  realpath,
  rename,
  rm,
  stat,
  writeFile,
} from "node:fs/promises";
import { basename, delimiter, dirname, extname, isAbsolute, join, resolve } from "node:path";
import { parse, stringify } from "yaml";
import { Logger } from "./log.js";

const expectedPnpmVersion = "12.6.0";

export function pnpmEmitterLockPath(manifest: string): string {
  return join(dirname(manifest), `${basename(manifest, extname(manifest))}-pnpm-lock.yaml`);
}

export function pnpmEmitterWorkspacePath(manifest: string): string {
  return join(dirname(manifest), `${basename(manifest, extname(manifest))}-pnpm-workspace.yaml`);
}

export async function pnpmLockExists(path: string): Promise<boolean> {
  try {
    if (!(await lstat(path)).isFile())
      throw new Error(`Expected a regular emitter lockfile: ${path}`);
    return true;
  } catch (error: any) {
    if (error.code === "ENOENT") return false;
    throw error;
  }
}

/** Stage the contents on the same filesystem so a failed replacement does not truncate the target. */
export async function publishEmitterFile(path: string, contents: string): Promise<void> {
  let originalMode: number | undefined;
  try {
    const existing = await lstat(path);
    if (!existing.isFile()) throw new Error(`Expected a regular emitter file: ${path}`);
    originalMode = existing.mode & 0o7777;
  } catch (error: any) {
    if (error.code !== "ENOENT") throw error;
  }
  const dir = await mkdtemp(join(dirname(path), ".tsp-emitter-"));
  const staged = join(dir, "input");
  try {
    await writeFile(staged, contents);
    if (originalMode !== undefined) await chmod(staged, originalMode);
    await rename(staged, path);
  } finally {
    await rm(dir, { force: true, recursive: true }).catch((error) => {
      Logger.warn(`Could not clean up emitter publication staging directory: ${error}`);
    });
  }
}

/** Construct an isolated, single-project workspace without discarding explicit pnpm policy. */
export async function pnpmWorkspaceContent(manifest: string, contents?: string): Promise<string> {
  await pnpmLockExists(manifest);
  const packageJson = JSON.parse(contents ?? (await readFile(manifest, "utf8")));
  if (
    packageJson.packageManager !== undefined ||
    packageJson.devEngines?.packageManager !== undefined
  ) {
    throw new Error(
      "Remove packageManager or devEngines.packageManager from the emitter manifest; tsp-client requires its pinned pnpm version",
    );
  }
  if (packageJson.pnpm || packageJson.workspaces) {
    throw new Error("Configure pnpm in the emitter workspace sidecar, not in the emitter manifest");
  }
  function rejectLocalReferences(dependencies: Record<string, unknown> | undefined) {
    for (const spec of Object.values(dependencies ?? {})) {
      if (
        typeof spec === "string" &&
        /^(?:file:|link:|workspace:|portal:|patch:|\.{1,2}[\\/]|[\\/]|[a-z]:[\\/])/i.test(spec)
      ) {
        throw new Error(
          `Local dependency reference cannot be staged in the emitter workspace: ${spec}`,
        );
      }
    }
  }
  for (const key of [
    "dependencies",
    "devDependencies",
    "optionalDependencies",
    "peerDependencies",
  ]) {
    rejectLocalReferences(packageJson[key]);
  }
  if (packageJson.overrides && Object.keys(packageJson.overrides).length > 0) {
    throw new Error(
      "npm package.json overrides are not supported by pnpm; migrate them explicitly to the emitter pnpm workspace configuration",
    );
  }
  const sidecar = pnpmEmitterWorkspacePath(manifest);
  const content = (await pnpmLockExists(sidecar)) ? await readFile(sidecar, "utf8") : undefined;
  const config = content ? parse(content) : {};
  if (!config || typeof config !== "object" || Array.isArray(config)) {
    throw new Error("Emitter pnpm workspace configuration must be a YAML mapping");
  }
  if (
    config.packages !== undefined &&
    (!Array.isArray(config.packages) || config.packages.length)
  ) {
    throw new Error("Emitter pnpm workspace cannot include additional projects");
  }
  for (const key of Object.keys(config)) {
    if (!["packages", "overrides", "allowBuilds"].includes(key)) {
      throw new Error(`Unsupported emitter pnpm workspace setting: ${key}`);
    }
  }
  rejectLocalReferences(config.overrides);
  config.packages = [];
  // Fail rather than silently skip unapproved scripts; do not cache their side effects.
  config.strictDepBuilds = true;
  config.sideEffectsCache = false;
  return stringify(config);
}

function noBootstrapEnvironment(): NodeJS.ProcessEnv {
  const env: NodeJS.ProcessEnv = { ...process.env };
  for (const key of Object.keys(env)) {
    if (["COREPACK_ENABLE_NETWORK", "COREPACK_ENABLE_AUTO_PIN"].includes(key.toUpperCase())) {
      delete env[key];
    }
  }
  env["COREPACK_ENABLE_NETWORK"] = "0";
  env["COREPACK_ENABLE_AUTO_PIN"] = "0";
  return env;
}

function environmentValue(env: NodeJS.ProcessEnv, name: string): string | undefined {
  if (process.platform !== "win32") return env[name];
  const key = Object.keys(env)
    .sort()
    .find((item) => item.toUpperCase() === name);
  return key === undefined ? undefined : env[key];
}

/** Resolve only explicit PATH entries: Windows command lookup otherwise searches cwd first. */
async function findExecutable(
  name: "npm" | "pnpm",
  workingDir: string,
  env: NodeJS.ProcessEnv,
): Promise<string | undefined> {
  const path = environmentValue(env, "PATH") ?? "";
  const extensions =
    process.platform === "win32"
      ? (environmentValue(env, "PATHEXT") || ".COM;.EXE;.BAT;.CMD")
          .split(";")
          .filter((extension) => /^\.[a-z0-9]+$/i.test(extension))
      : [""];
  for (const item of path.split(delimiter)) {
    const directory = process.platform === "win32" ? item.replace(/^"(.*)"$/, "$1") : item;
    if (!directory) continue;
    for (const extension of extensions) {
      const candidate = join(resolve(workingDir, directory), `${name}${extension}`);
      try {
        if (!(await stat(candidate)).isFile()) continue;
        await access(candidate, constants.X_OK);
        return candidate;
      } catch {
        // Missing or non-executable entries are not usable PATH candidates.
      }
    }
  }
  return undefined;
}

function spawnExecutable(executable: string, args: string[], options: SpawnOptions) {
  try {
    return spawn(executable, args, options);
  } catch (error) {
    if (process.platform === "win32" || (error as NodeJS.ErrnoException).code !== "ENOEXEC") {
      throw error;
    }
    // A provisioned pnpm can be a shell shim without a shebang. Use a fixed
    // shell program with literal positional arguments, including the resolved path.
    return spawn("/bin/sh", ["-c", 'exec "$@"', "tsp-client-pnpm", executable, ...args], options);
  }
}

/** Resolve and verify pnpm before touching a standalone installation destination. */
export async function preparePnpmCommand(
  workingDir: string,
  pathBase = workingDir,
): Promise<(args: string[]) => Promise<void>> {
  // pnpm and Corepack wrappers may otherwise download a native binary during
  // the version check. Package installation and audit still use their registry.
  const env = noBootstrapEnvironment();
  const setup = `Install pnpm ${expectedPnpmVersion} and ensure it is available on PATH; automatic binary downloads are disabled`;
  const executable = await findExecutable("pnpm", pathBase, env);
  if (!executable) throw new Error(`pnpm not found on PATH. ${setup}`);
  const actualVersion = await new Promise<string>((resolveVersion, reject) => {
    let child: ReturnType<typeof spawnExecutable>;
    try {
      child = spawnExecutable(executable, ["--version"], {
        cwd: workingDir,
        env,
        stdio: ["ignore", "pipe", "pipe"],
      });
    } catch (cause) {
      reject(new Error(`Could not execute pnpm. ${setup}`, { cause }));
      return;
    }
    let stdout = "";
    let stderr = "";
    child.stdout?.on("data", (chunk: Buffer) => {
      stdout = (stdout + chunk.toString()).slice(0, 4097);
    });
    child.stderr?.on("data", (chunk: Buffer) => {
      stderr = (stderr + chunk.toString()).slice(-2048);
    });
    child.once("error", (cause) =>
      reject(new Error(`Could not execute pnpm. ${setup}`, { cause })),
    );
    child.once("close", (code, signal) => {
      if (code === 0) resolveVersion(stdout.trim());
      else {
        const reason = signal ? `signal ${signal}` : `exit ${code}`;
        reject(
          new Error(
            `pnpm --version failed (${reason}). ${setup}${stderr ? `\n${stderr.trim()}` : ""}`,
          ),
        );
      }
    });
  });
  if (actualVersion !== expectedPnpmVersion) {
    throw new Error(
      `Emitter pnpm requires version ${expectedPnpmVersion}, but the executable reports ${actualVersion}. ${setup}`,
    );
  }
  return async (args: string[]) => {
    await new Promise<void>((resolveCommand, reject) => {
      let child: ReturnType<typeof spawnExecutable>;
      try {
        child = spawnExecutable(executable, ["--dir", workingDir, ...args], {
          cwd: workingDir,
          env,
          stdio: "inherit",
        });
      } catch (cause) {
        reject(new Error(`Could not start pnpm ${args[0]}`, { cause }));
        return;
      }
      child.once("error", (cause) =>
        reject(new Error(`Could not start pnpm ${args[0]}`, { cause })),
      );
      child.once("exit", (code, signal) => {
        if (code === 0) resolveCommand();
        else
          reject(
            new Error(`pnpm ${args[0]} failed (${signal ? `signal ${signal}` : `exit ${code}`})`),
          );
      });
    });
  };
}

export async function pnpmCommand(workingDir: string, args: string[]): Promise<void> {
  await (
    await preparePnpmCommand(workingDir)
  )(args);
}

const auditSettingUnavailableMessage =
  "Could not determine npm's effective audit setting; pnpm audit was not run. Check npm and its configuration.";

/** Read npm's effective audit policy without printing configuration or credentials. */
async function npmAuditEnabled(workingDir: string): Promise<boolean> {
  const message = auditSettingUnavailableMessage;
  const env = noBootstrapEnvironment();
  // Match the POSIX shell used by npmCommand: it preserves a logical PWD
  // only if that absolute path identifies the current working directory.
  if (process.platform !== "win32") {
    let physicalDirectory: string;
    try {
      physicalDirectory = await realpath(workingDir);
    } catch {
      throw new Error(message);
    }
    let validLogicalPwd = false;
    if (env["PWD"] && isAbsolute(env["PWD"])) {
      try {
        const [pwdStat, cwdStat] = await Promise.all([
          stat(env["PWD"], { bigint: true }),
          stat(workingDir, { bigint: true }),
        ]);
        validLogicalPwd = pwdStat.dev === cwdStat.dev && pwdStat.ino === cwdStat.ino;
      } catch {
        // A missing or inaccessible PWD is not authoritative.
      }
    }
    if (!validLogicalPwd) env["PWD"] = physicalDirectory;
  }
  const executable = await findExecutable("npm", workingDir, env);
  if (!executable) throw new Error(message);
  const result = await new Promise<string>((resolveResult, reject) => {
    let child: ReturnType<typeof spawnExecutable>;
    try {
      child = spawnExecutable(executable, ["config", "get", "audit", "--json"], {
        cwd: workingDir,
        env,
        stdio: ["ignore", "pipe", "pipe"],
      });
    } catch {
      reject(new Error(message));
      return;
    }
    let stdout = "";
    let oversized = false;
    let done = false;
    const finish = (value?: string) => {
      if (done) return;
      done = true;
      clearTimeout(timer);
      if (value === undefined) reject(new Error(message));
      else resolveResult(value);
    };
    const timer = setTimeout(() => {
      child.kill();
      finish();
    }, 10_000);
    child.stdout?.on("data", (chunk: Buffer) => {
      if (oversized) return;
      stdout += chunk.toString();
      if (stdout.length > 4096) {
        // Keep draining until close; killing a Windows command shim can leave
        // its child running while callers clean up the working directory.
        stdout = "";
        oversized = true;
      }
    });
    // Drain without retaining or logging potentially sensitive diagnostics.
    child.stderr?.on("data", () => {});
    child.once("error", () => finish());
    child.once("close", (code, signal) => {
      if (code !== 0 || signal || oversized) finish();
      else finish(stdout.trim());
    });
  });
  if (result === "false") return false;
  if (result === "true") return true;
  throw new Error(message);
}

/** Honor npm's effective audit opt-out; audit and policy lookup failures remain non-fatal. */
export async function auditPnpmDependencies(workingDir: string): Promise<void> {
  let enabled: boolean;
  try {
    enabled = await npmAuditEnabled(workingDir);
  } catch {
    // Do not leak npm diagnostics or submit an audit when the policy is unknown.
    Logger.warn(auditSettingUnavailableMessage);
    return;
  }
  if (!enabled) {
    Logger.debug("Skipping pnpm audit because npm audit is disabled.");
    return;
  }
  try {
    await pnpmCommand(workingDir, ["audit"]);
  } catch (error) {
    Logger.warn(`pnpm audit reported findings or could not complete: ${error}`);
  }
}
