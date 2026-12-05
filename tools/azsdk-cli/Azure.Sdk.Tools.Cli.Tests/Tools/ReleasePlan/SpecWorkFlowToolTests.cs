using System.CommandLine;
using Azure.Sdk.Tools.Cli.Helpers;
using Azure.Sdk.Tools.Cli.Models;
using Azure.Sdk.Tools.Cli.Models.AzureDevOps;
using Azure.Sdk.Tools.Cli.Services;
using Azure.Sdk.Tools.Cli.Tests.Mocks.Services;
using Azure.Sdk.Tools.Cli.Tests.TestHelpers;
using Azure.Sdk.Tools.Cli.Tools.ReleasePlan;
using Microsoft.Extensions.Logging;
using Microsoft.TeamFoundation.Build.WebApi;
using Moq;
using Octokit;

namespace Azure.Sdk.Tools.Cli.Tests.Tools.ReleasePlan
{
    [TestFixture]
    internal class SpecWorkflowToolTests
    {
        private const string SpecCommit = "0123456789abcdef0123456789abcdef01234567";
        private const string PreviousGenerationPipelineUrl = "https://dev.azure.com/azure-sdk/internal/_build/results?buildId=99";
        private MockDevOpsService mockDevOpsService;
        private Mock<IGitHubService> mockGitHubService;
        private Mock<ITypeSpecHelper> mockTypeSpecHelper;
        private ILogger<SpecWorkflowTool> logger;
        private SpecWorkflowTool specWorkflowTool;
        private IInputSanitizer inputSanitizer;

        [SetUp]
        public void Setup()
        {
            mockDevOpsService = new MockDevOpsService();
            mockGitHubService = new Mock<IGitHubService>();
            mockTypeSpecHelper = new Mock<ITypeSpecHelper>();
            logger = new TestLogger<SpecWorkflowTool>();
            inputSanitizer = new InputSanitizer();

            mockTypeSpecHelper.Setup(x => x.IsRepoPathForPublicSpecRepoAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            mockTypeSpecHelper.Setup(x => x.IsTypeSpecProjectForMgmtPlane(It.IsAny<string>()))
                .Returns(true);

            specWorkflowTool = new SpecWorkflowTool(
                mockGitHubService.Object,
                mockDevOpsService,
                mockTypeSpecHelper.Object,
                logger,
                inputSanitizer
            );
        }

        [TestCase(nameof(SpecWorkflowTool.RunGenerateSdkAsync), "generate-sdk", "--typespec-project test --release-type stable --language .NET --workitem-id 456")]
        [TestCase(nameof(SpecWorkflowTool.GetSDKPullRequestDetails), "get-sdk-pr", "--language .NET --workitem-id 456 --pipeline-run 100")]
        public void ProvisioningSelector_IsOptionalInCliAndMcp(string methodName, string commandName, string arguments)
        {
            var command = specWorkflowTool.GetCommandInstances().Single(c => c.Name == commandName);
            var option = command.Options.OfType<Option<bool>>().Single(o => o.Name == "--is-provisioning");
            var normal = command.Parse(arguments);
            var provisioning = command.Parse(arguments + " --is-provisioning");
            Assert.That(normal.Errors, Is.Empty);
            Assert.That(provisioning.Errors, Is.Empty);
            Assert.That(normal.GetValue(option), Is.False);
            Assert.That(provisioning.GetValue(option), Is.True);

            var method = typeof(SpecWorkflowTool).GetMethod(methodName)!;
            var schema = ModelContextProtocol.Server.McpServerTool.Create(method, _ => specWorkflowTool).ProtocolTool.InputSchema;
            Assert.That(schema.GetProperty("properties").GetProperty("isProvisioning").GetProperty("type").GetString(), Is.EqualTo("boolean"));
            Assert.That(schema.GetProperty("required").EnumerateArray().Any(property => property.GetString() == "isProvisioning"), Is.False);
        }

        [TestCase(".NET")]
        public async Task ProvisioningGeneration_DoesNotUseNormalReleaseOrConflictState(string language)
        {
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 456,
                IsManagementPlane = true,
                SDKInfo =
                [
                    new SDKInfo { Language = language, PackageName = "normal-package", ReleaseStatus = "Released", SdkPullRequestUrl = "normal-pr" },
                    new SDKInfo { Language = language, IsProvisioning = true, PackageName = "provisioning-package" }
                ]
            };
            var service = SetupSdkGenerationTool(plan);
            service.Setup(x => x.RunSDKGenerationPipelineAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), language, 456, It.IsAny<string>(), It.IsAny<string?>(), true, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Build { Id = 100, Status = BuildStatus.InProgress });
            service.Setup(x => x.GetActiveReleasePlansByTypeSpecProjectPathAsync(
                It.IsAny<string>(), It.IsAny<ApiReleaseType>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([new ReleasePlanWorkItem
                {
                    WorkItemId = 999,
                    SDKInfo = [new SDKInfo { Language = language, SdkPullRequestUrl = "other-normal-pr", ReleaseStatus = "Pending" }]
                }]);

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", "stable", language,
                workItemId: 456, isProvisioning: true);

            Assert.That(result.ResponseError, Is.Null);
            Assert.That(result.Status, Is.EqualTo("Success"));
            service.Verify(x => x.RunSDKGenerationPipelineAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), language, 456, "", null, true, It.IsAny<CancellationToken>()), Times.Once);
            mockGitHubService.Verify(x => x.GetPullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [TestCase(".NET", false)]
        [TestCase("Python", true)]
        [TestCase("JavaScript", true)]
        public async Task ProvisioningGeneration_RejectsDataPlaneAndUnsupportedLanguage(string language, bool managementPlane)
        {
            var service = SetupSdkGenerationTool(new ReleasePlanWorkItem
            {
                WorkItemId = 456,
                IsManagementPlane = managementPlane,
                SDKInfo = [new SDKInfo { Language = language, IsProvisioning = true, PackageName = "provisioning-package" }]
            });

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", "stable", language,
                workItemId: 456, isProvisioning: true);

            Assert.That(result.ResponseError, Is.Not.Null);
            Assert.That(service.Invocations.Any(i => i.Method.Name == nameof(IDevOpsService.RunSDKGenerationPipelineAsync)), Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task GetSdkPr_SelectsNormalOrProvisioningEntry(bool isProvisioning)
        {
            SetupSdkGenerationTool(new ReleasePlanWorkItem
            {
                WorkItemId = 456,
                Status = "Finished",
                IsManagementPlane = true,
                SDKInfo =
                [
                    new SDKInfo { Language = ".NET", IsProvisioning = true, SdkPullRequestUrl = "provisioning-pr" },
                    new SDKInfo { Language = ".NET", SdkPullRequestUrl = "normal-pr" }
                ]
            });

            var result = await specWorkflowTool.GetSDKPullRequestDetails(".NET", 456, isProvisioning: isProvisioning);

            Assert.That(result.ResponseError, Is.Null);
            Assert.That(result.Details, Has.Some.Contains(isProvisioning ? "provisioning-pr" : "normal-pr"));
        }

        [TestCase(".NET", false, 7412, true)]
        [TestCase("JavaScript", false, 7422, true)]
        [TestCase("Python", false, 7423, true)]
        [TestCase("Java", false, 7421, true)]
        [TestCase("Go", false, 7426, true)]
        [TestCase(".NET", true, 8473, true)]
        [TestCase("JavaScript", true, 8472, false)]
        [TestCase(".NET", false, 8473, false)]
        [TestCase("JavaScript", false, 8472, false)]
        [TestCase(".NET", true, 7412, false)]
        [TestCase(".NET", false, 7422, false)]
        [TestCase(".NET", true, 8472, false)]
        [TestCase(".NET", false, 0, false)]
        public async Task GetSdkPr_VerifiesPipelineLanguageAndKindBeforeLinking(string language, bool isProvisioning, int pipelineId, bool expectedSuccess)
        {
            var service = SetupSdkGenerationTool(new ReleasePlanWorkItem { WorkItemId = 456, IsManagementPlane = true });
            service.Setup(x => x.GetPipelineRunAsync(100, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Build { Id = 100, Definition = pipelineId == 0 ? null : new DefinitionReference { Id = pipelineId }, Status = BuildStatus.Completed, Result = BuildResult.Succeeded });
            service.Setup(x => x.GetSDKPullRequestFromPipelineRunAsync(100, language, 456, It.IsAny<CancellationToken>()))
                .ReturnsAsync("normal-pr");
            service.Setup(x => x.GetSDKPullRequestFromPipelineRunAsync(100, language, 456, true, It.IsAny<CancellationToken>()))
                .ReturnsAsync("provisioning-pr");

            var result = await specWorkflowTool.GetSDKPullRequestDetails(language, 456, 100, isProvisioning: isProvisioning);

            Assert.That(result.ResponseError == null, Is.EqualTo(expectedSuccess));
            Assert.That(service.Invocations.Count(i => i.Method.Name == nameof(IDevOpsService.GetSDKPullRequestFromPipelineRunAsync)),
                Is.EqualTo(expectedSuccess ? 1 : 0));
            if (expectedSuccess)
            {
                Assert.That(result.Details, Has.Some.Contains(isProvisioning ? "provisioning-pr" : "normal-pr"));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task GenerateSdk_RejectsFinishedPlanBeforeQueueing(bool isProvisioning)
        {
            var service = SetupSdkGenerationTool(new ReleasePlanWorkItem
            {
                WorkItemId = 456,
                Status = "finished",
                IsManagementPlane = true,
                SDKInfo = [new SDKInfo { Language = ".NET", IsProvisioning = isProvisioning, PackageName = "package", ReleaseStatus = "Released" }]
            });

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", "stable", ".NET",
                workItemId: 456, isProvisioning: isProvisioning);

            Assert.That(result.Status, Is.EqualTo("Failed"));
            Assert.That(result.ResponseErrors, Has.Some.Contains("Finished"));
            Assert.That(service.Invocations.Any(i => i.Method.Name == nameof(IDevOpsService.RunSDKGenerationPipelineAsync)), Is.False);
        }

        [Test]
        public async Task GenerateSDK_WhenPackageNameEmpty()
        {
            var releasePlan = new ReleasePlanWorkItem
            {
                SDKInfo = new List<SDKInfo>
                {
                    new SDKInfo
                    {
                        Language = "python",
                        PackageName = ""
                    }
                }
            };

            mockDevOpsService.ConfiguredReleasePlanForWorkItem = releasePlan;

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                typespecProjectRoot: "valid/path",
                apiVersion: "2023-01-01",
                sdkReleaseType: "beta",
                language: "python",
                pullRequestNumber: 123,
                workItemId: 456
            );

            Assert.That(result.ToString(), Does.Contain("does not have a package name specified for python"));
        }

        [Test]
        public async Task GenerateSDK_WhenLanguageNotInReleasePlan()
        {
            // Test 1: Different language than requested
            var releasePlan = new ReleasePlanWorkItem
            {
                SDKInfo = new List<SDKInfo>
                {
                    new SDKInfo
                    {
                        Language = "java", // Different language than requested
                        PackageName = "com.azure.test"
                    }
                }
            };

            mockDevOpsService.ConfiguredReleasePlanForWorkItem = releasePlan;

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                typespecProjectRoot: "valid/path",
                apiVersion: "2023-01-01",
                sdkReleaseType: "beta",
                language: "python", // Requesting python but release plan has java
                pullRequestNumber: 123,
                workItemId: 456
            );

            Assert.That(result.ToString(), Does.Contain("does not have a language specified"));

            // Test 2: Empty language
            var releasePlanWithEmptyLanguage = new ReleasePlanWorkItem
            {
                SDKInfo = new List<SDKInfo>
                {
                    new SDKInfo
                    {
                        Language = "", // Empty language
                        PackageName = "some-package"
                    }
                }
            };

            mockDevOpsService.ConfiguredReleasePlanForWorkItem = releasePlanWithEmptyLanguage;

            var resultEmptyLanguage = await specWorkflowTool.RunGenerateSdkAsync(
                typespecProjectRoot: "valid/path",
                apiVersion: "2023-01-01",
                sdkReleaseType: "beta",
                language: "python",
                pullRequestNumber: 123,
                workItemId: 456
            );

            Assert.That(resultEmptyLanguage.ToString(), Does.Contain("does not have a language specified"));
        }

        [Test]
        public async Task GenerateSDK_WhenSDKInfoListIsEmpty()
        {
            var releasePlan = new ReleasePlanWorkItem
            {
                SDKInfo = new List<SDKInfo>() // Empty list - no SDK info at all
            };

            mockDevOpsService.ConfiguredReleasePlanForWorkItem = releasePlan;

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                typespecProjectRoot: "valid/path",
                apiVersion: "2023-01-01",
                sdkReleaseType: "beta",
                language: "python",
                pullRequestNumber: 123,
                workItemId: 456
            );

            Assert.That(result.ToString(), Does.Contain("SDK details are not present in the release plan"));
        }

        [Test]
        public async Task GenerateSdk_Uses_WorkItemApi()
        {
            // Test 1: Different language than requested
            var releasePlan = new ReleasePlanWorkItem
            {
                SDKInfo = new List<SDKInfo>
                {
                    new SDKInfo
                    {
                        Language = "Java", // Different language than requested
                        PackageName = "com.azure.test"
                    }
                }
            };

            mockDevOpsService.ConfiguredReleasePlanForWorkItem = releasePlan;
            mockDevOpsService.ConfiguredRunSDKGenerationPipeline = new Build()
            {
                Id = 100,
                Status = BuildStatus.InProgress,
            };

            mockTypeSpecHelper.Setup(x => x.GetTypeSpecProjectRelativePath(It.IsAny<string>()))
                .Returns("specification/testcontoso/Contoso.Management");
            mockTypeSpecHelper.Setup(x => x.IsValidTypeSpecProjectPath(It.IsAny<string>()))
                .Returns(true);
            var labels = new List<Label>
            {
               new Label(1, "", SpecWorkflowTool.ARM_SIGN_OFF_LABEL, "", "", "", false)
            };
            mockGitHubService.Setup(x => x.GetPullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(
                new Octokit.PullRequest(123, null, null, null, null, null, null, null, 123, ItemState.Open, null, null, DateTimeOffset.Now, DateTimeOffset.Now, DateTimeOffset.Now, null, null, null, null, null, null, false, null, null, null, null, 0, 1, 1, 1, 1, null, false, null, null, null, labels, null));

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                typespecProjectRoot: "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                apiVersion: "2023-01-01",
                sdkReleaseType: "beta",
                language: "Java",
                pullRequestNumber: 123,
                workItemId: 456
            );

            Assert.That(result.TypeSpecProject, Is.EqualTo("specification/testcontoso/Contoso.Management"));
            Assert.That(result.ToString(), Does.Contain("Azure DevOps pipeline https://dev.azure.com/azure-sdk/internal/_build/results?buildId=100 has been initiated to generate the SDK. Build ID is 100"));
        }

        [TestCase("Java", "Java", "Released", false, "Completed")]
        [TestCase("Java", "Java", "Released", true, "Completed")]
        [TestCase("java", "java", "RELEASED", false, "Completed")]
        [TestCase("Python", "Python", "released", false, "Completed")]
        [TestCase("typescript", "JavaScript", "Released", false, "Completed")]
        [TestCase("dotnet", ".NET", "Released", false, "Completed")]
        [TestCase("csharp", ".net", "Released", false, "Completed")]
        [TestCase("Go", "Go", "Released", false, "")]
        [TestCase("Java", "Java", "Released", true, "In progress")]
        [TestCase("Java", "Java", "Released", true, "Pending")]
        public async Task GenerateSDK_WhenRequestedSdkAlreadyReleased_SkipsNewRun(
            string language, string releasePlanLanguage, string releaseStatus, bool hasSdkPullRequest, string generationStatus)
        {
            var releasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 456,
                ReleasePlanId = 1234,
                SDKInfo =
                [
                    new SDKInfo
                    {
                        Language = releasePlanLanguage,
                        PackageName = "azure-test",
                        ReleaseStatus = releaseStatus,
                        GenerationStatus = generationStatus,
                        GenerationPipelineUrl = PreviousGenerationPipelineUrl,
                        SdkPullRequestUrl = hasSdkPullRequest ? "https://github.com/Azure/azure-sdk-for-java/pull/456" : ""
                    }
                ]
            };
            var devOpsService = SetupSdkGenerationTool(releasePlan);

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                typespecProjectRoot: "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                apiVersion: "2023-01-01",
                sdkReleaseType: "beta",
                language: language,
                pullRequestNumber: hasSdkPullRequest ? 123 : 0,
                workItemId: 1234
            );

            Assert.Multiple(() =>
            {
                Assert.That(result.Status, Is.EqualTo("Success"));
                Assert.That(result.ExitCode, Is.Zero);
                Assert.That(result.ResponseErrors, Is.Empty);
                Assert.That(result.Language, Is.EqualTo(SdkLanguageHelpers.GetSdkLanguage(language)));
                Assert.That(result.Details, Has.Some.Contains("has already been released for release plan work item 456"));
                Assert.That(result.Details, Has.Some.Contains("A new SDK generation run was not triggered"));
            });
            devOpsService.Verify(x => x.RunSDKGenerationPipelineAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
            devOpsService.Verify(x => x.GetActiveReleasePlansByTypeSpecProjectPathAsync(
                It.IsAny<string>(), It.IsAny<ApiReleaseType>(), It.IsAny<CancellationToken>()), Times.Never);
            devOpsService.Verify(x => x.GetPipelineRunAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
            mockGitHubService.VerifyNoOtherCalls();
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("Not started")]
        [TestCase("In progress")]
        [TestCase("Pending")]
        [TestCase("Failed")]
        public async Task GenerateSDK_WhenOnlyAnotherLanguageIsReleased_AllowsGeneration(string? releaseStatus)
        {
            var releasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 456,
                SDKInfo =
                [
                    new SDKInfo
                    {
                        Language = "Python",
                        PackageName = "azure-test-python",
                        ReleaseStatus = "Released"
                    },
                    new SDKInfo
                    {
                        Language = "Java",
                        PackageName = "azure-test",
                        ReleaseStatus = releaseStatus!,
                        GenerationStatus = "Completed"
                    }
                ]
            };
            var devOpsService = SetupSdkGenerationTool(releasePlan);

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                typespecProjectRoot: "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                apiVersion: "2023-01-01",
                sdkReleaseType: "beta",
                language: "Java",
                workItemId: 456
            );

            Assert.That(result.Status, Is.EqualTo("Success"));
            Assert.That(result.ResponseErrors, Is.Empty);
            Assert.That(result.Details, Has.Some.Contains("has been initiated to generate the SDK"));
            devOpsService.Verify(x => x.RunSDKGenerationPipelineAsync(
                "main", "specification/testcontoso/Contoso.Management", "2023-01-01", "beta",
                "Java", 456, "", null, It.IsAny<CancellationToken>()), Times.Once);
        }

        [Test, Combinatorial]
        public async Task GenerateSDK_WhenPending_SkipsNewRunWithoutLookingUpPipeline(
            [Values("Pending", "PENDING", "pending")] string generationStatus,
            [Values(null, "", " \t", "not-a-url", PreviousGenerationPipelineUrl)] string? pipelineUrl)
        {
            var devOpsService = SetupSdkGenerationToolWithPipeline(generationStatus, pipelineUrl);

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", "beta", "Java", workItemId: 456);

            Assert.That(result.Status, Is.EqualTo("Success"));
            Assert.That(result.ResponseErrors, Is.Empty);
            Assert.That(result.Details, Has.Some.Contains("Pending"));
            Assert.That(result.Details, Has.Some.Contains("was not triggered to avoid duplicate generation"));
            devOpsService.Verify(x => x.GetPipelineRunAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
            devOpsService.Verify(x => x.RunSDKGenerationPipelineAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Test, Combinatorial]
        public async Task GenerateSDK_WhenInProgressAndPreviousPipelineIsActive_SkipsNewRun(
            [Values("In progress", "IN PROGRESS")] string generationStatus,
            [Values(BuildStatus.NotStarted, BuildStatus.InProgress, BuildStatus.Postponed, BuildStatus.Cancelling)] BuildStatus pipelineStatus)
        {
            var devOpsService = SetupSdkGenerationToolWithPipeline(generationStatus);
            devOpsService.Setup(x => x.GetPipelineRunAsync(99, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Build { Id = 99, Status = pipelineStatus });

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                typespecProjectRoot: "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                apiVersion: "2023-01-01",
                sdkReleaseType: "beta",
                language: "Java",
                workItemId: 456
            );

            Assert.That(result.Status, Is.EqualTo("Success"));
            Assert.That(result.ToString(), Does.Contain("was not triggered to avoid duplicate generation"));
            Assert.That(result.ToString(), Does.Contain(PreviousGenerationPipelineUrl));
            devOpsService.Verify(x => x.GetPipelineRunAsync(99, It.IsAny<CancellationToken>()), Times.Once);
            devOpsService.Verify(x => x.RunSDKGenerationPipelineAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
            mockGitHubService.VerifyNoOtherCalls();
        }

        [Test, Combinatorial]
        public async Task GenerateSDK_WhenInProgressHasNoPipelineUrl_RetriesGeneration(
            [Values("In progress", "IN PROGRESS")] string generationStatus,
            [Values(null, "", " \t")] string? pipelineUrl)
        {
            var devOpsService = SetupSdkGenerationToolWithPipeline(generationStatus, pipelineUrl);

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                typespecProjectRoot: "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                apiVersion: "2023-01-01",
                sdkReleaseType: "beta",
                language: "Java",
                workItemId: 456
            );

            Assert.That(result.Status, Is.EqualTo("Success"));
            Assert.That(result.Details, Has.Some.Contains("has been initiated to generate the SDK"));
            devOpsService.Verify(x => x.GetPipelineRunAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
            devOpsService.Verify(x => x.RunSDKGenerationPipelineAsync(
                "main", "specification/testcontoso/Contoso.Management", "2023-01-01", "beta",
                "Java", 456, "", null, It.IsAny<CancellationToken>()), Times.Once);
        }

        [Test, Combinatorial]
        public async Task GenerateSDK_WhenInProgressAndPreviousPipelineCompleted_AllowsGeneration(
            [Values("In progress", "IN PROGRESS")] string generationStatus,
            [Values(BuildResult.Succeeded, BuildResult.PartiallySucceeded, BuildResult.Failed, BuildResult.Canceled)] BuildResult pipelineResult)
        {
            var devOpsService = SetupSdkGenerationToolWithPipeline(generationStatus);
            devOpsService.Setup(x => x.GetPipelineRunAsync(99, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Build { Id = 99, Status = BuildStatus.Completed, Result = pipelineResult });

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", "beta", "Java",
                workItemId: 456, apiVersion: "2023-01-01");

            Assert.That(result.Status, Is.EqualTo("Success"));
            Assert.That(result.Details, Has.Some.Contains("has been initiated to generate the SDK"));
            devOpsService.Verify(x => x.GetPipelineRunAsync(99, It.IsAny<CancellationToken>()), Times.Once);
            devOpsService.Verify(x => x.RunSDKGenerationPipelineAsync(
                "main", "specification/testcontoso/Contoso.Management", "2023-01-01", "beta",
                "Java", 456, "", null, It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestCase("https://dev.azure.com/azure-sdk/internal/_build/results?buildId=99&view=results")]
        [TestCase("https://dev.azure.com/azure-sdk/internal/_build/results?view=results&buildId=99")]
        public async Task GenerateSDK_WhenPipelineLinkHasOtherQueryParameters_ChecksCorrectBuild(string pipelineUrl)
        {
            var devOpsService = SetupSdkGenerationToolWithPipeline("In progress", pipelineUrl);
            devOpsService.Setup(x => x.GetPipelineRunAsync(99, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Build { Id = 99, Status = BuildStatus.Completed });

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", "beta", "Java", workItemId: 456);

            Assert.That(result.Status, Is.EqualTo("Success"));
            Assert.That(result.Details, Has.Some.Contains("has been initiated to generate the SDK"));
            devOpsService.Verify(x => x.GetPipelineRunAsync(99, It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestCase("not-a-url")]
        [TestCase("https://dev.azure.com/azure-sdk/internal/_build/results")]
        [TestCase("https://dev.azure.com/azure-sdk/internal/_build/results?buildId=0")]
        [TestCase("https://dev.azure.com/azure-sdk/internal/_build/results?buildId=-1")]
        [TestCase("https://dev.azure.com/azure-sdk/internal/_build/results?buildId=2147483648")]
        [TestCase("https://dev.azure.com/azure-sdk/internal/_build/results?buildId=99&buildId=100")]
        [TestCase("https://dev.azure.com/another-org/internal/_build/results?buildId=99")]
        [TestCase("https://dev.azure.com/azure-sdk/public/_build/results?buildId=99")]
        public async Task GenerateSDK_WhenInProgressPipelineLinkIsInvalid_AllowsGeneration(string pipelineUrl)
        {
            var devOpsService = SetupSdkGenerationToolWithPipeline("In progress", pipelineUrl);

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", "beta", "Java", workItemId: 456);

            Assert.That(result.Status, Is.EqualTo("Success"));
            Assert.That(result.ResponseErrors, Is.Empty);
            Assert.That(result.Details, Has.Some.Contains("has been initiated to generate the SDK"));
            devOpsService.Verify(x => x.GetPipelineRunAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
            devOpsService.Verify(x => x.RunSDKGenerationPipelineAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                "Java", 456, It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestCase(null)]
        [TestCase(BuildStatus.None)]
        [TestCase(BuildStatus.All)]
        [TestCase((BuildStatus)1024)]
        public async Task GenerateSDK_WhenInProgressPipelineStatusIsUnknown_AllowsGeneration(BuildStatus? status)
        {
            var devOpsService = SetupSdkGenerationToolWithPipeline("In progress");
            devOpsService.Setup(x => x.GetPipelineRunAsync(99, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Build { Id = 99, Status = status });

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", "beta", "Java", workItemId: 456);

            Assert.That(result.Status, Is.EqualTo("Success"));
            Assert.That(result.ResponseErrors, Is.Empty);
            Assert.That(result.Details, Has.Some.Contains("has been initiated to generate the SDK"));
            devOpsService.Verify(x => x.GetPipelineRunAsync(99, It.IsAny<CancellationToken>()), Times.Once);
            devOpsService.Verify(x => x.RunSDKGenerationPipelineAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                "Java", 456, It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task GenerateSDK_WhenInProgressPipelineIsMissingOrMismatched_AllowsGeneration(bool isMissing)
        {
            var devOpsService = SetupSdkGenerationToolWithPipeline("In progress");
            devOpsService.Setup(x => x.GetPipelineRunAsync(99, It.IsAny<CancellationToken>()))
                .ReturnsAsync(isMissing ? null! : new Build { Id = 98, Status = BuildStatus.InProgress });

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", "beta", "Java", workItemId: 456);

            Assert.That(result.Status, Is.EqualTo("Success"));
            Assert.That(result.ResponseErrors, Is.Empty);
            Assert.That(result.Details, Has.Some.Contains("has been initiated to generate the SDK"));
            devOpsService.Verify(x => x.GetPipelineRunAsync(99, It.IsAny<CancellationToken>()), Times.Once);
            devOpsService.Verify(x => x.RunSDKGenerationPipelineAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                "Java", 456, It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestCase("archived")]
        [TestCase("inaccessible")]
        [TestCase("timeout")]
        public async Task GenerateSDK_WhenInProgressPipelineLookupFails_AllowsGeneration(string failureKind)
        {
            var devOpsService = SetupSdkGenerationToolWithPipeline("In progress");
            Exception failure = failureKind switch
            {
                "archived" => new HttpRequestException("Build has been archived", null, System.Net.HttpStatusCode.NotFound),
                "inaccessible" => new HttpRequestException("Build is not accessible", null, System.Net.HttpStatusCode.Forbidden),
                _ => new TaskCanceledException("Lookup timed out")
            };
            devOpsService.Setup(x => x.GetPipelineRunAsync(99, It.IsAny<CancellationToken>()))
                .ThrowsAsync(failure);

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", "beta", "Java", workItemId: 456);

            Assert.That(result.Status, Is.EqualTo("Success"));
            Assert.That(result.ResponseErrors, Is.Empty);
            Assert.That(result.Details, Has.Some.Contains("has been initiated to generate the SDK"));
            devOpsService.Verify(x => x.GetPipelineRunAsync(99, It.IsAny<CancellationToken>()), Times.Once);
            devOpsService.Verify(x => x.RunSDKGenerationPipelineAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                "Java", 456, It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("Not applicable")]
        [TestCase("not applicable")]
        [TestCase("Completed")]
        [TestCase("Failed")]
        public async Task GenerateSDK_WhenStatusIsNotPendingOrInProgress_DoesNotCheckOldPipeline(string? generationStatus)
        {
            var devOpsService = SetupSdkGenerationToolWithPipeline(generationStatus!);

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", "beta", "Java", workItemId: 456);

            Assert.That(result.Status, Is.EqualTo("Success"));
            Assert.That(result.ResponseErrors, Is.Empty);
            Assert.That(result.Details, Has.Some.Contains("has been initiated to generate the SDK"));
            devOpsService.Verify(x => x.GetPipelineRunAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
            devOpsService.Verify(x => x.RunSDKGenerationPipelineAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                "Java", 456, It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Test]
        public async Task GenerateSDK_WhenPipelineLookupIsCanceled_DoesNotQueue()
        {
            var devOpsService = SetupSdkGenerationToolWithPipeline("In progress");
            using var cancellation = new CancellationTokenSource();
            var lookup = new TaskCompletionSource<Build>(TaskCreationOptions.RunContinuationsAsynchronously);
            devOpsService.Setup(x => x.GetPipelineRunAsync(99, cancellation.Token)).Returns(lookup.Task);

            var generation = specWorkflowTool.RunGenerateSdkAsync(
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", "beta", "Java",
                workItemId: 456, ct: cancellation.Token);
            cancellation.Cancel();

            try
            {
                Assert.CatchAsync<OperationCanceledException>(async () => await generation.WaitAsync(TimeSpan.FromSeconds(5)));
                devOpsService.Verify(x => x.GetPipelineRunAsync(99, cancellation.Token), Times.Once);
                devOpsService.Verify(x => x.RunSDKGenerationPipelineAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
            }
            finally
            {
                lookup.TrySetResult(new Build { Id = 99, Status = BuildStatus.Completed });
                await generation.ContinueWith(_ => { });
            }
        }

        [Test]
        public async Task GenerateSDK_WhenAllLanguagesAreNotApplicable_AllowsEachLanguage()
        {
            string[] languages = [".NET", "Java", "JavaScript", "Go", "Python"];
            var releasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 456,
                SDKInfo = languages.Select(language => new SDKInfo
                {
                    Language = language,
                    PackageName = "azure-test",
                    GenerationStatus = "Not applicable"
                }).ToList()
            };
            var devOpsService = SetupSdkGenerationTool(releasePlan);

            foreach (var language in languages)
            {
                var result = await specWorkflowTool.RunGenerateSdkAsync(
                    "TypeSpecTestData/specification/testcontoso/Contoso.Management", "beta", language,
                    workItemId: 456, apiVersion: "2023-01-01");

                Assert.That(result.Status, Is.EqualTo("Success"));
                Assert.That(result.Details, Has.Some.Contains("has been initiated to generate the SDK"));
                devOpsService.Verify(x => x.RunSDKGenerationPipelineAsync(
                    "main", "specification/testcontoso/Contoso.Management", "2023-01-01", "beta",
                    language, 456, "", null, It.IsAny<CancellationToken>()), Times.Once);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task GenerateSDK_WhenPreviousPipelineIsFinishedOrMissing_StillChecksConflictingReleasePlans(bool lookupFails)
        {
            var devOpsService = SetupSdkGenerationToolWithPipeline("In progress");
            if (lookupFails)
            {
                devOpsService.Setup(x => x.GetPipelineRunAsync(99, It.IsAny<CancellationToken>()))
                    .ThrowsAsync(new HttpRequestException("Build has been archived", null, System.Net.HttpStatusCode.NotFound));
            }
            else
            {
                devOpsService.Setup(x => x.GetPipelineRunAsync(99, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new Build { Id = 99, Status = BuildStatus.Completed });
            }
            devOpsService.Setup(x => x.GetActiveReleasePlansByTypeSpecProjectPathAsync(
                It.IsAny<string>(), It.IsAny<ApiReleaseType>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(
                [
                    new ReleasePlanWorkItem
                    {
                        WorkItemId = 999,
                        SDKInfo =
                        [
                            new SDKInfo
                            {
                                Language = "Java",
                                SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-java/pull/123"
                            }
                        ]
                    }
                ]);

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", "beta", "Java", workItemId: 456);

            Assert.That(result.Status, Is.EqualTo("Failed"));
            Assert.That(result.ToString(), Does.Contain("Another active release plan"));
            devOpsService.Verify(x => x.GetPipelineRunAsync(99, It.IsAny<CancellationToken>()), Times.Once);
            devOpsService.Verify(x => x.RunSDKGenerationPipelineAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Test]
        public async Task GenerateSDK_WhenAnotherActiveReleasePlanHasSdkPullRequest_BlocksGeneration()
        {
            mockTypeSpecHelper.Setup(x => x.GetTypeSpecProjectRelativePath(It.IsAny<string>()))
                .Returns("specification/testcontoso/Contoso.Management");
            mockTypeSpecHelper.Setup(x => x.IsValidTypeSpecProjectPath(It.IsAny<string>()))
                .Returns(true);

            mockDevOpsService.ConfiguredRunSDKGenerationPipeline = new Build()
            {
                Id = 100,
                Status = BuildStatus.InProgress,
            };

            var releasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 456,
                SDKInfo = new List<SDKInfo>
                {
                    new SDKInfo
                    {
                        Language = "Java",
                        PackageName = "azure-test"
                    }
                }
            };
            mockDevOpsService.ConfiguredReleasePlanForWorkItem = releasePlan;

            // Another active release plan for the same TypeSpec project that already has an SDK pull request.
            mockDevOpsService.ConfiguredActiveReleasePlansForTypeSpecPath = new List<ReleasePlanWorkItem>
            {
                releasePlan,
                new ReleasePlanWorkItem
                {
                    WorkItemId = 999,
                    ReleasePlanId = 999,
                    SDKInfo = new List<SDKInfo>
                    {
                        new SDKInfo
                        {
                            Language = "Java",
                            PackageName = "azure-test",
                            SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-java/pull/123",
                            ReleaseStatus = "In progress"
                        }
                    }
                }
            };

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                typespecProjectRoot: "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                apiVersion: "2023-01-01",
                sdkReleaseType: "beta",
                language: "Java",
                workItemId: 456
            );

            Assert.That(result.Status, Is.EqualTo("Failed"));
            Assert.That(result.ToString(), Does.Contain("Another active release plan"));
            Assert.That(result.ToString(), Does.Contain("999"));
            Assert.That(result.ToString(), Does.Not.Contain("has been initiated to generate the SDK"));
        }

        [Test]
        public async Task GenerateSDK_WhenAnotherReleasePlanSdkPullRequestIsReleased_AllowsGeneration()
        {
            mockTypeSpecHelper.Setup(x => x.GetTypeSpecProjectRelativePath(It.IsAny<string>()))
                .Returns("specification/testcontoso/Contoso.Management");
            mockTypeSpecHelper.Setup(x => x.IsValidTypeSpecProjectPath(It.IsAny<string>()))
                .Returns(true);

            mockDevOpsService.ConfiguredRunSDKGenerationPipeline = new Build()
            {
                Id = 100,
                Status = BuildStatus.InProgress,
            };

            var releasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 456,
                SDKInfo = new List<SDKInfo>
                {
                    new SDKInfo
                    {
                        Language = "Java",
                        PackageName = "azure-test"
                    }
                }
            };
            mockDevOpsService.ConfiguredReleasePlanForWorkItem = releasePlan;

            // Another active release plan whose SDK pull request has already been released should not block generation.
            mockDevOpsService.ConfiguredActiveReleasePlansForTypeSpecPath = new List<ReleasePlanWorkItem>
            {
                releasePlan,
                new ReleasePlanWorkItem
                {
                    WorkItemId = 999,
                    ReleasePlanId = 999,
                    SDKInfo = new List<SDKInfo>
                    {
                        new SDKInfo
                        {
                            Language = "Java",
                            PackageName = "azure-test",
                            SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-java/pull/123",
                            ReleaseStatus = "Released"
                        }
                    }
                }
            };

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                typespecProjectRoot: "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                apiVersion: "2023-01-01",
                sdkReleaseType: "beta",
                language: "Java",
                workItemId: 456
            );

            Assert.That(result.Status, Is.EqualTo("Success"));
            Assert.That(result.ToString(), Does.Contain("has been initiated to generate the SDK"));
        }

        [Test]
        public async Task GenerateSDK_WhenCurrentReleasePlanHasSdkPullRequestForSameLanguage_AllowsRegeneration()
        {
            mockTypeSpecHelper.Setup(x => x.GetTypeSpecProjectRelativePath(It.IsAny<string>()))
                .Returns("specification/testcontoso/Contoso.Management");
            mockTypeSpecHelper.Setup(x => x.IsValidTypeSpecProjectPath(It.IsAny<string>()))
                .Returns(true);

            mockDevOpsService.ConfiguredRunSDKGenerationPipeline = new Build()
            {
                Id = 100,
                Status = BuildStatus.InProgress,
            };

            // Current release plan already has an SDK pull request for the requested language (regeneration scenario).
            var releasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 456,
                SDKInfo = new List<SDKInfo>
                {
                    new SDKInfo
                    {
                        Language = "Java",
                        PackageName = "azure-test",
                        SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-java/pull/456"
                    }
                }
            };
            mockDevOpsService.ConfiguredReleasePlanForWorkItem = releasePlan;

            // Another active release plan with an unreleased SDK pull request also exists, but regeneration of the
            // current release plan should still be allowed because it already has its own SDK pull request.
            mockDevOpsService.ConfiguredActiveReleasePlansForTypeSpecPath = new List<ReleasePlanWorkItem>
            {
                releasePlan,
                new ReleasePlanWorkItem
                {
                    WorkItemId = 999,
                    ReleasePlanId = 999,
                    SDKInfo = new List<SDKInfo>
                    {
                        new SDKInfo
                        {
                            Language = "Java",
                            PackageName = "azure-test",
                            SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-java/pull/123",
                            ReleaseStatus = "In progress"
                        }
                    }
                }
            };

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                typespecProjectRoot: "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                apiVersion: "2023-01-01",
                sdkReleaseType: "beta",
                language: "Java",
                workItemId: 456
            );

            Assert.That(result.Status, Is.EqualTo("Success"));
            Assert.That(result.ToString(), Does.Contain("has been initiated to generate the SDK"));
        }

        [Test]
        public async Task GenerateSdk_Without_pr_and_workitem()
        {
            mockTypeSpecHelper.Setup(x => x.GetTypeSpecProjectRelativePath(It.IsAny<string>()))
                .Returns("specification/testcontoso/Contoso.Management");
            mockTypeSpecHelper.Setup(x => x.IsValidTypeSpecProjectPath(It.IsAny<string>()))
                .Returns(true);

            mockDevOpsService.ConfiguredRunSDKGenerationPipeline = new Build()
            {
                Id = 100,
                Status = BuildStatus.InProgress,
            };

            var releasePlan = new ReleasePlanWorkItem
            {
                SDKInfo = new List<SDKInfo>
                {
                    new SDKInfo
                    {
                        Language = "Java",
                        PackageName = "azure-test"
                    }
                }
            };
            mockDevOpsService.ConfiguredReleasePlanForWorkItem = releasePlan;

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                typespecProjectRoot: "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                apiVersion: "2023-01-01",
                sdkReleaseType: "beta",
                language: "Java",
                workItemId: 456
            );
            Assert.That(result.ToString(), Does.Contain("Azure DevOps pipeline https://dev.azure.com/azure-sdk/internal/_build/results?buildId=100 has been initiated to generate the SDK. Build ID is 100"));
        }

        [TestCase("2024-01-01-preview", "2024-01-01")]
        [TestCase("", "2024-01-01-preview")]
        [TestCase("none", "2024-01-01-preview")]
        public async Task GenerateSdk_BlocksStableSdkForPreviewApiVersion(string apiVersion, string releasePlanApiVersion)
        {
            mockTypeSpecHelper.Setup(x => x.GetTypeSpecProjectRelativePath(It.IsAny<string>()))
                .Returns("specification/testcontoso/Contoso.Management");

            mockDevOpsService.ConfiguredReleasePlanForWorkItem = new ReleasePlanWorkItem
            {
                SpecAPIVersion = releasePlanApiVersion,
                SDKInfo =
                [
                    new SDKInfo
                    {
                        Language = "Java",
                        PackageName = "azure-test"
                    }
                ]
            };

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                typespecProjectRoot: "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                apiVersion: apiVersion,
                sdkReleaseType: "stable",
                language: "Java",
                workItemId: 456
            );

            Assert.That(result.Status, Is.EqualTo("Failed"));
            Assert.That(result.ResponseErrors, Has.Some.Contains("Stable SDK generation is not allowed from preview API version"));
        }

        [TestCase("")]
        [TestCase("none")]
        public async Task GenerateSdk_AllowsBetaSdkForPreviewApiVersion(string apiVersion)
        {
            mockTypeSpecHelper.Setup(x => x.GetTypeSpecProjectRelativePath(It.IsAny<string>()))
                .Returns("specification/testcontoso/Contoso.Management");
            mockDevOpsService.ConfiguredRunSDKGenerationPipeline = new Build
            {
                Id = 100,
                Status = BuildStatus.InProgress,
            };
            mockDevOpsService.ConfiguredReleasePlanForWorkItem = new ReleasePlanWorkItem
            {
                SpecAPIVersion = "2024-01-01-preview",
                SDKInfo =
                [
                    new SDKInfo
                    {
                        Language = "Java",
                        PackageName = "azure-test"
                    }
                ]
            };

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                typespecProjectRoot: "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                apiVersion: apiVersion,
                sdkReleaseType: "beta",
                language: "Java",
                workItemId: 456
            );

            Assert.That(result.Status, Is.EqualTo("Success"));
            Assert.That(result.ToString(), Does.Contain("Azure DevOps pipeline"));
        }

        [Test]
        public async Task GenerateSdk_With_pr_and_no_workitem()
        {
            mockTypeSpecHelper.Setup(x => x.GetTypeSpecProjectRelativePath(It.IsAny<string>()))
                .Returns("specification/testcontoso/Contoso.Management");
            mockTypeSpecHelper.Setup(x => x.IsValidTypeSpecProjectPath(It.IsAny<string>()))
                .Returns(true);

            mockDevOpsService.ConfiguredRunSDKGenerationPipeline = new Build()
            {
                Id = 100,
                Status = BuildStatus.InProgress,
            };

            mockGitHubService.Setup(x => x.GetPullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(
                new Octokit.PullRequest(123, null, null, null, null, null, null, null, 123, ItemState.Open, null, null, DateTimeOffset.Now, DateTimeOffset.Now, DateTimeOffset.Now, null, null, null, null, null, null, false, null, null, null, null, 0, 1, 1, 1, 1, null, false, null, null, null, null, null));

            var releasePlan = new ReleasePlanWorkItem
            {
                SDKInfo = new List<SDKInfo>
                {
                    new SDKInfo
                    {
                        Language = "Java",
                        PackageName = "azure-test"
                    }
                }
            };
            mockDevOpsService.ConfiguredReleasePlanForWorkItem = releasePlan;

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                typespecProjectRoot: "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                apiVersion: "2023-01-01",
                sdkReleaseType: "beta",
                language: "Java",                
                pullRequestNumber: 123,
                workItemId: 456               
            );
            Assert.That(result.ToString(), Does.Contain("Azure DevOps pipeline https://dev.azure.com/azure-sdk/internal/_build/results?buildId=100 has been initiated to generate the SDK. Build ID is 100"));
        }

        [TestCase(SpecCommit, "2023-01-01")]
        [TestCase(SpecCommit, "")]
        [TestCase(null, "2023-01-01")]
        [TestCase(null, "")]
        public async Task GenerateSdk_ForwardsOptionalSavedCommitAndPreservesApiVersion(string? commitSha, string apiVersion)
        {
            using var cancellation = new CancellationTokenSource();
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 456,
                SpecCommitSHA = commitSha ?? "",
                SDKInfo = [new SDKInfo { Language = "Java", PackageName = "azure-test" }]
            };
            var service = SetupSdkGenerationTool(plan);

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", "beta", "Java",
                workItemId: 456, apiVersion: apiVersion, ct: cancellation.Token);

            Assert.That(result.Status, Is.EqualTo("Success"));
            service.Verify(s => s.RunSDKGenerationPipelineAsync(
                "main", "specification/testcontoso/Contoso.Management", apiVersion, "beta", "Java", 456,
                "", commitSha, cancellation.Token), Times.Once);
            mockGitHubService.VerifyNoOtherCalls();
        }

        [TestCase(false, null, "refs/pull/123/merge")]
        [TestCase(true, null, "release")]
        [TestCase(false, SpecCommit, "refs/pull/123/merge")]
        [TestCase(true, SpecCommit, "release")]
        [TestCase(false, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "refs/pull/123/merge")]
        [TestCase(true, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "release")]
        public async Task GenerateSdk_PreservesRequestedPrBranchBehaviorWithOptionalSavedCommit(bool merged, string? commitSha, string expectedRef)
        {
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 456,
                SpecCommitSHA = commitSha ?? "",
                SDKInfo = [new SDKInfo { Language = "Java", PackageName = "azure-test" }]
            };
            var service = SetupSdkGenerationTool(plan);
            var pullRequest = new Octokit.Internal.SimpleJsonSerializer().Deserialize<Octokit.PullRequest>(
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    number = 123,
                    merged_at = merged ? "2026-09-01T00:00:00Z" : null,
                    merge_commit_sha = SpecCommit,
                    @base = new { @ref = "release" }
                }));
            mockGitHubService.Setup(g => g.GetPullRequestAsync("Azure", "azure-rest-api-specs", 123, It.IsAny<CancellationToken>()))
                .ReturnsAsync(pullRequest);

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", "beta", "Java",
                pullRequestNumber: 123, workItemId: 456, apiVersion: "2023-01-01");

            Assert.That(result.Status, Is.EqualTo("Success"));
            service.Verify(s => s.RunSDKGenerationPipelineAsync(
                expectedRef, "specification/testcontoso/Contoso.Management", "2023-01-01", "beta", "Java", 456,
                "", commitSha, It.IsAny<CancellationToken>()), Times.Once);
            mockGitHubService.Verify(g => g.GetPullRequestAsync("Azure", "azure-rest-api-specs", 123, It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestCase(false, SpecCommit, "refs/pull/123/merge")]
        [TestCase(true, SpecCommit, "main")]
        [TestCase(false, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "refs/pull/123/merge")]
        [TestCase(true, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "main")]
        [TestCase(false, null, "refs/pull/123/merge")]
        [TestCase(true, null, "main")]
        public async Task GenerateSdk_UsesLinkedPrRefForSavedCommitWhenPrIsOmitted(bool merged, string? mergeCommitSha, string expectedRef)
        {
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 456,
                SpecCommitSHA = SpecCommit,
                ActiveSpecPullRequest = "https://github.com/Azure/azure-rest-api-specs/pull/123",
                SDKInfo = [new SDKInfo { Language = "Java", PackageName = "azure-test" }]
            };
            var service = SetupSdkGenerationTool(plan);
            var pullRequest = new Octokit.Internal.SimpleJsonSerializer().Deserialize<Octokit.PullRequest>(
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    number = 123,
                    merged_at = merged ? "2026-09-01T00:00:00Z" : null,
                    merge_commit_sha = mergeCommitSha,
                    @base = new { @ref = "main" }
                }));
            mockGitHubService.Setup(g => g.GetPullRequestAsync("Azure", "azure-rest-api-specs", 123, It.IsAny<CancellationToken>()))
                .ReturnsAsync(pullRequest);

            var result = await specWorkflowTool.RunGenerateSdkAsync(
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", "beta", "Java",
                workItemId: 456, apiVersion: "2023-01-01");

            Assert.That(result.Status, Is.EqualTo("Success"));
            service.Verify(s => s.RunSDKGenerationPipelineAsync(
                expectedRef, "specification/testcontoso/Contoso.Management", "2023-01-01", "beta", "Java", 456,
                "", SpecCommit, It.IsAny<CancellationToken>()), Times.Once);
        }

        [Test]
        public async Task GetSDKPullRequestDetails_WithInvalidLanguage_ReturnsError()
        {
            var result = await specWorkflowTool.GetSDKPullRequestDetails("InvalidLanguage", workItemId: 123, buildId: 456);
            
            Assert.IsNotNull(result.ResponseError);
            Assert.That(result.ResponseError, Does.Contain("Unsupported language"));
            Assert.That(result.Language, Is.EqualTo(SdkLanguage.Unknown));
        }

        [Test]
        public async Task GetSDKPullRequestDetails_WithNoBuildIdOrWorkItemId_ReturnsError()
        {
            var result = await specWorkflowTool.GetSDKPullRequestDetails("Python", workItemId: 0, buildId: 0);
            
            Assert.IsNotNull(result.ResponseError);
            Assert.That(result.ResponseError, Does.Contain("Either build ID or release plan work item ID is required"));
            Assert.That(result.Language, Is.EqualTo(SdkLanguage.Python));
        }

        [Test]
        public async Task GetSDKPullRequestDetails_WithWorkItemId_ButNoSDKInfo_ReturnsError()
        {
            var releasePlan = new ReleasePlanWorkItem
            {
                SDKInfo = new List<SDKInfo>()
            };

            mockDevOpsService.ConfiguredReleasePlanForWorkItem = releasePlan;

            var result = await specWorkflowTool.GetSDKPullRequestDetails("Python", workItemId: 123, buildId: 0);
            
            Assert.IsNotNull(result.ResponseError);
            Assert.That(result.ResponseError, Does.Contain("No SDK pull request details"));
            Assert.That(result.Language, Is.EqualTo(SdkLanguage.Python));
        }

        [Test]
        public async Task GetSDKPullRequestDetails_WithWorkItemId_ButDifferentLanguage_ReturnsError()
        {
            var releasePlan = new ReleasePlanWorkItem
            {
                SDKInfo = new List<SDKInfo>
                {
                    new SDKInfo
                    {
                        Language = "Java",
                        SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-java/pull/123"
                    }
                }
            };

            mockDevOpsService.ConfiguredReleasePlanForWorkItem = releasePlan;

            var result = await specWorkflowTool.GetSDKPullRequestDetails("Python", workItemId: 123, buildId: 0);
            
            Assert.IsNotNull(result.ResponseError);
            Assert.That(result.ResponseError, Does.Contain("No SDK pull request details found"));
            Assert.That(result.Language, Is.EqualTo(SdkLanguage.Python));
        }

        [Test]
        public async Task GetSDKPullRequestDetails_WithBuildId_PipelineNotFound_ReturnsError()
        {
            mockDevOpsService.ConfiguredPipelineRun = null;

            var result = await specWorkflowTool.GetSDKPullRequestDetails("Python", workItemId: 0, buildId: 456);
            
            Assert.IsNotNull(result.ResponseError);
            Assert.That(result.ResponseError, Does.Contain("Failed to get SDK generation pipeline run"));
            Assert.That(result.Language, Is.EqualTo(SdkLanguage.Python));
        }

        [Test]
        public async Task GetSDKPullRequestDetails_WithBuildId_PipelineNotCompleted_ReturnsDetails()
        {
            var build = new Build
            {
                Id = 456,
                Definition = new DefinitionReference { Id = 7423 },
                Status = BuildStatus.InProgress
            };

            mockDevOpsService.ConfiguredPipelineRun = build;

            var result = await specWorkflowTool.GetSDKPullRequestDetails("Python", workItemId: 0, buildId: 456);
            
            Assert.IsNull(result.ResponseError);
            Assert.That(result.Details, Has.Some.Contains("SDK generation pipeline is not in completed status"));
            Assert.That(result.Details, Has.Some.Contains("InProgress"));
            Assert.That(result.Language, Is.EqualTo(SdkLanguage.Python));
        }

        [Test]
        public async Task GetSDKPullRequestDetails_WithBuildId_PipelineFailed_ReturnsError()
        {
            var build = new Build
            {
                Id = 456,
                Definition = new DefinitionReference { Id = 7423 },
                Status = BuildStatus.Completed,
                Result = BuildResult.Failed
            };

            mockDevOpsService.ConfiguredPipelineRun = build;

            var result = await specWorkflowTool.GetSDKPullRequestDetails("Python", workItemId: 0, buildId: 456);
            
            Assert.IsNotNull(result.ResponseError);
            Assert.That(result.ResponseError, Does.Contain("SDK generation pipeline did not succeed"));
            Assert.That(result.ResponseError, Does.Contain("Failed"));
            Assert.That(result.Language, Is.EqualTo(SdkLanguage.Python));
        }

        [Test]
        public async Task GetSDKPullRequestDetails_WithBuildId_PipelineSucceeded_WithPullRequest_ReturnsDetails()
        {
            var build = new Build
            {
                Id = 456,
                Definition = new DefinitionReference { Id = 7423 },
                Status = BuildStatus.Completed,
                Result = BuildResult.Succeeded
            };

            mockDevOpsService.ConfiguredPipelineRun = build;
            mockDevOpsService.ConfiguredSDKPullRequest = "https://github.com/Azure/azure-sdk-for-python/pull/789";

            var result = await specWorkflowTool.GetSDKPullRequestDetails("Python", workItemId: 0, buildId: 456);

            Assert.IsNull(result.ResponseError);
            Assert.That(result.Details, Has.Some.Contains("SDK pull request details"));
            Assert.That(result.Details, Has.Some.Contains("https://github.com/Azure/azure-sdk-for-python/pull/789"));
            Assert.That(result.Language, Is.EqualTo(SdkLanguage.Python));
        }

        [Test]
        public async Task GenerateSdk_With_Invalid_TypeSpec_Path()
        {
            var result = await specWorkflowTool.RunGenerateSdkAsync(
                typespecProjectRoot: "InvalidPath/specification/testcontoso/Contoso.Management",
                apiVersion: "2023-01-01",
                sdkReleaseType: "beta",
                language: "Java",
                workItemId: 456
            );
            Assert.That(result.TypeSpecProject, Is.EqualTo(""));
            Assert.That(result.Language, Is.EqualTo(SdkLanguage.Java));
            Assert.That(result.ResponseErrors, Does.Contain("Invalid TypeSpec project root path [InvalidPath/specification/testcontoso/Contoso.Management]."));
        }

        private Mock<IDevOpsService> SetupSdkGenerationToolWithPipeline(string generationStatus, string? pipelineUrl = PreviousGenerationPipelineUrl)
        {
            return SetupSdkGenerationTool(new ReleasePlanWorkItem
            {
                WorkItemId = 456,
                SDKInfo =
                [
                    new SDKInfo
                    {
                        Language = "Java",
                        PackageName = "azure-test",
                        GenerationStatus = generationStatus,
                        GenerationPipelineUrl = pipelineUrl!
                    }
                ]
            });
        }

        private Mock<IDevOpsService> SetupSdkGenerationTool(ReleasePlanWorkItem releasePlan)
        {
            var devOpsService = new Mock<IDevOpsService>();
            devOpsService.Setup(x => x.ResolveReleasePlanByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(releasePlan);
            devOpsService.Setup(x => x.GetActiveReleasePlansByTypeSpecProjectPathAsync(
                It.IsAny<string>(), It.IsAny<ApiReleaseType>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<ReleasePlanWorkItem>());
            devOpsService.Setup(x => x.RunSDKGenerationPipelineAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Build { Id = 100, Status = BuildStatus.InProgress });
            mockTypeSpecHelper.Setup(x => x.GetTypeSpecProjectRelativePath(It.IsAny<string>()))
                .Returns("specification/testcontoso/Contoso.Management");

            specWorkflowTool = new SpecWorkflowTool(
                mockGitHubService.Object,
                devOpsService.Object,
                mockTypeSpecHelper.Object,
                logger,
                inputSanitizer
            );
            return devOpsService;
        }
    }
}
