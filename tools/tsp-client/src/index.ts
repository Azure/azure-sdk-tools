import { parseArgs } from "node:util";
import { checkDebugLogging, Logger, printBanner, usageText } from "./log.ts";
import {
  convertCommand,
  generateCommand,
  generateConfigFilesCommand,
  generateLockFileCommand,
  initCommand,
  installDependencies,
  sortSwaggerCommand,
  syncCommand,
  updateCommand,
} from "./commands.ts";
import { resolvePath } from "@typespec/compiler";
import { getPackageJson } from "./utils.ts";

interface CliOption {
  type: "string" | "boolean";
  short?: string;
  multiple?: boolean;
  /** Options without a description are hidden from help. */
  description?: string;
}

const options = {
  help: { type: "boolean", description: "Show help" },
  version: { type: "boolean", short: "v", description: "Show version number" },
  debug: { type: "boolean", short: "d", description: "Enable debug logging" },
  "output-dir": {
    type: "string",
    short: "o",
    description: "Specify an alternate output directory for the generated files (default: .)",
  },
  // Accepted for compatibility; tsp-client no longer prompts.
  "no-prompt": { type: "boolean", short: "y" },
  "tsp-config": { type: "string", short: "c", description: "Path to tspconfig.yaml" },
  "skip-sync-and-generate": {
    type: "boolean",
    description: "Skip syncing and generating the TypeSpec project",
  },
  "local-spec-repo": { type: "string", description: "Path to local spec repo" },
  "save-inputs": {
    type: "boolean",
    description: "Don't clean up the temp directory after generation",
  },
  "emitter-options": { type: "string", description: "The options to pass to the emitter" },
  commit: { type: "string", description: "Commit hash to be used" },
  repo: { type: "string", description: "Repository where the project is defined" },
  "skip-install": { type: "boolean", description: "Skip installing dependencies" },
  "emitter-package-json-path": {
    type: "string",
    description: "Alternate path for emitter-package.json file",
  },
  trace: {
    type: "string",
    multiple: true,
    description: "Enable tracing during compile (repeat for multiple filters)",
  },
  "update-if-exists": {
    type: "boolean",
    description: "Update the library if it exists, keeping extra tsp-location.yaml data",
  },
  "swagger-readme": { type: "string" },
  arm: { type: "boolean" },
  "fully-compatible": { type: "boolean" },
  "package-json": { type: "string", description: "Path to the emitter's package.json file" },
  overrides: {
    type: "string",
    description: "Path to an override config file for pinning specific dependencies",
  },
  "npm-args": {
    type: "string",
    description:
      'Pass space separated string of flags to the underlying npm install command, e.g. --npm-args="--force --legacy-peer-deps"',
  },
  "use-npm-pinning": {
    type: "boolean",
    description: "Use `npm view` to get the package's dependencies for pinning versions",
  },
} as const satisfies Record<string, CliOption>;

type OptionName = keyof typeof options;
type Positional = "path" | "swagger-file";
type CliArgs = ReturnType<typeof parseCommandLine>["values"] & Partial<Record<Positional, string>>;

interface Command {
  name: string;
  run: (argv: CliArgs) => Promise<void>;
  /** Commands without a description are hidden from help. */
  description?: string;
  options?: readonly OptionName[];
  required?: OptionName;
  positional?: Positional;
  usesOutputDir?: boolean;
  outputDirWarning?: string;
}

class UsageError extends Error {}

function isUsageError(err: unknown): err is Error {
  return (
    err instanceof UsageError ||
    (err instanceof Error && "code" in err && String(err.code).startsWith("ERR_PARSE_ARGS"))
  );
}

const globalOptions = ["help", "version", "debug", "output-dir", "no-prompt"] as const;
const generationOptions = ["emitter-options", "save-inputs", "skip-install", "trace"] as const;
const lockFileOptions = ["emitter-package-json-path", "npm-args"] as const;

const commands: Command[] = [
  {
    name: "init",
    run: initCommand,
    description: "Initialize the SDK project folder from a tspconfig.yaml",
    options: [
      "tsp-config",
      "skip-sync-and-generate",
      "local-spec-repo",
      ...generationOptions,
      "commit",
      "repo",
      "emitter-package-json-path",
      "update-if-exists",
    ],
    required: "tsp-config",
    usesOutputDir: true,
    outputDirWarning:
      "'output-dir' option is ignored when 'emitter-output-dir' is specified in emitter options.",
  },
  {
    name: "sync",
    run: syncCommand,
    description: "Sync TypeSpec project specified in tsp-location.yaml",
    options: ["local-spec-repo"],
    usesOutputDir: true,
  },
  {
    name: "generate",
    run: generateCommand,
    description: "Generate from a TypeSpec project",
    options: generationOptions,
    usesOutputDir: true,
  },
  {
    name: "update",
    run: updateCommand,
    description: "Sync and generate from a TypeSpec project",
    options: ["repo", "commit", "tsp-config", "local-spec-repo", ...generationOptions],
    usesOutputDir: true,
    outputDirWarning:
      "'output-dir' is only used to find directory containing tsp-location.yaml, the value isn't interpolated when 'emitter-output-dir' is specified in emitter options.",
  },
  {
    name: "generate-config-files",
    run: generateConfigFilesCommand,
    description:
      "Generate emitter-package.json and emitter-package-lock.json files from a TypeSpec emitter's package.json",
    options: ["package-json", "overrides", ...lockFileOptions, "use-npm-pinning"],
    required: "package-json",
    usesOutputDir: true,
  },
  {
    name: "generate-lock-file",
    run: generateLockFileCommand,
    description:
      "Generate a lock file under the eng/ directory from an existing emitter-package.json",
    options: lockFileOptions,
    usesOutputDir: true,
  },
  {
    name: "install-dependencies",
    run: installDependencies,
    description: "Install dependencies for the TypeSpec project. Defaults to the repository root.",
    positional: "path",
  },
  // Retired commands stay registered so invoking them prints removal guidance.
  { name: "convert", run: convertCommand, options: ["swagger-readme", "arm", "fully-compatible"] },
  { name: "sort-swagger", run: sortSwaggerCommand, positional: "swagger-file" },
];

function parseCommandLine(args: string[]) {
  return parseArgs({ args, options, allowPositionals: true });
}

function getOptionNames(command: Command): OptionName[] {
  return [
    ...globalOptions.filter(
      (name) => name !== "output-dir" || command.name !== "install-dependencies",
    ),
    ...(command.options ?? []),
  ];
}

function formatRows(rows: [string, string][]): string[] {
  const width = Math.max(...rows.map(([left]) => left.length));
  return rows.map(([left, right]) => `  ${left.padEnd(width)}  ${right}`);
}

function formatHelp(command?: Command): string {
  const usage = ({ name, positional }: Command) => `${name}${positional ? ` [${positional}]` : ""}`;
  const lines = command
    ? [`Usage: tsp-client ${usage(command)} [OPTIONS]`]
    : [
        usageText.trim(),
        "",
        "Commands:",
        ...formatRows(
          commands.flatMap((cmd): [string, string][] =>
            cmd.description ? [[usage(cmd), cmd.description]] : [],
          ),
        ),
      ];
  if (command?.description) {
    lines.push("", command.description);
  }

  const optionRows: [string, string][] = [];
  for (const name of command ? getOptionNames(command) : globalOptions) {
    const option: CliOption = options[name];
    if (option.description) {
      const short = option.short ? `-${option.short}, ` : "";
      const value = option.type === "string" ? " <value>" : "";
      const required = command?.required === name ? " (required)" : "";
      optionRows.push([`${short}--${name}${value}`, `${option.description}${required}`]);
    }
  }
  lines.push("", "Options:", ...formatRows(optionRows));
  return lines.join("\n");
}

async function main(args: string[]): Promise<void> {
  let command: Command | undefined;
  try {
    const { values, positionals } = parseCommandLine(args);
    const argv: CliArgs = values;
    const [commandName] = positionals;
    command = commands.find((cmd) => cmd.name === commandName);

    if (argv.help) {
      Logger(formatHelp(command));
      return;
    }
    if (argv.version) {
      Logger((await getPackageJson()).version);
      return;
    }
    if (!commandName) {
      throw new UsageError("Please provide a command.");
    }
    if (!command) {
      throw new UsageError(`Unknown command: ${commandName}`);
    }

    const allowed = new Set<string>(getOptionNames(command));
    const invalid = Object.keys(argv).find((name) => !allowed.has(name));
    if (invalid !== undefined) {
      throw new UsageError(`Option '--${invalid}' is not supported by '${commandName}'`);
    }
    if (command.required && argv[command.required] === undefined) {
      throw new UsageError(`Missing required argument: ${command.required}`);
    }
    const maxPositionals = command.positional ? 2 : 1;
    if (positionals.length > maxPositionals) {
      throw new UsageError(`Unexpected argument: ${positionals[maxPositionals]}`);
    }
    if (command.positional) {
      argv[command.positional] = positionals[1];
    }

    checkDebugLogging(argv);
    if (command.usesOutputDir) {
      if (command.outputDirWarning && argv["output-dir"] !== undefined) {
        Logger.warn(command.outputDirWarning);
      }
      argv["output-dir"] = resolvePath(process.cwd(), argv["output-dir"] ?? ".");
      Logger.info(`Using output directory '${argv["output-dir"]}'`);
      printBanner();
      Logger.info((await getPackageJson()).version);
    }
    await command.run(argv);
  } catch (err) {
    if (isUsageError(err)) {
      Logger.error(formatHelp(command));
      Logger.error(err.message);
    } else {
      Logger.error(err);
    }
    process.exitCode = 1;
  }
}

await main(process.argv.slice(2));
