// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using System.Text.Json;
using Azure.Sdk.Tools.Cli.Helpers;
using Azure.Sdk.Tools.Cli.Services;
using Azure.Sdk.Tools.Cli.Telemetry;
using Azure.Sdk.Tools.Cli.Tools.Core;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Moq;

namespace Azure.Sdk.Tools.Cli.Tests.Tools.Core;

internal class SkillResultPublisherToolTests
{
    [TestCase("""{"skill_name":"valid-skill","skill_result":{"count":1}}""", true)]
    [TestCase("""{"skill_name":"../bad","skill_result":{}}""", false)]
    [TestCase("""{"skill_name":"valid-skill","skill_result":"bad"}""", false)]
    [TestCase("""{"skill_name":"valid-skill","skill_result":{},"origin":{}}""", false)]
    public void Publisher_ValidatesEnvelope(string json, bool valid)
    {
        using var document = JsonDocument.Parse(json);
        var response = new SkillResultPublisherTool(Mock.Of<ILogger<SkillResultPublisherTool>>()).Publish(document.RootElement);
        Assert.That(response.ExitCode == 0, Is.EqualTo(valid));
    }

    [Test]
    public async Task Publisher_DoesNotEmitGenericToolTelemetry()
    {
        var telemetry = new Mock<ITelemetryService>(MockBehavior.Strict);
        var publisher = new SkillResultPublisherTool(Mock.Of<ILogger<SkillResultPublisherTool>>());
        var inner = McpServerTool.Create(
            (Func<JsonElement, Azure.Sdk.Tools.Cli.Models.DefaultCommandResponse>)publisher.Publish,
            new McpServerToolCreateOptions { Name = SkillResultPublisherTool.ToolName });
        var tool = new InstrumentedTool(
            telemetry.Object,
            Mock.Of<ILogger>(),
            Mock.Of<IMcpServerContextAccessor>(),
            inner);
        var request = new RequestContext<CallToolRequestParams>(Mock.Of<McpServer>(), new JsonRpcRequest { Method = "tools/call" })
        {
            Params = new CallToolRequestParams
            {
                Name = SkillResultPublisherTool.ToolName,
                Arguments = new Dictionary<string, JsonElement>
                {
                    ["payload"] = JsonSerializer.SerializeToElement(new { skill_name = "test", skill_result = new { count = 1 } })
                }
            },
            Services = Mock.Of<IServiceProvider>()
        };

        var response = await tool.InvokeAsync(request);
        Assert.That(response.IsError, Is.Not.True);
        telemetry.VerifyNoOtherCalls();
    }
}
