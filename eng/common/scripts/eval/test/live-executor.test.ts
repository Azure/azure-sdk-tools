import assert from "node:assert/strict";
import { describe, it } from "node:test";
import { createLiveExecutor } from "../lib/live-executor.js";

const token = "dummy-installation-credential-1234567890";
const stimulus = { name: "test", prompt: "test" };
const options = () => ({
  workDir: process.cwd(),
  timeout: 1000,
  mcpServers: {
    "azure-sdk-mcp": {
      type: "stdio",
      command: "dotnet",
      args: ["azsdk.dll", "start"],
      env: { AZSDKTOOLS_AGENT_TESTING: "true" },
    },
    unrelated: { type: "stdio", command: "unrelated" },
  },
});

describe("live MCP executor authentication", () => {
  it("injects only into the test MCP and preserves options, lifecycle, and caller configuration", async () => {
    const input = options();
    const original = structuredClone(input);
    const result = { events: [], metadata: { model: "test" } };
    let shutDown = false;
    let tracing;
    const delegate = {
      name: "copilot-sdk",
      supportsMultiTurn: true,
      configureTracing(value) { tracing = value; },
      async execute(actualStimulus, actual) {
        assert.equal(actualStimulus, stimulus);
        assert.equal(actual.workDir, input.workDir);
        assert.equal(actual.timeout, input.timeout);
        assert.equal(actual.mcpServers["azure-sdk-mcp"].env.GITHUB_TOKEN, token);
        assert.equal(actual.mcpServers["azure-sdk-mcp"].env.AZSDKTOOLS_AGENT_TESTING, "true");
        assert.deepEqual(actual.mcpServers.unrelated, input.mcpServers.unrelated);
        assert.equal(actual.env.GITHUB_PERSONAL_ACCESS_TOKEN, token);
        return result;
      },
      async shutdown() { shutDown = true; },
    };
    const executor = createLiveExecutor(delegate, { GITHUB_PERSONAL_ACCESS_TOKEN: token });
    executor.configureTracing({ spansDir: "test" });
    assert.deepEqual(await executor.execute(stimulus, input), result);
    await executor.shutdown();
    assert.deepEqual(input, original);
    assert.deepEqual(tracing, { spansDir: "test" });
    assert.equal(shutDown, true);
  });

  it("fails before delegation when credentials are missing or the server is not test-mode stdio", async () => {
    const delegate = () => ({
      name: "copilot-sdk",
      async execute() { assert.fail("must not execute"); },
      async shutdown() {},
    });
    await assert.rejects(createLiveExecutor(delegate(), {}).execute(stimulus, options()),
      /requires GITHUB_PERSONAL_ACCESS_TOKEN/);
    for (const server of [undefined, { type: "http", url: "https://example.com" },
      { type: "stdio", command: "dotnet", env: { AZSDKTOOLS_AGENT_TESTING: "false" } }]) {
      const input = options();
      input.mcpServers["azure-sdk-mcp"] = server;
      await assert.rejects(createLiveExecutor(delegate(), { GITHUB_PERSONAL_ACCESS_TOKEN: token })
        .execute(stimulus, input), /requires the test-mode/);
    }
  });

  it("redacts credentials from saved trajectory and raw events without mutating delegate output", async () => {
    const raw = { type: "tool_result", data: { content: `echo ${token}` } };
    const trajectory = { events: [raw], metadata: {} };
    const captured = [];
    const executor = createLiveExecutor({
      name: "copilot-sdk",
      async execute(_stimulus, actual) {
        actual.onRawEvent(raw);
        return trajectory;
      },
      async shutdown() {},
    }, { GITHUB_PERSONAL_ACCESS_TOKEN: token });
    const result = await executor.execute(stimulus, {
      ...options(),
      onRawEvent: event => captured.push(event),
    });
    const saved = JSON.stringify({ result, captured });
    assert.ok(!saved.includes(token));
    assert.ok(saved.includes("[REDACTED]"));
    assert.equal(raw.data.content, `echo ${token}`);
  });
});
