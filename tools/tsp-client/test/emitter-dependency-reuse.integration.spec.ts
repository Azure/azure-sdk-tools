import { execFile } from "node:child_process";
import { createHash } from "node:crypto";
import {
  cp,
  lstat,
  mkdir,
  mkdtemp,
  readFile,
  readdir,
  readlink,
  realpath,
  rm,
  writeFile,
} from "node:fs/promises";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { promisify } from "node:util";
import { afterEach, expect, it, vi } from "vitest";
import { updateCommand } from "../src/commands.js";
import { BatchEmitterDependencies } from "../src/emitter-dependency-reuse.js";
import { Logger } from "../src/log.js";
import { npmReuseFingerprint } from "../src/npm.js";

// Run in a supported Linux/npm environment with public registry access. CI sets
// this explicitly so missing prerequisites fail rather than silently skipping.
const enabled = process.env["TSP_CLIENT_TEST_EMITTER_REUSE"] === "1";
let root: string | undefined;

async function dependencyTreeDigest(root: string): Promise<string> {
  const hash = createHash("sha256");
  async function visit(path: string, name: string): Promise<void> {
    const info = await lstat(path);
    hash.update(
      JSON.stringify([name, info.mode & 0o777, info.isDirectory(), info.isSymbolicLink()]),
    );
    if (info.isDirectory()) {
      for (const child of (await readdir(path)).sort())
        await visit(join(path, child), `${name}/${child}`);
    } else if (info.isSymbolicLink()) {
      hash.update(await readlink(path));
    } else if (info.isFile()) {
      hash.update(await readFile(path));
    } else {
      throw new Error(`Unexpected dependency tree entry: ${path}`);
    }
  }
  await visit(root, "");
  return hash.digest("hex");
}

afterEach(async () => {
  vi.restoreAllMocks();
  vi.unstubAllEnvs();
  if (root) await rm(root, { recursive: true, force: true });
  root = undefined;
});

it.runIf(enabled)(
  "reuses real npm dependencies and audits each workspace in a batch",
  async () => {
    expect(process.platform).toBe("linux");
    const exec = promisify(execFile);
    expect((await exec("npm", ["--version"])).stdout.trim()).toBe("12.2.3");
    await exec("getfacl", ["--version"]);

    root = await realpath(await mkdtemp(join(tmpdir(), "tsp-reuse-integration-")));
    const repo = join(root, "repo");
    const batch = join(repo, "batch");
    const spec = join(repo, "spec");
    const cache = join(root, "npm-cache");
    await mkdir(join(repo, "eng"), { recursive: true });
    await mkdir(spec, { recursive: true });
    await exec("git", ["init", "--quiet", repo]);
    await cp(resolve("test/utils/emitter-package.json"), join(repo, "eng/emitter-package.json"));
    await cp(
      resolve("test/utils/emitter-package-lock.json"),
      join(repo, "eng/emitter-package-lock.json"),
    );
    await writeFile(
      join(spec, "main.tsp"),
      'import "@typespec/http";\n@service namespace Example;\n',
    );
    await writeFile(
      join(spec, "tspconfig.yaml"),
      'options:\n  "@azure-tools/typespec-ts":\n    emitter-output-dir: "{project-root}/../generated"\n',
    );
    await mkdir(batch, { recursive: true });
    await writeFile(join(batch, "tsp-location.yaml"), "batch:\n  - first\n  - second\n");
    for (const name of ["first", "second"]) {
      const child = join(batch, name);
      await mkdir(child);
      await writeFile(
        join(child, "tsp-location.yaml"),
        "directory: spec\ncommit: unused\nrepo: unused\n",
      );
    }

    // Do not inherit machine-specific npm configuration, credentials or proxy settings.
    for (const key of Object.keys(process.env)) {
      if (
        /^npm_config_/i.test(key) ||
        /^(https?_proxy|all_proxy|no_proxy|node_extra_ca_certs|ssl_cert_file|ssl_cert_dir|node_options|node_path|tspclient_force_install|tsp_client_emitter_reuse)$/i.test(
          key,
        )
      ) {
        vi.stubEnv(key, undefined);
      }
    }
    const userConfig = join(root, "user.npmrc");
    const globalConfig = join(root, "global.npmrc");
    await writeFile(userConfig, "");
    await writeFile(globalConfig, "");
    vi.stubEnv("npm_config_userconfig", userConfig);
    vi.stubEnv("npm_config_globalconfig", globalConfig);
    vi.stubEnv("npm_config_cache", cache);
    vi.stubEnv("npm_config_loglevel", "http");
    vi.stubEnv("npm_config_logs_max", "100");
    // npm 12 defaults to "none"; the current reuse policy admits only "all".
    vi.stubEnv("npm_config_allow_remote", "all");
    vi.stubEnv("TMPDIR", root);
    vi.stubEnv("TMP", root);
    vi.stubEnv("TEMP", root);

    const debug = vi.spyOn(Logger, "debug");
    const realInstall = BatchEmitterDependencies.prototype.install;
    const fingerprints: string[] = [];
    const install = vi
      .spyOn(BatchEmitterDependencies.prototype, "install")
      .mockImplementation(async function (
        this: BatchEmitterDependencies,
        packageRoot,
        srcDir,
        args,
      ) {
        const fingerprint = await npmReuseFingerprint(srcDir, packageRoot);
        expect(fingerprint, "the integration workspace must be eligible").toBeDefined();
        fingerprints.push(fingerprint!);
        return realInstall.call(this, packageRoot, srcDir, args);
      });
    await updateCommand({ "output-dir": batch, "local-spec-repo": repo, "save-inputs": true });

    expect(install).toHaveBeenCalledTimes(2);
    expect(fingerprints[0]).toBe(fingerprints[1]);
    expect(debug.mock.calls.map(([message]) => message)).toContain(
      "Reused the batch's installed emitter dependencies.",
    );
    const firstModules = join(batch, "first/TempTypeSpecFiles/node_modules");
    const secondModules = join(batch, "second/TempTypeSpecFiles/node_modules");
    expect(await dependencyTreeDigest(firstModules)).toBe(
      await dependencyTreeDigest(secondModules),
    );
    const emitterManifest = "@azure-tools/typespec-ts/package.json";
    const originalManifest = await readFile(join(secondModules, emitterManifest));
    await writeFile(join(firstModules, emitterManifest), "changed by the first workspace");
    expect(await readFile(join(secondModules, emitterManifest))).toEqual(originalManifest);

    // npm logs the advisory request in each real ci invocation. Fingerprint queries
    // also create logs, so distinguish the install commands by their argv.
    const logs = await Promise.all(
      (await readdir(join(cache, "_logs"))).map((name) =>
        readFile(join(cache, "_logs", name), "utf8"),
      ),
    );
    const cold = logs.find((log) => /verbose argv "ci"\s*$/m.test(log));
    const warm = logs.find((log) => /verbose argv "ci" "--package-lock-only"\s*$/m.test(log));
    expect(cold).toBeDefined();
    expect(warm).toBeDefined();
    for (const log of [cold!, warm!]) {
      expect(log).toMatch(
        /http fetch POST 200 https:\/\/registry\.npmjs\.org\/-\/npm\/v1\/security\/advisories\/bulk/,
      );
    }
    expect(warm).not.toMatch(/http fetch GET .*\.tgz/);
    expect((await readdir(root)).filter((name) => name.startsWith("tsp-emitter-deps-"))).toEqual(
      [],
    );
  },
  180_000,
);
