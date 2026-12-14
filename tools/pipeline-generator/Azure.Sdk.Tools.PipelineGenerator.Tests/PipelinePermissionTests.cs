using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.Services.ServiceEndpoints.WebApi;
using Xunit;

namespace PipelineGenerator.Tests
{
    public class PipelinePermissionTests
    {
        private static readonly ServiceEndpoint[] Connections =
        {
            new ServiceEndpoint { Id = Guid.Parse("11111111-1111-1111-1111-111111111111"), Name = "Azure" },
            new ServiceEndpoint { Id = Guid.Parse("22222222-2222-2222-2222-222222222222"), Name = "Other" }
        };

        [Fact]
        public void AddsOnlyMissingPermissionsAndLeavesRevocationsUnchanged()
        {
            var permissions = JsonNode.Parse("{\"pipelines\":[{\"id\":1,\"authorized\":true},{\"id\":3,\"authorized\":false}]}");
            Assert.Equal(1, Program.AddPipelinePermissions(permissions, new[] { 1, 2, 2, 3 }));
            Assert.Equal(new[] { 1, 3, 2 }, permissions["pipelines"].AsArray().Select(p => p["id"].GetValue<int>()));
            Assert.False(permissions["pipelines"][1]["authorized"].GetValue<bool>());
        }

        [Fact]
        public async Task StrictModeGrantsOnlyTargetsWithoutReadingExistingPermissions()
        {
            var context = new RecordingContext { Strict = true };
            await Generator().GrantPipelinePermissionsAsync(context, Connections, new[] { 58, 64, 58 }, new[] { 8527, 8527 }, CancellationToken.None);

            Assert.Empty(context.Reads);
            Assert.Equal(new[]
            {
                "endpoint/11111111-1111-1111-1111-111111111111",
                "endpoint/22222222-2222-2222-2222-222222222222",
                "variablegroup/58",
                "variablegroup/64"
            }, context.Updates.Select(u => u.Resource));
            Assert.All(context.Updates, u =>
                Assert.Equal("{\"pipelines\":[{\"id\":8527,\"authorized\":true}]}", u.Body));
        }

        [Fact]
        public async Task StrictModeWithNoDefinitionsSendsNothing()
        {
            var context = new RecordingContext { Strict = true };
            await Generator().GrantPipelinePermissionsAsync(context, Connections, new[] { 58 }, Array.Empty<int>(), CancellationToken.None);
            Assert.Empty(context.Reads);
            Assert.Empty(context.Updates);
        }

        [Fact]
        public async Task LegacyModeStillReadsAndSendsTheMergedListOnlyWhenSomethingIsMissing()
        {
            var context = new RecordingContext
            {
                Existing = "{\"pipelines\":[{\"id\":1,\"authorized\":true},{\"id\":2,\"authorized\":false}]}"
            };
            await Generator().GrantPipelinePermissionsAsync(context, Connections.Take(1), new[] { 58 }, new[] { 1, 2 }, CancellationToken.None);
            Assert.Equal(new[] { "endpoint/11111111-1111-1111-1111-111111111111" }, context.Reads);
            Assert.Empty(context.Updates);

            await Generator().GrantPipelinePermissionsAsync(context, Connections.Take(1), new[] { 58 }, new[] { 1, 3 }, CancellationToken.None);
            var update = Assert.Single(context.Updates);
            Assert.Equal("endpoint/11111111-1111-1111-1111-111111111111", update.Resource);
            var ids = JsonNode.Parse(update.Body)["pipelines"].AsArray().Select(p => p["id"].GetValue<int>());
            Assert.Equal(new[] { 1, 2, 3 }, ids);
            // Variable groups are not touched by the manual/nightly path.
            Assert.DoesNotContain(context.Reads.Concat(context.Updates.Select(u => u.Resource)), r => r.StartsWith("variablegroup", StringComparison.Ordinal));
        }

        private static Program Generator() => new Program(null, NullLogger<Program>.Instance);

        private sealed class RecordingContext : PipelineGenerationContext
        {
            public RecordingContext() : base(NullLogger.Instance, "https://unused.invalid", "internal", "Azure",
                "Azure/azure-sdk-for-net", "refs/heads/main", "Hosted", Array.Empty<int>(), "\\net", "net",
                false, false, true, false) { }

            public string Existing { get; set; } = "{\"pipelines\":[]}";
            public List<string> Reads { get; } = new List<string>();
            public List<(string Resource, string Body)> Updates { get; } = new List<(string, string)>();

            public override Task<JsonNode> GetPipelinePermissionsAsync(string resourceType, string resourceId, CancellationToken cancellationToken)
            {
                Reads.Add($"{resourceType}/{resourceId}");
                return Task.FromResult(JsonNode.Parse(Existing));
            }

            public override Task UpdatePipelinePermissionsAsync(string resourceType, string resourceId, JsonNode permissions, CancellationToken cancellationToken)
            {
                Updates.Add(($"{resourceType}/{resourceId}", permissions.ToJsonString()));
                return Task.CompletedTask;
            }
        }
    }
}