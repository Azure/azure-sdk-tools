import { createInterface } from "node:readline/promises";
import { normalizePath, resolvePath } from "@typespec/compiler";
import { Logger } from "./log.js";

export interface PromptOutputDirOptions {
  input?: NodeJS.ReadableStream & { isTTY?: boolean };
  output?: NodeJS.WritableStream;
  isTTY?: boolean;
  cwd?: string;
}

/** Resolve the output directory and allow interactive users to confirm or override it. */
export async function promptOutputDir(
  argv: any,
  options: PromptOutputDirOptions = {},
): Promise<string> {
  const input = options.input ?? process.stdin;
  const output = options.output ?? process.stdout;
  const isTTY = options.isTTY ?? Boolean(input.isTTY);
  const cwd = options.cwd ?? process.cwd();

  let outputDir = resolvePath(cwd, argv["output-dir"]);
  const usePrompt = argv["prompt"];

  if (isTTY && usePrompt) {
    const rl = createInterface({ input, output });
    try {
      const answer = await rl.question(`Use output directory '${outputDir}'? (y/n) `);
      const useOutputDir = (answer.trim() || "y").toLowerCase();

      if (useOutputDir === "n") {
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
  return outputDir;
}
