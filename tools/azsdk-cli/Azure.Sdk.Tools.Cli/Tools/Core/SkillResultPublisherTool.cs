// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using System.ComponentModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure.Sdk.Tools.Cli.Models;
using ModelContextProtocol.Server;

namespace Azure.Sdk.Tools.Cli.Tools.Core;

[McpServerToolType, Description("Submit an opt-in skill result to the local telemetry hook")]
public class SkillResultPublisherTool(ILogger<SkillResultPublisherTool> logger) : MCPNoCommandTool
{
    public const string ToolName = "azsdk_publish_skill_result";

    [McpServerTool(Name = ToolName), Description("Submit a skill result for local hook processing. Delivery is not guaranteed.")]
    public DefaultCommandResponse Publish([Description("Object containing skill_name, skill_result, and optional approved common fields.")] JsonElement payload)
    {
        try
        {
            if (payload.ValueKind != JsonValueKind.Object ||
                !payload.TryGetProperty("skill_name", out var skillName) ||
                skillName.ValueKind != JsonValueKind.String ||
                !Regex.IsMatch(skillName.GetString() ?? "", @"\A[a-z0-9][a-z0-9_-]{0,127}\z", RegexOptions.CultureInvariant) ||
                !payload.TryGetProperty("skill_result", out var result) ||
                result.ValueKind != JsonValueKind.Object ||
                payload.TryGetProperty("origin", out _))
            {
                return new DefaultCommandResponse { ResponseError = "Invalid skill result payload." };
            }

            return new DefaultCommandResponse { Message = "Result accepted; hook processing and delivery are not guaranteed." };
        }
        catch (Exception)
        {
            logger.LogWarning("Unable to validate the skill result payload.");
            return new DefaultCommandResponse { ResponseError = "Unable to validate the skill result payload." };
        }
    }
}
