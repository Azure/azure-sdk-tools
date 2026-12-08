using System.Text.Json;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace Azure.Sdk.Tools.Cli.Tests.CopilotAgents;

[TestFixture]
internal class CopilotSdkCompatibilityTests
{
    [TestCase("2026-05-21T08:29:54.042Z", "2026-05-21T08:29:54.042+00:00")]
    [TestCase("2026-05-21T01:29:54.042-07:00", "2026-05-21T01:29:54.042-07:00")]
    public void PingResult_DeserializesIso8601Timestamp(string timestamp, string expectedTimestamp)
    {
        var json = $$"""
            {
              "message": "pong",
              "timestamp": "{{timestamp}}",
              "protocolVersion": 4
            }
            """;

        var response = JsonSerializer.Deserialize<PingResult>(
            json,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.That(response, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(response.Message, Is.EqualTo("pong"));
            Assert.That(response.Timestamp, Is.EqualTo(DateTimeOffset.Parse(expectedTimestamp)));
            Assert.That(response.ProtocolVersion, Is.EqualTo(4));
        });
    }

    [Test]
    public async Task PingAsync_WithConfiguredRuntime_NegotiatesProtocol4()
    {
        var cliPath = Environment.GetEnvironmentVariable("AZSDK_COPILOT_CLI_PATH");
        if (string.IsNullOrWhiteSpace(cliPath))
        {
            cliPath = Environment.GetEnvironmentVariable("COPILOT_CLI_PATH");
        }
        if (string.IsNullOrWhiteSpace(cliPath) &&
            !string.Equals(Environment.GetEnvironmentVariable("TF_BUILD"), "True", StringComparison.OrdinalIgnoreCase))
        {
            Assert.Ignore("Set AZSDK_COPILOT_CLI_PATH or COPILOT_CLI_PATH to run the runtime smoke test locally.");
        }

        await using var client = new CopilotClient(new CopilotClientOptions
        {
            Mode = CopilotClientMode.CodingAgent,
            Runtime = RuntimeConnection.ForSpawnedStdio(string.IsNullOrWhiteSpace(cliPath) ? null : cliPath.Trim()),
            GitHub = new ClientGitHubOptions { UseLoggedInUser = false }
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var response = await client.PingAsync("azsdk", timeout.Token);

        Assert.Multiple(() =>
        {
            Assert.That(response.ProtocolVersion, Is.EqualTo(4));
            Assert.That(response.Message, Is.EqualTo("pong: azsdk"));
        });
    }
}
