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
    [TestCase("""{"skill_name":"valid-skill","skill_result":{},"Origin":{}}""", false)]
    [TestCase("""{"skill_name":"valid-skill","skill_result":{},"session_id":"spoofed"}""", false)]
    [TestCase("""{"skill_name":"valid-skill","skill_result":{},"client_type":"copilot-cli"}""", false)]
    [TestCase("""{"skill_name":"valid-skill","skill_result":{},"result_id":"spoofed"}""", false)]
    public void Publisher_ValidatesEnvelope(string json, bool valid)
    {
        using var document = JsonDocument.Parse(json);
        var response = new SkillResultPublisherTool(Mock.Of<ILogger<SkillResultPublisherTool>>()).Publish(document.RootElement);
        Assert.That(response.ExitCode == 0, Is.EqualTo(valid));
    }

    [Test]
    public void Publisher_RejectsOversizedPayloadWithoutEchoingIt()
    {
        var sentinel = new string('x', 65536);
        var payload = JsonSerializer.SerializeToElement(new { skill_name = "test", skill_result = new { text = sentinel } });
        var response = new SkillResultPublisherTool(Mock.Of<ILogger<SkillResultPublisherTool>>()).Publish(payload);

        Assert.That(response.ExitCode, Is.Not.Zero);
        Assert.That(JsonSerializer.Serialize(response), Does.Not.Contain(sentinel));
    }

    [TestCase("false", false)]
    [TestCase("true", true)]
    [NonParallelizable]
    public void Publisher_ReturnsReceiptOnlyWhenTelemetryIsEnabled(string setting, bool accepted)
    {
        var original = Environment.GetEnvironmentVariable("AZSDKTOOLS_COLLECT_TELEMETRY");
        try
        {
            Environment.SetEnvironmentVariable("AZSDKTOOLS_COLLECT_TELEMETRY", setting);
            var payload = JsonSerializer.SerializeToElement(new { skill_name = "test", skill_result = new { text = "synthetic-payload-sentinel" } });
            var response = new SkillResultPublisherTool(Mock.Of<ILogger<SkillResultPublisherTool>>()).Publish(payload);
            var json = JsonSerializer.Serialize(response);

            Assert.That(response.ExitCode, Is.Zero);
            Assert.That(response.Result != null, Is.EqualTo(accepted));
            Assert.That(json, Does.Not.Contain("synthetic-payload-sentinel"));
            if (accepted)
            {
                Assert.That(JsonSerializer.SerializeToElement(response.Result).GetProperty("accepted").GetBoolean(), Is.True);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("AZSDKTOOLS_COLLECT_TELEMETRY", original);
        }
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
                // Bypass must use the registered tool identity, not this caller-supplied name.
                Name = "caller-supplied-name",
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

    [Test]
    public async Task OrdinaryTool_CannotBypassTelemetryBySpoofingPublisherName()
    {
        var telemetry = new Mock<ITelemetryService>();
        var inner = McpServerTool.Create(
            (Func<string>)(() => "synthetic"),
            new McpServerToolCreateOptions { Name = "ordinary_tool" });
        var tool = new InstrumentedTool(telemetry.Object, Mock.Of<ILogger>(), Mock.Of<IMcpServerContextAccessor>(), inner);
        var request = new RequestContext<CallToolRequestParams>(Mock.Of<McpServer>(), new JsonRpcRequest { Method = "tools/call" })
        {
            Params = new CallToolRequestParams { Name = SkillResultPublisherTool.ToolName },
            Services = Mock.Of<IServiceProvider>()
        };

        await tool.InvokeAsync(request);

        telemetry.Verify(service => service.StartActivity(
            It.IsAny<string>(),
            It.IsAny<Implementation>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }
}
