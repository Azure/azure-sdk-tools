import { createDefaultExecutorRegistry } from "@microsoft/vally";

function redact(value, secret) {
  if (typeof value === "string") {
    return value.split(secret).join("[REDACTED]");
  }
  if (Array.isArray(value)) {
    return value.map(item => redact(item, secret));
  }
  if (value && typeof value === "object") {
    return Object.fromEntries(Object.entries(value).map(([key, item]) =>
      [key, redact(item, secret)]));
  }
  return value;
}

export function createLiveExecutor(executor, env = process.env) {
  const execute = executor.execute.bind(executor);
  executor.name = "azsdk-live";
  executor.execute = async (stimulus, options) => {
    const token = env.GITHUB_PERSONAL_ACCESS_TOKEN;
    if (!token) {
      throw new Error("The live executor requires GITHUB_PERSONAL_ACCESS_TOKEN.");
    }
    const server = options.mcpServers?.["azure-sdk-mcp"];
    if (server?.type !== "stdio" || server.env?.AZSDKTOOLS_AGENT_TESTING !== "true") {
      throw new Error("The live executor requires the test-mode azure-sdk-mcp stdio server.");
    }
    const trajectory = await execute(stimulus, {
      ...options,
      // The runtime strips inherited credentials; authorize only this MCP explicitly.
      mcpServers: {
        ...options.mcpServers,
        "azure-sdk-mcp": { ...server, env: { ...server.env, GITHUB_TOKEN: token } },
      },
      // Include the credential in the delegate's startup/error redaction set.
      env: { ...options.env, GITHUB_PERSONAL_ACCESS_TOKEN: token },
      ...(options.onRawEvent && {
        onRawEvent: event => options.onRawEvent(redact(event, token)),
      }),
    });
    return redact(trajectory, token);
  };
  return executor;
}

export function registerExecutors(registry) {
  registry.register(createLiveExecutor(createDefaultExecutorRegistry().get("copilot-sdk")));
}
