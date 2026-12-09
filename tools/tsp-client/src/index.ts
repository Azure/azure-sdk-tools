import { createInterface } from "node:readline/promises";
import yargs from "yargs/yargs";
import { hideBin } from "yargs/helpers";
import { checkDebugLogging, Logger, printBanner, usageText } from "./log.js";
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
} from "./commands.js";
import { normalizePath, resolvePath } from "@typespec/compiler";
import { getPackageJson } from "./utils.js";

const packageJson = await getPackageJson();

/**
 * Prints the command preamble, including the version and banner.
 * This is called at the start of each command to provide context.
 *
 * @param argv The parsed arguments from yargs.
 */
function commandPreamble(argv: any) {
  checkDebugLogging(argv);
  printBanner();
  Logger.info(packageJson.version);
}

/** Ensure the output directory exists and allow interactive users to confirm or override the value. */
export async function resolveOutputDir(argv: any): Promise<string> {
  let outputDir = resolvePath(process.cwd(), argv["output-dir"]);
  const usePrompt = argv["prompt"];

  if (process.stdin.isTTY && usePrompt) {
    const rl = createInterface({ input: process.stdin, output: process.stdout });
    try {
      const answer = await rl.question(`Use output directory '${outputDir}'? (y/n) `);
      if ((answer.trim() || "y").toLowerCase() === "n") {
        const newOutputDir = (await rl.question("Enter output directory: ")).trim();
        if (!newOutputDir) {
          Logger.error("Output directory is required");
          process.exit(1);
        }
        outputDir = resolvePath(normalizePath(newOutputDir));
      }
    } finally {
      rl.close();
    }
  }

  Logger.info(`Using output directory '${outputDir}'`);
  commandPreamble(argv);
  return outputDir;
}

const parser = yargs(hideBin(process.argv))
  .version(packageJson.version)
  .alias("v", "version")
  .scriptName("")
  .usage(usageText)
  .option("debug", {
    alias: "d",
    type: "boolean",
    description: "Enable debug logging",
  })
  .option("output-dir", {
    alias: "o",
    type: "string",
    description: "Specify an alternate output directory for the generated files.",
    default: ".",
  })
  .option("no-prompt", {
    alias: "y",
    type: "boolean",
    description: "Skip any interactive prompts.",
  })
  .command(
    "init",
    "Initialize the SDK project folder from a tspconfig.yaml",
    (yargs: any) => {
      return yargs
        .option("tsp-config", {
          alias: "c",
          type: "string",
          description: "Path to tspconfig.yaml",
          demandOption: true,
        })
        .option("skip-sync-and-generate", {
          type: "boolean",
          description: "Skip syncing and generating the TypeSpec project",
        })
        .option("local-spec-repo", {
          type: "string",
          description: "Path to local repository with the TypeSpec project",
        })
        .option("save-inputs", {
          type: "boolean",
          description: "Don't clean up the temp directory after generation",
        })
        .option("emitter-options", {
          type: "string",
          description: "The options to pass to the emitter",
        })
        .option("commit", {
          type: "string",
          description: "Commit hash to be used",
        })
        .option("repo", {
          type: "string",
          description: "Repository where the project is defined",
        })
        .option("skip-install", {
          type: "boolean",
          description: "Skip installing dependencies",
        })
        .option("emitter-package-json-path", {
          type: "string",
          description: "Alternate path for emitter-package.json file",
        })
        .option("trace", {
          type: "array",
          description: "Enable tracing during compile",
        })
        .option("update-if-exists", {
          type: "boolean",
          description: "Update the library if it exists, keeping extra tsp-location.yaml data",
          default: false,
        });
    },
    async (argv: any) => {
      if (argv["output-dir"] !== undefined) {
        Logger.warn(
          "'output-dir' option is ignored when 'emitter-output-dir' is specified in emitter options.",
        );
      }
      argv["output-dir"] = await resolveOutputDir(argv);
      await initCommand(argv);
    },
  )
  .command(
    "sync",
    "Sync TypeSpec project specified in tsp-location.yaml",
    (yargs: any) => {
      return yargs.option("local-spec-repo", {
        type: "string",
        description: "Path to local spec repo",
      });
    },
    async (argv: any) => {
      argv["output-dir"] = await resolveOutputDir(argv);
      await syncCommand(argv);
    },
  )
  .command(
    "generate",
    "Generate from a TypeSpec project",
    (yargs: any) => {
      return yargs
        .options("emitter-options", {
          type: "string",
          description: "The options to pass to the emitter",
        })
        .options("save-inputs", {
          type: "boolean",
          description: "Don't clean up the temp directory after generation",
        })
        .option("skip-install", {
          type: "boolean",
          description: "Skip installing dependencies",
        })
        .option("trace", {
          type: "array",
          description: "Enable tracing during compile",
        });
    },
    async (argv: any) => {
      argv["output-dir"] = await resolveOutputDir(argv);
      await generateCommand(argv);
    },
  )
  .command(
    "update",
    "Sync and generate from a TypeSpec project",
    (yargs: any) => {
      return yargs
        .option("repo", {
          type: "string",
          description: "Repository where the project is defined",
        })
        .option("commit", {
          type: "string",
          description: "Commit hash to be used",
        })
        .option("tsp-config", {
          type: "string",
          description: "Path to tspconfig.yaml",
        })
        .option("local-spec-repo", {
          type: "string",
          description: "Path to local spec repo",
        })
        .option("emitter-options", {
          type: "string",
          description: "The options to pass to the emitter",
        })
        .option("save-inputs", {
          type: "boolean",
          description: "Don't clean up the temp directory after generation",
        })
        .option("skip-install", {
          type: "boolean",
          description: "Skip installing dependencies",
        })
        .option("trace", {
          type: "array",
          description: "Enable tracing during compile",
        });
    },
    async (argv: any) => {
      if (argv["output-dir"] !== undefined) {
        Logger.warn(
          "'output-dir' is only used to find directory containing tsp-location.yaml, the value isn't interpolated when 'emitter-output-dir' is specified in emitter options.",
        );
      }
      argv["output-dir"] = await resolveOutputDir(argv);
      await updateCommand(argv);
    },
  )
  .command(
    "convert",
    "Convert a swagger specification to TypeSpec",
    (yargs: any) => {
      return yargs
        .option("swagger-readme", {
          type: "string",
          description: "Path to the swagger readme file",
          demandOption: true,
        })
        .option("arm", {
          type: "boolean",
          description: "Convert swagger to ARM TypeSpec",
        })
        .option("fully-compatible", {
          type: "boolean",
          description: "Convert swagger to fully compatible TypeSpec",
        });
    },
    async (argv: any) => {
      argv["output-dir"] = await resolveOutputDir(argv);
      await convertCommand(argv);
    },
  )
  .command(
    "generate-config-files",
    "Generate the emitter manifest and dependency lock from a TypeSpec emitter's package.json",
    (yargs: any) => {
      return yargs
        .option("package-json", {
          type: "string",
          description: "Path to the emitter's package.json file",
          demandOption: true,
        })
        .option("overrides", {
          type: "string",
          description: "Path to an override config file for pinning specific dependencies",
        })
        .option("emitter-package-json-path", {
          type: "string",
          description: "Alternate path for emitter-package.json file",
        })
        .option("npm-args", {
          type: "string",
          description:
            'Pass space separated string of flags to the underlying npm install command, e.g. --npm-args="--force --legacy-peer-deps"',
        })
        .option("package-manager", {
          choices: ["npm", "pnpm"],
          description:
            "Emitter dependency manager (defaults to the existing lockfile, otherwise npm)",
        })
        .option("use-npm-pinning", {
          type: "boolean",
          description: "Use `npm view` to get the package's dependencies for pinning versions",
        });
    },
    async (argv: any) => {
      argv["output-dir"] = await resolveOutputDir(argv);
      await generateConfigFilesCommand(argv);
    },
  )
  .command(
    "generate-lock-file",
    "Generate a lock file under the eng/ directory from an existing emitter-package.json",
    (yargs: any) => {
      return yargs
        .option("emitter-package-json-path", {
          type: "string",
          description: "Alternate path for emitter-package.json file",
        })
        .option("npm-args", {
          type: "string",
          description:
            'Pass space separated string of flags to the underlying npm install command, e.g. --npm-args="--force --legacy-peer-deps"',
        })
        .option("package-manager", {
          choices: ["npm", "pnpm"],
          description:
            "Emitter dependency manager (defaults to the existing lockfile, otherwise npm)",
        });
    },
    async (argv: any) => {
      argv["output-dir"] = await resolveOutputDir(argv);
      await generateLockFileCommand(argv);
    },
  )
  .command(
    "sort-swagger <swagger-file>",
    "Sort a swagger file to be the same content order with TypeSpec generated swagger",
    (yargs: any) => {
      return yargs.positional("swagger-file", {
        type: "string",
        description: "Path to the swagger file",
      });
    },
    async (argv: any) => {
      commandPreamble(argv);
      await sortSwaggerCommand(argv);
    },
  )
  .command(
    "install-dependencies [path]",
    "Install dependencies for the TypeSpec project. Default to the root of the repository.",
    (yargs: any) => {
      return yargs
        .option("output-dir", {
          alias: "o",
          type: "string",
          description: "This option is disabled for this command",
          hidden: true, // Hide the option from help output
          default: undefined, // Remove the default value
        })
        .positional("path", {
          type: "string",
          description: "Install path of the node_modules/ directory",
        });
    },
    async (argv: any) => {
      await installDependencies(argv);
    },
  )
  .demandCommand(1, "Please provide a command.")
  .help()
  .showHelpOnFail(true);

try {
  await parser.parse();
} catch (err: any) {
  Logger.error(err);
  process.exit(1);
}
