import { PassThrough } from "node:stream";
import { normalizePath, resolvePath } from "@typespec/compiler";
import { afterEach, describe, expect, it, vi } from "vitest";
import { promptOutputDir } from "../src/prompt.js";

function createInteractiveStreams(responses: string[]) {
  const input = new PassThrough();
  const output = new PassThrough();
  const prompts: string[] = [];
  let index = 0;

  output.on("data", (chunk: Buffer) => {
    const text = chunk.toString("utf8");
    prompts.push(text);
    if (
      (text.includes("Use output directory") || text.includes("Enter output directory")) &&
      index < responses.length
    ) {
      const next = responses[index++];
      queueMicrotask(() => {
        input.write(`${next}\n`);
      });
    }
  });

  return { input, output, prompts };
}

describe("promptOutputDir", () => {
  afterEach(() => {
    vi.restoreAllMocks();
  });

  it("bypasses prompts when stdin is not a TTY or --no-prompt is set", async () => {
    vi.spyOn(console, "info").mockImplementation(() => {});
    const cwd = "/work/repo";

    const nonTty = createInteractiveStreams([]);
    const nonTtyResult = await promptOutputDir(
      { "output-dir": "out", prompt: true },
      { input: nonTty.input, output: nonTty.output, isTTY: false, cwd },
    );
    expect(nonTtyResult).toBe(resolvePath(cwd, "out"));
    expect(nonTty.prompts).toEqual([]);

    const noPrompt = createInteractiveStreams([]);
    const noPromptResult = await promptOutputDir(
      { "output-dir": "out", prompt: false },
      { input: noPrompt.input, output: noPrompt.output, isTTY: true, cwd },
    );
    expect(noPromptResult).toBe(resolvePath(cwd, "out"));
    expect(noPrompt.prompts).toEqual([]);
  });

  it("keeps the default output directory on 'y' or empty Enter and closes readline", async () => {
    vi.spyOn(console, "info").mockImplementation(() => {});
    const cwd = "/work/repo";

    for (const answer of ["y", ""]) {
      const { input, output, prompts } = createInteractiveStreams([answer]);
      const result = await promptOutputDir(
        { "output-dir": ".", prompt: true },
        { input, output, isTTY: true, cwd },
      );

      expect(result).toBe(resolvePath(cwd, "."));
      expect(prompts).toHaveLength(1);
      expect(prompts[0]).toContain(`Use output directory '${resolvePath(cwd, ".")}'? (y/n)`);
      expect(input.listenerCount("data")).toBe(0);
    }
  });

  it("uses the custom directory when the user answers 'n'", async () => {
    vi.spyOn(console, "info").mockImplementation(() => {});
    const cwd = "/work/repo";
    const { input, output, prompts } = createInteractiveStreams(["n", "  /custom/sdk/dir  "]);

    const result = await promptOutputDir(
      { "output-dir": ".", prompt: true },
      { input, output, isTTY: true, cwd },
    );

    expect(result).toBe(resolvePath(normalizePath("/custom/sdk/dir")));
    expect(prompts).toHaveLength(2);
    expect(prompts[1]).toBe("Enter output directory: ");
    expect(input.listenerCount("data")).toBe(0);
  });

  it("exits with code 1 and still closes readline when 'n' is followed by empty input", async () => {
    const errorSpy = vi.spyOn(console, "error").mockImplementation(() => {});
    const exitSpy = vi.spyOn(process, "exit").mockImplementation((code) => {
      throw new Error(`process.exit:${code}`);
    });
    const cwd = "/work/repo";
    const { input, output } = createInteractiveStreams(["N", "   "]);

    await expect(
      promptOutputDir({ "output-dir": ".", prompt: true }, { input, output, isTTY: true, cwd }),
    ).rejects.toThrow("process.exit:1");

    expect(errorSpy).toHaveBeenCalledOnce();
    expect(String(errorSpy.mock.calls[0]?.[0])).toContain("Output directory is required");
    expect(exitSpy).toHaveBeenCalledWith(1);
    expect(input.listenerCount("data")).toBe(0);
  });
});
