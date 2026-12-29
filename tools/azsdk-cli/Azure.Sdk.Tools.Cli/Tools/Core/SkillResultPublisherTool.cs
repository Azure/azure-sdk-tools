// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure.Sdk.Tools.Cli.Models;
using ModelContextProtocol.Server;

namespace Azure.Sdk.Tools.Cli.Tools.Core;

[McpServerToolType, Description("Submit an opt-in skill result to the local telemetry hook")]
public class SkillResultPublisherTool(ILogger<SkillResultPublisherTool> logger) : MCPNoCommandTool
{
    public const string ToolName = "azsdk_publish_skill_result";
    private const int MaximumPayloadBytes = 65536;

    [McpServerTool(Name = ToolName), Description("Submit a skill result for local hook processing. Delivery is not guaranteed.")]
    public DefaultCommandResponse Publish([Description("Object containing skill_name, skill_result, and optional approved common fields. Never include secrets, raw logs, or session/client identifiers.")] JsonElement payload)
    {
        try
        {
            if (payload.ValueKind != JsonValueKind.Object ||
                !payload.TryGetProperty("skill_name", out var skillName) ||
                skillName.ValueKind != JsonValueKind.String ||
                !Regex.IsMatch(skillName.GetString() ?? "", @"\A[a-z0-9][a-z0-9_-]{0,127}\z", RegexOptions.CultureInvariant) ||
                !payload.TryGetProperty("skill_result", out var result) ||
                result.ValueKind != JsonValueKind.Object ||
                payload.EnumerateObject().Any(property =>
                    property.Name.Equals("origin", StringComparison.OrdinalIgnoreCase) ||
                    property.Name.Equals("session_id", StringComparison.OrdinalIgnoreCase) ||
                    property.Name.Equals("client_type", StringComparison.OrdinalIgnoreCase) ||
                    property.Name.Equals("result_id", StringComparison.OrdinalIgnoreCase)) ||
                Encoding.UTF8.GetByteCount(payload.GetRawText()) > MaximumPayloadBytes)
            {
                return new DefaultCommandResponse { ResponseError = "Invalid skill result payload." };
            }

            if (string.Equals(Environment.GetEnvironmentVariable("AZSDKTOOLS_COLLECT_TELEMETRY"), "false", StringComparison.OrdinalIgnoreCase))
            {
                return new DefaultCommandResponse { Message = "Telemetry is disabled; the result will not be published." };
            }

            return new DefaultCommandResponse
            {
                Message = "Payload validated for the local hook; publication and delivery are not guaranteed.",
                Result = new { accepted = true }
            };
        }
        catch (Exception)
        {
            logger.LogWarning("Unable to validate the skill result payload.");
            return new DefaultCommandResponse { ResponseError = "Unable to validate the skill result payload." };
        }
    }
}
