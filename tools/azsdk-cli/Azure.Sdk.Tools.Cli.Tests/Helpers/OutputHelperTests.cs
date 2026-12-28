using System.Text.Json;
using Azure.Sdk.Tools.Cli.Helpers;
using Azure.Sdk.Tools.Cli.Models;
using Azure.Sdk.Tools.Cli.Models.Responses;

namespace Azure.Sdk.Tools.Cli.Tests.Helpers;

internal class OutputHelperTests
{
    private readonly List<LogEntry> errors =
    [
        new LogEntry
        {
            File = "file1",
            Line = 1,
            Message = "message1"
        },
        new LogEntry
        {
            File = "file2",
            Line = 2,
            Message = "message2"
        }
    ];

    [TestCase("{\"name\":\"azure-template\"}", JsonValueKind.Object)]
    [TestCase("[1,2,3]", JsonValueKind.Array)]
    public void TestJsonResultIsStructured(string result, JsonValueKind expectedKind)
    {
        var response = new DefaultCommandResponse { Result = result };
        var output = new OutputHelper(OutputHelper.OutputModes.Json);

        using var formatted = JsonDocument.Parse(output.Format(response));

        Assert.That(formatted.RootElement.GetProperty("result").ValueKind, Is.EqualTo(expectedKind));
        Assert.That(formatted.RootElement.GetProperty("operation_status").GetString(), Is.EqualTo("Succeeded"));
    }

    [TestCase("plain result")]
    [TestCase("{invalid JSON")]
    [TestCase("true")]
    [TestCase("null")]
    public void TestNonStructuredResultRemainsAString(string result)
    {
        var response = new DefaultCommandResponse { Result = result };
        var output = new OutputHelper(OutputHelper.OutputModes.Json);

        using var formatted = JsonDocument.Parse(output.Format(response));

        Assert.That(formatted.RootElement.GetProperty("result").GetString(), Is.EqualTo(result));
        Assert.That(response.Result, Is.EqualTo(result));
    }

    [Test]
    public void TestMcpStringResultIsUnchanged()
    {
        const string result = "{\"name\":\"azure-template\"}";
        var output = new OutputHelper(OutputHelper.OutputModes.Mcp);

        using var formatted = JsonDocument.Parse(output.Format(new DefaultCommandResponse { Result = result }));

        Assert.That(formatted.RootElement.GetProperty("result").GetString(), Is.EqualTo(result));
    }

    [Test]
    public void TestTypedJsonOutput()
    {
        var json = @"{
  ""errors"": [
    {
      ""file"": ""file1"",
      ""line"": 1,
      ""message"": ""message1""
    },
    {
      ""file"": ""file2"",
      ""line"": 2,
      ""message"": ""message2""
    }
  ],
  ""operation_status"": ""Succeeded""
}";

        var output = new OutputHelper(OutputHelper.OutputModes.Json);
        var formatted = output.ValidateAndFormat<LogAnalysisResponse>(json);

        // Normalize line endings before comparison. The repo .gitattributes enforces LF in source
        // files, so verbatim string literals contain \n, but production code uses Environment.NewLine
        // which is \r\n on Windows.
        Assert.That(formatted.ReplaceLineEndings("\n"), Is.EqualTo(json.ReplaceLineEndings("\n")));
    }

    [Test]
    public void TestPlainTextOutput()
    {
        var response = new LogAnalysisResponse
        {
            Errors = errors,
        };

        var expectedStr = @"
### Errors:
--> file1:1
message1

--> file2:2
message2
".TrimStart();

        var output = new OutputHelper(OutputHelper.OutputModes.Plain);
        var formatted = output.Format(response);

        // Normalize line endings before comparison. See comment in TestTypedJsonOutput.
        Assert.That(formatted.ReplaceLineEndings("\n"), Is.EqualTo(expectedStr.ReplaceLineEndings("\n")));
    }
}
