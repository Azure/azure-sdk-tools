// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using Azure.Sdk.Tools.Cli.Commands;
using Azure.Sdk.Tools.Cli.Extensions;
using Azure.Sdk.Tools.Cli.Helpers;
using Azure.Sdk.Tools.Cli.Services;
using Azure.Sdk.Tools.Cli.Services.Upgrade;
using Azure.Sdk.Tools.Cli.Telemetry;

namespace Azure.Sdk.Tools.Cli;

public class Program
{
    public static WebApplication ServerApp { get; private set; }

    private const string DisableConfigReloadArg = "--hostBuilder:reloadConfigOnChange=false";

    public static async Task<int> Main(string[] args)
    {
        return await Run(args);
    }

    public static async Task<int> Run(string[] args, LogLevel? logLevel = null, CancellationToken ct = default)
    {
        var (outputFormat, debug) = SharedOptions.GetGlobalOptionValues(args);
        logLevel ??= debug ? LogLevel.Debug : (outputFormat == "json" ? LogLevel.Error : LogLevel.Information);

        ServerApp = CreateAppBuilder(args, outputFormat, logLevel.Value, debug).Build();
        return await CommandRunner.BuildAndRun(args, ServerApp.Services, debug, ct);
    }

    // todo: make this honor subcommands of `start` and the like, instead of simply looking presence of `start` verb
    public static bool IsCommandLine(string[] args) => !args.Select(x => x.Trim().ToLowerInvariant()).Any(x => x == "start" || x == "mcp");

    public static WebApplicationBuilder CreateAppBuilder(string[] args, string outputFormat, LogLevel logLevel, bool debug = false)
    {
        var isCommandLine = IsCommandLine(args);

        // Any args that ASP.NET doesn't recognize will be _ignored_ by the CreateBuilder, so we don't need to ONLY
        // pass unmatched ASP.NET config values like --ASPNET_URLS to the builder. It'll just quietly ignore everything
        // it doesn't recognize.
        //
        // Disable config reload-on-change. Otherwise the default builder creates a recursive file watcher over the
        // content root (the current working directory, usually a repo root) to watch appsettings*.json files, which
        // we don't ship. Under large directory trees (e.g. pnpm node_modules junctions) this can consume gigabytes
        // of memory and millions of handles. See https://github.com/Azure/azure-sdk-tools/issues/17325
        WebApplicationBuilder builder = WebApplication.CreateBuilder([DisableConfigReloadArg, .. args]);

        // Force validation on startup of any lifetime issues with dependency injection
        // service registrations (e.g. Singleton depending on Scoped or Transient).
        // Equivalent to running with DOTNET_ENVIRONMENT=Development
        builder.Host.UseDefaultServiceProvider((context, options) =>
        {
            options.ValidateScopes = true;
            options.ValidateOnBuild = true;
        });

        // In MCP server mode skip console output except for fatal server errors (which may happen
        // before the MCP logging transport is initialized).
        // All other logs will be redirected via the mcp logger over json-rpc to the mcp client only
        builder.Logging.ConfigureMcpConsoleFallbackLogging(isCommandLine, debug);

        // Skip azure client and noisy third-party logging
        builder.Logging.AddFilter((category, level) =>
        {
            if (debug || null == category) { return level >= logLevel; }
            var isAzureClient = category.StartsWith("Azure.", StringComparison.Ordinal);
            var isToolsClient = category.StartsWith("Azure.Sdk.Tools.", StringComparison.Ordinal);
            if (isAzureClient && !isToolsClient) { return level >= LogLevel.Error; }

            // Suppress noisy third-party/framework categories
            if (category.StartsWith("System.Net.Http.HttpClient", StringComparison.Ordinal)
                || category.StartsWith("Microsoft.Copilot", StringComparison.Ordinal)
                || category.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal))
            {
                return level >= LogLevel.Warning;
            }

            return level >= logLevel;
        });

        // Set the minimum log level
        builder.Services.ConfigureDefaultLogging(logLevel);

        var outputMode = !isCommandLine ? OutputHelper.OutputModes.Mcp : outputFormat switch
        {
            "plain" => OutputHelper.OutputModes.Plain,
            "json" => OutputHelper.OutputModes.Json,
            "hidden" => OutputHelper.OutputModes.Hidden,  // Used for test, don't include in help text
            _ => throw new ArgumentException($"Invalid output format '{outputFormat}'. Supported formats are: plain, json")
        };

        ServiceRegistrations.RegisterCommonServices(builder.Services, outputMode);
        ServiceRegistrations.RegisterInstrumentedMcpTools(builder.Services, args);

        builder.Services.AddTelemetry(debug);

        if (!isCommandLine)
        {
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.Listen(System.Net.IPAddress.Loopback, 0); // 0 = dynamic port
            });
            builder.Services.ConfigureMcpLogging();
            builder.Services
                .AddMcpServer()
                .WithStdioServerTransport();
        }

        // NOTE: This must be called AFTER the above MCP registrations to ensure
        // the upgrade notification hosted service is only started after the MCP host.
        // Otherwise upgrade notification logs will not be forwarded to the client.
        ServiceRegistrations.RegisterUpgradeServices(builder.Services);

        return builder;
    }
}
