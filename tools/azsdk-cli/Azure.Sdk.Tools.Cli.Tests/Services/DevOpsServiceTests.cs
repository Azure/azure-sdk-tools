// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using Azure.Sdk.Tools.Cli.Models;
using Azure.Sdk.Tools.Cli.Models.AzureDevOps;
using Azure.Sdk.Tools.Cli.Services;
using Azure.Sdk.Tools.Cli.Tests.TestHelpers;
using Microsoft.TeamFoundation.Build.WebApi;
using Microsoft.TeamFoundation.Core.WebApi;
using Microsoft.TeamFoundation.WorkItemTracking.WebApi;
using Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models;
using Microsoft.VisualStudio.Services.Common;
using Moq;
using DevOpsJsonPatchDocument = Microsoft.VisualStudio.Services.WebApi.Patch.Json.JsonPatchDocument;

namespace Azure.Sdk.Tools.Cli.Tests.Services
{
    [TestFixture]
    public class DevOpsServiceTests
    {
        private TestDevOpsConnection _connection = null!;
        private TestLogger<DevOpsService> _logger = null!;
        private DevOpsService _devOpsService = null!;

        [SetUp]
        public void SetUp()
        {
            _connection = new TestDevOpsConnection();
            _logger = new TestLogger<DevOpsService>();
            _devOpsService = new DevOpsService(_logger, _connection);
        }

        [TestCase(0)]
        [TestCase(199)]
        [TestCase(200)]
        [TestCase(999)]
        [TestCase(1000)]
        [TestCase(1001)]
        public async Task GetWorkItemUpdatesAsync_ReturnsCompleteHistory(int updateCount)
        {
            var updates = Enumerable.Range(1, updateCount)
                .Select(revision => new WorkItemUpdate { Rev = revision }).ToList();
            _connection.SetWorkItemUpdates(123, updates);

            var result = await _devOpsService.GetWorkItemUpdatesAsync(123);

            Assert.That(result.Select(update => update.Rev), Is.EqualTo(Enumerable.Range(1, updateCount)));
        }

        [TestCase(null, false)]
        [TestCase("false", false)]
        [TestCase("true", true)]
        [NonParallelizable]
        public async Task GetReleasePlanReadinessAsync_UsesExistingAgentTestMode(string? mode, bool testing)
        {
            var original = Environment.GetEnvironmentVariable("AZSDKTOOLS_AGENT_TESTING");
            try
            {
                Environment.SetEnvironmentVariable("AZSDKTOOLS_AGENT_TESTING", mode);

                var result = await _devOpsService.GetReleasePlanReadinessAsync(
                    "https://github.com/Azure/azure-sdk-for-java/pull/12", "Java");

                Assert.That(result, Is.Null);
                Assert.That(_connection.LastCapturedQuery, Does.Contain(testing
                    ? "[System.Tags] CONTAINS 'Release Planner App Test'"
                    : "[System.Tags] NOT CONTAINS 'Release Planner App Test'"));
            }
            finally
            {
                Environment.SetEnvironmentVariable("AZSDKTOOLS_AGENT_TESTING", original);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task GetProductTypeFromPreviousReleasePlansAsync_FindsUsableOlderType(bool isTestReleasePlan)
        {
            const string productId = "22222222-2222-2222-2222-222222222222";
            foreach (var (id, type) in new[] { (90, "Offering"), (100, "Sku"), (110, ""), (120, "Unknown") })
            {
                var plan = CreateReleasePlanWorkItem(id, "Finished");
                plan.Fields["Custom.ProductServiceTreeID"] = productId;
                plan.Fields["Custom.ProductType"] = type;
                _connection.AddWorkItemToQuery(plan);
            }

            var result = await _devOpsService.GetProductTypeFromPreviousReleasePlansAsync(productId, 130, isTestReleasePlan, CancellationToken.None);

            Assert.That(result, Is.EqualTo("Sku"));
            Assert.That(_connection.LastCapturedQuery, Does.Contain($"[Custom.ProductServiceTreeID] = '{productId}'"));
            Assert.That(_connection.LastCapturedQuery, Does.Contain("[System.Id] <> 130"));
            Assert.That(_connection.LastCapturedQuery, Does.Contain("[Custom.ProductType] IN ('Offering','Feature','Sku')"));
            Assert.That(_connection.LastCapturedQuery, Does.Contain(isTestReleasePlan
                ? "[System.Tags] CONTAINS 'Release Planner App Test'"
                : "[System.Tags] NOT CONTAINS 'Release Planner App Test'"));
        }

        [Test]
        public async Task GetProductTypeFromPreviousReleasePlansAsync_NoUsableTypeReturnsEmpty()
        {
            var result = await _devOpsService.GetProductTypeFromPreviousReleasePlansAsync(
                "22222222-2222-2222-2222-222222222222", 42, false, CancellationToken.None);

            Assert.That(result, Is.Empty);
        }

        [TestCase("GA")]
        [TestCase("APEX GA")]
        public async Task GetReleasePlansByProductAndLifecycleAsync_GaIncludesLegacyFinishedPlans(string releasePlanType)
        {
            const string productId = "22222222-2222-2222-2222-222222222222";
            var replacement = CreateReleasePlanWorkItem(200, "In Progress");
            replacement.Fields["Custom.ReleasePlanType"] = "GA";
            var finished = CreateReleasePlanWorkItem(100, "Finished");
            finished.Fields["Custom.ReleasePlanType"] = "APEX GA";
            finished.Fields["Custom.AttestationStatus"] = "Completed";
            _connection.AddWorkItemToQuery(replacement);
            _connection.AddWorkItemToQuery(finished);

            var plans = await _devOpsService.GetReleasePlansByProductAndLifecycleAsync(
                productId, releasePlanType, false, CancellationToken.None);

            Assert.That(_connection.LastCapturedQuery, Does.Contain("[Custom.ReleasePlanType] IN ('GA','APEX GA')"));
            Assert.That(plans.Select(plan => plan.WorkItemId), Is.EquivalentTo(new[] { 200, 100 }));
            Assert.That(plans.Single(plan => plan.WorkItemId == 100).AttestationStatus, Is.EqualTo("Completed"));
        }

        [Test]
        public async Task GetReleasePlansByProductAndLifecycleAsync_FetchesLargeHistoryInBatches()
        {
            for (var id = 1; id <= 201; id++)
            {
                var plan = CreateReleasePlanWorkItem(id, "Finished");
                plan.Fields["Custom.ReleasePlanType"] = "GA";
                _connection.AddWorkItemToQuery(plan);
            }

            var plans = await _devOpsService.GetReleasePlansByProductAndLifecycleAsync(
                "22222222-2222-2222-2222-222222222222", "GA", false, CancellationToken.None);

            Assert.That(plans, Has.Count.EqualTo(201));
            Assert.That(_connection.FetchedBatchSizes, Is.EqualTo(new[] { 200, 1 }));
        }

        [TestCase(".NET", "Dotnet", "Azure.Provisioning.Contoso")]
        [TestCase("JavaScript", "JavaScript", "@azure/provisioning-contoso")]
        public async Task ProvisioningSdkDetails_RoundTripWithoutOverwritingNormalSdk(string language, string fieldId, string packageName)
        {
            var workItem = CreateReleasePlanWorkItem(100, "In Progress");
            workItem.Fields["Custom.MgmtScope"] = "Yes";
            workItem.Fields[$"Custom.{fieldId}PackageName"] = "normal-package";
            workItem.Fields[$"Custom.SDKPullRequestFor{fieldId}"] = "normal-pr";
            workItem.Fields[$"Custom.ReleaseStatusFor{fieldId}"] = "Released";
            _connection.AddWorkItem(workItem);

            await _devOpsService.UpdateReleasePlanSDKDetailsAsync(100,
                [new SDKInfo { Language = language, IsProvisioning = true, PackageName = packageName }], CancellationToken.None);
            await _devOpsService.AddSdkInfoInReleasePlanAsync(100, language, "provisioning-pipeline", "provisioning-pr", "Completed", true, CancellationToken.None);
            await _devOpsService.UpdateWorkItemAsync(100, new Dictionary<string, string>
            {
                [$"Custom.ReleaseStatusFor{fieldId}Provisioning"] = "Pending",
                [$"Custom.ReleasedVersionFor{fieldId}Provisioning"] = "1.0.0"
            }, CancellationToken.None);
            var plan = await _devOpsService.GetReleasePlanForWorkItemAsync(100, CancellationToken.None);

            var normal = plan.SDKInfo.Single(sdk => sdk.Language == language && !sdk.IsProvisioning);
            var provisioning = plan.SDKInfo.Single(sdk => sdk.Language == language && sdk.IsProvisioning);
            Assert.That(normal.PackageName, Is.EqualTo("normal-package"));
            Assert.That(normal.SdkPullRequestUrl, Is.EqualTo("normal-pr"));
            Assert.That(normal.ReleaseStatus, Is.EqualTo("Released"));
            Assert.That(provisioning.PackageName, Is.EqualTo(packageName));
            Assert.That(provisioning.GenerationPipelineUrl, Is.EqualTo("provisioning-pipeline"));
            Assert.That(provisioning.SdkPullRequestUrl, Is.EqualTo("provisioning-pr"));
            Assert.That(provisioning.GenerationStatus, Is.EqualTo("Completed"));
            Assert.That(provisioning.ReleaseStatus, Is.EqualTo("Pending"));
            Assert.That(provisioning.ReleasedVersion, Is.EqualTo("1.0.0"));
            Assert.That(plan.SDKInfo, Has.Count.EqualTo(6), "An absent optional SDK must not add a placeholder.");
            Assert.That(workItem.Fields["Custom.SDKLanguages"].ToString(), Does.Not.Contain("Provisioning"));
        }

        [TestCase(".NET", "Dotnet", "net")]
        [TestCase("JavaScript", "JavaScript", "js")]
        public async Task ProvisioningLookup_UsesOnlyProvisioningPackageAndPrFields(string language, string fieldId, string repo)
        {
            await _devOpsService.GetReleasePlansForPackageAsync("provisioning-package", language, false, true, CancellationToken.None);
            Assert.That(_connection.LastCapturedQuery, Does.Contain($"[Custom.{fieldId}ProvisioningPackageName] = 'provisioning-package'"));
            Assert.That(_connection.LastCapturedQuery, Does.Contain($"[Custom.ReleaseStatusFor{fieldId}Provisioning] <> 'Released'"));

            var pr = $"https://github.com/Azure/azure-sdk-for-{repo}/pull/100";
            await _devOpsService.GetReleasePlansBySdkPullRequestAsync(pr, language, false, true, CancellationToken.None);
            Assert.That(_connection.LastCapturedQuery, Does.Contain($"[Custom.SDKPullRequestFor{fieldId}Provisioning] = '{pr}'"));
        }

        [TestCase("Python", true)]
        [TestCase(".NET", false)]
        public void ProvisioningDetails_RejectUnsupportedLanguageOrDataPlaneBeforeWriting(string language, bool managementPlane)
        {
            var workItem = CreateReleasePlanWorkItem(100, "In Progress");
            workItem.Fields["Custom.MgmtScope"] = managementPlane ? "Yes" : "No";
            _connection.AddWorkItem(workItem);

            Assert.ThrowsAsync<Exception>(() => _devOpsService.UpdateReleasePlanSDKDetailsAsync(100,
                [new SDKInfo { Language = language, IsProvisioning = true, PackageName = "provisioning-package" }], CancellationToken.None));
            Assert.That(_connection.WorkItemUpdateCount, Is.Zero);
        }

        [Test]
        public void SdkDetails_RejectDuplicateIdentityBeforeWriting()
        {
            var workItem = CreateReleasePlanWorkItem(100, "In Progress");
            workItem.Fields["Custom.MgmtScope"] = "Yes";
            _connection.AddWorkItem(workItem);

            Assert.ThrowsAsync<Exception>(() => _devOpsService.UpdateReleasePlanSDKDetailsAsync(100,
            [
                new SDKInfo { Language = ".NET", IsProvisioning = true, PackageName = "one" },
                new SDKInfo { Language = "dotnet", IsProvisioning = true, PackageName = "two" }
            ], CancellationToken.None));
            Assert.That(_connection.WorkItemUpdateCount, Is.Zero);
        }

        [TestCase(".NET", 8473, "Dotnet")]
        [TestCase("JavaScript", 8472, "JavaScript")]
        public async Task ProvisioningGeneration_QueuesDedicatedPipelineAndSavesProvisioningLink(string language, int pipelineId, string fieldId)
        {
            var ct = CancellationToken.None;
            var plan = CreateReleasePlanWorkItem(100, "In Progress");
            plan.Fields["Custom.MgmtScope"] = "Yes";
            plan.Fields[$"Custom.SDKGenerationPipelineFor{fieldId}"] = "normal-pipeline";
            _connection.AddWorkItem(plan);
            var buildClient = new Mock<BuildHttpClient>(new Uri("https://dev.azure.com/test"), new VssCredentials());
            var projectClient = new Mock<ProjectHttpClient>(new Uri("https://dev.azure.com/test"), new VssCredentials());
            var connection = new Mock<IDevOpsConnection>();
            connection.Setup(x => x.GetWorkItemClient(ct)).Returns(_connection.GetWorkItemClient(ct));
            connection.Setup(x => x.GetBuildClient(ct)).Returns(buildClient.Object);
            connection.Setup(x => x.GetProjectClient(ct)).Returns(projectClient.Object);
            buildClient.Setup(x => x.GetDefinitionAsync("internal", pipelineId, null, null, null, null, null, ct))
                .ReturnsAsync(new BuildDefinition { Id = pipelineId });
            projectClient.Setup(x => x.GetProject("internal", null, false, null))
                .ReturnsAsync(new TeamProject { Id = Guid.NewGuid(), Name = "internal" });
            Build? queuedBuild = null;
            buildClient.Setup(x => x.QueueBuildAsync(It.IsAny<Build>(), null, null, null, null, null, ct))
                .Callback(new InvocationAction(invocation => queuedBuild = (Build)invocation.Arguments[0]))
                .ReturnsAsync(new Build { Id = 99 });

            await new DevOpsService(_logger, connection.Object).RunSDKGenerationPipelineAsync(
                "main", "specification/test/service", "2026-01-01", "stable", language, 100,
                "provisioning-branch", "saved-commit", true, ct);

            Assert.That(queuedBuild!.Definition.Id, Is.EqualTo(pipelineId));
            Assert.That(queuedBuild.SourceVersion, Is.EqualTo("saved-commit"));
            Assert.That(queuedBuild.TemplateParameters["SdkRepoBranch"], Is.EqualTo("provisioning-branch"));
            Assert.That(plan.Fields[$"Custom.SDKGenerationPipelineFor{fieldId}"], Is.EqualTo("normal-pipeline"));
            Assert.That(plan.Fields[$"Custom.SDKGenerationPipelineFor{fieldId}Provisioning"], Is.EqualTo(DevOpsService.GetPipelineUrl(99)));
            Assert.That(plan.Fields[$"Custom.GenerationStatusFor{fieldId}Provisioning"], Is.EqualTo("In progress"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SdkGeneration_RejectsFinishedPlanBeforeQueueing(bool isProvisioning)
        {
            var ct = CancellationToken.None;
            var plan = CreateReleasePlanWorkItem(100, "Finished");
            plan.Fields["Custom.MgmtScope"] = "Yes";
            _connection.AddWorkItem(plan);
            var connection = new Mock<IDevOpsConnection>();
            connection.Setup(x => x.GetWorkItemClient(ct)).Returns(_connection.GetWorkItemClient(ct));

            var exception = Assert.ThrowsAsync<InvalidOperationException>(() => new DevOpsService(_logger, connection.Object)
                .RunSDKGenerationPipelineAsync("main", "specification/test/service", "2026-01-01", "stable", ".NET", 100,
                    "", null, isProvisioning, ct));

            Assert.That(exception!.Message, Does.Contain("Finished"));
            connection.Verify(x => x.GetBuildClient(It.IsAny<CancellationToken>()), Times.Never);
            Assert.That(_connection.WorkItemUpdateCount, Is.Zero);
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task SdkLinks_RejectFinishedPlanBeforeWriting(bool isProvisioning, bool generationLink)
        {
            var plan = CreateReleasePlanWorkItem(100, "finished");
            plan.Fields["Custom.MgmtScope"] = "Yes";
            _connection.AddWorkItem(plan);

            var result = await _devOpsService.AddSdkInfoInReleasePlanAsync(100, ".NET",
                generationLink ? "pipeline-url" : "", generationLink ? "" : "sdk-pr", "Completed", isProvisioning, CancellationToken.None);

            Assert.That(result, Is.False);
            Assert.That(_connection.WorkItemUpdateCount, Is.Zero);
        }

        [Test]
        public async Task SdkLinks_CompletionBetweenStateCheckAndWrite_IsRejectedByRevisionTest()
        {
            var plan = CreateReleasePlanWorkItem(100, "In Progress");
            plan.Fields["Custom.MgmtScope"] = "Yes";
            _connection.AddWorkItem(plan);
            _connection.BeforeWorkItemUpdate = () =>
            {
                // Plan completion lands after the link path read "In Progress" but before its patch is applied.
                _connection.BeforeWorkItemUpdate = null;
                plan.Fields["System.State"] = "Finished";
                plan.Rev++;
            };

            var result = await _devOpsService.AddSdkInfoInReleasePlanAsync(100, ".NET", "", "provisioning-pr", "", true, CancellationToken.None);

            Assert.That(result, Is.False);
            Assert.That(_connection.WorkItemUpdateCount, Is.EqualTo(1));
            Assert.That(_connection.LastCapturedPatchDocument![0].Path, Is.EqualTo("/rev"));
            Assert.That(plan.Fields.ContainsKey("Custom.SDKPullRequestForDotnetProvisioning"), Is.False);
        }
        [TestCase("")]
        public async Task GetReleasePlanForWorkItemAsync_ReadsOptionalSavedCommit(string sha)
        {
            var plan = CreateReleasePlanWorkItemWithApiSpecChild(100, "In Progress", 200);
            if (sha.Length > 0)
            {
                plan.Fields[ReleasePlanWorkItem.SpecCommitSHAField] = sha;
            }
            _connection.AddWorkItem(plan);
            _connection.AddWorkItem(CreateApiSpecWorkItem(200, "https://github.com/Azure/azure-rest-api-specs/pull/42", "New"));

            var result = await _devOpsService.GetReleasePlanForWorkItemAsync(100, CancellationToken.None);

            Assert.That(result.SpecCommitSHA, Is.EqualTo(sha));
        }

        [TestCase("missing")]
        [TestCase("invalid")]
        [TestCase("string")]
        [TestCase("dateTime")]
        [TestCase("offset")]
        public async Task GetReleasePlanForWorkItemAsync_MapsReadinessWithoutGenericWrites(string timeKind)
        {
            const string details = "{&quot;schemaVersion&quot;:4,&quot;results&quot;:[]}";
            var checkedAt = new DateTimeOffset(2026, 11, 19, 12, 34, 56, TimeSpan.Zero).AddMilliseconds(123);
            var plan = CreateReleasePlanWorkItemWithApiSpecChild(100, "In Progress", 200);
            plan.Rev = 7;
            plan.Fields[ReleasePlanWorkItem.ServiceReadinessStatusField] = "Ready";
            plan.Fields[ReleasePlanWorkItem.ServiceReadinessDetailsField] = details;
            if (timeKind != "missing")
            {
                plan.Fields[ReleasePlanWorkItem.ServiceReadinessCheckedAtField] = timeKind switch
                {
                    "string" => checkedAt.ToString("O"),
                    "dateTime" => DateTime.SpecifyKind(checkedAt.UtcDateTime, DateTimeKind.Unspecified),
                    "offset" => checkedAt,
                    _ => "not a timestamp"
                };
            }
            _connection.AddWorkItem(plan);
            _connection.AddWorkItem(CreateApiSpecWorkItem(200, "https://github.com/Azure/azure-rest-api-specs/pull/42", "New"));

            var result = await _devOpsService.GetReleasePlanForWorkItemAsync(100, CancellationToken.None);

            Assert.That(result.ServiceReadinessStatus, Is.EqualTo("Ready"));
            Assert.That(result.ServiceReadinessDetails, Is.EqualTo(details));
            Assert.That(result.ServiceReadinessCheckedAt, Is.EqualTo(timeKind is "missing" or "invalid" ? (DateTimeOffset?)null : checkedAt));
            Assert.That(result.Revision, Is.EqualTo(7));
            var paths = result.GetPatchDocument().Select(operation => operation.Path).ToArray();
            Assert.That(paths, Does.Not.Contain($"/fields/{ReleasePlanWorkItem.ServiceReadinessStatusField}"));
            Assert.That(paths, Does.Not.Contain($"/fields/{ReleasePlanWorkItem.ServiceReadinessCheckedAtField}"));
            Assert.That(paths, Does.Not.Contain($"/fields/{ReleasePlanWorkItem.ServiceReadinessDetailsField}"));
        }

        [TestCase("DotNet", "net", "Dotnet")]
        [TestCase("Java", "java", "Java")]
        [TestCase("JavaScript", "js", "JavaScript")]
        [TestCase("Python", "python", "Python")]
        [TestCase("Go", "go", "Go")]
        public async Task GetReleasePlanReadinessAsync_ReusesMappedModelsWithoutRefetchingChild(string language, string repository, string fieldLanguage)
        {
            var url = $"https://github.com/Azure/azure-sdk-for-{repository}/pull/12";
            var checkedAt = new DateTimeOffset(2026, 11, 19, 12, 0, 0, TimeSpan.Zero);
            var plan = CreateReleasePlanWorkItemWithApiSpecChild(100, "In Progress", 200);
            plan.Rev = 7;
            plan.Fields[$"Custom.SDKPullRequestFor{fieldLanguage}"] = url;
            plan.Fields[ReleasePlanWorkItem.ServiceReadinessStatusField] = "Ready";
            plan.Fields[ReleasePlanWorkItem.ServiceReadinessCheckedAtField] = checkedAt;
            plan.Fields[ReleasePlanWorkItem.ServiceReadinessDetailsField] = "{&quot;schemaVersion&quot;:4,&quot;results&quot;:[]}";
            var specification = CreateApiSpecWorkItemWithVersion(200, "https://github.com/Azure/azure-rest-api-specs/pull/42", "New", "2026-04-01");
            specification.Rev = 3;
            _connection.AddWorkItemToQuery(plan);
            _connection.AddWorkItem(plan);
            _connection.AddWorkItem(specification);
            _connection.SetWorkItemUpdates(100, [new WorkItemUpdate { Rev = 7 }]);
            _connection.SetWorkItemUpdates(200, [new WorkItemUpdate { Rev = 3 }]);

            var result = await _devOpsService.GetReleasePlanReadinessAsync(url, language);

            Assert.That(result.HasValue, Is.True);
            var snapshot = result!.Value;
            Assert.That(snapshot.Plan.WorkItemId, Is.EqualTo(100));
            Assert.That(snapshot.Plan.Revision, Is.EqualTo(7));
            Assert.That(snapshot.Plan.ServiceReadinessStatus, Is.EqualTo("Ready"));
            Assert.That(snapshot.Plan.ServiceReadinessCheckedAt, Is.EqualTo(checkedAt));
            Assert.That(snapshot.Plan.ApiSpecWorkItemId, Is.EqualTo(200));
            Assert.That(snapshot.Specification.WorkItemId, Is.EqualTo(200));
            Assert.That(snapshot.Specification.Revision, Is.EqualTo(3));
            Assert.That(snapshot.Specification.SpecAPIVersion, Is.EqualTo("2026-04-01"));
            Assert.That(snapshot.Plan.SDKInfo.Single(sdk => sdk.Language == DevOpsService.MapLanguageIdToName(language)).SdkPullRequestUrl, Is.EqualTo(url));
            Assert.That(snapshot.PlanUpdates.Single().Rev, Is.EqualTo(7));
            Assert.That(snapshot.SpecificationUpdates.Single().Rev, Is.EqualTo(3));
            Assert.That(_connection.FetchedWorkItemIds, Is.EqualTo(new[] { 200 }));
        }

        [Test]
        public async Task UpdateWorkItemAsync_ReadinessWritesOnlySelectedFields()
        {
            var plan = CreateReleasePlanWorkItem(100, "In Progress");
            plan.Rev = 7;
            plan.Fields["Custom.ProductName"] = "Existing product";
            _connection.AddWorkItem(plan);
            var fields = new Dictionary<string, string>
            {
                [ReleasePlanWorkItem.ServiceReadinessStatusField] = "Ready",
                [ReleasePlanWorkItem.ServiceReadinessCheckedAtField] = "2026-11-19T12:00:00Z",
                [ReleasePlanWorkItem.ServiceReadinessDetailsField] = "{&quot;schemaVersion&quot;:4,&quot;results&quot;:[]}"
            };

            await _devOpsService.UpdateWorkItemAsync(100, fields, 7, CancellationToken.None);

            var patch = _connection.LastCapturedPatchDocument!;
            Assert.That(patch, Has.Count.EqualTo(4));
            Assert.That(patch[0].Path, Is.EqualTo("/rev"));
            Assert.That(patch[0].Value, Is.EqualTo(7));
            Assert.That(patch.Skip(1).Select(operation => operation.Path), Is.EquivalentTo(fields.Keys.Select(field => $"/fields/{field}")));
            Assert.That(plan.Fields["System.State"], Is.EqualTo("In Progress"));
            Assert.That(plan.Fields["Custom.ProductName"], Is.EqualTo("Existing product"));
        }

        [Test]
        public async Task ListOverdueReleasePlansAsync_IncludesAutoPlansOnlyAfterWarningDays()
        {
            var youngPlan = CreateReleasePlanWorkItem(110, "In Progress");
            youngPlan.Fields["Custom.SDKReleasemonth"] = "auto";
            youngPlan.Fields["System.CreatedDate"] = DateTime.UtcNow.AddDays(-10);
            var oldPlan = CreateReleasePlanWorkItem(120, "In Progress");
            oldPlan.Fields["Custom.SDKReleasemonth"] = "auto";
            oldPlan.Fields["System.CreatedDate"] = DateTime.UtcNow.AddDays(-(ReleasePlanWorkItem.AutoTargetMonthWarningDays + 1));
            _connection.AddWorkItemToQuery(youngPlan);
            _connection.AddWorkItemToQuery(oldPlan);

            var result = await _devOpsService.ListOverdueReleasePlansAsync(CancellationToken.None);

            Assert.That(result.Select(plan => plan.WorkItemId), Is.EqualTo(new[] { 120 }));
        }

        [TestCase("January 2020")]
        [TestCase("Jan 2020")]
        public async Task ListOverdueReleasePlansAsync_PrivatePreviewWithoutSpecChild_IsMissing(string targetMonth)
        {
            var plan = CreateReleasePlanWorkItem(100, "In Progress");
            plan.Fields["Custom.ReleasePlanType"] = ApiReleaseType.PrivatePreview.ToAdoFieldValue();
            plan.Fields["Custom.SDKReleasemonth"] = targetMonth;
            _connection.AddWorkItemToQuery(plan);

            var result = await _devOpsService.ListOverdueReleasePlansAsync(CancellationToken.None);

            Assert.That(result, Has.Count.EqualTo(1));
            Assert.That(result[0].ApiReleaseType, Is.EqualTo(ApiReleaseType.PrivatePreview));
            Assert.That(result[0].ActiveSpecPullRequest, Is.Empty);
        }

        [Test]
        public void ListOverdueReleasePlansAsync_UnreadablePrivateSpecChild_DoesNotBecomeMissing()
        {
            var plan = CreateReleasePlanWorkItemWithApiSpecChild(100, "In Progress", 200);
            plan.Fields["Custom.ReleasePlanType"] = ApiReleaseType.PrivatePreview.ToAdoFieldValue();
            plan.Fields["Custom.SDKReleasemonth"] = "January 2020";
            _connection.AddWorkItemToQuery(plan);
            _connection.AddWorkItem(plan);

            var error = Assert.ThrowsAsync<Exception>(async () =>
                await _devOpsService.ListOverdueReleasePlansAsync(CancellationToken.None));

            Assert.That(error!.GetBaseException().Message, Does.Contain("200"));
            Assert.That(error.Message, Does.Contain("Work item 200 not found"));
            Assert.That(error.Message, Does.Not.Contain("{ex}"));
        }

        [Test]
        public async Task ListOverdueReleasePlansAsync_MapsPrivateSpecPullRequest()
        {
            const string specPr = "https://github.com/Azure/azure-rest-api-specs-pr/pull/42";
            var plan = CreateReleasePlanWorkItemWithApiSpecChild(100, "In Progress", 200);
            plan.Rev = 7;
            plan.Fields["Custom.ReleasePlanType"] = ApiReleaseType.PrivatePreview.ToAdoFieldValue();
            plan.Fields["Custom.SDKReleasemonth"] = "January 2020";
            _connection.AddWorkItemToQuery(plan);
            _connection.AddWorkItem(plan);
            _connection.AddWorkItem(CreateApiSpecWorkItem(200, specPr, "New"));

            var result = await _devOpsService.ListOverdueReleasePlansAsync(CancellationToken.None);

            Assert.That(result, Has.Count.EqualTo(1));
            Assert.That(result[0].ActiveSpecPullRequest, Is.EqualTo(specPr));
            Assert.That(result[0].Revision, Is.EqualTo(7));
        }

        [Test]
        public async Task UpdateWorkItemAsync_WithExpectedRevision_TestsRevisionBeforeUpdatingState()
        {
            var plan = CreateReleasePlanWorkItem(100, "In Progress");
            plan.Rev = 7;
            _connection.AddWorkItem(plan);

            var result = await _devOpsService.UpdateWorkItemAsync(100,
                new Dictionary<string, string> { ["System.State"] = "Abandoned" }, 7, CancellationToken.None);

            var patch = _connection.LastCapturedPatchDocument!;
            Assert.That(patch, Has.Count.EqualTo(2));
            Assert.That(patch[0].Operation, Is.EqualTo(Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Test));
            Assert.That(patch[0].Path, Is.EqualTo("/rev"));
            Assert.That(patch[0].Value, Is.EqualTo(7));
            Assert.That(patch[1].Path, Is.EqualTo("/fields/System.State"));
            Assert.That(patch[1].Value, Is.EqualTo("Abandoned"));
            Assert.That(result.Fields["System.State"], Is.EqualTo("Abandoned"));
        }

        [TestCase("Custom.SDKReleasemonth", "December 2026")]
        [TestCase("Custom.ReleaseStatusForPython", "Released")]
        [TestCase("System.State", "Finished")]
        public void UpdateWorkItemAsync_ChangedRevision_RejectsAbandonmentWithoutRetry(string changedField, string value)
        {
            var plan = CreateReleasePlanWorkItem(100, "In Progress");
            plan.Fields[changedField] = value;
            plan.Rev = 8; // The owner or release automation changed the plan after revision 7 was scanned.
            _connection.AddWorkItem(plan);

            Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await _devOpsService.UpdateWorkItemAsync(100,
                    new Dictionary<string, string> { ["System.State"] = "Abandoned" }, 7, CancellationToken.None));

            Assert.That(plan.Fields[changedField], Is.EqualTo(value));
            Assert.That(plan.Fields["System.State"], Is.Not.EqualTo("Abandoned"));
            Assert.That(_connection.WorkItemUpdateCount, Is.EqualTo(1));
        }

        [TestCase(0)]
        [TestCase(-1)]
        public void UpdateWorkItemAsync_InvalidExpectedRevision_DoesNotSendPatch(int revision)
        {
            Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
                await _devOpsService.UpdateWorkItemAsync(100,
                    new Dictionary<string, string> { ["System.State"] = "Abandoned" }, revision, CancellationToken.None));

            Assert.That(_connection.LastCapturedPatchDocument, Is.Null);
                }

        [Test]
        public async Task EnsureReleasePlanAutomationRelation_AddsRelatedLinkWithContextAndPreservesOtherLinks()
        {
            var previous = new WorkItem { Id = 100, Url = "https://dev.azure.com/test/_apis/wit/workItems/100" };
            var pending = new WorkItem
            {
                Id = 200,
                Relations = [new WorkItemRelation { Rel = "System.LinkTypes.Related", Url = "https://dev.azure.com/test/_apis/wit/workItems/300" }]
            };
            _connection.AddWorkItem(previous);
            _connection.AddWorkItem(pending);

            await _devOpsService.EnsureReleasePlanAutomationRelationAsync(200, 100, CancellationToken.None);
            await _devOpsService.EnsureReleasePlanAutomationRelationAsync(200, 100, CancellationToken.None);

            Assert.That(_connection.CapturedPatches, Has.Count.EqualTo(1));
            Assert.That(_connection.CapturedPatches[0].WorkItemId, Is.EqualTo(200));
            var patch = _connection.CapturedPatches[0].Document.Single();
            Assert.That(patch.Path, Is.EqualTo("/relations/-"));
            var relation = (WorkItemRelation)patch.Value;
            Assert.That(relation.Rel, Is.EqualTo("System.LinkTypes.Related"));
            Assert.That(relation.Url, Is.EqualTo(previous.Url));
            Assert.That(relation.Attributes["comment"].ToString(), Does.Contain("Automatic SDK generation"));
            Assert.That(pending.Relations, Has.Count.EqualTo(2));
        }

        [Test]
        public async Task EnsureReleasePlanAutomationRelation_ConcurrentInsert_IsSuccessful()
        {
            _connection.AddWorkItem(new WorkItem { Id = 100, Url = "https://dev.azure.com/test/_apis/wit/workItems/100" });
            _connection.AddWorkItem(new WorkItem { Id = 200, Relations = [] });
            _connection.FailNextRelationUpdate(addRelationBeforeFailure: true);

            await _devOpsService.EnsureReleasePlanAutomationRelationAsync(200, 100, CancellationToken.None);

            Assert.That(_connection.CapturedPatches, Has.Count.EqualTo(1));
        }

        [Test]
        public void EnsureReleasePlanAutomationRelation_UpdateFailureWithoutLink_Propagates()
        {
            _connection.AddWorkItem(new WorkItem { Id = 100, Url = "https://dev.azure.com/test/_apis/wit/workItems/100" });
            _connection.AddWorkItem(new WorkItem { Id = 200, Relations = [] });
            _connection.FailNextRelationUpdate(addRelationBeforeFailure: false);

            Assert.ThrowsAsync<VssServiceException>(() =>
                _devOpsService.EnsureReleasePlanAutomationRelationAsync(200, 100, CancellationToken.None));
        }

        [Test]
        public void EnsureReleasePlanAutomationRelation_Cancellation_DoesNotUpdate()
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            Assert.ThrowsAsync<TaskCanceledException>(() =>
                _devOpsService.EnsureReleasePlanAutomationRelationAsync(200, 100, cts.Token));
            Assert.That(_connection.CapturedPatches, Is.Empty);
        }

        #region GetReleasePlanAsync(string pullRequestUrl) Tests

        [Test]
        public async Task GetReleasePlanAsync_WithPullRequestUrl_ShouldSkipAbandonedParent()
        {
            // Arrange
            var pullRequestUrl = "https://github.com/Azure/azure-rest-api-specs/pull/12345";
            var apiSpecWorkItem = CreateApiSpecWorkItem(1, pullRequestUrl, "Active");
            var abandonedParent = CreateReleasePlanWorkItem(100, "Abandoned");

            _connection.AddWorkItemToQuery(apiSpecWorkItem);
            _connection.AddWorkItem(abandonedParent);

            // Act
            var result = await _devOpsService.GetReleasePlanAsync(pullRequestUrl, ct: CancellationToken.None);

            // Assert
            Assert.IsNull(result, "Should return null when parent release plan is in Abandoned state");
        }

        [Test]
        public async Task GetReleasePlanAsync_WithPullRequestUrl_ShouldSkipClosedParent()
        {
            // Arrange
            var pullRequestUrl = "https://github.com/Azure/azure-rest-api-specs/pull/12345";
            var apiSpecWorkItem = CreateApiSpecWorkItem(1, pullRequestUrl, "Active");
            var closedParent = CreateReleasePlanWorkItem(100, "Closed");

            _connection.AddWorkItemToQuery(apiSpecWorkItem);
            _connection.AddWorkItem(closedParent);

            // Act
            var result = await _devOpsService.GetReleasePlanAsync(pullRequestUrl, ct: CancellationToken.None);

            // Assert
            Assert.IsNull(result, "Should return null when parent release plan is in Closed state");
        }

        [Test]
        public async Task GetReleasePlanAsync_WithPullRequestUrl_ShouldSkipDuplicateParent()
        {
            // Arrange
            var pullRequestUrl = "https://github.com/Azure/azure-rest-api-specs/pull/12345";
            var apiSpecWorkItem = CreateApiSpecWorkItem(1, pullRequestUrl, "Active");
            var duplicateParent = CreateReleasePlanWorkItem(100, "Duplicate");

            _connection.AddWorkItemToQuery(apiSpecWorkItem);
            _connection.AddWorkItem(duplicateParent);

            // Act
            var result = await _devOpsService.GetReleasePlanAsync(pullRequestUrl, ct: CancellationToken.None);

            // Assert
            Assert.IsNull(result, "Should return null when parent release plan is in Duplicate state");
        }

        [Test]
        public async Task GetReleasePlanAsync_WithPullRequestUrl_ShouldReturnActiveParent()
        {
            // Arrange
            var pullRequestUrl = "https://github.com/Azure/azure-rest-api-specs/pull/12345";
            var apiSpecWorkItem = CreateApiSpecWorkItem(1, pullRequestUrl, "Active");
            var activeParent = CreateReleasePlanWorkItem(100, "In Progress");

            _connection.AddWorkItemToQuery(apiSpecWorkItem);
            _connection.AddWorkItem(activeParent);

            // Act
            var result = await _devOpsService.GetReleasePlanAsync(pullRequestUrl, ct: CancellationToken.None);

            // Assert
            Assert.IsNotNull(result, "Should return release plan when parent is in valid state");
            Assert.That(result.WorkItemId, Is.EqualTo(100));
        }

        [Test]
        public async Task GetReleasePlanAsync_WithPullRequestUrl_ShouldReturnNewParent()
        {
            // Arrange
            var pullRequestUrl = "https://github.com/Azure/azure-rest-api-specs/pull/12345";
            var apiSpecWorkItem = CreateApiSpecWorkItem(1, pullRequestUrl, "Active");
            var newParent = CreateReleasePlanWorkItem(100, "New");

            _connection.AddWorkItemToQuery(apiSpecWorkItem);
            _connection.AddWorkItem(newParent);

            // Act
            var result = await _devOpsService.GetReleasePlanAsync(pullRequestUrl, ct: CancellationToken.None);

            // Assert
            Assert.IsNotNull(result, "Should return release plan when parent is in New state");
            Assert.That(result.WorkItemId, Is.EqualTo(100));
        }

        [Test]
        public async Task GetReleasePlanAsync_WithPullRequestUrl_MultipleParents_ShouldSkipAbandonedAndReturnActive()
        {
            // Arrange
            var pullRequestUrl = "https://github.com/Azure/azure-rest-api-specs/pull/12345";
            var apiSpecWorkItem1 = CreateApiSpecWorkItem(1, pullRequestUrl, "Active", parentId: 100);
            var apiSpecWorkItem2 = CreateApiSpecWorkItem(2, pullRequestUrl, "Active", parentId: 200);
            var abandonedParent = CreateReleasePlanWorkItem(100, "Abandoned");
            var activeParent = CreateReleasePlanWorkItem(200, "In Progress");

            _connection.AddWorkItemToQuery(apiSpecWorkItem1);
            _connection.AddWorkItemToQuery(apiSpecWorkItem2);
            _connection.AddWorkItem(abandonedParent);
            _connection.AddWorkItem(activeParent);

            // Act
            var result = await _devOpsService.GetReleasePlanAsync(pullRequestUrl, ct: CancellationToken.None);

            // Assert
            Assert.IsNotNull(result, "Should return active release plan when one parent is abandoned and another is active");
            Assert.That(result.WorkItemId, Is.EqualTo(200));
        }

        [TestCase(null, 0)]
        [TestCase("In Progress", 200)]
        public async Task GetReleasePlanAsync_WithPullRequestUrl_OnlyCreationSkipsFinishedParents(string? activeState, int expectedActiveId)
        {
            const string pullRequestUrl = "https://github.com/Azure/azure-rest-api-specs/pull/12345";
            var finishedSpec = CreateApiSpecWorkItem(1, pullRequestUrl, "Active", parentId: 100);
            var finishedParent = CreateReleasePlanWorkItem(100, "FiNiShEd");
            finishedParent.Fields["Custom.ReleasePlanType"] = "GA";
            _connection.AddWorkItemToQuery(finishedSpec);
            _connection.AddWorkItem(finishedParent);

            if (activeState != null)
            {
                var activeSpec = CreateApiSpecWorkItem(2, pullRequestUrl, "Active", parentId: 200);
                var activeParent = CreateReleasePlanWorkItem(200, activeState);
                activeParent.Fields["Custom.ReleasePlanType"] = "GA";
                _connection.AddWorkItemToQuery(activeSpec);
                _connection.AddWorkItem(activeParent);
            }

            var creationMatch = await _devOpsService.GetReleasePlanAsync(
                pullRequestUrl, ApiReleaseType.GA,
                includeFinishedPlans: false, isTestReleasePlan: false, ct: CancellationToken.None);
            var historicalMatch = await _devOpsService.GetReleasePlanAsync(
                pullRequestUrl, ApiReleaseType.GA, isTestReleasePlan: false, ct: CancellationToken.None);

            Assert.That(creationMatch?.WorkItemId ?? 0, Is.EqualTo(expectedActiveId));
            Assert.That(historicalMatch?.WorkItemId, Is.EqualTo(100));
            Assert.That(_connection.CapturedPatches, Is.Empty);
        }

        [TestCase(false, true, 200)]
        [TestCase(true, false, 100)]
        [NonParallelizable]
        public async Task GetReleasePlanAsync_WithPullRequestUrl_CreationPreservesTestPlanIsolation(bool isAgentTesting, bool? isTestReleasePlan, int expectedId)
        {
            var original = Environment.GetEnvironmentVariable("AZSDKTOOLS_AGENT_TESTING");
            try
            {
                Environment.SetEnvironmentVariable("AZSDKTOOLS_AGENT_TESTING", isAgentTesting ? "true" : "false");
                const string pullRequestUrl = "https://github.com/Azure/azure-rest-api-specs/pull/12345";
                var productionParent = CreateReleasePlanWorkItem(100, "In Progress");
                var testParent = CreateReleasePlanWorkItem(200, "In Progress");
                productionParent.Fields["Custom.ReleasePlanType"] = "GA";
                testParent.Fields["Custom.ReleasePlanType"] = "GA";
                testParent.Fields["System.Tags"] = "Release Planner App Test";
                _connection.AddWorkItemToQuery(CreateApiSpecWorkItem(1, pullRequestUrl, "Active", parentId: 100));
                _connection.AddWorkItemToQuery(CreateApiSpecWorkItem(2, pullRequestUrl, "Active", parentId: 200));
                _connection.AddWorkItem(productionParent);
                _connection.AddWorkItem(testParent);

                var result = await _devOpsService.GetReleasePlanAsync(
                    pullRequestUrl, ApiReleaseType.GA,
                    includeFinishedPlans: false, isTestReleasePlan: isTestReleasePlan, ct: CancellationToken.None);

                Assert.That(result?.WorkItemId, Is.EqualTo(expectedId));
            }
            finally
            {
                Environment.SetEnvironmentVariable("AZSDKTOOLS_AGENT_TESTING", original);
            }
        }

        [Test]
        public async Task GetReleasePlanAsync_WithPullRequestUrl_CaseInsensitiveStateCheck()
        {
            // Arrange
            var pullRequestUrl = "https://github.com/Azure/azure-rest-api-specs/pull/12345";
            var apiSpecWorkItem = CreateApiSpecWorkItem(1, pullRequestUrl, "Active");
            var abandonedParent = CreateReleasePlanWorkItem(100, "ABANDONED"); // uppercase

            _connection.AddWorkItemToQuery(apiSpecWorkItem);
            _connection.AddWorkItem(abandonedParent);

            // Act
            var result = await _devOpsService.GetReleasePlanAsync(pullRequestUrl, ct: CancellationToken.None);

            // Assert
            Assert.IsNull(result, "Should handle state comparison case-insensitively");
        }

        [Test]
        public async Task GetReleasePlanAsync_WithPullRequestUrl_NullRelations_ShouldNotThrow()
        {
            // Arrange: the ADO client leaves Relations null (rather than empty) for work items
            // returned without any relations, e.g. an API Spec item never linked to a parent.
            var pullRequestUrl = "https://github.com/Azure/azure-rest-api-specs/pull/12345";
            var apiSpecWorkItem = CreateApiSpecWorkItem(1, pullRequestUrl, "Active");
            apiSpecWorkItem.Relations = null;

            _connection.AddWorkItemToQuery(apiSpecWorkItem);

            // Act
            var result = await _devOpsService.GetReleasePlanAsync(pullRequestUrl, ct: CancellationToken.None);

            // Assert
            Assert.IsNull(result, "Should return null instead of throwing when Relations is null");
        }

        [Test]
        public async Task GetReleasePlanAsync_WithPullRequestUrl_DifferentConcreteReleaseTypeStillSkipped()
        {
            // Arrange: an existing GA plan; requesting Public Preview must NOT treat it as a duplicate,
            // since multiple release types are allowed to coexist for the same spec PR/TypeSpec project.
            var pullRequestUrl = "https://github.com/Azure/azure-rest-api-specs/pull/12345";
            var apiSpecWorkItem = CreateApiSpecWorkItem(1, pullRequestUrl, "Active");
            var gaParent = CreateReleasePlanWorkItem(100, "In Progress");
            gaParent.Fields["Custom.ReleasePlanType"] = "GA";

            _connection.AddWorkItemToQuery(apiSpecWorkItem);
            _connection.AddWorkItem(gaParent);

            // Act
            var result = await _devOpsService.GetReleasePlanAsync(pullRequestUrl, ApiReleaseType.PublicPreview, ct: CancellationToken.None);

            // Assert: a different, concrete release type must not be treated as a duplicate.
            Assert.IsNull(result, "A plan with a different, concrete release type must not be treated as a duplicate.");
        }

        #endregion

        #region ResolveReleasePlanByIdAsync Tests

        [Test]
        public async Task ResolveReleasePlanByIdAsync_WithWorkItemId_FallsBackAndResolves()
        {
            // Arrange: a Release Plan whose work item ID (35000) differs from its Release Plan ID (50001).
            // It is only registered as a work item (not discoverable via the Release Plan ID query),
            // so resolution must fall back to the work item ID lookup.
            var plan = CreateReleasePlanWorkItemWithReleasePlanId(workItemId: 35000, releasePlanId: 50001, state: "In Progress");
            _connection.AddWorkItem(plan);

            // Act: caller passes the work item ID (the rare edge case).
            var result = await _devOpsService.ResolveReleasePlanByIdAsync(35000, CancellationToken.None);

            // Assert: the Release Plan ID lookup fails, then the work item ID fallback resolves it.
            Assert.IsNotNull(result, "Should fall back and resolve when given the work item ID.");
            Assert.That(result!.WorkItemId, Is.EqualTo(35000));
            Assert.That(result.ReleasePlanId, Is.EqualTo(50001));
        }

        [Test]
        public async Task ResolveReleasePlanByIdAsync_WithReleasePlanId_ResolvesViaPrimaryLookup()
        {
            // Arrange: the plan is discoverable via the Release Plan ID query (50001), which is the
            // primary lookup. This is the common case: users have the Release Plan ID in hand.
            var plan = CreateReleasePlanWorkItemWithReleasePlanId(workItemId: 35000, releasePlanId: 50001, state: "In Progress");
            _connection.AddWorkItemToQuery(plan);

            // Act: caller passes the user-facing Release Plan ID.
            var result = await _devOpsService.ResolveReleasePlanByIdAsync(50001, CancellationToken.None);

            // Assert: the Release Plan ID lookup resolves to the right plan.
            Assert.IsNotNull(result, "Should resolve via the Release Plan ID lookup.");
            Assert.That(result!.WorkItemId, Is.EqualTo(35000));
            Assert.That(result.ReleasePlanId, Is.EqualTo(50001));
        }

        [Test]
        public async Task ResolveReleasePlanByIdAsync_WhenWorkItemIsNotReleasePlan_DoesNotMisresolve()
        {
            // Arrange: a work item with the given id exists but is NOT a Release Plan, and there is no
            // Release Plan with that Release Plan ID either.
            var apiSpecWorkItem = CreateApiSpecWorkItem(35000, "https://github.com/Azure/azure-rest-api-specs/pull/1", "Active");
            _connection.AddWorkItem(apiSpecWorkItem);

            // Act
            var result = await _devOpsService.ResolveReleasePlanByIdAsync(35000, CancellationToken.None);

            // Assert: it must not map a non-Release-Plan work item, and falls back to null.
            Assert.IsNull(result, "Should not resolve a non-Release-Plan work item.");
        }

        [Test]
        public async Task ResolveReleasePlanByIdAsync_WithInvalidId_ReturnsNull()
        {
            Assert.IsNull(await _devOpsService.ResolveReleasePlanByIdAsync(0, CancellationToken.None));
            Assert.IsNull(await _devOpsService.ResolveReleasePlanByIdAsync(-5, CancellationToken.None));
        }

        #endregion

        #region GetReleasePlanForWorkItemAsync Tests

        [Test]
        public async Task GetReleasePlanForWorkItemAsync_WhenWorkItemIsReleasePlan_Maps()
        {
            // Arrange
            var plan = CreateReleasePlanWorkItem(35000, "In Progress");
            _connection.AddWorkItem(plan);

            // Act
            var result = await _devOpsService.GetReleasePlanForWorkItemAsync(35000, CancellationToken.None);

            // Assert
            Assert.IsNotNull(result);
            Assert.That(result.WorkItemId, Is.EqualTo(35000));
        }

        [Test]
        public void GetReleasePlanForWorkItemAsync_WhenWorkItemIsNotReleasePlan_Throws()
        {
            // Arrange: the work item exists but is an API Spec, not a Release Plan.
            var apiSpecWorkItem = CreateApiSpecWorkItem(35000, "https://github.com/Azure/azure-rest-api-specs/pull/1", "Active");
            _connection.AddWorkItem(apiSpecWorkItem);

            // Act + Assert: must not map a non-Release-Plan work item to a release plan.
            var ex = Assert.ThrowsAsync<InvalidOperationException>(
                async () => await _devOpsService.GetReleasePlanForWorkItemAsync(35000, CancellationToken.None));
            Assert.That(ex!.Message, Does.Contain("is not a Release Plan"));
        }

        #endregion

        #region UpdateReleasePlanSDKDetailsAsync Tests

        [Test]
        public async Task UpdateReleasePlanSDKDetailsAsync_WhenCurrentStatusIsMissingEmitterConfig_ResetsExclusionStatusToNotApplicable()
        {
            // Arrange: the language was previously auto-marked MissingEmitterConfig because the parser did
            // not detect a package name. Now a package name is detected, so the status must be reset.
            var plan = CreateReleasePlanWorkItemWithExclusionStatus(35000, "Python", "MissingEmitterConfig");
            _connection.AddWorkItem(plan);
            var sdkLanguages = new List<SDKInfo>
            {
                new() { Language = "Python", PackageName = "azure-mgmt-contoso" }
            };

            // Act
            var result = await _devOpsService.UpdateReleasePlanSDKDetailsAsync(35000, sdkLanguages, CancellationToken.None);

            // Assert
            Assert.That(result, Is.True);
            var patch = _connection.LastCapturedPatchDocument;
            Assert.IsNotNull(patch, "UpdateWorkItemAsync should have been called with a patch document");
            var resetOp = patch!.FirstOrDefault(op => op.Path == "/fields/Custom.ReleaseExclusionStatusForPython");
            Assert.IsNotNull(resetOp, "Exclusion status should be reset when the current status is MissingEmitterConfig");
            Assert.That(resetOp!.Value, Is.EqualTo("Not applicable"));
        }

        [Test]
        public async Task UpdateReleasePlanSDKDetailsAsync_WhenCurrentStatusIsRequested_DoesNotResetExclusionStatus()
        {
            // Arrange: an intentional exclusion (Requested) must be preserved even when a package name is detected.
            var plan = CreateReleasePlanWorkItemWithExclusionStatus(35000, "Java", "Requested");
            _connection.AddWorkItem(plan);
            var sdkLanguages = new List<SDKInfo>
            {
                new() { Language = "Java", PackageName = "com.azure.contoso" }
            };

            // Act
            var result = await _devOpsService.UpdateReleasePlanSDKDetailsAsync(35000, sdkLanguages, CancellationToken.None);

            // Assert
            Assert.That(result, Is.True);
            var patch = _connection.LastCapturedPatchDocument;
            Assert.IsNotNull(patch);
            // The package name is still updated, but an intentional exclusion must not be reset.
            Assert.That(patch!.Any(op => op.Path == "/fields/Custom.JavaPackageName"), Is.True);
            Assert.That(patch.Any(op => op.Path == "/fields/Custom.ReleaseExclusionStatusForJava"), Is.False,
                "Requested exclusion status must not be reset");
        }

        [Test]
        public async Task UpdateReleasePlanSDKDetailsAsync_WhenCurrentStatusIsApproved_DoesNotResetExclusionStatus()
        {
            // Arrange: an approved exclusion must be preserved.
            var plan = CreateReleasePlanWorkItemWithExclusionStatus(35000, "Go", "Approved");
            _connection.AddWorkItem(plan);
            var sdkLanguages = new List<SDKInfo>
            {
                new() { Language = "Go", PackageName = "sdk/contoso/armcontoso" }
            };

            // Act
            var result = await _devOpsService.UpdateReleasePlanSDKDetailsAsync(35000, sdkLanguages, CancellationToken.None);

            // Assert
            Assert.That(result, Is.True);
            var patch = _connection.LastCapturedPatchDocument;
            Assert.IsNotNull(patch);
            Assert.That(patch!.Any(op => op.Path == "/fields/Custom.ReleaseExclusionStatusForGo"), Is.False,
                "Approved exclusion status must not be reset");
        }

        [Test]
        public async Task UpdateReleasePlanSDKDetailsAsync_WhenCurrentStatusIsEmpty_DoesNotResetExclusionStatus()
        {
            // Arrange: no prior exclusion status, so there is nothing to reset.
            var plan = CreateReleasePlanWorkItem(35000, "In Progress");
            _connection.AddWorkItem(plan);
            var sdkLanguages = new List<SDKInfo>
            {
                new() { Language = "Python", PackageName = "azure-mgmt-contoso" }
            };

            // Act
            var result = await _devOpsService.UpdateReleasePlanSDKDetailsAsync(35000, sdkLanguages, CancellationToken.None);

            // Assert
            Assert.That(result, Is.True);
            var patch = _connection.LastCapturedPatchDocument;
            Assert.IsNotNull(patch);
            Assert.That(patch!.Any(op => op.Path == "/fields/Custom.ReleaseExclusionStatusForPython"), Is.False,
                "An empty exclusion status must not be reset");
        }

        [Test]
        public async Task UpdateReleasePlanSDKDetailsAsync_MissingEmitterConfigComparisonIsCaseInsensitive()
        {
            // Arrange: the current status comparison must be case-insensitive.
            var plan = CreateReleasePlanWorkItemWithExclusionStatus(35000, "Python", "missingemitterconfig");
            _connection.AddWorkItem(plan);
            var sdkLanguages = new List<SDKInfo>
            {
                new() { Language = "Python", PackageName = "azure-mgmt-contoso" }
            };

            // Act
            var result = await _devOpsService.UpdateReleasePlanSDKDetailsAsync(35000, sdkLanguages, CancellationToken.None);

            // Assert
            Assert.That(result, Is.True);
            var patch = _connection.LastCapturedPatchDocument;
            Assert.IsNotNull(patch);
            var resetOp = patch!.FirstOrDefault(op => op.Path == "/fields/Custom.ReleaseExclusionStatusForPython");
            Assert.IsNotNull(resetOp, "MissingEmitterConfig comparison must be case-insensitive");
            Assert.That(resetOp!.Value, Is.EqualTo("Not applicable"));
        }

        #endregion

        #region UpdateSpecPullRequestAsync Tests

        [TestCase("Not applicable", "")]
        [TestCase("Pending", "")]
        [TestCase("Failed", "https://dev.azure.com/azure-sdk/internal/_build/results?buildId=90")]
        [TestCase("Completed", "https://dev.azure.com/azure-sdk/internal/_build/results?buildId=90")]
        [TestCase("In progress", "")]
        [TestCase("In progress", " \t")]
        public async Task UpdateSpecPullRequestAsync_NewSpec_MarksWaitingLanguagesNotApplicable(string generationStatus, string pipelineUrl)
        {
            const string oldSpec = "https://github.com/Azure/azure-rest-api-specs/pull/123";
            const string newSpec = "https://github.com/Azure/azure-rest-api-specs/pull/456";
            var plan = CreateReleasePlanWorkItemWithApiSpecChild(100, "In Progress", 200);
            var apiSpec = CreateApiSpecWorkItem(200, oldSpec, "Active");
            apiSpec.Fields["Custom.RESTAPIReviews"] = $"<a href=\"{oldSpec}\">{oldSpec}</a>";
            string[] languages = ["Dotnet", "Java", "JavaScript", "Go", "Python"];
            foreach (var language in languages)
            {
                plan.Fields[$"Custom.GenerationStatusFor{language}"] = generationStatus;
                plan.Fields[$"Custom.SDKGenerationPipelineFor{language}"] = pipelineUrl;
                plan.Fields[$"Custom.SDKPullRequestFor{language}"] = "existing-sdk-pr";
            }
            _connection.AddWorkItem(plan);
            _connection.AddWorkItem(apiSpec);

            var result = await _devOpsService.UpdateSpecPullRequestAsync(100, newSpec, CancellationToken.None);

            Assert.That(result, Is.True);
            Assert.That(_connection.CapturedPatches, Has.Count.EqualTo(2));
            var specPatch = _connection.CapturedPatches.Single(p => p.WorkItemId == 200).Document;
            Assert.That(specPatch.Single(op => op.Path == "/fields/Custom.ActiveSpecPullRequestUrl").Value, Is.EqualTo(newSpec));
            Assert.That(specPatch.Single(op => op.Path == "/fields/Custom.RESTAPIReviews").Value,
                Is.EqualTo($"<a href=\"{oldSpec}\">{oldSpec}</a><br><a href=\"{newSpec}\">{newSpec}</a>"));
            var statusPatch = _connection.CapturedPatches.Single(p => p.WorkItemId == 100).Document;
            Assert.That(statusPatch, Has.Count.EqualTo(languages.Length));
            foreach (var language in languages)
            {
                Assert.That(statusPatch.Single(op => op.Path == $"/fields/Custom.GenerationStatusFor{language}").Value, Is.EqualTo("Not applicable"));
            }
            Assert.That(statusPatch.All(op => op.Path.StartsWith("/fields/Custom.GenerationStatusFor", StringComparison.Ordinal)), Is.True,
                "Linking a spec must not remove pipeline or SDK PR links, or change release/exclusion state.");
        }

        [TestCase("In progress")]
        [TestCase("IN PROGRESS")]
        public async Task UpdateSpecPullRequestAsync_PreservesRecordedInProgressRun(string generationStatus)
        {
            var plan = CreateReleasePlanWorkItemWithApiSpecChild(100, "In Progress", 200);
            plan.Fields["Custom.GenerationStatusForJava"] = generationStatus;
            plan.Fields["Custom.SDKGenerationPipelineForJava"] = "https://dev.azure.com/azure-sdk/internal/_build/results?buildId=99";
            _connection.AddWorkItem(plan);
            _connection.AddWorkItem(CreateApiSpecWorkItem(200, "https://github.com/Azure/azure-rest-api-specs/pull/123", "Active"));

            var result = await _devOpsService.UpdateSpecPullRequestAsync(
                100, "https://github.com/Azure/azure-rest-api-specs/pull/456", CancellationToken.None);

            Assert.That(result, Is.True);
            var patch = _connection.CapturedPatches.Single(p => p.WorkItemId == 100).Document;
            Assert.That(patch, Has.Count.EqualTo(4));
            Assert.That(patch.Any(op => op.Path == "/fields/Custom.GenerationStatusForJava"), Is.False);
            Assert.That(patch.All(op => Equals(op.Value, "Not applicable")), Is.True);
        }

        [TestCase("Dotnet", "JavaScript", "", "Pending", "")]
        [TestCase("JavaScript", "Dotnet", " \t", "In progress", " \t")]
        public async Task UpdateSpecPullRequestAsync_ResetsOnlyConfiguredProvisioningStatus(
            string language, string otherLanguage, string otherPackageName, string status, string pipelineUrl)
        {
            var plan = CreateReleasePlanWorkItemWithApiSpecChild(100, "In Progress", 200);
            plan.Fields["Custom.MgmtScope"] = "Yes";
            plan.Fields[$"Custom.{language}ProvisioningPackageName"] = "provisioning-package";
            plan.Fields[$"Custom.GenerationStatusFor{language}Provisioning"] = status;
            plan.Fields[$"Custom.SDKGenerationPipelineFor{language}Provisioning"] = pipelineUrl;
            plan.Fields[$"Custom.{otherLanguage}ProvisioningPackageName"] = otherPackageName;
            plan.Fields[$"Custom.GenerationStatusFor{otherLanguage}Provisioning"] = "Pending";
            plan.Fields[$"Custom.GenerationStatusFor{language}"] = "In progress";
            plan.Fields[$"Custom.SDKGenerationPipelineFor{language}"] = "https://dev.azure.com/azure-sdk/internal/_build/results?buildId=99";
            _connection.AddWorkItem(plan);
            _connection.AddWorkItem(CreateApiSpecWorkItem(200, "https://github.com/Azure/azure-rest-api-specs/pull/123", "Active"));

            var result = await _devOpsService.UpdateSpecPullRequestAsync(
                100, "https://github.com/Azure/azure-rest-api-specs/pull/456", CancellationToken.None);

            Assert.That(result, Is.True);
            var patch = _connection.CapturedPatches.Single(p => p.WorkItemId == 100).Document;
            Assert.That(patch.Single(op => op.Path == $"/fields/Custom.GenerationStatusFor{language}Provisioning").Value, Is.EqualTo("Not applicable"));
            Assert.That(patch.Any(op => op.Path == $"/fields/Custom.GenerationStatusFor{otherLanguage}Provisioning"), Is.False);
            Assert.That(patch.Any(op => op.Path == $"/fields/Custom.GenerationStatusFor{language}"), Is.False);
            Assert.That(plan.Fields[$"Custom.GenerationStatusFor{otherLanguage}Provisioning"], Is.EqualTo("Pending"));
        }

        [Test]
        public async Task UpdateSpecPullRequestAsync_InitializesBothConfiguredProvisioningStatuses()
        {
            var plan = CreateReleasePlanWorkItemWithApiSpecChild(100, "In Progress", 200);
            plan.Fields["Custom.MgmtScope"] = "Yes";
            plan.Fields["Custom.DotnetProvisioningPackageName"] = "dotnet-provisioning-package";
            plan.Fields["Custom.JavaScriptProvisioningPackageName"] = "javascript-provisioning-package";
            _connection.AddWorkItem(plan);
            _connection.AddWorkItem(CreateApiSpecWorkItem(200, "https://github.com/Azure/azure-rest-api-specs/pull/123", "Active"));

            var result = await _devOpsService.UpdateSpecPullRequestAsync(
                100, "https://github.com/Azure/azure-rest-api-specs/pull/456", CancellationToken.None);

            Assert.That(result, Is.True);
            var patch = _connection.CapturedPatches.Single(p => p.WorkItemId == 100).Document;
            Assert.That(patch, Has.Count.EqualTo(7));
            Assert.That(patch.Single(op => op.Path == "/fields/Custom.GenerationStatusForDotnetProvisioning").Value, Is.EqualTo("Not applicable"));
            Assert.That(patch.Single(op => op.Path == "/fields/Custom.GenerationStatusForJavaScriptProvisioning").Value, Is.EqualTo("Not applicable"));
        }

        [TestCase("Dotnet")]
        [TestCase("JavaScript")]
        public async Task UpdateSpecPullRequestAsync_PreservesRecordedProvisioningInProgressRun(string language)
        {
            var plan = CreateReleasePlanWorkItemWithApiSpecChild(100, "In Progress", 200);
            plan.Fields["Custom.MgmtScope"] = "Yes";
            plan.Fields[$"Custom.{language}ProvisioningPackageName"] = "provisioning-package";
            plan.Fields[$"Custom.GenerationStatusFor{language}Provisioning"] = "IN PROGRESS";
            plan.Fields[$"Custom.SDKGenerationPipelineFor{language}Provisioning"] = "https://dev.azure.com/azure-sdk/internal/_build/results?buildId=99";
            plan.Fields[$"Custom.GenerationStatusFor{language}"] = "Pending";
            _connection.AddWorkItem(plan);
            _connection.AddWorkItem(CreateApiSpecWorkItem(200, "https://github.com/Azure/azure-rest-api-specs/pull/123", "Active"));

            var result = await _devOpsService.UpdateSpecPullRequestAsync(
                100, "https://github.com/Azure/azure-rest-api-specs/pull/456", CancellationToken.None);

            Assert.That(result, Is.True);
            var patch = _connection.CapturedPatches.Single(p => p.WorkItemId == 100).Document;
            Assert.That(patch.Single(op => op.Path == $"/fields/Custom.GenerationStatusFor{language}").Value, Is.EqualTo("Not applicable"));
            Assert.That(patch.Any(op => op.Path == $"/fields/Custom.GenerationStatusFor{language}Provisioning"), Is.False);
            Assert.That(plan.Fields[$"Custom.GenerationStatusFor{language}Provisioning"], Is.EqualTo("IN PROGRESS"));
        }

        [Test]
        public async Task UpdateSpecPullRequestAsync_AllLanguagesHaveRecordedRuns_DoesNotSendEmptyStatusPatch()
        {
            var plan = CreateReleasePlanWorkItemWithApiSpecChild(100, "In Progress", 200);
            foreach (var language in new[] { "Dotnet", "Java", "JavaScript", "Go", "Python" })
            {
                plan.Fields[$"Custom.GenerationStatusFor{language}"] = "In progress";
                plan.Fields[$"Custom.SDKGenerationPipelineFor{language}"] = "https://dev.azure.com/azure-sdk/internal/_build/results?buildId=99";
            }
            _connection.AddWorkItem(plan);
            _connection.AddWorkItem(CreateApiSpecWorkItem(200, "https://github.com/Azure/azure-rest-api-specs/pull/123", "Active"));

            var result = await _devOpsService.UpdateSpecPullRequestAsync(
                100, "https://github.com/Azure/azure-rest-api-specs/pull/456", CancellationToken.None);

            Assert.That(result, Is.True);
            Assert.That(_connection.CapturedPatches, Has.Count.EqualTo(1));
            Assert.That(_connection.CapturedPatches[0].WorkItemId, Is.EqualTo(200));
        }

        #endregion

        #region Helper Methods

        private WorkItem CreateReleasePlanWorkItemWithReleasePlanId(int workItemId, int releasePlanId, string state)
        {
            return new WorkItem
            {
                Id = workItemId,
                Fields = new Dictionary<string, object>
                {
                    { "System.WorkItemType", "Release Plan" },
                    { "System.State", state },
                    { "System.Title", $"Release Plan {releasePlanId}" },
                    { "System.TeamProject", "internal" },
                    { "Custom.ReleasePlanID", releasePlanId.ToString() }
                },
                Relations = new List<WorkItemRelation>()
            };
        }

        private WorkItem CreateApiSpecWorkItem(int id, string pullRequestUrl, string state, int parentId = 100)
        {
            var workItem = new WorkItem
            {
                Id = id,
                Fields = new Dictionary<string, object>
                {
                    { "System.WorkItemType", "API Spec" },
                    { "System.State", state },
                    { "Custom.ActiveSpecPullRequestUrl", pullRequestUrl },
                    { "System.TeamProject", "internal" }
                },
                Relations = new List<WorkItemRelation>
                {
                    new WorkItemRelation
                    {
                        Rel = "System.LinkTypes.Hierarchy-Reverse",
                        Url = $"https://dev.azure.com/azure-sdk/internal/_apis/wit/workItems/{parentId}"
                    }
                }
            };
            return workItem;
        }

        private WorkItem CreateApiSpecWorkItemWithVersion(int id, string pullRequestUrl, string state, string apiVersion, int parentId = 100)
        {
            var workItem = CreateApiSpecWorkItem(id, pullRequestUrl, state, parentId);
            workItem.Fields["Custom.APISpecversion"] = apiVersion;
            return workItem;
        }

        /// <summary>
        /// Creates a release plan work item with a Hierarchy-Forward relation pointing to a child API Spec work item.
        /// Required so GetApiSpecWorkItemAsync can traverse the parent→child link to read the API version.
        /// </summary>
        private WorkItem CreateReleasePlanWorkItemWithApiSpecChild(int id, string state, int apiSpecChildId)
        {
            var workItem = CreateReleasePlanWorkItem(id, state);
            workItem.Relations.Add(new WorkItemRelation
            {
                Rel = "System.LinkTypes.Hierarchy-Forward",
                Url = $"https://dev.azure.com/azure-sdk/internal/_apis/wit/workItems/{apiSpecChildId}"
            });
            return workItem;
        }

        private WorkItem CreateReleasePlanWorkItem(int id, string state)
        {
            var workItem = new WorkItem
            {
                Id = id,
                Fields = new Dictionary<string, object>
                {
                    { "System.WorkItemType", "Release Plan" },
                    { "System.State", state },
                    { "System.Title", $"Release Plan {id}" },
                    { "System.TeamProject", "internal" },
                    { "Custom.ReleasePlanID", id.ToString() }
                },
                Relations = new List<WorkItemRelation>(),
                Rev = 1
            };
            return workItem;
        }

        private WorkItem CreateReleasePlanWorkItemWithExclusionStatus(int id, string languageId, string exclusionStatus)
        {
            var workItem = CreateReleasePlanWorkItem(id, "In Progress");
            workItem.Fields[$"Custom.ReleaseExclusionStatusFor{languageId}"] = exclusionStatus;
            return workItem;
        }

        #endregion

        #region MapPackageWorkItemToModel PlannedReleases parsing Tests

        private static string CreateReleaseTable(string rows)
        {
            // GetMDVersionValue stores Markdown in a hidden div alongside its rendered HTML.
            return "<div style='display:none' id=__md>| Type | Version | Date |\n" +
                "| - | - | - |\n" + rows + "\n</div>";
        }

        private static WorkItem CreatePackageWorkItem(string plannedPackages, string version = "1.2.1")
        {
            return new WorkItem
            {
                Id = 1,
                Url = "https://dev.azure.com/azure-sdk/internal/_apis/wit/workItems/1",
                Fields = new Dictionary<string, object>
                {
                    { "System.WorkItemType", "Package" },
                    { "System.State", "Active" },
                    { "Custom.Package", "arm-computelimit" },
                    { "Custom.PackageVersion", version },
                    { "Custom.Language", "JavaScript" },
                    { "Custom.PlannedPackages", plannedPackages }
                },
                Relations = new List<WorkItemRelation>()
            };
        }

        [TestCase("2026-07-07")]
        [TestCase("07/07/2026")]
        public void MapPackageWorkItemToModel_ParsesPatchPlannedReleaseRow(string releaseDate)
        {
            // A Patch row must parse; previously the release-type allowlist (Beta|Stable|GA)
            // dropped it, causing a false "No planned release date found" readiness failure.
            var plannedPackages = CreateReleaseTable($"| Patch | 1.2.1 | {releaseDate} |");

            var model = DevOpsService.MapPackageWorkItemToModel(CreatePackageWorkItem(plannedPackages));

            Assert.That(model.PlannedReleases, Has.Count.EqualTo(1));
            var planned = model.PlannedReleases[0];
            Assert.Multiple(() =>
            {
                Assert.That(planned.ReleaseType, Is.EqualTo("Patch"));
                Assert.That(planned.Version, Is.EqualTo("1.2.1"));
                Assert.That(planned.ReleaseDate, Is.EqualTo(releaseDate));
            });
        }

        [Test]
        public void MapPackageWorkItemToModel_ParsesAllReleaseTypeLabels()
        {
            // All labels should parse, but the production header and separator must not.
            var plannedPackages = CreateReleaseTable(
                "| Beta | 1.0.0-beta.1 | 2026-07-01 |\n" +
                "| Stable | 1.0.0 | 2026-07-02 |\n" +
                "| GA | 1.3.0 | 2026-07-03 |\n" +
                "| Patch | 1.2.1 | 2026-07-04 |\n" +
                "| Hotfix | 1.3.0.post1 | 2026-07-05 |");

            var model = DevOpsService.MapPackageWorkItemToModel(CreatePackageWorkItem(plannedPackages));

            Assert.That(
                model.PlannedReleases.Select(r => r.ReleaseType),
                Is.EqualTo(new[] { "Beta", "Stable", "GA", "Patch", "Hotfix" }));
        }

        [TestCase("Custom.PlannedPackages")]
        [TestCase("Custom.ShippedPackages")]
        public void MapPackageWorkItemToModel_IgnoresReleaseTableWithoutDataRows(string field)
        {
            var workItem = CreatePackageWorkItem(string.Empty);
            workItem.Fields[field] = CreateReleaseTable(string.Empty);

            var model = DevOpsService.MapPackageWorkItemToModel(workItem);

            Assert.Multiple(() =>
            {
                Assert.That(model.PlannedReleases, Is.Empty);
                Assert.That(model.ReleasedVersions, Is.Empty);
            });
        }

        [Test]
        public void MapPackageWorkItemToModel_ParsesShippedReleaseWithoutTableMetadata()
        {
            var workItem = CreatePackageWorkItem(string.Empty);
            workItem.Fields["Custom.ShippedPackages"] = CreateReleaseTable("| Patch | 1.2.1 | 07/07/2026 |");

            var model = DevOpsService.MapPackageWorkItemToModel(workItem);

            Assert.That(model.ReleasedVersions, Has.Count.EqualTo(1));
            Assert.Multiple(() =>
            {
                Assert.That(model.ReleasedVersions[0].ReleaseType, Is.EqualTo("Patch"));
                Assert.That(model.ReleasedVersions[0].Version, Is.EqualTo("1.2.1"));
                Assert.That(model.ReleasedVersions[0].ReleaseDate, Is.EqualTo("07/07/2026"));
            });
        }

        #endregion

        #region RunSDKGenerationPipelineAsync Tests

        [Test]
        public async Task RunPipelineAsync_GenericQueueKeepsSourceVersionUnset()
        {
            var ct = CancellationToken.None;
            var buildClient = new Mock<BuildHttpClient>(new Uri("https://dev.azure.com/test"), new Microsoft.VisualStudio.Services.Common.VssCredentials());
            var projectClient = new Mock<ProjectHttpClient>(new Uri("https://dev.azure.com/test"), new Microsoft.VisualStudio.Services.Common.VssCredentials());
            var connection = new Mock<IDevOpsConnection>();
            connection.Setup(x => x.GetBuildClient(ct)).Returns(buildClient.Object);
            connection.Setup(x => x.GetProjectClient(ct)).Returns(projectClient.Object);
            buildClient.Setup(x => x.GetDefinitionAsync("internal", 7421, null, null, null, null, null, ct))
                .ReturnsAsync(new BuildDefinition { Id = 7421 });
            projectClient.Setup(x => x.GetProject("internal", null, false, null))
                .ReturnsAsync(new TeamProject { Id = Guid.NewGuid(), Name = "internal" });
            Build? queuedBuild = null;
            buildClient.Setup(x => x.QueueBuildAsync(It.IsAny<Build>(), null, null, null, null, null, ct))
                .Callback(new InvocationAction(invocation => queuedBuild = (Build)invocation.Arguments[0]))
                .ReturnsAsync(new Build { Id = 99 });
            var parameters = new Dictionary<string, string> { ["UnrelatedParameter"] = "value" };

            await new DevOpsService(_logger, connection.Object).RunPipelineAsync(7421, parameters, "feature/release", ct);

            Assert.That(queuedBuild, Is.Not.Null);
            Assert.That(queuedBuild!.SourceBranch, Is.EqualTo("feature/release"));
            Assert.That(queuedBuild.SourceVersion, Is.Null);
            Assert.That(queuedBuild.TemplateParameters, Is.EquivalentTo(parameters));
            buildClient.Verify(x => x.QueueBuildAsync(It.IsAny<Build>(), null, null, null, null, null, ct), Times.Once);
        }

        [Test]
        public void RunSDKGenerationPipelineAsync_WhenRunningInAzurePipelines_DoesNotIncludeSdkReleaseTypeOrApiVersionTemplateParams()
        {
            // Arrange
            var method = typeof(DevOpsService).GetMethod("BuildSdkGenerationTemplateParams", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Assert.That(method, Is.Not.Null);

            // Act
            var templateParams = (Dictionary<string, string>)method!.Invoke(null, ["specification/test/service", 0, "stable", "v1", "feature/sdk-branch", true])!;

            // Assert
            Assert.That(templateParams, Contains.Key("ConfigType"));
            Assert.That(templateParams, Contains.Key("ConfigPath"));
            Assert.That(templateParams, Contains.Key("CreatePullRequest"));
            Assert.That(templateParams, Contains.Key("ReleasePlanWorkItemId"));
            Assert.That(templateParams, Contains.Key("TriggerSource"));
            Assert.That(templateParams, Contains.Key("SdkRepoBranch"));
            Assert.That(templateParams["SdkRepoBranch"], Is.EqualTo("feature/sdk-branch"));
            Assert.That(templateParams, Does.Not.ContainKey("SdkReleaseType"));
            Assert.That(templateParams, Does.Not.ContainKey("ApiVersion"));
        }

        [Test, Combinatorial]
        [NonParallelizable]
        public async Task RunSDKGenerationPipelineAsync_QueuesSavedCommitWithoutChangingTemplateParameters(
            [Values(false, true)] bool inPipeline,
            [Values(null, "", "0123456789abcdef0123456789abcdef01234567")] string? commitSha,
            [Values("refs/pull/123/merge", "main")] string sourceRef)
        {
            using var cancellation = new CancellationTokenSource();
            var ct = cancellation.Token;
            var buildClient = new Mock<BuildHttpClient>(new Uri("https://dev.azure.com/test"), new Microsoft.VisualStudio.Services.Common.VssCredentials());
            var projectClient = new Mock<ProjectHttpClient>(new Uri("https://dev.azure.com/test"), new Microsoft.VisualStudio.Services.Common.VssCredentials());
            var connection = new Mock<IDevOpsConnection>();
            connection.Setup(x => x.GetBuildClient(ct)).Returns(buildClient.Object);
            connection.Setup(x => x.GetProjectClient(ct)).Returns(projectClient.Object);
            buildClient.Setup(x => x.GetDefinitionAsync("internal", 7421, null, null, null, null, null, ct))
                .ReturnsAsync(new BuildDefinition { Id = 7421, Name = "SDK generation" });
            projectClient.Setup(x => x.GetProject("internal", null, false, null))
                .ReturnsAsync(new TeamProject { Id = Guid.NewGuid(), Name = "internal" });
            List<Build> queuedBuilds = [];
            buildClient.Setup(x => x.QueueBuildAsync(It.IsAny<Build>(), null, null, null, null, null, ct))
                .Callback(new InvocationAction(invocation => queuedBuilds.Add((Build)invocation.Arguments[0])))
                .ReturnsAsync(new Build { Id = 99 });
            var service = new DevOpsService(_logger, connection.Object);
            var originalTeamProject = Environment.GetEnvironmentVariable("SYSTEM_TEAMPROJECTID");
            try
            {
                Environment.SetEnvironmentVariable("SYSTEM_TEAMPROJECTID", inPipeline ? "test-project" : null);

                await service.RunSDKGenerationPipelineAsync(
                    sourceRef, "specification/test/service", "2024-01-01", "stable", "Java", 0,
                    sdkRepoBranch: "feature/existing-sdk", specCommitSha: commitSha, ct: ct);

                Assert.That(queuedBuilds, Has.Count.EqualTo(1));
                Assert.That(queuedBuilds[0].SourceBranch, Is.EqualTo(sourceRef));
                Assert.That(queuedBuilds[0].SourceVersion, Is.EqualTo(commitSha));
                var expectedParameters = new Dictionary<string, string>
                {
                    ["ConfigType"] = "TypeSpec",
                    ["ConfigPath"] = "specification/test/service/tspconfig.yaml",
                    ["CreatePullRequest"] = "true",
                    ["ReleasePlanWorkItemId"] = "0",
                    ["TriggerSource"] = "sdk-release",
                    ["SdkRepoBranch"] = "feature/existing-sdk"
                };
                if (!inPipeline)
                {
                    expectedParameters["SdkReleaseType"] = "stable";
                    expectedParameters["ApiVersion"] = "2024-01-01";
                }
                Assert.That(queuedBuilds[0].TemplateParameters, Is.EquivalentTo(expectedParameters));
                buildClient.Verify(x => x.QueueBuildAsync(It.IsAny<Build>(), null, null, null, null, null, ct), Times.Once);
            }
            finally
            {
                Environment.SetEnvironmentVariable("SYSTEM_TEAMPROJECTID", originalTeamProject);
            }
        }

        #endregion

        #region FindPackageWorkItemIdsAsync Tests

        [Test]
        public async Task FindPackageWorkItemIdsAsync_GoLanguage_QueryUsesInConditionForBothCases()
        {
            // Arrange - no work items needed, just capture the query
            // Act
            await _devOpsService.FindPackageWorkItemIdsAsync("azure-sdk-go", "go", "1.0", CancellationToken.None);

            // Assert
            var capturedQuery = _connection.LastCapturedQuery;
            Assert.That(capturedQuery, Does.Contain("[Custom.Language] IN ('Go', 'go')"),
                "Go language query should search for both 'Go' and 'go' to handle ADO case inconsistency");
        }

        [Test]
        public async Task FindPackageWorkItemIdsAsync_PythonLanguage_QueryUsesInConditionForBothCases()
        {
            // Arrange - no work items needed, just capture the query
            // Act
            await _devOpsService.FindPackageWorkItemIdsAsync("azure-core", "Python", "1.0", CancellationToken.None);

            // Assert
            var capturedQuery = _connection.LastCapturedQuery;
            Assert.That(capturedQuery, Does.Contain("[Custom.Language] IN ('Python', 'python')"),
                "Language query should search for both canonical and lowercase forms to handle ADO case inconsistency");
        }

        #endregion

        #region ListPartialPackageWorkItemAsync Tests

        [Test]
        public async Task ListPartialPackageWorkItemAsync_GoLanguage_QueryUsesInConditionForBothCases()
        {
            // Arrange - no work items needed, just capture the query
            // Act
            await _devOpsService.ListPartialPackageWorkItemAsync("azure-sdk-go", "go", CancellationToken.None);

            // Assert
            var capturedQuery = _connection.LastCapturedQuery;
            Assert.That(capturedQuery, Does.Contain("[Custom.Language] IN ('Go', 'go')"),
                "Go language query should search for both 'Go' and 'go' to handle ADO case inconsistency");
        }

        [Test]
        public async Task ListPartialPackageWorkItemAsync_PythonLanguage_QueryUsesInConditionForBothCases()
        {
            // Arrange - no work items needed, just capture the query
            // Act
            await _devOpsService.ListPartialPackageWorkItemAsync("azure-core", "Python", CancellationToken.None);

            // Assert
            var capturedQuery = _connection.LastCapturedQuery;
            Assert.That(capturedQuery, Does.Contain("[Custom.Language] IN ('Python', 'python')"),
                "Language query should search for both canonical and lowercase forms to handle ADO case inconsistency");
        }

        #endregion

        #region GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync Tests

        [Test]
        public async Task GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync_ReturnsNullWhenNoReleasePlanExists()
        {
            // Arrange: no release plans in the system
            var typeSpecPath = "specification/contoso/Contoso.Management";
            var apiVersion = "2024-01-01";

            // Act
            var result = await _devOpsService.GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(typeSpecPath, apiVersion, ApiReleaseType.GA, ct: CancellationToken.None);

            // Assert
            Assert.IsNull(result, "Should return null when no release plans exist for the TypeSpec path");
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync_ReturnsNullWhenApiVersionDoesNotMatch(bool includeFinishedPlans)
        {
            // Arrange: release plan exists but with different API version
            var typeSpecPath = "specification/contoso/Contoso.Management";
            var requestedApiVersion = "2024-01-01";
            var existingApiVersion = "2023-06-01";
            
            var releasePlan = CreateReleasePlanWorkItemWithApiSpecChild(100, "In Progress", 200);
            var apiSpec = CreateApiSpecWorkItemWithVersion(200, "https://github.com/Azure/azure-rest-api-specs/pull/12345", "Active", 
                existingApiVersion, parentId: 100);
            
            _connection.AddWorkItemToQuery(releasePlan);
            _connection.AddWorkItem(releasePlan);
            _connection.AddWorkItem(apiSpec);

            // Act
            var result = await _devOpsService.GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(typeSpecPath, requestedApiVersion, ApiReleaseType.GA, includeFinishedPlans, ct: CancellationToken.None);

            // Assert
            Assert.IsNull(result, "Should return null when API version does not match");
        }

        [Test]
        public async Task GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync_ReturnsReleasePlanWhenApiVersionMatches()
        {
            // Arrange: release plan with matching API version
            var typeSpecPath = "specification/contoso/Contoso.Management";
            var apiVersion = "2024-01-01";
            
            var releasePlan = CreateReleasePlanWorkItemWithApiSpecChild(100, "In Progress", 200);
            releasePlan.Fields["Custom.ReleasePlanType"] = "GA";
            var apiSpec = CreateApiSpecWorkItemWithVersion(200, "https://github.com/Azure/azure-rest-api-specs/pull/12345", "Active", 
                apiVersion, parentId: 100);
            releasePlan.Fields["Custom.ApiSpecProjectPath"] = typeSpecPath;
            
            _connection.AddWorkItemToQuery(releasePlan);
            _connection.AddWorkItem(releasePlan);
            _connection.AddWorkItem(apiSpec);

            // Act
            var result = await _devOpsService.GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(typeSpecPath, apiVersion, ApiReleaseType.GA, ct: CancellationToken.None);

            // Assert
            Assert.IsNotNull(result, "Should return release plan when API version matches");
            Assert.That(result!.WorkItemId, Is.EqualTo(100));
            Assert.That(result.SpecAPIVersion, Is.EqualTo(apiVersion));
        }

        [Test]
        public async Task GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync_LoopsToFindMatchingApiVersionWhenMultipleExist()
        {
            // Arrange: multiple release plans with different API versions
            var typeSpecPath = "specification/contoso/Contoso.Management";
            var requestedApiVersion = "2024-01-01";
            
            var releasePlan1 = CreateReleasePlanWorkItemWithApiSpecChild(100, "In Progress", 200);
            releasePlan1.Fields["Custom.ApiSpecProjectPath"] = typeSpecPath;
            releasePlan1.Fields["Custom.ReleasePlanType"] = "GA";
            var apiSpec1 = CreateApiSpecWorkItemWithVersion(200, "https://github.com/Azure/azure-rest-api-specs/pull/12345", "Active", 
                "2023-06-01", parentId: 100);
            
            var releasePlan2 = CreateReleasePlanWorkItemWithApiSpecChild(101, "In Progress", 201);
            releasePlan2.Fields["Custom.ApiSpecProjectPath"] = typeSpecPath;
            releasePlan2.Fields["Custom.ReleasePlanType"] = "GA";
            var apiSpec2 = CreateApiSpecWorkItemWithVersion(201, "https://github.com/Azure/azure-rest-api-specs/pull/12346", "Active", 
                requestedApiVersion, parentId: 101);
            
            _connection.AddWorkItemToQuery(releasePlan1);
            _connection.AddWorkItemToQuery(releasePlan2);
            _connection.AddWorkItem(releasePlan1);
            _connection.AddWorkItem(releasePlan2);
            _connection.AddWorkItem(apiSpec1);
            _connection.AddWorkItem(apiSpec2);

            // Act
            var result = await _devOpsService.GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(typeSpecPath, requestedApiVersion, ApiReleaseType.GA, ct: CancellationToken.None);

            // Assert
            Assert.IsNotNull(result, "Should find matching release plan even when multiple exist");
            Assert.That(result!.WorkItemId, Is.EqualTo(101), "Should return the release plan with matching API version");
            Assert.That(result.SpecAPIVersion, Is.EqualTo(requestedApiVersion));
        }

        [Test]
        public async Task GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync_ApiVersionMatchingIsCaseInsensitive()
        {
            // Arrange: API version with different case
            var typeSpecPath = "specification/contoso/Contoso.Management";
            var requestedApiVersion = "2024-01-01";
            var existingApiVersion = "2024-01-01"; // same version
            
            var releasePlan = CreateReleasePlanWorkItemWithApiSpecChild(100, "In Progress", 200);
            releasePlan.Fields["Custom.ApiSpecProjectPath"] = typeSpecPath;
            releasePlan.Fields["Custom.ReleasePlanType"] = "GA";
            var apiSpec = CreateApiSpecWorkItemWithVersion(200, "https://github.com/Azure/azure-rest-api-specs/pull/12345", "Active", 
                existingApiVersion, parentId: 100);
            
            _connection.AddWorkItemToQuery(releasePlan);
            _connection.AddWorkItem(releasePlan);
            _connection.AddWorkItem(apiSpec);

            // Act
            var result = await _devOpsService.GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(typeSpecPath, requestedApiVersion, ApiReleaseType.GA, ct: CancellationToken.None);

            // Assert
            Assert.IsNotNull(result, "Should match API version case-insensitively");
        }

        [Test]
        public async Task GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync_ReturnsNullWhenApiVersionIsEmpty()
        {
            // Arrange
            var typeSpecPath = "specification/contoso/Contoso.Management";
            var apiVersion = "";

            // Act
            var result = await _devOpsService.GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(typeSpecPath, apiVersion, ApiReleaseType.GA, ct: CancellationToken.None);

            // Assert
            Assert.IsNull(result, "Should return null when API version is empty");
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync_ReturnsNullWhenApiReleaseTypeDoesNotMatch(bool includeFinishedPlans)
        {
            var typeSpecPath = "specification/contoso/Contoso.Management";
            var apiVersion = "2024-01-01";
            var releasePlan = CreateReleasePlanWorkItemWithApiSpecChild(100, "In Progress", 200);
            releasePlan.Fields["Custom.ApiSpecProjectPath"] = typeSpecPath;
            releasePlan.Fields["Custom.ReleasePlanType"] = "APEX Public Preview";
            var apiSpec = CreateApiSpecWorkItemWithVersion(200, "https://github.com/Azure/azure-rest-api-specs/pull/12345", "Active",
                apiVersion, parentId: 100);

            _connection.AddWorkItemToQuery(releasePlan);
            _connection.AddWorkItem(releasePlan);
            _connection.AddWorkItem(apiSpec);

            var result = await _devOpsService.GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(
                typeSpecPath, apiVersion, ApiReleaseType.GA, includeFinishedPlans, ct: CancellationToken.None);

            Assert.IsNull(result, "Should return null when API release type does not match");
            Assert.That(_connection.LastCapturedQuery, Does.Contain(includeFinishedPlans
                ? "[Custom.ReleasePlanType] = 'GA'"
                : "[Custom.ReleasePlanType] IN ('GA','APEX GA')"));
        }

        [Test]
        public async Task GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync_CreationExcludesFinishedButHistoryKeepsThem()
        {
            const string typeSpecPath = "specification/contoso/Contoso.Management";
            const string apiVersion = "2026-01-01-preview";
            var plan = CreateReleasePlanWorkItemWithApiSpecChild(201, "Finished", 1201);
            plan.Fields["Custom.ApiSpecProjectPath"] = typeSpecPath;
            plan.Fields["Custom.ReleasePlanType"] = "GA";
            _connection.AddWorkItemToQuery(plan);
            _connection.AddWorkItem(plan);
            _connection.AddWorkItem(CreateApiSpecWorkItemWithVersion(1201, "", "Active", apiVersion, 201));

            await _devOpsService.GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(
                typeSpecPath, "2026-01-01-PREVIEW", ApiReleaseType.GA, includeFinishedPlans: false, ct: CancellationToken.None);
            Assert.That(_connection.LastCapturedQuery, Does.Contain("[System.State] NOT IN ('Closed','Duplicate','Abandoned','Finished')"));

            var historicalMatch = await _devOpsService.GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(
                typeSpecPath, apiVersion, ApiReleaseType.GA, ct: CancellationToken.None);
            Assert.That(historicalMatch?.WorkItemId, Is.EqualTo(201));
            Assert.That(_connection.LastCapturedQuery, Does.Contain("[System.State] NOT IN ('Closed','Duplicate','Abandoned')"));
            Assert.That(_connection.CapturedPatches, Is.Empty);
        }

        [Test]
        public async Task GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync_CreationFindsUnfinishedLegacyGaPlan()
        {
            const string typeSpecPath = "specification/contoso/Contoso.Management";
            const string apiVersion = "2026-01-01";
            var plan = CreateReleasePlanWorkItemWithApiSpecChild(100, "In Progress", 1100);
            plan.Fields["Custom.ApiSpecProjectPath"] = typeSpecPath;
            plan.Fields["Custom.ReleasePlanType"] = "APEX GA";
            _connection.AddWorkItemToQuery(plan);
            _connection.AddWorkItem(plan);
            _connection.AddWorkItem(CreateApiSpecWorkItemWithVersion(1100, "", "Active", apiVersion, 100));

            var creationMatch = await _devOpsService.GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(
                typeSpecPath, apiVersion, ApiReleaseType.GA, includeFinishedPlans: false, ct: CancellationToken.None);
            Assert.That(creationMatch?.WorkItemId, Is.EqualTo(100));
            Assert.That(_connection.LastCapturedQuery, Does.Contain("[Custom.ReleasePlanType] IN ('GA','APEX GA')"));

            await _devOpsService.GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(
                typeSpecPath, apiVersion, ApiReleaseType.GA, ct: CancellationToken.None);
            Assert.That(_connection.LastCapturedQuery, Does.Contain("[Custom.ReleasePlanType] = 'GA'"));

            await _devOpsService.GetReleasePlanByTypeSpecProjectPathAsync(
                typeSpecPath, apiReleaseType: ApiReleaseType.GA, ct: CancellationToken.None);
            Assert.That(_connection.LastCapturedQuery, Does.Contain("[Custom.ReleasePlanType] = 'GA'"));
        }

        [Test]
        public void GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync_CreationPropagatesUnreadableApiSpec()
        {
            var plan = CreateReleasePlanWorkItemWithApiSpecChild(100, "In Progress", 1100);
            plan.Fields["Custom.ReleasePlanType"] = "GA";
            _connection.AddWorkItemToQuery(plan);
            _connection.AddWorkItem(plan);

            var error = Assert.ThrowsAsync<Exception>(async () =>
                await _devOpsService.GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(
                    "specification/contoso/Contoso.Management", "2026-01-01", ApiReleaseType.GA,
                    includeFinishedPlans: false, ct: CancellationToken.None));

            Assert.That(error!.InnerException, Is.TypeOf<InvalidOperationException>());
        }

        [Test]
        public async Task GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync_FinishedPlanRemainsRetrievableByIdAfterReplacement()
        {
            const string typeSpecPath = "specification/contoso/Contoso.Management";
            const string apiVersion = "2026-01-01";
            foreach (var (id, state) in new[] { (200, "In Progress"), (100, "Finished") })
            {
                var plan = CreateReleasePlanWorkItemWithApiSpecChild(id, state, id + 1000);
                plan.Fields["Custom.ApiSpecProjectPath"] = typeSpecPath;
                plan.Fields["Custom.ReleasePlanType"] = "GA";
                plan.Fields["Custom.AttestationStatus"] = state == "Finished" ? "Completed" : "";
                _connection.AddWorkItemToQuery(plan);
                _connection.AddWorkItem(plan);
                _connection.AddWorkItem(CreateApiSpecWorkItemWithVersion(id + 1000, "", "Active", apiVersion, id));
            }

            var currentPlan = await _devOpsService.GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(
                typeSpecPath, apiVersion, ApiReleaseType.GA, ct: CancellationToken.None);
            var finishedPlan = await _devOpsService.GetReleasePlanForWorkItemAsync(100, CancellationToken.None);

            Assert.That(currentPlan?.WorkItemId, Is.EqualTo(200));
            Assert.That(finishedPlan.WorkItemId, Is.EqualTo(100));
            Assert.That(finishedPlan.Status, Is.EqualTo("Finished"));
            Assert.That(finishedPlan.AttestationStatus, Is.EqualTo("Completed"));
            Assert.That(finishedPlan.SpecAPIVersion, Is.EqualTo(apiVersion));
            Assert.That(_connection.CapturedPatches, Is.Empty);
        }

        [TestCase(false, true, true)]
        [TestCase(true, false, false)]
        [NonParallelizable]
        public async Task GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync_CreationPreservesTestPlanIsolation(
            bool isAgentTesting, bool? isTestReleasePlan, bool expectedTestPlans)
        {
            var original = Environment.GetEnvironmentVariable("AZSDKTOOLS_AGENT_TESTING");
            try
            {
                Environment.SetEnvironmentVariable("AZSDKTOOLS_AGENT_TESTING", isAgentTesting ? "true" : "false");

                await _devOpsService.GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(
                    "specification/contoso/Contoso.Management", "2026-01-01", ApiReleaseType.GA,
                    includeFinishedPlans: false, isTestReleasePlan: isTestReleasePlan, ct: CancellationToken.None);

                var expectedTagFilter = expectedTestPlans
                    ? "[System.Tags] CONTAINS 'Release Planner App Test'"
                    : "[System.Tags] NOT CONTAINS 'Release Planner App Test'";
                Assert.That(_connection.LastCapturedQuery, Does.Contain(expectedTagFilter));

                await _devOpsService.GetReleasePlanByTypeSpecProjectPathAsync(
                    "specification/contoso/Contoso.Management", apiReleaseType: ApiReleaseType.GA,
                    ct: CancellationToken.None, isTestReleasePlan: isTestReleasePlan);
                Assert.That(_connection.LastCapturedQuery, Does.Contain(expectedTagFilter));
            }
            finally
            {
                Environment.SetEnvironmentVariable("AZSDKTOOLS_AGENT_TESTING", original);
            }
        }

        [Test]
        public void GetActiveReleasePlansByTypeSpecProjectPathAsync_PropagatesCancellationWhileMapping()
        {
            var releasePlanWorkItem = CreateReleasePlanWorkItem(100, "In Progress");
            releasePlanWorkItem.Fields["Custom.ApiSpecProjectPath"] = "specification/contoso/Contoso.Management";
            _connection.AddWorkItemToQuery(releasePlanWorkItem);
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            Assert.ThrowsAsync<TaskCanceledException>(async () =>
                await _devOpsService.GetActiveReleasePlansByTypeSpecProjectPathAsync(
                    "specification/contoso/Contoso.Management",
                    ct: cts.Token));
        }

        [Test]
        public void GetActiveReleasePlansByTypeSpecProjectPathAsync_PropagatesCancellationFromQuery()
        {
            _connection.CancelQuery();

            Assert.ThrowsAsync<TaskCanceledException>(async () =>
                await _devOpsService.GetActiveReleasePlansByTypeSpecProjectPathAsync(
                    "specification/contoso/Contoso.Management"));
        }

        [Test]
        public void GetActiveReleasePlansByTypeSpecProjectPathAsync_PropagatesCancellationFromBulkFetch()
        {
            var releasePlanWorkItem = CreateReleasePlanWorkItem(100, "In Progress");
            releasePlanWorkItem.Fields["Custom.ApiSpecProjectPath"] = "specification/contoso/Contoso.Management";
            _connection.AddWorkItemToQuery(releasePlanWorkItem);
            _connection.CancelBulkFetch();

            Assert.ThrowsAsync<TaskCanceledException>(async () =>
                await _devOpsService.GetActiveReleasePlansByTypeSpecProjectPathAsync(
                    "specification/contoso/Contoso.Management"));
        }

        #endregion
        #region Explicit release status correlation

        [TestCase(".NET", "Dotnet", "net")]
        [TestCase("Java", "Java", "java")]
        [TestCase("JavaScript", "JavaScript", "js")]
        [TestCase("Python", "Python", "python")]
        [TestCase("Go", "Go", "go")]
        public async Task GetReleasePlansBySdkPullRequestAsync_QueriesExactLanguagePrAndInProgressPlans(string language, string fieldId, string repoSuffix)
        {
            var sdkPr = $"https://github.com/Azure/azure-sdk-for-{repoSuffix}/pull/123";
            var plan = CreateReleasePlanWorkItemWithReleasePlanId(35000, 100, "In Progress");
            plan.Fields[$"Custom.SDKPullRequestFor{fieldId}"] = sdkPr;
            _connection.AddWorkItemToQuery(plan);

            var plans = await _devOpsService.GetReleasePlansBySdkPullRequestAsync(sdkPr, language);

            Assert.That(_connection.LastCapturedQuery, Does.Contain($"[Custom.SDKPullRequestFor{fieldId}] = '{sdkPr}'"));
            Assert.That(_connection.LastCapturedQuery, Does.Contain("[System.State] = 'In Progress'"));
            Assert.That(_connection.LastCapturedQuery, Does.Contain("[System.WorkItemType] = 'Release Plan'"));
            Assert.That(_connection.LastCapturedQuery, Does.Contain("[System.Tags] NOT CONTAINS 'Release Planner App Test'"));
            Assert.That(_connection.LastCapturedQuery, Does.Not.Contain("PackageName").And.Not.Contain("APISpecversion"));
            Assert.That(plans.Single().ReleasePlanId, Is.EqualTo(100));
            Assert.That(plans.Single().WorkItemId, Is.EqualTo(35000));
        }

        [Test]
        public async Task GetReleasePlansBySdkPullRequestAsync_ReturnsAllCandidatesInTestScope()
        {
            _connection.AddWorkItemToQuery(CreateReleasePlanWorkItemWithReleasePlanId(11111, 100, "In Progress"));
            _connection.AddWorkItemToQuery(CreateReleasePlanWorkItemWithReleasePlanId(22222, 200, "In Progress"));

            var plans = await _devOpsService.GetReleasePlansBySdkPullRequestAsync("https://github.com/azure/azure-sdk-for-python/pull/123/", "Python", true);

            Assert.That(plans.Select(p => p.WorkItemId), Is.EquivalentTo(new[] { 11111, 22222 }));
            Assert.That(_connection.LastCapturedQuery, Does.Contain("[System.Tags] CONTAINS 'Release Planner App Test'"));
            Assert.That(_connection.LastCapturedQuery, Does.Contain("'https://github.com/Azure/azure-sdk-for-python/pull/123'"));
        }

        [Test]
        public async Task GetReleasePlansBySdkPullRequestAsync_NoMatchesReturnsEmpty()
        {
            var plans = await _devOpsService.GetReleasePlansBySdkPullRequestAsync("https://github.com/Azure/azure-sdk-for-python/pull/123", "Python");
            Assert.That(plans, Is.Empty);
        }

        [TestCase("https://github.com/Azure/azure-sdk-for-java/pull/123")]
        [TestCase("https://github.com/Azure/azure-sdk-for-python/pull/123' OR '1'='1")]
        [TestCase("https://github.com/Azure/azure-sdk-for-python/pull/2147483648")]
        [TestCase("http://github.com/Azure/azure-sdk-for-python/pull/123")]
        public void GetReleasePlansBySdkPullRequestAsync_InvalidIdentityDoesNotQuery(string sdkPr)
        {
            Assert.ThrowsAsync<ArgumentException>(() => _devOpsService.GetReleasePlansBySdkPullRequestAsync(sdkPr, "Python"));
            Assert.That(_connection.LastCapturedQuery, Is.Null);
        }

        [Test]
        public void GetReleasePlansBySdkPullRequestAsync_QueryCancellationPropagates()
        {
            _connection.CancelQuery();
            Assert.CatchAsync<OperationCanceledException>(() => _devOpsService.GetReleasePlansBySdkPullRequestAsync("https://github.com/Azure/azure-sdk-for-python/pull/123", "Python"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task GetReleasePlanAsync_UsesDisplayIdAndMapsSnapshotAndEnvironment(bool isTest)
        {
            var plan = CreateReleasePlanWorkItemWithApiSpecChild(35000, "In Progress", 35001);
            plan.Rev = 7;
            plan.Fields["Custom.ReleasePlanID"] = "100";
            plan.Fields["System.Tags"] = isTest ? "Release Planner App Test" : "";
            plan.Fields["Custom.PythonPackageName"] = "azure-test";
            plan.Fields["Custom.ReleasedVersionForPython"] = "1.2.3";
            var apiSpec = CreateApiSpecWorkItemWithVersion(35001, "https://github.com/Azure/azure-rest-api-specs/pull/1", "Active", "2026-07-01", 35000);
            _connection.AddWorkItemToQuery(plan);
            _connection.AddWorkItem(plan);
            _connection.AddWorkItem(apiSpec);

            var result = await _devOpsService.GetReleasePlanAsync(100, CancellationToken.None);

            Assert.That(_connection.LastCapturedQuery, Does.Contain("[Custom.ReleasePlanID] = '100'"));
            Assert.That(_connection.LastCapturedQuery, Does.Contain("[System.WorkItemType] = 'Release Plan'"));
            Assert.That(_connection.LastCapturedQuery, Does.Contain("[System.State] NOT IN ('Closed','Duplicate','Abandoned')"));
            Assert.That(_connection.LastCapturedQuery, Does.Not.Contain("PackageName"));
            Assert.That(result.ReleasePlanId, Is.EqualTo(100));
            Assert.That(result.WorkItemId, Is.EqualTo(35000));
            Assert.That(result.Revision, Is.EqualTo(7));
            Assert.That(result.IsTestReleasePlan, Is.EqualTo(isTest));
            Assert.That(result.SpecAPIVersion, Is.EqualTo("2026-07-01"));
            Assert.That(result.SDKInfo.Single(s => s.Language == "Python").ReleasedVersion, Is.EqualTo("1.2.3"));
        }

        [Test]
        public void GetReleasePlanAsync_DuplicateIdRejectsInsteadOfSelectingFirst()
        {
            var first = CreateReleasePlanWorkItemWithReleasePlanId(11111, 100, "In Progress");
            var second = CreateReleasePlanWorkItemWithReleasePlanId(22222, 100, "Finished");
            _connection.AddWorkItemToQuery(first);
            _connection.AddWorkItemToQuery(second);

            var error = Assert.ThrowsAsync<InvalidOperationException>(() => _devOpsService.GetReleasePlanAsync(100, CancellationToken.None));

            Assert.That(error!.Message, Does.Contain("exactly one").And.Contain("11111").And.Contain("22222"));
        }

        [TestCase(false)]
        [TestCase(true)]
        [NonParallelizable]
        public async Task GetReleasePlanAsync_TestModeScopesDisplayIdLookupToTestPlans(bool includeAbandoned)
        {
            var original = Environment.GetEnvironmentVariable("AZSDKTOOLS_AGENT_TESTING");
            try
            {
                Environment.SetEnvironmentVariable("AZSDKTOOLS_AGENT_TESTING", "true");
                var plan = CreateReleasePlanWorkItemWithReleasePlanId(29262, 1538, "In Progress");
                plan.Fields["System.Tags"] = "Release Planner App Test";
                _connection.AddWorkItemToQuery(plan);

                var result = await _devOpsService.GetReleasePlanAsync(1538, CancellationToken.None, includeAbandoned);

                Assert.That(_connection.LastCapturedQuery, Does.Contain("[Custom.ReleasePlanID] = '1538'"));
                Assert.That(_connection.LastCapturedQuery, Does.Contain("[System.Tags] CONTAINS 'Release Planner App Test'"));
                Assert.That(result.WorkItemId, Is.EqualTo(29262));
            }
            finally
            {
                Environment.SetEnvironmentVariable("AZSDKTOOLS_AGENT_TESTING", original);
            }
        }

        [Test]
        public void GetReleasePlanAsync_MissingDisplayId_DoesNotFallBackToWorkItemId()
        {
            _connection.AddWorkItem(CreateReleasePlanWorkItemWithReleasePlanId(100, 200, "In Progress"));
            var error = Assert.ThrowsAsync<Exception>(() => _devOpsService.GetReleasePlanAsync(100, CancellationToken.None));
            Assert.That(error!.Message, Does.Contain("Failed to find release plan"));
        }

        [TestCase(false)]
        [TestCase(true)]
        [NonParallelizable]
        public async Task GetReleasePlanByTypeSpecProjectPathAsync_ScopesExistingPlanLookupToEnvironment(bool testMode)
        {
            var original = Environment.GetEnvironmentVariable("AZSDKTOOLS_AGENT_TESTING");
            try
            {
                Environment.SetEnvironmentVariable("AZSDKTOOLS_AGENT_TESTING", testMode ? "true" : "false");

                var result = await _devOpsService.GetReleasePlanByTypeSpecProjectPathAsync(
                    "specification/contosowidgetmanager/Contoso.WidgetManager",
                    apiReleaseType: ApiReleaseType.PublicPreview,
                    ct: CancellationToken.None);

                Assert.That(result, Is.Null);
                Assert.That(_connection.LastCapturedQuery, Does.Contain(testMode
                    ? "[System.Tags] CONTAINS 'Release Planner App Test'"
                    : "[System.Tags] NOT CONTAINS 'Release Planner App Test'"));
            }
            finally
            {
                Environment.SetEnvironmentVariable("AZSDKTOOLS_AGENT_TESTING", original);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task GetReleasePlanAsync_IncludeAbandonedControlsQueryAndPreservesMapping(bool includeAbandoned)
        {
            _connection.AddWorkItemToQuery(CreateReleasePlanWorkItemWithReleasePlanId(35000, 100, "Abandoned"));
            var result = await _devOpsService.GetReleasePlanAsync(100, CancellationToken.None, includeAbandoned);
            Assert.That(_connection.LastCapturedQuery, Does.Contain("[Custom.ReleasePlanID] = '100'"));
            Assert.That(_connection.LastCapturedQuery, Does.Contain(includeAbandoned
                ? "[System.State] NOT IN ('Closed','Duplicate')"
                : "[System.State] NOT IN ('Closed','Duplicate','Abandoned')"));
            Assert.That(result.WorkItemId, Is.EqualTo(35000));
            Assert.That(result.ReleasePlanId, Is.EqualTo(100));
            Assert.That(result.Status, Is.EqualTo("Abandoned"));
            Assert.That(_connection.CapturedPatches, Is.Empty);
        }

        [Test]
        public void GetReleasePlanAsync_IncludeAbandonedStillRejectsAmbiguousIdentity()
        {
            _connection.AddWorkItemToQuery(CreateReleasePlanWorkItemWithReleasePlanId(35000, 100, "Abandoned"));
            _connection.AddWorkItemToQuery(CreateReleasePlanWorkItemWithReleasePlanId(35001, 100, "In Progress"));
            Assert.ThrowsAsync<InvalidOperationException>(() => _devOpsService.GetReleasePlanAsync(100, CancellationToken.None, true));
            Assert.That(_connection.CapturedPatches, Is.Empty);
        }

        [TestCase(0)]
        [TestCase(-1)]
        public void GetReleasePlanAsync_IncludeAbandonedInvalidIdDoesNotQuery(int id)
        {
            Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _devOpsService.GetReleasePlanAsync(id, CancellationToken.None, true));
            Assert.That(_connection.LastCapturedQuery, Is.Null);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task GetReleasePlanAsync_RealClientTransportHonorsAbandonedFilter(bool includeAbandoned)
        {
            using var handler = new AbandonmentTransport();
            using var client = new WorkItemTrackingHttpClient(new Uri("https://dev.azure.com/offline"), handler, disposeHandler: false);
            var connection = new Mock<IDevOpsConnection>(MockBehavior.Strict);
            connection.Setup(c => c.GetWorkItemClient(It.IsAny<CancellationToken>())).Returns(client);
            var service = new DevOpsService(_logger, connection.Object);
            if (includeAbandoned)
            {
                var result = await service.GetReleasePlanAsync(100, CancellationToken.None, true);
                Assert.That(result.Status, Is.EqualTo("Abandoned"));
                Assert.That(result.WorkItemId, Is.EqualTo(35000));
                Assert.That(result.ReleasePlanId, Is.EqualTo(100));
            }
            else
            {
                Assert.ThrowsAsync<Exception>(() => service.GetReleasePlanAsync(100, CancellationToken.None));
            }
            Assert.That(handler.Query, Does.Contain("[Custom.ReleasePlanID] = '100'"));
            Assert.That(handler.Query, Does.Contain(includeAbandoned
                ? "NOT IN ('Closed','Duplicate')" : "NOT IN ('Closed','Duplicate','Abandoned')"));
            Assert.That(handler.QueryCount, Is.EqualTo(1));
            Assert.That(handler.Writes, Is.Zero);
        }

        [Test]
        public void UpdateWorkItemAsync_RealClientRevisionConflictDoesNotRetryOrPost()
        {
            using var handler = new AbandonmentTransport();
            using var client = new WorkItemTrackingHttpClient(new Uri("https://dev.azure.com/offline"), handler, disposeHandler: false);
            var connection = new Mock<IDevOpsConnection>(MockBehavior.Strict);
            connection.Setup(c => c.GetWorkItemClient(It.IsAny<CancellationToken>())).Returns(client);
            var service = new DevOpsService(_logger, connection.Object);
            Assert.CatchAsync<Exception>(() => service.UpdateWorkItemAsync(35000,
                new Dictionary<string, string> { ["System.State"] = "Abandoned" }, 7, CancellationToken.None));
            Assert.That(handler.Writes, Is.EqualTo(1));
            Assert.That(handler.QueryCount, Is.Zero);
            Assert.That(handler.Methods, Does.Not.Contain(HttpMethod.Post));
            using var patch = System.Text.Json.JsonDocument.Parse(handler.Patch!);
            Assert.That(patch.RootElement.GetArrayLength(), Is.EqualTo(2));
            Assert.That(patch.RootElement[0].GetProperty("op").GetString(), Is.EqualTo("test"));
            Assert.That(patch.RootElement[0].GetProperty("path").GetString(), Is.EqualTo("/rev"));
            Assert.That(patch.RootElement[0].GetProperty("value").GetInt32(), Is.EqualTo(7));
            Assert.That(patch.RootElement[1].GetProperty("path").GetString(), Is.EqualTo("/fields/System.State"));
            Assert.That(patch.RootElement[1].GetProperty("value").GetString(), Is.EqualTo("Abandoned"));
        }

        private sealed class AbandonmentTransport : HttpMessageHandler
        {
            public string? Query { get; private set; }
            public string? Patch { get; private set; }
            public int QueryCount { get; private set; }
            public int Writes { get; private set; }
            public List<HttpMethod> Methods { get; } = [];

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Methods.Add(request.Method);
                string json;
                if (request.Method == HttpMethod.Options)
                {
                    json = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        count = 2,
                        value = new[]
                        {
                            new { id = "1a9c53f7-f243-4447-b110-35ef023636e4", area = "wit", resourceName = "wiql", routeTemplate = "{project}/_apis/wit/wiql/{id}", resourceVersion = 1, minVersion = "1.0", maxVersion = "7.1", releasedVersion = "7.0" },
                            new { id = "72c7ddf8-2cdc-4f60-90cd-ab71c14a399b", area = "wit", resourceName = "workItems", routeTemplate = "{project}/_apis/wit/workitems/{id}", resourceVersion = 3, minVersion = "1.0", maxVersion = "7.1", releasedVersion = "7.0" }
                        }
                    });
                }
                else if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.Contains("/wiql", StringComparison.Ordinal))
                {
                    QueryCount++;
                    using var body = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                    Query = body.RootElement.GetProperty("query").GetString();
                    json = Query!.Contains("'Abandoned'", StringComparison.Ordinal)
                        ? "{\"workItems\":[]}"
                        : "{\"workItems\":[{\"id\":35000}]}";
                }
                else if (request.Method == HttpMethod.Patch && request.RequestUri!.AbsolutePath.Contains("/workitems", StringComparison.OrdinalIgnoreCase))
                {
                    Writes++;
                    Patch = await request.Content!.ReadAsStringAsync(ct);
                    return new HttpResponseMessage(System.Net.HttpStatusCode.PreconditionFailed)
                    {
                        RequestMessage = request,
                        Content = new StringContent("{\"message\":\"revision conflict\"}", System.Text.Encoding.UTF8, "application/json")
                    };
                }
                else if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/workitems", StringComparison.OrdinalIgnoreCase))
                {
                    var fields = new Dictionary<string, object>
                    {
                        ["System.WorkItemType"] = "Release Plan",
                        ["System.State"] = "Abandoned",
                        ["System.Title"] = "Offline abandonment transport fixture",
                        ["Custom.ReleasePlanID"] = "100"
                    };
                    json = System.Text.Json.JsonSerializer.Serialize(new { count = 1, value = new[] { new { id = 35000, rev = 7, fields } } });
                }
                else
                {
                    Writes++;
                    throw new InvalidOperationException($"Unexpected offline transport request: {request.Method} {request.RequestUri}");
                }
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    RequestMessage = request,
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                };
            }
        }

        [TestCase(0)]
        [TestCase(-1)]
        public void GetReleasePlanAsync_InvalidId_DoesNotQuery(int releasePlanId)
        {
            Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _devOpsService.GetReleasePlanAsync(releasePlanId, CancellationToken.None));
            Assert.That(_connection.LastCapturedQuery, Is.Null);
        }

        [Test]
        public void GetReleasePlanAsync_QueryCancellationPropagates()
        {
            _connection.CancelQuery();
            Assert.CatchAsync<OperationCanceledException>(() => _devOpsService.GetReleasePlanAsync(100, CancellationToken.None));
        }

        [Test]
        public async Task UpdateWorkItemAsync_ExpectedRevisionIsTestedBeforeAnyFieldWrite()
        {
            var plan = CreateReleasePlanWorkItem(12345, "In Progress");
            plan.Rev = 7;
            _connection.AddWorkItem(plan);

            await _devOpsService.UpdateWorkItemAsync(12345,
                new Dictionary<string, string> { ["Custom.ReleaseStatusForPython"] = "Released" }, 7, CancellationToken.None);

            var patch = _connection.LastCapturedPatchDocument!;
            Assert.That(patch, Has.Count.EqualTo(2));
            Assert.That(patch[0].Operation, Is.EqualTo(Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Test));
            Assert.That(patch[0].Path, Is.EqualTo("/rev"));
            Assert.That(patch[0].Value, Is.EqualTo(7));
            Assert.That(patch[1].Path, Is.EqualTo("/fields/Custom.ReleaseStatusForPython"));
            Assert.That(patch[1].Value, Is.EqualTo("Released"));
        }

        [TestCase(0)]
        [TestCase(-1)]
        public void UpdateWorkItemAsync_InvalidExpectedRevision_DoesNotWrite(int revision)
        {
            Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _devOpsService.UpdateWorkItemAsync(12345,
                new Dictionary<string, string> { ["System.State"] = "Finished" }, revision, CancellationToken.None));
            Assert.That(_connection.CapturedPatches, Is.Empty);
        }

        #endregion

        #region TestDevOpsConnection

        internal class TestDevOpsConnection : IDevOpsConnection
        {
            private readonly TestWorkItemClient _workItemClient = new();

            public string? LastCapturedQuery => _workItemClient.LastCapturedQuery;

            public Microsoft.VisualStudio.Services.WebApi.Patch.Json.JsonPatchDocument? LastCapturedPatchDocument => _workItemClient.LastCapturedPatchDocument;

            public int WorkItemUpdateCount => _workItemClient.UpdateCount;

            public List<(int WorkItemId, DevOpsJsonPatchDocument Document)> CapturedPatches => _workItemClient.CapturedPatches;

            public Action? BeforeWorkItemUpdate
            {
                get => _workItemClient.BeforeUpdate;
                set => _workItemClient.BeforeUpdate = value;
            }
            public List<int> FetchedWorkItemIds => _workItemClient.FetchedWorkItemIds;

            public List<int> FetchedBatchSizes => _workItemClient.FetchedBatchSizes;

            public void SetWorkItemUpdates(int id, List<WorkItemUpdate> updates) => _workItemClient.SetWorkItemUpdates(id, updates);

            public BuildHttpClient GetBuildClient(CancellationToken ct = default)
            {
                throw new NotImplementedException();
            }

            public Azure.Core.AccessToken GetToken(CancellationToken ct)
            {
                throw new NotImplementedException();
            }

            public BuildHttpClient GetAnonymousBuildClient()
            {
                throw new NotImplementedException();
            }

            public WorkItemTrackingHttpClient GetWorkItemClient(CancellationToken ct = default)
            {
                return _workItemClient;
            }

            public ProjectHttpClient GetProjectClient(CancellationToken ct = default)
            {
                throw new NotImplementedException();
            }

            public void AddWorkItemToQuery(WorkItem workItem)
            {
                _workItemClient.AddWorkItemToQuery(workItem);
            }

            public void AddWorkItem(WorkItem workItem)
            {
                _workItemClient.AddWorkItem(workItem);
            }

            public void CancelQuery()
            {
                _workItemClient.CancelQuery = true;
            }

            public void CancelBulkFetch()
            {
                _workItemClient.CancelBulkFetch = true;
            }

            public void FailNextRelationUpdate(bool addRelationBeforeFailure)
            {
                _workItemClient.FailRelationUpdate = true;
                _workItemClient.AddRelationBeforeFailure = addRelationBeforeFailure;
            }
        }

        private class TestWorkItemClient : WorkItemTrackingHttpClient
        {
            private readonly List<WorkItem> _queryWorkItems = new();
            private readonly Dictionary<int, WorkItem> _workItems = new();
            private readonly Dictionary<int, List<WorkItemUpdate>> _updates = new();

            public List<int> FetchedWorkItemIds { get; } = [];

            public List<int> FetchedBatchSizes { get; } = [];

            public void SetWorkItemUpdates(int id, List<WorkItemUpdate> updates) => _updates[id] = updates;

            public string? LastCapturedQuery { get; private set; }

            public Microsoft.VisualStudio.Services.WebApi.Patch.Json.JsonPatchDocument? LastCapturedPatchDocument { get; private set; }

            public List<(int WorkItemId, DevOpsJsonPatchDocument Document)> CapturedPatches { get; } = [];

            public bool CancelQuery { get; set; }

            public bool CancelBulkFetch { get; set; }
            public bool FailRelationUpdate { get; set; }
            public bool AddRelationBeforeFailure { get; set; }

            public int UpdateCount { get; private set; }

            public Action? BeforeUpdate { get; set; }

            public TestWorkItemClient() : base(new Uri("https://dev.azure.com/test"), null)
            {
            }

            public void AddWorkItemToQuery(WorkItem workItem)
            {
                _queryWorkItems.Add(workItem);
            }

            public void AddWorkItem(WorkItem workItem)
            {
                if (workItem.Id.HasValue)
                {
                    _workItems[workItem.Id.Value] = workItem;
                }
            }

            public override Task<WorkItemQueryResult> QueryByWiqlAsync(
                Wiql wiql,
                string? project = null,
                bool? timePrecision = null,
                int? top = null,
                object? userState = null,
                CancellationToken cancellationToken = default)
            {
                LastCapturedQuery = wiql?.Query;
                if (CancelQuery)
                {
                    return Task.FromCanceled<WorkItemQueryResult>(new CancellationToken(canceled: true));
                }
                var result = new WorkItemQueryResult
                {
                    WorkItems = _queryWorkItems.Select(wi => new WorkItemReference { Id = wi.Id ?? 0 }).ToList()
                };
                return Task.FromResult(result);
            }


            public override Task<WorkItemQueryResult> QueryByWiqlAsync(
                Wiql wiql,
                bool? timePrecision = null,
                int? top = null,
                object? userState = null,
                CancellationToken cancellationToken = default)
            {
                LastCapturedQuery = wiql?.Query;
                if (CancelQuery)
                {
                    return Task.FromCanceled<WorkItemQueryResult>(new CancellationToken(canceled: true));
                }
                var result = new WorkItemQueryResult
                {
                    WorkItems = _queryWorkItems.Select(wi => new WorkItemReference { Id = wi.Id ?? 0 }).ToList()
                };
                return Task.FromResult(result);
            }


            public override Task<List<WorkItem>> GetWorkItemsAsync(IEnumerable<int> ids, IEnumerable<string>? fields = null, DateTime? asOf = null, WorkItemExpand? expand = null, WorkItemErrorPolicy? errorPolicy = null, object? userState = null, CancellationToken cancellationToken = default(CancellationToken))
            {
                if (CancelBulkFetch)
                {
                    return Task.FromCanceled<List<WorkItem>>(new CancellationToken(canceled: true));
                }
                FetchedBatchSizes.Add(ids.Count());
                var workItems = _queryWorkItems.Where(wi => ids.Contains(wi.Id ?? 0)).ToList();
                return Task.FromResult(workItems);
            }

            public override Task<WorkItem> GetWorkItemAsync(string project, int id, IEnumerable<string>? fields = null, DateTime? asOf = null, WorkItemExpand? expand = null, object? userState = null, CancellationToken cancellationToken = default(CancellationToken))
            {
                FetchedWorkItemIds.Add(id);
                if (_workItems.TryGetValue(id, out var workItem))
                {
                    return Task.FromResult(workItem);
                }
                throw new InvalidOperationException($"Work item {id} not found");
            }


            public override Task<WorkItem> GetWorkItemAsync(
                int id,
                IEnumerable<string>? fields = null,
                DateTime? asOf = null,
                WorkItemExpand? expand = null,
                object? userState = null,
                CancellationToken cancellationToken = default)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return Task.FromCanceled<WorkItem>(cancellationToken);
                }
                FetchedWorkItemIds.Add(id);
                if (_workItems.TryGetValue(id, out var workItem))
                {
                    return Task.FromResult(workItem);
                }
                throw new InvalidOperationException($"Work item {id} not found");
            }

            public override Task<List<WorkItemUpdate>> GetUpdatesAsync(int id, int? top = null, int? skip = null,
                object? userState = null, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_updates.TryGetValue(id, out var updates))
                {
                    return Task.FromResult(new List<WorkItemUpdate>());
                }
                return Task.FromResult(updates.Skip(skip.GetValueOrDefault()).Take(top ?? int.MaxValue).ToList());
            }

            public override Task<WorkItem> UpdateWorkItemAsync(
                Microsoft.VisualStudio.Services.WebApi.Patch.Json.JsonPatchDocument document,
                int id,
                bool? validateOnly = null,
                bool? bypassRules = null,
                bool? suppressNotifications = null,
                WorkItemExpand? expand = null,
                object? userState = null,
                CancellationToken cancellationToken = default)
            {
                UpdateCount++;
                BeforeUpdate?.Invoke();
                LastCapturedPatchDocument = document;
                CapturedPatches.Add((id, document));
                _workItems.TryGetValue(id, out var workItem);
                var revisionTest = document.FirstOrDefault(operation => operation.Path == "/rev"
                    && operation.Operation == Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Test);
                if (revisionTest != null)
                {
                    if (workItem == null || workItem.Rev != (int)revisionTest.Value)
                    {
                        throw new InvalidOperationException("Work item revision conflict.");
                    }
                }
                if (workItem != null)
                {
                    foreach (var operation in document.Where(operation => operation.Operation == Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Add
                        && operation.Path.StartsWith("/fields/", StringComparison.Ordinal)))
                    {
                        workItem.Fields[operation.Path["/fields/".Length..]] = operation.Value;
                    }
                    workItem.Rev++;
                }
                foreach (var operation in document.Where(operation => operation.Path == "/relations/-"))
                {
                    if (workItem != null && (!FailRelationUpdate || AddRelationBeforeFailure))
                    {
                        workItem.Relations ??= new List<WorkItemRelation>();
                        workItem.Relations.Add((WorkItemRelation)operation.Value);
                    }
                    if (FailRelationUpdate)
                    {
                        FailRelationUpdate = false;
                        throw new VssServiceException("Relation update failed");
                    }
                }
                return Task.FromResult(workItem ?? new WorkItem { Id = id });
            }

        }

        #endregion
    }
}
