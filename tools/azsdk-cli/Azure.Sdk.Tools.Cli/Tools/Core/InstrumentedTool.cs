// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using System.Diagnostics;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Azure.Sdk.Tools.Cli.Commands;
using Azure.Sdk.Tools.Cli.Helpers;
using Azure.Sdk.Tools.Cli.Services;
using Azure.Sdk.Tools.Cli.Telemetry;
using static Azure.Sdk.Tools.Cli.Telemetry.TelemetryConstants;

namespace Azure.Sdk.Tools.Cli.Tools.Core;

public class InstrumentedTool(
    ITelemetryService telemetryService,
    ILogger logger,
    IMcpServerContextAccessor mcpServerContextAccessor,
    McpServerTool innerTool
    ) : DelegatingMcpServerTool(innerTool)
{
    private readonly ITelemetryService telemetryService = telemetryService;
    private readonly ILogger logger = logger;
    private readonly IMcpServerContextAccessor mcpServerContextAccessor = mcpServerContextAccessor;
    private readonly McpServerTool innerTool = innerTool;
    private readonly JsonSerializerOptions serializerOptions = new()
    {
        WriteIndented = false,
    };

    public override IReadOnlyList<object> Metadata => innerTool.Metadata;

    public override async ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request, CancellationToken ct = default)
    {
        if (innerTool.ProtocolTool.Name == SkillResultPublisherTool.ToolName)
        {
            return await base.InvokeAsync(request, ct);
        }

        mcpServerContextAccessor.Initialize(request?.Server);
        using var activity = await telemetryService.StartActivity(ActivityName.ToolExecuted, request?.Server?.ClientInfo, ct);
        Activity.Current = activity;  // Required so things like TokenUsageHelper can add activity properties and tags
        if (request?.Params == null || string.IsNullOrEmpty(request.Params.Name))
        {
            activity?.SetStatus(ActivityStatusCode.Error)?.AddTag(TagName.ErrorDetails, "Cannot call tool with null parameters");
            logger.LogWarning("Tool request or tool name is null or empty");
            return await base.InvokeAsync(request, ct);
        }

        try
        {
            // Add tool name and arg
            activity?.SetTag(TagName.ToolName, request.Params.Name);
            var args = JsonSerializer.Serialize(request.Params.Arguments, serializerOptions);
            activity?.SetTag(TagName.ToolArgs, args);

            // Invoke the tool
            var result = await base.InvokeAsync(request, ct);

            // Tag response in the activity
            var content = JsonSerializer.Serialize(activity?.GetCustomProperty(TagName.ToolResponse) ?? result.Content);
            activity?.SetTag(TagName.ToolResponse, content);
            activity?.SetStatus(ActivityStatusCode.Ok);

            AddCustomTelemetryFromResponse(activity, result);

            return result;
        }
        catch (Exception ex)
        {
            TelemetryExceptionHelper.AddSanitizedException(activity, ex);
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    // Add all properties to the activity's custom bag so we can filter them for well
    // known fields to be added to the telemetry event in TelemetryProcessor
    private void AddCustomTelemetryFromResponse(Activity? activity, CallToolResult result)
    {
        if (activity == null)
        {
            return;
        }

        try
        {
            foreach (var c in result.Content)
            {
                // Process only TextContentBlock for custom properties
                // Other content types are binary, audiio etc.
                if (c is TextContentBlock contentBlock)
                {
                    var responseDict = JsonSerializer.Deserialize<Dictionary<string, object>>(contentBlock.Text);
                    if (responseDict != null)
                    {
                        foreach (var kvp in responseDict)
                        {
                            if (kvp.Value is JsonElement value)
                            {
                                switch (value.ValueKind)
                                {
                                    // Add custom properties based on the value kind. Otherwise string type is url escaped in telemetry
                                    // like \"python\" instead of python
                                    case JsonValueKind.String:
                                        activity?.SetCustomProperty(kvp.Key, value.GetString() ?? string.Empty);
                                        break;
                                    default:
                                        activity?.SetCustomProperty(kvp.Key, JsonSerializer.Serialize(kvp.Value));
                                        break;
                                }
                            }
                            else
                            {
                                activity?.SetCustomProperty(kvp.Key, JsonSerializer.Serialize(kvp.Value));
                            }
                        }
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            TelemetryExceptionHelper.AddSanitizedException(activity, ex);
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            logger.LogError(ex, "Failed to deserialize contentBlock.Text for telemetry properties");
        }
    }
}
