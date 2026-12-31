using System.Globalization;
using Moq;
using Moq.Protected;
using Azure.Sdk.Tools.Cli.Helpers;
using Azure.Sdk.Tools.Cli.Services;
using Azure.Sdk.Tools.Cli.Services.Notification;
using Azure.Sdk.Tools.Cli.Tests.Mocks.Services;
using Azure.Sdk.Tools.Cli.Tests.TestHelpers;
using Azure.Sdk.Tools.Cli.Tools.ReleasePlan;
using System.Text.Json;
using Azure.Sdk.Tools.Cli.Models;
using Azure.Sdk.Tools.Cli.Models.AzureDevOps;
using Azure.Sdk.Tools.Cli.Models.Responses.ReleasePlanList;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

namespace Azure.Sdk.Tools.Cli.Tests.Tools.ReleasePlan
{
    internal class ReleasePlanToolTests
    {
        private TestLogger<ReleasePlanTool> logger;
        private IDevOpsService devOpsService;
        private IGitHelper gitHelper;
        private IGitHubService gitHubService;
        private ITypeSpecHelper typeSpecHelper;
        private IUserHelper userHelper;
        private IEnvironmentHelper environmentHelper;
        private ReleasePlanTool releasePlanTool;
        private IInputSanitizer inputSanitizer;
        private HttpClient httpClient;
        // Keep existing historical target-month fixtures independent of the wall clock.
        private readonly TimeProvider _timeProvider = new FixedTimeProvider(new DateTimeOffset(2025, 6, 15, 0, 0, 0, TimeSpan.Zero));

        [SetUp]
        public void Setup()
        {

            logger = new TestLogger<ReleasePlanTool>();
            devOpsService = new MockDevOpsService();
            gitHubService = new MockGitHubService();
            inputSanitizer = new InputSanitizer();
            httpClient = new Mock<HttpClient>().Object;

            var userHelperMock = new Mock<IUserHelper>();
            userHelperMock.Setup(x => x.GetUserEmail(It.IsAny<CancellationToken>())).ReturnsAsync("test@example.com");
            userHelper = userHelperMock.Object;

            var environmentHelperMock = new Mock<IEnvironmentHelper>();
            environmentHelperMock.Setup(x => x.GetBooleanVariable(It.IsAny<string>(), It.IsAny<bool>())).Returns(false);
            environmentHelper = environmentHelperMock.Object;

            var gitHelperMock = new Mock<IGitHelper>();
            gitHelperMock.Setup(x => x.GetBranchNameAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync("testBranch");
            gitHelperMock.Setup(x => x.GetRepoRemoteUriAsync(It.Is<string>(p => !string.IsNullOrEmpty(p) && !Uri.IsWellFormedUriString(p, UriKind.Absolute)), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Uri("https://github.com/Azure/azure-rest-api-specs.git"));
            gitHelperMock.Setup(x => x.DiscoverRepoRootAsync(It.Is<string>(p => !string.IsNullOrEmpty(p) && !Uri.IsWellFormedUriString(p, UriKind.Absolute)), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string path, CancellationToken _) => path.Contains("specification") ? path.Substring(0, path.IndexOf("specification")) : path);
            gitHelper = gitHelperMock.Object;

            var processHelper = new ProcessHelper(new TestLogger<ProcessHelper>(), Mock.Of<IRawOutputHelper>());
            var realTypeSpecHelper = new TypeSpecHelper(gitHelper, processHelper);

            // Wrap the real TypeSpecHelper in a mock so ParseTypeSpecProjectAsync returns dummy metadata
            // without requiring the npx emitter to be installed and runnable in CI/test environments.
            var typeSpecHelperMock = new Mock<ITypeSpecHelper>();
            typeSpecHelperMock.Setup(x => x.IsValidTypeSpecProjectPath(It.IsAny<string>())).Returns((string p) => realTypeSpecHelper.IsValidTypeSpecProjectPath(p));
            typeSpecHelperMock.Setup(x => x.IsTypeSpecProjectForMgmtPlane(It.IsAny<string>())).Returns((string p) => realTypeSpecHelper.IsTypeSpecProjectForMgmtPlane(p));
            typeSpecHelperMock.Setup(x => x.IsUrl(It.IsAny<string>())).Returns((string p) => realTypeSpecHelper.IsUrl(p));
            typeSpecHelperMock.Setup(x => x.IsValidTypeSpecProjectUrl(It.IsAny<string>())).Returns((string p) => realTypeSpecHelper.IsValidTypeSpecProjectUrl(p));
            typeSpecHelperMock.Setup(x => x.IsTypeSpecUrlForMgmtPlane(It.IsAny<string>())).Returns((string p) => realTypeSpecHelper.IsTypeSpecUrlForMgmtPlane(p));
            typeSpecHelperMock.Setup(x => x.GetTypeSpecProjectRelativePath(It.IsAny<string>())).Returns((string p) => realTypeSpecHelper.GetTypeSpecProjectRelativePath(p));
            typeSpecHelperMock.Setup(x => x.GetTypeSpecProjectRelativePathFromUrl(It.IsAny<string>())).Returns((string p) => realTypeSpecHelper.GetTypeSpecProjectRelativePathFromUrl(p));
            typeSpecHelperMock.Setup(x => x.GetSpecRepoRootPath(It.IsAny<string>())).Returns((string p) => realTypeSpecHelper.GetSpecRepoRootPath(p));
            typeSpecHelperMock.Setup(x => x.IsRepoPathForPublicSpecRepoAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns((string p, CancellationToken ct) => realTypeSpecHelper.IsRepoPathForPublicSpecRepoAsync(p, ct));
            typeSpecHelperMock.Setup(x => x.IsRepoPathForSpecRepoAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns((string p, CancellationToken ct) => realTypeSpecHelper.IsRepoPathForSpecRepoAsync(p, ct));
            typeSpecHelperMock.Setup(x => x.ParseTypeSpecProjectAsync(It.IsAny<string>(), It.IsAny<INpxHelper>(), It.IsAny<ILogger>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateDummyTypeSpecProject());
            typeSpecHelper = typeSpecHelperMock.Object;

            var notificationServiceMock = new Mock<INotificationService>();
            notificationServiceMock
                .Setup(n => n.SendEmailNotificationAsync(It.IsAny<EmailPayload>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new NotificationResult(NotificationStatus.Disabled));
            releasePlanTool = new ReleasePlanTool(
                devOpsService,
                gitHelper,
                typeSpecHelper,
                logger,
                userHelper,
                gitHubService,
                environmentHelper,
                inputSanitizer,
                httpClient,
                Mock.Of<INpxHelper>(),
                Mock.Of<IRawOutputHelper>(),
                notificationServiceMock.Object,
                _timeProvider);
        }

        [TestCase("", "Offering", true, "Offering")]
        [TestCase("", "Offering", false, "Offering")]
        [TestCase(null, "Sku", true, "Sku")]
        [TestCase("Feature", "Offering", false, "Feature")]
        [TestCase("Feature", "Offering", true, "Feature")]
        [TestCase("Feature", null, true, "Feature")]
        [TestCase(null, null, true, "")]
        [TestCase(" ", "Unknown", false, "")]
        public async Task CreateReleasePlan_ResolvesProductTypeBeforeSaving(
            string? previousType, string? triageType, bool supplyIds, string expectedType)
        {
            const string productId = "22222222-2222-2222-2222-222222222222";
            var service = new Mock<IDevOpsService>();
            service.Setup(s => s.GetProductInfoByTypeSpecProjectPathAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(previousType == null ? null : new ProductInfo
                {
                    ProductServiceTreeId = productId,
                    ServiceId = "11111111-1111-1111-1111-111111111111",
                    ProductType = previousType
                });
            service.Setup(s => s.GetProductInfoFromTriageWorkItemAsync(productId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(triageType == null ? null : new ProductInfo { ProductType = triageType });
            service.Setup(s => s.GetProductTypeFromPreviousReleasePlansAsync(productId, 0, false, It.IsAny<CancellationToken>()))
                .ReturnsAsync(previousType ?? string.Empty);
            ReleasePlanWorkItem? savedPlan = null;
            service.Setup(s => s.CreateReleasePlanWorkItemAsync(It.IsAny<ReleasePlanWorkItem>(), It.IsAny<CancellationToken>()))
                .Callback<ReleasePlanWorkItem, CancellationToken>((plan, _) => savedPlan = plan)
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem
                {
                    Id = 42,
                    Fields = new Dictionary<string, object>()
                });
            service.Setup(s => s.GetReleasePlanForWorkItemAsync(42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => savedPlan!);
            service.Setup(s => s.UpdateReleasePlanSDKDetailsAsync(42, It.IsAny<List<SDKInfo>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            var tool = new ReleasePlanTool(service.Object, gitHelper, typeSpecHelper, logger, userHelper,
                gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(),
                Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), _timeProvider);

            var response = await tool.CreateReleasePlan(null,
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", "July 2025", "GA",
                serviceTreeId: supplyIds ? "11111111-1111-1111-1111-111111111111" : "",
                productTreeId: supplyIds ? productId : "");

            Assert.That(response.ResponseError, Is.Null);
            Assert.That(savedPlan, Is.Not.Null);
            Assert.That(savedPlan!.ProductTreeId, Is.EqualTo(productId));
            Assert.That(savedPlan.ProductType, Is.EqualTo(expectedType));
            service.Verify(s => s.CreateReleasePlanWorkItemAsync(It.IsAny<ReleasePlanWorkItem>(), It.IsAny<CancellationToken>()), Times.Once);
            if (!string.IsNullOrEmpty(expectedType))
            {
                Assert.That(savedPlan.GetPatchDocument().Single(p => p.Path == "/fields/Custom.ProductType").Value, Is.EqualTo(expectedType));
            }

            var needsTriage = ProductTypeExtensions.FromAdoFieldValue(previousType) == ProductType.Unknown;
            service.Verify(s => s.GetProductInfoFromTriageWorkItemAsync(productId, It.IsAny<CancellationToken>()),
                needsTriage ? Times.Once() : Times.Never());
        }

        [Test]
        public void CreateReleasePlan_DoesNotAcceptProductTypeParameter()
        {
            var command = releasePlanTool.GetCommandInstances().Single(command => command.Name == "create");
            var parsed = command.Parse("--typespec-path TypeSpecTestData/specification/testcontoso/Contoso.Management --release-month \"July 2025\" --api-release-type GA --product-type Sku --test-release");

            Assert.That(parsed.Errors, Has.Some.Property("Message").Contains("--product-type"));
            Assert.That(typeof(ReleasePlanTool).GetMethod(nameof(ReleasePlanTool.CreateReleasePlan))!.GetParameters(),
                Has.None.Property("Name").EqualTo("productType"));
        }

        [TestCase("0123456789abcdef0123456789abcdef01234567")]
        [TestCase("")]
        public async Task CreateReleasePlan_SavesOnlySuppliedSpecCommit(string sha)
        {
            var response = await releasePlanTool.CreateReleasePlan(null,
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", "July 2025", "GA",
                specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446",
                isTestReleasePlan: true, specCommitSha: sha);

            Assert.That(response.ResponseError, Is.Null);
            Assert.That(response.ReleasePlanDetails!.SpecCommitSHA, Is.EqualTo(sha));
            var patch = response.ReleasePlanDetails.GetPatchDocument();
            Assert.That(patch.Single(p => p.Path == "/fields/Custom.SpecCommitSHA").Value, Is.EqualTo(sha));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task CreateReleasePlan_ApiVersionComesFromNormalMetadata(bool includeProvisioning)
        {
            var project = CreateDummyTypeSpecProject();
            if (includeProvisioning)
            {
                project.Packages.Insert(0, new PackageInfo
                {
                    Language = SdkLanguage.DotNet,
                    IsProvisioning = true,
                    PackageName = "Azure.Provisioning.WidgetService",
                    ApiVersion = "all"
                });
            }
            Mock.Get(typeSpecHelper).Setup(x => x.ParseTypeSpecProjectAsync(It.IsAny<string>(), It.IsAny<INpxHelper>(), It.IsAny<ILogger>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(project);

            var response = await releasePlanTool.CreateReleasePlan(null,
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", "July 2025", "Public Preview",
                specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446",
                isTestReleasePlan: true);

            Assert.That(response.ResponseError, Is.Null);
            Assert.That(response.ReleasePlanDetails!.SpecAPIVersion, Is.EqualTo("2026-05-02-preview"));
        }

        [Test]
        public async Task UpdateSdkDetails_ProvisioningDoesNotSatisfyMissingNormalEmitter()
        {
            var path = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var project = TypeSpecProject.ParseTypeSpecConfig(path);
            project.Packages =
            [
                new PackageInfo { Language = SdkLanguage.DotNet, IsProvisioning = true, PackageName = "Azure.Provisioning.Contoso" },
                new PackageInfo { Language = SdkLanguage.JavaScript, PackageName = "@azure/arm-contoso" }
            ];
            var service = new Mock<IDevOpsService>();
            service.Setup(x => x.ResolveReleasePlanByIdAsync(100, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ReleasePlanWorkItem { WorkItemId = 100, IsManagementPlane = true });
            List<SDKInfo>? sdkInfos = null;
            service.Setup(x => x.UpdateReleasePlanSDKDetailsAsync(100, It.IsAny<List<SDKInfo>>(), It.IsAny<CancellationToken>()))
                .Callback<int, List<SDKInfo>, CancellationToken>((_, infos, _) => sdkInfos = infos)
                .ReturnsAsync(true);
            Dictionary<string, string>? fields = null;
            service.Setup(x => x.UpdateWorkItemAsync(100, It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
                .Callback<int, Dictionary<string, string>, CancellationToken>((_, values, _) => fields = values)
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem { Id = 100 });
            var metadata = new Mock<ITypeSpecHelper>();
            metadata.Setup(x => x.IsValidTypeSpecProjectPath(path)).Returns(true);
            metadata.Setup(x => x.ParseTypeSpecProjectAsync(path, It.IsAny<INpxHelper>(), It.IsAny<ILogger>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(project);
            var tool = new ReleasePlanTool(service.Object, gitHelper, metadata.Object, logger, userHelper, gitHubService,
                environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());

            var response = await tool.UpdateSDKDetailsInReleasePlan(100, path, CancellationToken.None);

            Assert.That(response.ResponseError, Is.Null);
            Assert.That(sdkInfos!.Single(sdk => sdk.Language == ".NET").IsProvisioning, Is.True);
            Assert.That(fields!["Custom.ReleaseExclusionStatusForDotnet"], Is.EqualTo("MissingEmitterConfig"));
            Assert.That(fields.Keys.Any(key => key.Contains("Provisioning")), Is.False);
        }

        [TestCase(".NET", "net")]
        [TestCase("JavaScript", "js")]
        public async Task LinkProvisioningSdkPr_ForwardsFlagWithoutSelectingNormalEntry(string language, string repo)
        {
            var service = new Mock<IDevOpsService>();
            service.Setup(x => x.GetReleasePlanForWorkItemAsync(100, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ReleasePlanWorkItem
                {
                    WorkItemId = 100,
                    ReleasePlanId = 100,
                    IsManagementPlane = true,
                    SDKInfo =
                    [
                        new SDKInfo { Language = language, PackageName = "normal-package" },
                        new SDKInfo { Language = language, IsProvisioning = true, PackageName = "provisioning-package" }
                    ]
                });
            var pr = $"https://github.com/Azure/azure-sdk-for-{repo}/pull/12345";
            service.Setup(x => x.AddSdkInfoInReleasePlanAsync(100, language, "", pr, "Completed", true, It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            var tool = new ReleasePlanTool(service.Object, gitHelper, typeSpecHelper, logger, userHelper, gitHubService,
                environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());

            var response = await tool.LinkSdkPullRequestToReleasePlan(language, pr, workItemId: 100, isProvisioning: true);

            Assert.That(response.ResponseError, Is.Null);
            service.Verify(x => x.AddSdkInfoInReleasePlanAsync(100, language, "", pr, "Completed", true, It.IsAny<CancellationToken>()), Times.Once);
            service.Verify(x => x.AddSdkInfoInReleasePlanAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task LinkSdkPr_RejectsFinishedPlanWithoutUpdatingAdoOrGitHub(bool isProvisioning)
        {
            var service = new Mock<IDevOpsService>();
            service.Setup(x => x.GetReleasePlanForWorkItemAsync(100, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ReleasePlanWorkItem
                {
                    WorkItemId = 100,
                    Status = "finished",
                    IsManagementPlane = true,
                    SDKInfo = [new SDKInfo { Language = ".NET", IsProvisioning = isProvisioning, PackageName = "package" }]
                });
            var github = new Mock<IGitHubService>();
            var tool = new ReleasePlanTool(service.Object, gitHelper, typeSpecHelper, logger, userHelper, github.Object,
                environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());

            var response = await tool.LinkSdkPullRequestToReleasePlan(".NET",
                "https://github.com/Azure/azure-sdk-for-net/pull/12345", workItemId: 100, isProvisioning: isProvisioning);

            Assert.That(response.ResponseError, Does.Contain("Finished"));
            Assert.That(service.Invocations.Any(i => i.Method.Name == nameof(IDevOpsService.AddSdkInfoInReleasePlanAsync)), Is.False);
            Assert.That(github.Invocations, Is.Empty);
        }

        [Test]
        public void LinkSdkPr_ProvisioningSelectorIsOptionalInCliAndMcp()
        {
            var command = releasePlanTool.GetCommandInstances().Single(c => c.Name == "link-sdk-pr");
            Assert.That(command.Parse("--language .NET --pull-request https://github.com/Azure/azure-sdk-for-net/pull/100 --work-item-id 100 --is-provisioning").Errors, Is.Empty);
            var method = typeof(ReleasePlanTool).GetMethod(nameof(ReleasePlanTool.LinkSdkPullRequestToReleasePlan))!;
            var schema = ModelContextProtocol.Server.McpServerTool.Create(method, _ => releasePlanTool).ProtocolTool.InputSchema;
            Assert.That(schema.GetProperty("properties").GetProperty("isProvisioning").GetProperty("type").GetString(), Is.EqualTo("boolean"));
            Assert.That(schema.GetProperty("required").EnumerateArray().Any(property => property.GetString() == "isProvisioning"), Is.False);
        }

        [TestCase("GA")]
        [TestCase("Public Preview")]
        public async Task CreateReleasePlan_WhenEmitterReturnsNoPackages_FailsBeforeCreatingWorkItems(string apiReleaseType)
        {
            // A failed emitter run returns a project with no packages instead of null.
            var emitterFailedProject = TypeSpecProject.ParseTypeSpecConfig("TypeSpecTestData/specification/testcontoso/Contoso.Management");
            var typeSpecHelperMock = Mock.Get(typeSpecHelper);
            typeSpecHelperMock.Setup(x => x.ParseTypeSpecProjectAsync(It.IsAny<string>(), It.IsAny<INpxHelper>(), It.IsAny<ILogger>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(emitterFailedProject);
            var service = new Mock<IDevOpsService>();
            var tool = new ReleasePlanTool(service.Object, gitHelper, typeSpecHelper, logger, userHelper,
                gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(),
                Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), _timeProvider);

            var response = await tool.CreateReleasePlan(null,
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", "July 2025", apiReleaseType,
                specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446",
                isTestReleasePlan: true);

            Assert.That(response.ResponseError, Does.Contain("Failed to get SDK packages from TypeSpec metadata"));
            Assert.That(response.ResponseError, Does.Contain("pnpm ci").And.Contain("specs repository root"));
            Assert.That(response.NextSteps, Has.Some.Contains("pnpm ci"));
            service.Verify(s => s.CreateReleasePlanWorkItemAsync(It.IsAny<ReleasePlanWorkItem>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Test]
        public async Task CreateReleasePlan_PrivatePreviewWithoutEmitterPackages_StillCreatesPlan()
        {
            // Private Preview specs are not ready for package generation and may have no emitter config.
            var noEmitterConfigProject = TypeSpecProject.ParseTypeSpecConfig("TypeSpecTestData/specification/testcontoso/Contoso.Management");
            Mock.Get(typeSpecHelper).Setup(x => x.ParseTypeSpecProjectAsync(It.IsAny<string>(), It.IsAny<INpxHelper>(), It.IsAny<ILogger>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(noEmitterConfigProject);

            var response = await releasePlanTool.CreateReleasePlan(null,
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", "July 2025", "Private Preview",
                specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs-pr/pull/35446",
                isTestReleasePlan: true);

            Assert.That(response.ResponseError, Is.Null);
            Assert.That(response.ReleasePlanDetails, Is.Not.Null);
        }

        [TestCase("0123456789abcdef0123456789abcdef01234567")]
        [TestCase("")]
        public async Task UpdateReleasePlan_WritesSpecCommitOnlyWhenProvided(string sha)
        {
            const string previous = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            var plan = new ReleasePlanWorkItem { WorkItemId = 42, ReleasePlanId = 42, Revision = 7, SpecCommitSHA = previous };
            Dictionary<string, string>? writtenFields = null;
            var service = new Mock<IDevOpsService>();
            service.Setup(s => s.GetReleasePlanForWorkItemAsync(42, It.IsAny<CancellationToken>())).ReturnsAsync(plan);
            service.Setup(s => s.ResolveReleasePlanByIdAsync(42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ReleasePlanWorkItem { WorkItemId = 99, ReleasePlanId = 42 });
            service.Setup(s => s.UpdateWorkItemAsync(42, It.IsAny<Dictionary<string, string>>(), 7, It.IsAny<CancellationToken>()))
                .Callback<int, Dictionary<string, string>, int, CancellationToken>((_, fields, _, _) =>
                {
                    writtenFields = fields;
                    if (fields.TryGetValue(ReleasePlanWorkItem.SpecCommitSHAField, out var savedSha))
                    {
                        plan.SpecCommitSHA = savedSha;
                    }
                })
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem { Id = 42 });
            service.Setup(s => s.UpdateReleasePlanSDKDetailsAsync(42, It.IsAny<List<SDKInfo>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var tool = new ReleasePlanTool(service.Object, gitHelper, typeSpecHelper, logger, userHelper,
                gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(),
                Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), _timeProvider);

            var response = await tool.UpdateReleasePlan(
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", sdkReleaseType: "beta",
                workItemId: 42, specCommitSha: sha);

            Assert.That(response.ResponseError, Is.Null);
            Assert.That(writtenFields, Is.Not.Null);
            Assert.That(writtenFields!.ContainsKey(ReleasePlanWorkItem.SpecCommitSHAField), Is.EqualTo(sha.Length > 0));
            if (sha.Length > 0)
            {
                Assert.That(writtenFields[ReleasePlanWorkItem.SpecCommitSHAField], Is.EqualTo(sha));
            }
            Assert.That(response.ReleasePlanDetails!.SpecCommitSHA, Is.EqualTo(sha.Length > 0 ? sha : previous));
            Assert.That(response.ReleasePlanDetails.WorkItemId, Is.EqualTo(42));
            service.Verify(s => s.GetReleasePlanForWorkItemAsync(42, It.IsAny<CancellationToken>()), Times.Exactly(2));
            service.Verify(s => s.ResolveReleasePlanByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
            service.Verify(s => s.GetReleasePlanByTypeSpecProjectPathAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<ApiReleaseType>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Test]
        public async Task UpdateReleasePlan_ConcurrentChangeStopsBeforeUpdatingChildren()
        {
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 42,
                Revision = 7,
                ProductTreeId = "22222222-2222-2222-2222-222222222222",
                ProductType = "Feature"
            };
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(s => s.GetReleasePlanForWorkItemAsync(42, It.IsAny<CancellationToken>())).ReturnsAsync(plan);
            service.Setup(s => s.UpdateWorkItemAsync(42, It.IsAny<Dictionary<string, string>>(), 7, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("Work item revision changed."));
            var tool = new ReleasePlanTool(service.Object, gitHelper, typeSpecHelper, logger, userHelper,
                gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(),
                Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), _timeProvider);

            var response = await tool.UpdateReleasePlan(
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", sdkReleaseType: "beta",
                workItemId: 42, specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446");

            Assert.That(response.ResponseError, Does.Contain("Work item revision changed"));
            service.Verify(s => s.UpdateWorkItemAsync(42, It.IsAny<Dictionary<string, string>>(), 7, It.IsAny<CancellationToken>()), Times.Once);
            service.Verify(s => s.UpdateSpecPullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            service.Verify(s => s.UpdateReleasePlanSDKDetailsAsync(It.IsAny<int>(), It.IsAny<List<SDKInfo>>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [TestCase(0, "0123456789abcdef0123456789abcdef01234567")]
        [TestCase(-1, "0123456789abcdef0123456789abcdef01234567")]
        [TestCase(42, "0123456789abcdef0123456789abcdef01234567")]
        [TestCase(43, "0123456789abcdef0123456789abcdef01234567")]
        [TestCase(44, "0123456789abcdef0123456789abcdef01234567")]
        [TestCase(0, "")]
        [TestCase(-1, "")]
        [TestCase(42, "")]
        [TestCase(43, "")]
        [TestCase(44, "")]
        public async Task UpdateReleasePlan_RequiresAnExistingExplicitWorkItem(int id, string sha)
        {
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            if (id == 44)
            {
                service.Setup(s => s.GetReleasePlanForWorkItemAsync(id, It.IsAny<CancellationToken>()))
                    .ThrowsAsync(new InvalidOperationException("Work item not found."));
            }
            else if (id > 0)
            {
                service.Setup(s => s.GetReleasePlanForWorkItemAsync(id, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(id == 43 ? new ReleasePlanWorkItem { WorkItemId = 99 } : null!);
            }
            var tool = new ReleasePlanTool(service.Object, gitHelper, typeSpecHelper, logger, userHelper,
                gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(),
                Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), _timeProvider);

            var response = await tool.UpdateReleasePlan(
                "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446", sdkReleaseType: "beta",
                workItemId: id, specCommitSha: sha);

            Assert.That(response.ResponseError, Is.Not.Null);
            if (id > 0)
            {
                service.Verify(s => s.GetReleasePlanForWorkItemAsync(id, It.IsAny<CancellationToken>()), Times.Once);
            }
            service.VerifyNoOtherCalls();
        }

        [TestCase("", false)]
        [TestCase("--work-item-id 42", true)]
        [TestCase("--workitem-id 42", true)]
        [TestCase("-w 42", true)]
        public void UpdateReleasePlan_CommandRequiresWorkItemId(string arguments, bool valid)
        {
            var command = releasePlanTool.GetCommandInstances().Single(command => command.Name == "update");
            var parsed = command.Parse($"--typespec-path TypeSpecTestData/specification/testcontoso/Contoso.Management --sdk-type beta {arguments}");

            if (valid)
            {
                Assert.That(parsed.Errors, Is.Empty);
            }
            else
            {
                Assert.That(parsed.Errors, Has.Some.Property("Message").Contains("--work-item-id"));
            }
        }

        [Test]
        public async Task Test_Create_releasePlan_for_existing_product()
        {
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var releaseplan = await releasePlanTool.CreateReleasePlan(null, testCodeFilePath, "July 2025", "GA", specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446", isTestReleasePlan: true);
            Assert.IsNotNull(releaseplan);

            //Verify service ID and product ID in response. It should have values from previous release plans.
            Assert.That(releaseplan.ReleasePlanDetails?.ServiceTreeId, Is.EqualTo("87654321-4321-8765-1234-210987654321"));
            Assert.That(releaseplan.ReleasePlanDetails?.ProductTreeId, Is.EqualTo("12345678-1234-5678-9012-123456789012"));
        }

        [Test]
        public async Task Test_Create_releasePlan_warns_about_project_schedule_risks()
        {
            const string typeSpecProjectPath = "specification/testcontoso/Contoso.Management";
            var mockDevOpsService = (MockDevOpsService)devOpsService;
            mockDevOpsService.ConfiguredActiveReleasePlansForTypeSpecPath =
            [
                new ReleasePlanWorkItem
                {
                    WorkItemId = 801,
                    ReleasePlanId = 81,
                    APISpecProjectPath = typeSpecProjectPath,
                    SDKReleaseMonth = "August 2026"
                }
            ];
            var timeProvider = new FixedTimeProvider(new DateTimeOffset(2026, 9, 25, 0, 0, 0, TimeSpan.Zero));
            var tool = new ReleasePlanTool(devOpsService, gitHelper, typeSpecHelper, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), timeProvider);

            var response = await tool.CreateReleasePlan(
                null,
                "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                "October 2026",
                "GA",
                specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446",
                isTestReleasePlan: true);

            Assert.That(response.ResponseError, Is.Null);
            Assert.That(response.ReleasePlanDetails, Is.Not.Null);
            Assert.That(response.Warnings, Has.Some.Contains("Release plan 81").And.Contains("past due"));
            Assert.That(response.NextSteps, Has.Some.Contains("azsdk_update_release_plan_target"));
        }

        [Test]
        public async Task Test_Create_releasePlan_copies_product_details_from_previous_release_plan()
        {
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var releaseplan = await releasePlanTool.CreateReleasePlan(null, testCodeFilePath, "July 2025", "GA", specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446", isTestReleasePlan: true);
            Assert.IsNotNull(releaseplan);
            Assert.IsNull(releaseplan.ResponseError, $"Unexpected error: {releaseplan.ResponseError}");

            // Product name, type and lifecycle should be copied from the previous release plan's product info.
            Assert.That(releaseplan.ReleasePlanDetails?.ProductName, Is.EqualTo("Contoso Management Product Name"));
            Assert.That(releaseplan.ReleasePlanDetails?.ProductType, Is.EqualTo("Offering"));
            Assert.That(releaseplan.ReleasePlanDetails?.ProductLifecycle, Is.EqualTo("GA"));
        }

        [Test]
        public async Task Test_Create_releasePlan_reports_progress()
        {
            var reported = new List<ProgressNotificationValue>();
            var progressMock = new Mock<IProgress<ProgressNotificationValue>>();
            progressMock.Setup(p => p.Report(It.IsAny<ProgressNotificationValue>()))
                .Callback<ProgressNotificationValue>(v => reported.Add(v));

            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var releaseplan = await releasePlanTool.CreateReleasePlan(progressMock.Object, testCodeFilePath, "July 2025", "GA", specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446", isTestReleasePlan: true);

            Assert.IsNotNull(releaseplan);
            Assert.IsNull(releaseplan.ResponseError, $"Unexpected error: {releaseplan.ResponseError}");

            // The release plan creation should report progress via the MCP progress channel.
            Assert.That(reported, Is.Not.Empty, "Expected at least one progress notification to be reported.");
            Assert.That(reported.Any(r => r.Message != null && r.Message.Contains("Creating a release plan")), Is.True,
                "Expected a 'Creating a release plan' progress notification.");
            Assert.That(reported[0].Total, Is.EqualTo(2));
            Assert.That(reported[0].Progress, Is.EqualTo(1));
        }

        [Test]
        public async Task Test_Create_releasePlan_notification_excludes_owners_and_support_for_test_release_plan()
        {
            var notificationMock = new Mock<INotificationService>();
            EmailPayload? captured = null;
            notificationMock
                .Setup(n => n.SendEmailNotificationAsync(It.IsAny<EmailPayload>(), It.IsAny<CancellationToken>()))
                .Callback<EmailPayload, CancellationToken>((p, _) => captured = p)
                .ReturnsAsync(new NotificationResult(NotificationStatus.Sent));

            var tool = CreateReleasePlanToolWithNotificationService(notificationMock.Object);

            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            await tool.CreateReleasePlan(null, testCodeFilePath, "July 2025", "GA", specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446", isTestReleasePlan: true);

            Assert.IsNotNull(captured);
            Assert.That(captured!.CC, Is.Empty, "Test release plans must not CC sdkowners or azsdk support.");
            Assert.That(captured.EmailTo, Is.EqualTo(new List<string> { "test@example.com" }));
        }

        [Test]
        public async Task Test_Create_releasePlan_notification_includes_owners_and_support_for_management_release_plan()
        {
            var notificationMock = new Mock<INotificationService>();
            EmailPayload? captured = null;
            notificationMock
                .Setup(n => n.SendEmailNotificationAsync(It.IsAny<EmailPayload>(), It.IsAny<CancellationToken>()))
                .Callback<EmailPayload, CancellationToken>((p, _) => captured = p)
                .ReturnsAsync(new NotificationResult(NotificationStatus.Sent));

            var tool = CreateReleasePlanToolWithNotificationService(notificationMock.Object);

            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            await tool.CreateReleasePlan(null, testCodeFilePath, "July 2025", "GA", specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446", isTestReleasePlan: false);

            Assert.IsNotNull(captured);
            Assert.That(captured!.CC, Does.Contain("sdkreleaseowners@microsoft.com"));
            Assert.That(captured.CC, Does.Contain("azsdkexp@microsoft.com"));
        }

        [Test]
        public async Task Test_Create_releasePlan_notification_failure_is_returned_as_warning()
        {
            var notificationMock = new Mock<INotificationService>();
            notificationMock
                .Setup(n => n.SendEmailNotificationAsync(It.IsAny<EmailPayload>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new NotificationResult(NotificationStatus.Failed, "Notification endpoint unavailable"));
            var tool = CreateReleasePlanToolWithNotificationService(notificationMock.Object);

            var releaseplan = await tool.CreateReleasePlan(
                null,
                "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                "July 2025",
                "GA",
                specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446",
                isTestReleasePlan: true);

            Assert.IsNull(releaseplan.ResponseError, $"Unexpected error: {releaseplan.ResponseError}");
            Assert.That(releaseplan.Warnings, Has.Some.Contains("Failed to send release plan notification")
                .And.Contains("Notification endpoint unavailable"));
        }

        [Test]
        public async Task Test_Create_releasePlan_with_invalid_api_release_type()
        {
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var releaseplan = await releasePlanTool.CreateReleasePlan(null, testCodeFilePath, "July 2025", "invalid-type", specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446", isTestReleasePlan: true);
            Assert.IsNotNull(releaseplan);
            Assert.IsNotNull(releaseplan.ResponseError);
            Assert.True(releaseplan.ResponseError.Contains("Invalid API release type"));
        }

        [Test]
        public async Task Test_Create_releasePlan_with_invalid_service_tree_id()
        {
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var releaseplan = await releasePlanTool.CreateReleasePlan(null, testCodeFilePath, "July 2025", "GA", specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446", serviceTreeId: "InvalidServiceTreeId", isTestReleasePlan: true);
            Assert.IsNotNull(releaseplan);
            Assert.IsNotNull(releaseplan.ResponseError);
            Assert.True(releaseplan.ResponseError.Contains("Service tree ID 'InvalidServiceTreeId' is not a valid GUID"));
        }

        [Test]
        public async Task Test_Create_releasePlan_with_invalid_product_tree_id()
        {
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var releaseplan = await releasePlanTool.CreateReleasePlan(null, testCodeFilePath, "July 2025", "GA", specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446", productTreeId: "InvalidProductTreeId", isTestReleasePlan: true);
            Assert.IsNotNull(releaseplan);
            Assert.IsNotNull(releaseplan.ResponseError);
            Assert.True(releaseplan.ResponseError.Contains("Product tree ID 'InvalidProductTreeId' is not a valid GUID"));
        }

        [Test]
        public async Task Test_Create_releasePlan_with_invalid_pull_request_url()
        {
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var releaseplan = await releasePlanTool.CreateReleasePlan(null, testCodeFilePath, "July 2025", "GA", specPullRequestUrl: "https://github.com/Azure/invalid-repo/pull/35446", isTestReleasePlan: true);
            Assert.IsNotNull(releaseplan);
            Assert.IsNotNull(releaseplan.ResponseError);
            Assert.True(releaseplan.ResponseError.Contains("Invalid spec pull request URL"));
        }

        [Test]
        public async Task Test_Create_releasePlan_from_language_repo_returns_guidance()
        {
            // Simulate running from a language SDK repository (or any non-spec repo): the git remote
            // is not an azure-rest-api-specs(-pr) repo, so the tool should guide the user to provide an
            // absolute path or run from the specs repo instead of reporting a private-repo error.
            var languageRepoGitHelperMock = new Mock<IGitHelper>();
            languageRepoGitHelperMock.Setup(x => x.GetBranchNameAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync("testBranch");
            languageRepoGitHelperMock.Setup(x => x.GetRepoRemoteUriAsync(It.Is<string>(p => !string.IsNullOrEmpty(p) && !Uri.IsWellFormedUriString(p, UriKind.Absolute)), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Uri("https://github.com/Azure/azure-sdk-for-net.git"));
            languageRepoGitHelperMock.Setup(x => x.DiscoverRepoRootAsync(It.Is<string>(p => !string.IsNullOrEmpty(p) && !Uri.IsWellFormedUriString(p, UriKind.Absolute)), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string path, CancellationToken _) => path.Contains("specification") ? path.Substring(0, path.IndexOf("specification")) : path);

            var processHelper = new ProcessHelper(new TestLogger<ProcessHelper>(), Mock.Of<IRawOutputHelper>());
            var languageRepoTypeSpecHelper = new TypeSpecHelper(languageRepoGitHelperMock.Object, processHelper);

            var languageRepoReleasePlanTool = new ReleasePlanTool(
                devOpsService,
                languageRepoGitHelperMock.Object,
                languageRepoTypeSpecHelper,
                logger,
                userHelper,
                gitHubService,
                environmentHelper,
                inputSanitizer,
                httpClient,
                Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), _timeProvider);

            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var releaseplan = await languageRepoReleasePlanTool.CreateReleasePlan(null, testCodeFilePath, "July 2025", "GA", specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446", isTestReleasePlan: true);

            Assert.IsNotNull(releaseplan);
            Assert.IsNotNull(releaseplan.ResponseError);
            Assert.True(releaseplan.ResponseError.Contains("Could not locate the Azure REST API specs repository"), $"Unexpected error: {releaseplan.ResponseError}");
            Assert.True(releaseplan.ResponseError.Contains("absolute path"), $"Unexpected error: {releaseplan.ResponseError}");
        }

        [TestCase("TypeSpecTestData/specification/testcontoso/Contoso.Management", "July 2025", "https://github.com/Azure/azure-rest-api-specs/pull/35446", "GA", "", "")]
        [TestCase("TypeSpecTestData/specification/testcontoso/Contoso.Management", "July 2025", "https://github.com/Azure/azure-rest-api-specs/pull/35447", "Public Preview", "", "")]
        [TestCase("TypeSpecTestData/specification/testcontoso/Contoso.Management", "July 2025", "https://github.com/Azure/azure-rest-api-specs-pr/pull/35448", "Private Preview", "", "")]
        [TestCase("https://github.com/Azure/azure-rest-api-specs/blob/main/specification/dell/Dell.Storage.Management", "January 2026", "https://github.com/Azure/azure-rest-api-specs/pull/39310", "GA", "12345678-1234-5678-9012-123456789012", "87654321-4321-8765-1234-210987654321")]
        [Test]
        public async Task Test_Create_releasePlan_with_valid_inputs(string typeSpecPath, string targetMonth, string prUrl, string apiType, string serviceId, string productId)
        {
            ((MockDevOpsService)devOpsService).ConfiguredTriageProductInfo = new ProductInfo { ProductType = "Offering" };
            var result = await releasePlanTool.CreateReleasePlan(null, 
                typeSpecPath, 
                targetMonth,
                apiType,
                specPullRequestUrl: prUrl,
                serviceTreeId: serviceId,
                productTreeId: productId,
                isTestReleasePlan: true);

            Assert.IsNull(result.ResponseError, $"Unexpected error: {result.ResponseError}");
            Assert.IsNotNull(result.ReleasePlanDetails);
            Assert.IsNotNull(result.ReleasePlanDetails.WorkItemId);
            Assert.IsNotNull(result.ReleasePlanDetails.ReleasePlanId);
            Assert.IsNotNull(result.ReleasePlanDetails.ReleasePlanLink);
        }

        [Test]
        public async Task Test_Create_releasePlan_with_AZSDKTOOLS_AGENT_TESTING_true_creates_test_release_plan()
        {
            // Arrange
            var environmentHelperMock = new Mock<IEnvironmentHelper>();
            environmentHelperMock.Setup(x => x.GetBooleanVariable("AZSDKTOOLS_AGENT_TESTING", false)).Returns(true);

            var testReleasePlanTool = new ReleasePlanTool(
                devOpsService,
                gitHelper,
                typeSpecHelper,
                logger,
                userHelper,
                gitHubService,
                environmentHelperMock.Object,
                inputSanitizer,
                httpClient,
                Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), _timeProvider);

            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";

            // Act
            var releaseplan = await testReleasePlanTool.CreateReleasePlan(null, 
                testCodeFilePath,
                "July 2025",
                "GA",
                specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446",
                isTestReleasePlan: false); // This should be overridden to true by environment variable

            // Assert
            var releaseplanObj = releaseplan.ReleasePlanDetails as ReleasePlanWorkItem;
            Assert.IsNotNull(releaseplanObj);
            Assert.IsNotNull(releaseplanObj.WorkItemId);
            Assert.IsNotNull(releaseplanObj.ReleasePlanId);
            Assert.IsNotNull(releaseplanObj.ReleasePlanLink);

            // Verify the environment helper was called
            environmentHelperMock.Verify(x => x.GetBooleanVariable("AZSDKTOOLS_AGENT_TESTING", false), Times.Once);
        }

        [Test]
        public async Task Test_Create_releasePlan_with_AZSDKTOOLS_AGENT_TESTING_false_respects_parameter()
        {
            // Arrange
            var environmentHelperMock = new Mock<IEnvironmentHelper>();
            environmentHelperMock.Setup(x => x.GetBooleanVariable("AZSDKTOOLS_AGENT_TESTING", false)).Returns(false);

            var testReleasePlanTool = new ReleasePlanTool(
                devOpsService,
                gitHelper,
                typeSpecHelper,
                logger,
                userHelper,
                gitHubService,
                environmentHelperMock.Object,
                inputSanitizer,
                httpClient,
                Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), _timeProvider);

            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";

            // Act
            var releaseplan = await testReleasePlanTool.CreateReleasePlan(null, 
                testCodeFilePath,
                "July 2025",
                "GA",
                specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446",
                isTestReleasePlan: false);

            // Assert
            var releaseplanObj = releaseplan.ReleasePlanDetails as ReleasePlanWorkItem;
            Assert.IsNotNull(releaseplanObj);
            Assert.IsNotNull(releaseplanObj.WorkItemId);
            Assert.IsNotNull(releaseplanObj.ReleasePlanId);
            Assert.IsNotNull(releaseplanObj.ReleasePlanLink);

            // Verify the environment helper was called
            environmentHelperMock.Verify(x => x.GetBooleanVariable("AZSDKTOOLS_AGENT_TESTING", false), Times.Once);
        }
        
        [Test]
        public async Task Test_Create_releasePlan_private_preview_accepts_azure_rest_api_specs_pr_repo()
        {
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var releaseplan = await releasePlanTool.CreateReleasePlan(null, testCodeFilePath, "July 2025", "Private Preview", specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs-pr/pull/35446", isTestReleasePlan: true);
            Assert.IsNotNull(releaseplan);
            Assert.IsNull(releaseplan.ResponseError, $"Unexpected error: {releaseplan.ResponseError}");
            Assert.IsNotNull(releaseplan.ReleasePlanDetails);
        }

        [Test]
        public async Task Test_Create_releasePlan_private_preview_marks_finished_when_spec_pr_merged()
        {
            var mockGitHubService = (MockGitHubService)gitHubService;
            mockGitHubService.ConfiguredPullRequestMerged = true;

            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var releaseplan = await releasePlanTool.CreateReleasePlan(null, testCodeFilePath, "July 2025", "Private Preview", specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs-pr/pull/35446", isTestReleasePlan: true);

            Assert.IsNotNull(releaseplan);
            Assert.IsNull(releaseplan.ResponseError, $"Unexpected error: {releaseplan.ResponseError}");
            var details = releaseplan.ReleasePlanDetails as ReleasePlanWorkItem;
            Assert.IsNotNull(details);
            Assert.That(details.Status, Is.EqualTo("Finished"));
        }

        [Test]
        public async Task Test_Create_releasePlan_private_preview_warns_when_merge_check_fails_and_still_sends_notification()
        {
            var mockGitHubService = (MockGitHubService)gitHubService;
            mockGitHubService.ThrowOnGetPullRequest = true;

            var notificationMock = new Mock<INotificationService>();
            var notified = false;
            notificationMock
                .Setup(n => n.SendEmailNotificationAsync(It.IsAny<EmailPayload>(), It.IsAny<CancellationToken>()))
                .Callback(() => notified = true)
                .ReturnsAsync(new NotificationResult(NotificationStatus.Sent));

            var tool = CreateReleasePlanToolWithNotificationService(notificationMock.Object);

            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var releaseplan = await tool.CreateReleasePlan(null, testCodeFilePath, "July 2025", "Private Preview", specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs-pr/pull/35446", isTestReleasePlan: true);

            Assert.IsNotNull(releaseplan);
            Assert.IsNull(releaseplan.ResponseError, $"Unexpected error: {releaseplan.ResponseError}");
            Assert.IsNotNull(releaseplan.Warnings);
            Assert.That(releaseplan.Warnings, Has.Some.Contains("spec pull request is merged"));
            Assert.IsTrue(notified, "Notification should still be sent even if the merge check fails.");
        }

        [Test]
        public async Task Test_Create_releasePlan_private_preview_rejects_public_spec_pr()
        {
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var releaseplan = await releasePlanTool.CreateReleasePlan(null, testCodeFilePath, "July 2025", "Private Preview", specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446", isTestReleasePlan: true);
            Assert.IsNotNull(releaseplan);
            Assert.IsNotNull(releaseplan.ResponseError);
            Assert.True(releaseplan.ResponseError.Contains("cannot be linked to a Private Preview release plan"));
        }

        [Test]
        public async Task Test_Create_releasePlan_public_preview_rejects_private_spec_pr()
        {
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var releaseplan = await releasePlanTool.CreateReleasePlan(null, testCodeFilePath, "July 2025", "Public Preview", specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs-pr/pull/35446", isTestReleasePlan: true);
            Assert.IsNotNull(releaseplan);
            Assert.IsNotNull(releaseplan.ResponseError);
            Assert.True(releaseplan.ResponseError.Contains("cannot be linked to a Public Preview or GA release plan"));
        }

        [Test]
        public async Task Test_Create_releasePlan_ga_rejects_private_spec_pr()
        {
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var releaseplan = await releasePlanTool.CreateReleasePlan(null, testCodeFilePath, "July 2025", "GA", specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs-pr/pull/35446", isTestReleasePlan: true);
            Assert.IsNotNull(releaseplan);
            Assert.IsNotNull(releaseplan.ResponseError);
            Assert.True(releaseplan.ResponseError.Contains("cannot be linked to a Public Preview or GA release plan"));
        }

        [Test]
        public async Task Test_Create_releasePlan_spec_pr_validation_is_case_insensitive()
        {
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            // Use uppercase URL - should still work
            var releaseplan = await releasePlanTool.CreateReleasePlan(null, testCodeFilePath, "July 2025", "Private Preview", specPullRequestUrl: "https://github.com/Azure/Azure-Rest-Api-Specs-PR/pull/35446", isTestReleasePlan: true);
            Assert.IsNotNull(releaseplan);
            Assert.IsNull(releaseplan.ResponseError, $"Unexpected error: {releaseplan.ResponseError}");
        }

        [Test]
        public async Task Test_Create_releasePlan_defaults_sdk_type_to_beta_for_preview()
        {
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var releaseplan = await releasePlanTool.CreateReleasePlan(null, testCodeFilePath, "July 2025", "Public Preview", specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446", isTestReleasePlan: true);
            Assert.IsNotNull(releaseplan);
            Assert.IsNull(releaseplan.ResponseError, $"Unexpected error: {releaseplan.ResponseError}");
            var details = releaseplan.ReleasePlanDetails as ReleasePlanWorkItem;
            Assert.IsNotNull(details);
            Assert.That(details.SDKReleaseType, Is.EqualTo("beta"));
        }

        [Test]
        public async Task Test_Create_releasePlan_defaults_sdk_type_to_stable_for_ga()
        {
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var releaseplan = await releasePlanTool.CreateReleasePlan(null, testCodeFilePath, "July 2025", "GA", specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446", isTestReleasePlan: true);
            Assert.IsNotNull(releaseplan);
            Assert.IsNull(releaseplan.ResponseError, $"Unexpected error: {releaseplan.ResponseError}");
            var details = releaseplan.ReleasePlanDetails as ReleasePlanWorkItem;
            Assert.IsNotNull(details);
            Assert.That(details.SDKReleaseType, Is.EqualTo("stable"));
        }

        [Test]
        public async Task Test_Create_releasePlan_without_spec_pr_with_service_and_product_ids()
        {
            ((MockDevOpsService)devOpsService).ConfiguredTriageProductInfo = new ProductInfo { ProductType = "Offering" };
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var releaseplan = await releasePlanTool.CreateReleasePlan(null, 
                testCodeFilePath,
                "July 2025",
                "GA",
                serviceTreeId: "87654321-4321-8765-1234-210987654321",
                productTreeId: "12345678-1234-5678-9012-123456789012",
                isTestReleasePlan: true);
            Assert.IsNotNull(releaseplan);
            Assert.IsNull(releaseplan.ResponseError, $"Unexpected error: {releaseplan.ResponseError}");
            Assert.IsNotNull(releaseplan.ReleasePlanDetails);
            Assert.Greater(releaseplan.ReleasePlanDetails.WorkItemId, 0);
        }

        [Test]
        public async Task Test_Create_releasePlan_without_spec_pr_and_without_ids_succeeds_when_not_derivable()
        {
            // Use a URL TypeSpec path that has no previous release plans in mock
            var testCodeFilePath = "https://github.com/Azure/azure-rest-api-specs/blob/main/specification/unknownservice/Unknown.Service";
            var releaseplan = await releasePlanTool.CreateReleasePlan(null, 
                testCodeFilePath,
                "July 2025",
                "GA",
                isTestReleasePlan: true);
            Assert.IsNotNull(releaseplan);
            Assert.IsNull(releaseplan.ResponseError, $"Unexpected error: {releaseplan.ResponseError}");
            var releasePlanDetails = releaseplan.ReleasePlanDetails as ReleasePlanWorkItem;
            Assert.IsNotNull(releasePlanDetails);
            Assert.Greater(releasePlanDetails.WorkItemId, 0);
            Assert.That(releasePlanDetails.ServiceTreeId, Is.Empty);
            Assert.That(releasePlanDetails.ProductTreeId, Is.Empty);
        }

        [Test]
        public async Task Test_Create_releasePlan_returns_existing_plan_with_same_api_version()
        {
            // Arrange: configure the mock to return an existing release plan with matching API version
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var existingReleasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 999,
                ReleasePlanId = 50001,
                Title = "Existing Release Plan",
                ProductName = "Contoso Management Product Name",
                ProductType = "Offering",
                ProductLifecycle = "GA",
                ServiceTreeId = "87654321-4321-8765-1234-210987654321",
                ProductTreeId = "12345678-1234-5678-9012-123456789012",
                APISpecProjectPath = "specification/testcontoso/Contoso.Management",
                SpecAPIVersion = "2024-01-01",
                ApiReleaseType = ApiReleaseType.GA,
                Status = "In Progress",
                SDKReleaseMonth = "August 2026"
            };

            // The API version must match what CreateDummyTypeSpecProject returns ("2026-05-02-preview")
            existingReleasePlan.SpecAPIVersion = "2026-05-02-preview";
            ((MockDevOpsService)devOpsService).ConfiguredReleasePlanForTypeSpecPathAndApiVersion = existingReleasePlan;
            ((MockDevOpsService)devOpsService).ConfiguredReleasePlanForTypeSpecPathAndApiVersionKey = "specification/testcontoso/Contoso.Management";
            ((MockDevOpsService)devOpsService).ConfiguredApiVersionForTypeSpecPathAndApiVersion = "2026-05-02-preview";
            ((MockDevOpsService)devOpsService).ConfiguredActiveReleasePlansForTypeSpecPath = [existingReleasePlan];
            var timeProvider = new FixedTimeProvider(new DateTimeOffset(2026, 9, 25, 0, 0, 0, TimeSpan.Zero));
            var tool = new ReleasePlanTool(devOpsService, gitHelper, typeSpecHelper, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), timeProvider);

            // Act
            var releaseplan = await tool.CreateReleasePlan(null,
                testCodeFilePath, 
                "October 2026",
                "GA", 
                specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446", 
                isTestReleasePlan: true);

            // Assert
            Assert.IsNotNull(releaseplan);
            Assert.IsNull(releaseplan.ResponseError, $"Unexpected error: {releaseplan.ResponseError}");
            var releasePlanDetails = releaseplan.ReleasePlanDetails as ReleasePlanWorkItem;
            Assert.IsNotNull(releasePlanDetails);
            Assert.That(releasePlanDetails.WorkItemId, Is.EqualTo(999), "Should return existing release plan");
            Assert.That(releasePlanDetails.ReleasePlanId, Is.EqualTo(50001));
            Assert.That(releasePlanDetails.SpecAPIVersion, Is.EqualTo("2026-05-02-preview"));
            Assert.IsNotNull(releaseplan.Message, "Response should contain a message about existing plan");
            Assert.That(releaseplan.Message, Does.Contain("existing release plan"), "Message should indicate plan already exists");
            Assert.That(releaseplan.Warnings, Has.Some.Contains("Release plan 50001").And.Contains("past due"));
            Assert.That(((MockDevOpsService)devOpsService).LastApiReleaseTypeForTypeSpecPathAndApiVersion, Is.EqualTo(ApiReleaseType.GA));
        }

        [Test]
        public async Task Test_Create_releasePlan_creates_new_plan_after_finished_plan_for_same_version_and_pr()
        {
            const string projectPath = "specification/testcontoso/Contoso.Management";
            const string apiVersion = "2026-05-02-preview";
            const string specPrUrl = "https://github.com/Azure/azure-rest-api-specs/pull/35446";
            var finishedPlan = new ReleasePlanWorkItem
            {
                WorkItemId = 999,
                ReleasePlanId = 50001,
                APISpecProjectPath = projectPath,
                SpecAPIVersion = apiVersion,
                ApiReleaseType = ApiReleaseType.GA,
                Status = "Finished",
                AttestationStatus = "Completed",
                ActiveSpecPullRequest = specPrUrl,
                SDKInfo = [new SDKInfo { Language = "Python", ReleaseStatus = "Released" }]
            };
            var mockDevOps = (MockDevOpsService)devOpsService;
            mockDevOps.ConfiguredReleasePlanForTypeSpecPathAndApiVersion = finishedPlan;
            mockDevOps.ConfiguredReleasePlanForTypeSpecPathAndApiVersionKey = projectPath;
            mockDevOps.ConfiguredApiVersionForTypeSpecPathAndApiVersion = apiVersion;
            mockDevOps.ConfiguredReleasePlanForSpecPrUrl = finishedPlan;

            var response = await releasePlanTool.CreateReleasePlan(
                null,
                "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                "July 2025",
                "GA",
                specPullRequestUrl: specPrUrl,
                isTestReleasePlan: true);

            Assert.That(response.ResponseError, Is.Null);
            Assert.That(response.Message, Is.EqualTo("Created release plan."));
            Assert.That(response.ReleasePlanDetails?.WorkItemId, Is.EqualTo(1));
            Assert.That(response.ReleasePlanDetails?.SpecAPIVersion, Is.EqualTo(apiVersion));
            Assert.That(response.ReleasePlanDetails!.SDKInfo.All(sdk => sdk.ReleaseStatus != "Released"), Is.True);
        }

        [Test]
        public async Task Test_Create_releasePlan_reuses_unfinished_version_match_without_creating()
        {
            const string projectPath = "specification/testcontoso/Contoso.Management";
            const string apiVersion = "2026-05-02-preview";
            var existing = new ReleasePlanWorkItem
            {
                WorkItemId = 999,
                ReleasePlanId = 50001,
                APISpecProjectPath = projectPath,
                SpecAPIVersion = apiVersion,
                ApiReleaseType = ApiReleaseType.GA,
                Status = "In Progress"
            };
            var mockDevOps = new Mock<IDevOpsService>();
            mockDevOps.Setup(x => x.GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(
                    projectPath, apiVersion, ApiReleaseType.GA, false, true, It.IsAny<CancellationToken>()))
                .ReturnsAsync(existing);
            mockDevOps.Setup(x => x.GetActiveReleasePlansByTypeSpecProjectPathAsync(
                    projectPath, ApiReleaseType.Unknown, It.IsAny<CancellationToken>()))
                .ReturnsAsync([existing]);
            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper,
                gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(),
                Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), _timeProvider);

            var response = await tool.CreateReleasePlan(
                null,
                "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                "July 2025",
                "GA",
                isTestReleasePlan: true);

            Assert.That(response.ResponseError, Is.Null);
            Assert.That(response.ReleasePlanDetails?.WorkItemId, Is.EqualTo(999));
            Assert.That(response.Message, Does.Contain("No new release plan was created"));
            mockDevOps.Verify(x => x.GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(
                projectPath, apiVersion, ApiReleaseType.GA, false, true, It.IsAny<CancellationToken>()), Times.Once);
            mockDevOps.Verify(x => x.CreateReleasePlanWorkItemAsync(
                It.IsAny<ReleasePlanWorkItem>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Test]
        public async Task Test_Create_releasePlan_without_api_version_reuses_unfinished_project_plan()
        {
            const string projectPath = "specification/testcontoso/Contoso.Management";
            var metadata = CreateDummyTypeSpecProject();
            metadata.Packages.ForEach(package => package.ApiVersion = "");
            Mock.Get(typeSpecHelper).Setup(x => x.ParseTypeSpecProjectAsync(
                    It.IsAny<string>(), It.IsAny<INpxHelper>(), It.IsAny<ILogger>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(metadata);
            var existing = new ReleasePlanWorkItem
            {
                WorkItemId = 999,
                APISpecProjectPath = projectPath,
                ApiReleaseType = ApiReleaseType.GA,
                Status = "In Progress"
            };
            var mockDevOps = new Mock<IDevOpsService>();
            mockDevOps.Setup(x => x.GetReleasePlanByTypeSpecProjectPathAsync(
                    projectPath, false, ApiReleaseType.GA, true, It.IsAny<CancellationToken>()))
                .ReturnsAsync(existing);
            mockDevOps.Setup(x => x.GetActiveReleasePlansByTypeSpecProjectPathAsync(
                    projectPath, ApiReleaseType.Unknown, It.IsAny<CancellationToken>()))
                .ReturnsAsync([existing]);
            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper,
                gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(),
                Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), _timeProvider);

            var response = await tool.CreateReleasePlan(
                null,
                "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                "July 2025",
                "GA",
                isTestReleasePlan: true);

            Assert.That(response.ResponseError, Is.Null);
            Assert.That(response.ReleasePlanDetails?.WorkItemId, Is.EqualTo(999));
            mockDevOps.Verify(x => x.GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ApiReleaseType>(), It.IsAny<bool>(), It.IsAny<bool?>(),
                It.IsAny<CancellationToken>()), Times.Never);
            mockDevOps.Verify(x => x.CreateReleasePlanWorkItemAsync(
                It.IsAny<ReleasePlanWorkItem>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Test]
        public async Task Test_Create_releasePlan_reuses_unfinished_spec_pr_plan_in_requested_test_mode()
        {
            const string projectPath = "specification/testcontoso/Contoso.Management";
            const string specPrUrl = "https://github.com/Azure/azure-rest-api-specs/pull/35446";
            var existing = new ReleasePlanWorkItem
            {
                WorkItemId = 999,
                APISpecProjectPath = projectPath,
                ApiReleaseType = ApiReleaseType.GA,
                Status = "In Progress"
            };
            var mockDevOps = new Mock<IDevOpsService>();
            mockDevOps.Setup(x => x.GetReleasePlanAsync(
                    specPrUrl, ApiReleaseType.GA, false, true, It.IsAny<CancellationToken>()))
                .ReturnsAsync(existing);
            mockDevOps.Setup(x => x.GetActiveReleasePlansByTypeSpecProjectPathAsync(
                    projectPath, ApiReleaseType.Unknown, It.IsAny<CancellationToken>()))
                .ReturnsAsync([existing]);
            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper,
                gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(),
                Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), _timeProvider);

            var response = await tool.CreateReleasePlan(
                null, "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                "July 2025", "GA", specPullRequestUrl: specPrUrl, isTestReleasePlan: true);

            Assert.That(response.ResponseError, Is.Null);
            Assert.That(response.ReleasePlanDetails?.WorkItemId, Is.EqualTo(999));
            mockDevOps.Verify(x => x.GetReleasePlanAsync(
                specPrUrl, ApiReleaseType.GA, false, true, It.IsAny<CancellationToken>()), Times.Once);
            mockDevOps.Verify(x => x.CreateReleasePlanWorkItemAsync(
                It.IsAny<ReleasePlanWorkItem>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Test]
        public async Task Test_Create_releasePlan_creates_new_plan_when_project_plan_has_different_api_version()
        {
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var existingReleasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 999,
                ReleasePlanId = 50001,
                APISpecProjectPath = "specification/testcontoso/Contoso.Management",
                SpecAPIVersion = "2025-01-01",
                ApiReleaseType = ApiReleaseType.GA,
                Status = "In Progress"
            };
            var mockDevOpsService = (MockDevOpsService)devOpsService;
            mockDevOpsService.ConfiguredReleasePlanForTypeSpecPath = existingReleasePlan;
            mockDevOpsService.ConfiguredReleasePlanForTypeSpecPathKey = existingReleasePlan.APISpecProjectPath;

            var releaseplan = await releasePlanTool.CreateReleasePlan(
                null,
                testCodeFilePath,
                "July 2025",
                "GA",
                specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446",
                isTestReleasePlan: true);

            Assert.That(releaseplan.ResponseError, Is.Null);
            Assert.That(releaseplan.ReleasePlanDetails, Is.Not.Null);
            Assert.That(releaseplan.ReleasePlanDetails?.WorkItemId, Is.EqualTo(1), "A new release plan should be created.");
            Assert.That(releaseplan.ReleasePlanDetails?.SpecAPIVersion, Is.EqualTo("2026-05-02-preview"));
        }

        [Test]
        public async Task Test_Create_releasePlan_without_spec_pr_sets_empty_spec_pull_requests()
        {
            ((MockDevOpsService)devOpsService).ConfiguredTriageProductInfo = new ProductInfo { ProductType = "Offering" };
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            ((MockDevOpsService)devOpsService).ConfiguredActiveReleasePlansForTypeSpecPath =
            [
                new ReleasePlanWorkItem { WorkItemId = 801, ReleasePlanId = 81, SDKReleaseMonth = "January 2020" }
            ];
            var releaseplan = await releasePlanTool.CreateReleasePlan(null, 
                testCodeFilePath,
                "July 2025",
                "GA",
                serviceTreeId: "87654321-4321-8765-1234-210987654321",
                productTreeId: "12345678-1234-5678-9012-123456789012",
                isTestReleasePlan: true);
            Assert.IsNotNull(releaseplan);
            Assert.IsNull(releaseplan.ResponseError, $"Unexpected error: {releaseplan.ResponseError}");
            var releasePlanDetails = releaseplan.ReleasePlanDetails as ReleasePlanWorkItem;
            Assert.IsNotNull(releasePlanDetails);
            Assert.That(releasePlanDetails.SpecPullRequests, Is.Empty);
            Assert.That(releaseplan.Warnings, Is.Null);
        }

        [Test]
        public async Task Test_Create_releasePlan_allows_different_release_type_for_same_spec_pr()
        {
            // Arrange: configure the mock to return an existing GA release plan for the spec PR
            var mockDevOpsService = new MockDevOpsService
            {
                ConfiguredReleasePlanForSpecPrUrl = new ReleasePlanWorkItem
                {
                    WorkItemId = 42,
                    ReleasePlanId = 10,
                    Title = "Existing GA Release Plan",
                    ReleasePlanType = "GA" // ApiReleaseType.GA
                }
            };

            var tool = new ReleasePlanTool(
                mockDevOpsService,
                gitHelper,
                typeSpecHelper,
                logger,
                userHelper,
                gitHubService,
                environmentHelper,
                inputSanitizer,
                httpClient,
                Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), _timeProvider);

            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var specPrUrl = "https://github.com/Azure/azure-rest-api-specs/pull/35446";

            // Act: create a Public Preview plan using the same spec PR (should succeed because release type differs)
            var releaseplan = await tool.CreateReleasePlan(null, 
                testCodeFilePath,
                "July 2025",
                "Public Preview",
                specPullRequestUrl: specPrUrl,
                isTestReleasePlan: true);

            // Assert: creation succeeds
            Assert.IsNotNull(releaseplan);
            Assert.IsNull(releaseplan.ResponseError, $"Unexpected error: {releaseplan.ResponseError}");
            Assert.IsNotNull(releaseplan.ReleasePlanDetails);
            Assert.Greater(releaseplan.ReleasePlanDetails.WorkItemId, 0);
        }

        [Test]
        public async Task Test_Create_releasePlan_blocks_same_release_type_for_same_spec_pr()
        {
            // Arrange: configure the mock to return an existing GA release plan for the spec PR
            var mockDevOpsService = new MockDevOpsService
            {
                ConfiguredReleasePlanForSpecPrUrl = new ReleasePlanWorkItem
                {
                    WorkItemId = 42,
                    ReleasePlanId = 10,
                    Title = "Existing GA Release Plan",
                    ReleasePlanType = "GA" // ApiReleaseType.GA
                }
            };

            var tool = new ReleasePlanTool(
                mockDevOpsService,
                gitHelper,
                typeSpecHelper,
                logger,
                userHelper,
                gitHubService,
                environmentHelper,
                inputSanitizer,
                httpClient,
                Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), _timeProvider);

            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var specPrUrl = "https://github.com/Azure/azure-rest-api-specs/pull/35446";

            // Act: attempt to create another GA plan for the same spec PR (should be blocked)
            var releaseplan = await tool.CreateReleasePlan(null, 
                testCodeFilePath,
                "July 2025",
                "GA",
                specPullRequestUrl: specPrUrl,
                isTestReleasePlan: true);

            // Assert: returns existing plan with a message instead of creating a new one
            Assert.IsNotNull(releaseplan);
            Assert.IsNull(releaseplan.ResponseError);
            Assert.That(releaseplan.Message, Does.Contain("release plan already exists"));
            Assert.That(releaseplan.ReleasePlanDetails?.WorkItemId, Is.EqualTo(42));
        }

        
        [Test]
        public async Task Test_Get_Release_Plan_by_spec_pull_request_url()
        {
            var releaseplan = await releasePlanTool.GetReleasePlan(specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446");
            Assert.IsNotNull(releaseplan);
            Assert.IsNull(releaseplan.ResponseError);
            Assert.IsNotNull(releaseplan.ReleasePlanDetails);
            Assert.That(releaseplan.Message, Does.Contain("Successfully retrieved release plan"));
        }

        [TestCase("work-item")]
        [TestCase("release-plan")]
        [TestCase("spec-pr")]
        [TestCase("typespec")]
        [TestCase("api-version")]
        public async Task Test_Get_Release_Plan_omits_sdk_pr_status_without_fetching_github_for_each_identifier(string identifier)
        {
            const string typeSpecProjectPath = "specification/testcontoso/Contoso.Management";
            const string specPullRequestUrl = "https://github.com/Azure/azure-rest-api-specs/pull/35446";
            const string apiVersion = "2026-07-03-preview";
            (string Language, string Repository, string StoredStatus)[] sdks =
            [
                (".NET", "azure-sdk-for-net", "Merged"),
                ("JavaScript", "azure-sdk-for-js", "Ready for review"),
                ("Python", "azure-sdk-for-python", "Failed to generate SDK"),
                ("Java", "azure-sdk-for-java", "Closed"),
                ("Go", "azure-sdk-for-go", "")
            ];
            var releasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 777,
                ReleasePlanId = 77,
                // The missing project path produces existing spec guidance that must be retained.
                ActiveSpecPullRequest = specPullRequestUrl,
                SDKInfo = sdks.Select(sdk => new SDKInfo
                {
                    Language = sdk.Language,
                    SdkPullRequestUrl = $"https://github.com/Azure/{sdk.Repository}/pull/1",
                    PullRequestStatus = sdk.StoredStatus,
                    GenerationStatus = "Completed",
                    ReleaseStatus = "Pending"
                }).ToList()
            };
            var mockDevOps = new Mock<IDevOpsService>(MockBehavior.Strict);
            mockDevOps.Setup(x => x.GetReleasePlanForWorkItemAsync(777, It.IsAny<CancellationToken>())).ReturnsAsync(releasePlan);
            mockDevOps.Setup(x => x.GetReleasePlanAsync(77, It.IsAny<CancellationToken>(), false)).ReturnsAsync(releasePlan);
            mockDevOps.Setup(x => x.GetReleasePlanAsync(specPullRequestUrl, ApiReleaseType.Unknown, true, null, It.IsAny<CancellationToken>())).ReturnsAsync(releasePlan);
            mockDevOps.Setup(x => x.GetReleasePlanByTypeSpecProjectPathAsync(typeSpecProjectPath, It.IsAny<bool>(), ApiReleaseType.Unknown, null, It.IsAny<CancellationToken>())).ReturnsAsync(releasePlan);
            mockDevOps.Setup(x => x.GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(typeSpecProjectPath, apiVersion, ApiReleaseType.PublicPreview, true, null, It.IsAny<CancellationToken>())).ReturnsAsync(releasePlan);
            var mockGitHub = new Mock<IGitHubService>(MockBehavior.Strict);
            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper, mockGitHub.Object, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());

            var response = identifier switch
            {
                "work-item" => await tool.GetReleasePlan(workItemId: 777),
                "release-plan" => await tool.GetReleasePlan(releasePlanId: 77),
                "spec-pr" => await tool.GetReleasePlan(specPullRequestUrl: specPullRequestUrl),
                "typespec" => await tool.GetReleasePlan(typeSpecProjectPath: typeSpecProjectPath),
                _ => await tool.GetReleasePlan(typeSpecProjectPath: typeSpecProjectPath, apiReleaseType: "Public Preview", apiVersion: apiVersion)
            };

            Assert.That(response.ResponseError, Is.Null);
            Assert.That(response.Warnings, Is.Null);
            Assert.That(response.NextSteps, Has.Some.Contains("set the TypeSpec project path"));
            Assert.That(response.NextSteps, Has.Some.Contains("release plan dashboard").And.Contains("not current PR status"));
            Assert.That(new OutputHelper(OutputHelper.OutputModes.Plain).Format(response), Does.Contain("release plan dashboard").And.Contain(response.ReleasePlanLink));

            using var document = JsonDocument.Parse(new OutputHelper(OutputHelper.OutputModes.Json).Format(response));
            var sdkDetails = document.RootElement.GetProperty("release_plan_details").GetProperty("SDKInfo");
            Assert.That(sdkDetails.GetArrayLength(), Is.EqualTo(sdks.Length));
            for (var index = 0; index < sdks.Length; index++)
            {
                Assert.That(sdkDetails[index].TryGetProperty("PullRequestStatus", out _), Is.False);
                Assert.That(sdkDetails[index].GetProperty("SdkPullRequestUrl").GetString(), Is.EqualTo(releasePlan.SDKInfo[index].SdkPullRequestUrl));
                Assert.That(sdkDetails[index].GetProperty("GenerationStatus").GetString(), Is.EqualTo("Completed"));
                Assert.That(sdkDetails[index].GetProperty("ReleaseStatus").GetString(), Is.EqualTo("Pending"));
                Assert.That(response.ReleasePlanDetails!.SDKInfo[index].PullRequestStatus, Is.EqualTo(sdks[index].StoredStatus), "Stored PR status remains available to internal release-plan selection.");
            }
            Assert.That(mockDevOps.Invocations, Has.Count.EqualTo(1), "Reading the plan must not write SDK PR status back to Azure DevOps.");
            mockGitHub.VerifyNoOtherCalls();
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("  ")]
        public async Task Test_Get_Release_Plan_omits_stored_pr_status_even_without_pr_url(string? prUrl)
        {
            var sdk = new SDKInfo
            {
                Language = "Python",
                SdkPullRequestUrl = prUrl!,
                PullRequestStatus = "Failed to generate SDK",
                GenerationStatus = "Completed"
            };
            var mockGitHub = new Mock<IGitHubService>(MockBehavior.Strict);
            var mockDevOps = new Mock<IDevOpsService>(MockBehavior.Strict);
            mockDevOps.Setup(x => x.GetReleasePlanAsync(77, It.IsAny<CancellationToken>(), false))
                .ReturnsAsync(new ReleasePlanWorkItem { ReleasePlanId = 77, SDKInfo = [sdk] });
            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper, mockGitHub.Object, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());

            var response = await tool.GetReleasePlan(releasePlanId: 77);

            Assert.That(response.ResponseError, Is.Null);
            Assert.That(response.Warnings, Is.Null);
            Assert.That(response.NextSteps, Is.Null);
            Assert.That(response.ReleasePlanDetails!.SDKInfo.Single().PullRequestStatus, Is.EqualTo("Failed to generate SDK"));
            Assert.That(response.ReleasePlanDetails.SDKInfo.Single().GenerationStatus, Is.EqualTo("Completed"));
            using var document = JsonDocument.Parse(new OutputHelper(OutputHelper.OutputModes.Mcp).Format(response));
            Assert.That(document.RootElement.GetProperty("release_plan_details").GetProperty("SDKInfo")[0].TryGetProperty("PullRequestStatus", out _), Is.False);
            mockGitHub.VerifyNoOtherCalls();
            mockDevOps.Verify(x => x.GetReleasePlanAsync(77, It.IsAny<CancellationToken>(), false), Times.Once);
            mockDevOps.VerifyNoOtherCalls();
        }

        [Test]
        public async Task Test_Get_Release_Plan_by_typespec_project_path()
        {
            var mockDevOps = new Mock<IDevOpsService>();
            var expectedReleasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 777,
                ReleasePlanId = 77,
                IsDataPlane = true
            };
            mockDevOps.Setup(x => x.GetReleasePlanByTypeSpecProjectPathAsync("specification/testcontoso/Contoso.Management", It.IsAny<bool>(), It.IsAny<ApiReleaseType>(), null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(expectedReleasePlan);

            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());

            var releaseplan = await tool.GetReleasePlan(typeSpecProjectPath: "specification/testcontoso/Contoso.Management");
            Assert.IsNotNull(releaseplan);
            Assert.IsNull(releaseplan.ResponseError);
            Assert.IsNotNull(releaseplan.ReleasePlanDetails);
            Assert.That(releaseplan.ReleasePlanDetails.WorkItemId, Is.EqualTo(777));
        }

        [Test]
        public async Task Test_Get_Release_Plan_by_typespec_project_path_and_api_version()
        {
            const string typeSpecProjectPath = "specification/testcontoso/Contoso.Management";
            const string apiVersion = "2024-01-01";
            var mockDevOps = new Mock<IDevOpsService>();
            var expectedReleasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 778,
                ReleasePlanId = 78,
                SpecAPIVersion = apiVersion
            };
            mockDevOps.Setup(x => x.GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(typeSpecProjectPath, apiVersion, ApiReleaseType.GA, true, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(expectedReleasePlan);

            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());

            var response = await tool.GetReleasePlan(typeSpecProjectPath: typeSpecProjectPath, apiReleaseType: "GA", apiVersion: apiVersion);

            Assert.That(response.ResponseError, Is.Null);
            Assert.That(response.ReleasePlanDetails?.WorkItemId, Is.EqualTo(778));
            mockDevOps.Verify(x => x.GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(typeSpecProjectPath, apiVersion, ApiReleaseType.GA, true, null, It.IsAny<CancellationToken>()), Times.Once);
            mockDevOps.Verify(x => x.GetReleasePlanByTypeSpecProjectPathAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<ApiReleaseType>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Test]
        public async Task Test_Get_Release_Plan_by_spec_pull_request_and_api_version_uses_typespec_version_lookup()
        {
            const string typeSpecProjectPath = "specification/testcontoso/Contoso.Management";
            const string specPullRequestUrl = "https://github.com/Azure/azure-rest-api-specs/pull/35446";
            const string apiVersion = "2024-01-01-preview";
            var mockDevOps = new Mock<IDevOpsService>();
            var expectedReleasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 779,
                ReleasePlanId = 79,
                SpecAPIVersion = apiVersion
            };
            string? capturedTypeSpecProjectPath = null;
            string? capturedApiVersion = null;
            ApiReleaseType capturedApiReleaseType = ApiReleaseType.Unknown;
            mockDevOps.Setup(x => x.GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ApiReleaseType>(), true, null, It.IsAny<CancellationToken>()))
                .Callback((string path, string version, ApiReleaseType releaseType, bool _, bool? _, CancellationToken _) =>
                {
                    capturedTypeSpecProjectPath = path;
                    capturedApiVersion = version;
                    capturedApiReleaseType = releaseType;
                })
                .ReturnsAsync(expectedReleasePlan);

            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());

            var response = await tool.GetReleasePlan(specPullRequestUrl: specPullRequestUrl, typeSpecProjectPath: typeSpecProjectPath, apiReleaseType: "Public Preview", apiVersion: apiVersion);

            Assert.That(response.ResponseError, Is.Null);
            Assert.That(response.ReleasePlanDetails?.WorkItemId, Is.EqualTo(779));
            Assert.That(capturedTypeSpecProjectPath, Is.EqualTo(typeSpecProjectPath));
            Assert.That(capturedApiVersion, Is.EqualTo(apiVersion));
            Assert.That(capturedApiReleaseType, Is.EqualTo(ApiReleaseType.PublicPreview));
            mockDevOps.Verify(x => x.GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(typeSpecProjectPath, apiVersion, ApiReleaseType.PublicPreview, true, null, It.IsAny<CancellationToken>()), Times.Once);
            mockDevOps.Verify(x => x.GetReleasePlanAsync(It.IsAny<string>(), It.IsAny<ApiReleaseType>(), It.IsAny<bool>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Test]
        public async Task Test_Get_Release_Plan_with_api_version_requires_typespec_project_path()
        {
            var response = await releasePlanTool.GetReleasePlan(
                specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446",
                apiVersion: "2024-01-01");

            Assert.That(response.ResponseError, Does.Contain("TypeSpec project path is required"));
        }

        [Test]
        public async Task Test_Get_Release_Plan_with_api_version_requires_api_release_type()
        {
            var response = await releasePlanTool.GetReleasePlan(
                typeSpecProjectPath: "specification/testcontoso/Contoso.Management",
                apiVersion: "2024-01-01");

            Assert.That(response.ResponseError, Does.Contain("API release type is required"));
        }

        [Test]
        public async Task Test_Get_Release_Plan_with_api_version_rejects_invalid_api_release_type()
        {
            var response = await releasePlanTool.GetReleasePlan(
                typeSpecProjectPath: "specification/testcontoso/Contoso.Management",
                apiReleaseType: "invalid",
                apiVersion: "2024-01-01");

            Assert.That(response.ResponseError, Does.Contain("Invalid API release type"));
        }

        [Test]
        public async Task Test_Get_Release_Plan_warns_about_project_schedule_risks()
        {
            const string typeSpecProjectPath = "specification/testcontoso/Contoso.Management";
            var mockDevOps = new Mock<IDevOpsService>();
            var expectedReleasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 777,
                ReleasePlanId = 77,
                APISpecProjectPath = typeSpecProjectPath,
                SDKReleaseMonth = "October 2026"
            };
            var pastDuePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 801,
                ReleasePlanId = 81,
                APISpecProjectPath = typeSpecProjectPath,
                SDKReleaseMonth = "August 2026",
                SDKInfo =
                [
                    new SDKInfo
                    {
                        Language = "Python",
                        SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-python/pull/1",
                        PullRequestStatus = "Open"
                    }
                ]
            };
            var dueSoonPlan = new ReleasePlanWorkItem
            {
                WorkItemId = 802,
                ReleasePlanId = 82,
                APISpecProjectPath = typeSpecProjectPath,
                SDKReleaseMonth = "September 2026"
            };
            var autoPlan = new ReleasePlanWorkItem
            {
                WorkItemId = 803,
                ReleasePlanId = 83,
                APISpecProjectPath = typeSpecProjectPath,
                SDKReleaseMonth = "auto",
                CreatedDate = new DateTime(2026, 8, 26, 0, 0, 0, DateTimeKind.Utc)
            };
            var dueAutoPlan = new ReleasePlanWorkItem
            {
                WorkItemId = 804,
                ReleasePlanId = 84,
                APISpecProjectPath = typeSpecProjectPath,
                SDKReleaseMonth = "auto",
                CreatedDate = new DateTime(2026, 8, 25, 0, 0, 0, DateTimeKind.Utc)
            };
            mockDevOps.Setup(x => x.GetReleasePlanByTypeSpecProjectPathAsync(typeSpecProjectPath, It.IsAny<bool>(), It.IsAny<ApiReleaseType>(), null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(expectedReleasePlan);
            mockDevOps.Setup(x => x.GetActiveReleasePlansByTypeSpecProjectPathAsync(typeSpecProjectPath, ApiReleaseType.Unknown, It.IsAny<CancellationToken>()))
                .ReturnsAsync([pastDuePlan, dueSoonPlan, autoPlan, dueAutoPlan, expectedReleasePlan]);
            var timeProvider = new FixedTimeProvider(new DateTimeOffset(2026, 9, 24, 0, 0, 0, TimeSpan.Zero));
            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), timeProvider);

            var response = await tool.GetReleasePlan(typeSpecProjectPath: typeSpecProjectPath);

            Assert.That(response.Warnings, Has.Some.Contains("Release plan 81").And.Contains("past due"));
            Assert.That(response.Warnings, Has.Some.Contains("Release plan 82").And.Contains("October 1, 2026"));
            Assert.That(response.Warnings, Has.None.Contains("Release plan 77"));
            Assert.That(response.Warnings, Has.None.Contains("Release plan 83"));
            Assert.That(response.Warnings, Has.Some.Contains("Release plan 84").And.Contains("abandoned in 30 more days"));
            Assert.That(response.NextSteps, Has.Some.Contains("azsdk_update_release_plan_target"));
            Assert.That(response.NextSteps, Has.Some.Contains("abandon"));
        }

        [TestCase("work-item")]
        [TestCase("release-plan")]
        [TestCase("spec-pr")]
        public async Task Test_Get_Release_Plan_warns_for_each_identifier(string identifier)
        {
            const string typeSpecProjectPath = "specification/testcontoso/Contoso.Management";
            const string specPullRequestUrl = "https://github.com/Azure/azure-rest-api-specs/pull/35446";
            var mockDevOps = new Mock<IDevOpsService>();
            var releasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 777,
                ReleasePlanId = 77,
                APISpecProjectPath = typeSpecProjectPath,
                SDKReleaseMonth = "August 2026"
            };
            mockDevOps.Setup(x => x.GetReleasePlanForWorkItemAsync(releasePlan.WorkItemId, It.IsAny<CancellationToken>())).ReturnsAsync(releasePlan);
            mockDevOps.Setup(x => x.GetReleasePlanAsync(releasePlan.ReleasePlanId, It.IsAny<CancellationToken>(), false)).ReturnsAsync(releasePlan);
            mockDevOps.Setup(x => x.GetReleasePlanAsync(specPullRequestUrl, ApiReleaseType.Unknown, true, null, It.IsAny<CancellationToken>())).ReturnsAsync(releasePlan);
            mockDevOps.Setup(x => x.GetActiveReleasePlansByTypeSpecProjectPathAsync(typeSpecProjectPath, ApiReleaseType.Unknown, It.IsAny<CancellationToken>())).ReturnsAsync([releasePlan]);
            var timeProvider = new FixedTimeProvider(new DateTimeOffset(2026, 9, 24, 0, 0, 0, TimeSpan.Zero));
            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), timeProvider);

            var response = identifier switch
            {
                "work-item" => await tool.GetReleasePlan(workItemId: releasePlan.WorkItemId),
                "release-plan" => await tool.GetReleasePlan(releasePlanId: releasePlan.ReleasePlanId),
                _ => await tool.GetReleasePlan(specPullRequestUrl: specPullRequestUrl)
            };

            Assert.That(response.ResponseError, Is.Null);
            Assert.That(response.Warnings, Has.Some.Contains("Release plan 77").And.Contains("past due"));
        }

        [TestCase(23, false)]
        [TestCase(24, true)]
        public async Task Test_Get_Release_Plan_due_soon_window_is_inclusive(int dayOfMonth, bool expectedWarning)
        {
            const string typeSpecProjectPath = "specification/testcontoso/Contoso.Management";
            var mockDevOps = new Mock<IDevOpsService>();
            var requestedPlan = new ReleasePlanWorkItem
            {
                WorkItemId = 777,
                ReleasePlanId = 77,
                APISpecProjectPath = typeSpecProjectPath,
                SDKReleaseMonth = "October 2026"
            };
            var septemberPlan = new ReleasePlanWorkItem
            {
                WorkItemId = 802,
                ReleasePlanId = 82,
                APISpecProjectPath = typeSpecProjectPath,
                SDKReleaseMonth = "September 2026"
            };
            mockDevOps.Setup(x => x.GetReleasePlanByTypeSpecProjectPathAsync(typeSpecProjectPath, It.IsAny<bool>(), It.IsAny<ApiReleaseType>(), null, It.IsAny<CancellationToken>())).ReturnsAsync(requestedPlan);
            mockDevOps.Setup(x => x.GetActiveReleasePlansByTypeSpecProjectPathAsync(typeSpecProjectPath, ApiReleaseType.Unknown, It.IsAny<CancellationToken>())).ReturnsAsync([requestedPlan, septemberPlan]);
            var timeProvider = new FixedTimeProvider(new DateTimeOffset(2026, 9, dayOfMonth, 0, 0, 0, TimeSpan.Zero));
            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), timeProvider);

            var response = await tool.GetReleasePlan(typeSpecProjectPath: typeSpecProjectPath);

            Assert.That(response.Warnings?.Any(warning => warning.Contains("Release plan 82", StringComparison.Ordinal)) ?? false, Is.EqualTo(expectedWarning));
        }

        [Test]
        public async Task Test_Get_Release_Plan_reports_schedule_scan_failure_as_warning()
        {
            const string typeSpecProjectPath = "specification/testcontoso/Contoso.Management";
            var mockDevOps = new Mock<IDevOpsService>();
            var releasePlan = new ReleasePlanWorkItem { WorkItemId = 777, APISpecProjectPath = typeSpecProjectPath };
            mockDevOps.Setup(x => x.GetReleasePlanByTypeSpecProjectPathAsync(typeSpecProjectPath, It.IsAny<bool>(), It.IsAny<ApiReleaseType>(), null, It.IsAny<CancellationToken>())).ReturnsAsync(releasePlan);
            mockDevOps.Setup(x => x.GetActiveReleasePlansByTypeSpecProjectPathAsync(typeSpecProjectPath, ApiReleaseType.Unknown, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("query failed"));
            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());

            var response = await tool.GetReleasePlan(typeSpecProjectPath: typeSpecProjectPath);

            Assert.That(response.ResponseError, Is.Null);
            Assert.That(response.Warnings, Has.Some.Contains("Unable to check other release plans"));
        }

        [Test]
        public void Test_Get_Release_Plan_propagates_schedule_scan_cancellation()
        {
            const string typeSpecProjectPath = "specification/testcontoso/Contoso.Management";
            var mockDevOps = new Mock<IDevOpsService>();
            var releasePlan = new ReleasePlanWorkItem { WorkItemId = 777, APISpecProjectPath = typeSpecProjectPath };
            mockDevOps.Setup(x => x.GetReleasePlanByTypeSpecProjectPathAsync(typeSpecProjectPath, It.IsAny<bool>(), It.IsAny<ApiReleaseType>(), null, It.IsAny<CancellationToken>())).ReturnsAsync(releasePlan);
            mockDevOps.Setup(x => x.GetActiveReleasePlansByTypeSpecProjectPathAsync(typeSpecProjectPath, ApiReleaseType.Unknown, It.IsAny<CancellationToken>())).ThrowsAsync(new OperationCanceledException());
            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());

            Assert.ThrowsAsync<OperationCanceledException>(async () => await tool.GetReleasePlan(typeSpecProjectPath: typeSpecProjectPath));
        }

        [Test]
        public async Task Test_Get_Release_Plan_by_absolute_typespec_project_path()
        {
            var mockDevOps = new Mock<IDevOpsService>();
            var expectedReleasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 777,
                ReleasePlanId = 77,
                IsDataPlane = true
            };
            mockDevOps.Setup(x => x.GetReleasePlanByTypeSpecProjectPathAsync("specification/testcontoso/Contoso.Management", It.IsAny<bool>(), It.IsAny<ApiReleaseType>(), null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(expectedReleasePlan);

            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());

            var absolutePath = Path.GetFullPath("TypeSpecTestData/specification/testcontoso/Contoso.Management");
            var releaseplan = await tool.GetReleasePlan(typeSpecProjectPath: absolutePath);
            Assert.IsNotNull(releaseplan);
            Assert.IsNull(releaseplan.ResponseError);
            Assert.IsNotNull(releaseplan.ReleasePlanDetails);
            Assert.That(releaseplan.ReleasePlanDetails.WorkItemId, Is.EqualTo(777));
        }

        [Test]
        public async Task Test_Get_Release_Plan_with_no_params_returns_error()
        {
            var releaseplan = await releasePlanTool.GetReleasePlan();
            Assert.IsNotNull(releaseplan);
            Assert.IsNotNull(releaseplan.ResponseError);
            Assert.That(releaseplan.ResponseError, Does.Contain("At least one of the following options must be provided"));
        }

        [Test]
        public async Task Test_GetReleasePlan_by_typespec_path_with_no_matching_plan_returns_error()
        {
            var result = await releasePlanTool.GetReleasePlan(typeSpecProjectPath: "specification/nonexistent/Service");
            Assert.IsNotNull(result);
            Assert.IsNotNull(result.ResponseError);
            Assert.That(result.ResponseError, Does.Contain("Failed to get release plan details"));
        }

        private sealed class FixedTimeProvider(DateTimeOffset now, TimeZoneInfo? localTimeZone = null) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => now;

            public override TimeZoneInfo LocalTimeZone => localTimeZone ?? TimeZoneInfo.Utc;
        }

        [Test]
        public async Task Test_Update_SDK_Details_In_Release_Plan()
        {
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var project = TypeSpecProject.ParseTypeSpecConfig(testCodeFilePath);
            project.Packages = new List<PackageInfo>
            {
                new() { PackageName = "Azure.ResourceManager.Contoso", Language = SdkLanguage.DotNet },
                new() { PackageName = "azure-mgmt-contoso", Language = SdkLanguage.Python },
                new() { PackageName = "com.azure.resourcemanager.contoso", Language = SdkLanguage.Java },
                new() { PackageName = "@azure/arm-contoso", Language = SdkLanguage.JavaScript },
                new() { PackageName = "sdk/resourcemanager/contoso/armcontoso", Language = SdkLanguage.Go }
            };
            var tool = CreateReleasePlanToolWithMockedTypeSpec(testCodeFilePath, project);
            var updateStatus = await tool.UpdateSDKDetailsInReleasePlan(100, testCodeFilePath, CancellationToken.None);
            Assert.That(updateStatus.Message, Does.Contain("Updated SDK details in release plan"));
        }

        [Test]
        public async Task Test_Update_SDK_Details_accepts_azure_rest_JavaScript_package()
        {
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var project = TypeSpecProject.ParseTypeSpecConfig(testCodeFilePath);
            project.Packages =
            [
                new PackageInfo { PackageName = "@azure-rest/ai-content-safety", Language = SdkLanguage.JavaScript }
            ];

            var tool = CreateReleasePlanToolWithMockedTypeSpec(testCodeFilePath, project);
            var updateStatus = await tool.UpdateSDKDetailsInReleasePlan(100, testCodeFilePath, CancellationToken.None);

            Assert.That(updateStatus.ResponseError, Is.Null);
            Assert.That(updateStatus.Message, Does.Contain("Language: JavaScript, Package name: @azure-rest/ai-content-safety"));
        }

        [Test]
        public async Task Test_Update_SDK_Details_Mgmt_language_excl()
        {
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var project = TypeSpecProject.ParseTypeSpecConfig(testCodeFilePath);
            project.Packages = new List<PackageInfo>
            {
                new() { PackageName = "Azure.ResourceManager.Contoso", Language = SdkLanguage.DotNet },
                new() { PackageName = "@azure/arm-contoso", Language = SdkLanguage.JavaScript }
            };
            var tool = CreateReleasePlanToolWithMockedTypeSpec(testCodeFilePath, project);
            var updateStatus = await tool.UpdateSDKDetailsInReleasePlan(100, testCodeFilePath, CancellationToken.None);
            Assert.That(updateStatus.Message, Does.Contain("Updated SDK details in release plan"));
            Assert.That(updateStatus.Message, Does.Contain("Important: The following languages have missing emitter configuration in the TypeSpec project:"));
            Assert.True(updateStatus.NextSteps?.Contains("Configure the TypeSpec emitter for missing languages in tspconfig.yaml, or provide a justification for language exclusion.") ?? false);
        }

        [Test]
        public async Task Test_Update_SDK_Details_Data_language_excl()
        {
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var project = TypeSpecProject.ParseTypeSpecConfig(testCodeFilePath);
            project.Packages = new List<PackageInfo>
            {
                new() { PackageName = "Azure.Contoso", Language = SdkLanguage.DotNet },
                new() { PackageName = "@azure/contoso", Language = SdkLanguage.JavaScript }
            };
            var tool = CreateReleasePlanToolWithMockedTypeSpec(testCodeFilePath, project);
            var updateStatus = await tool.UpdateSDKDetailsInReleasePlan(1001, testCodeFilePath, CancellationToken.None);
            Assert.That(updateStatus.Message, Does.Contain("Updated SDK details in release plan"));
            Assert.That(updateStatus.Message, Does.Contain("Important: The following languages have missing emitter configuration in the TypeSpec project:"));
            Assert.That(updateStatus.NextSteps?.Contains("Configure the TypeSpec emitter for missing languages in tspconfig.yaml, or provide a justification for language exclusion.") ?? false);
        }

        [Test]
        public async Task Test_Update_SDK_Details_sets_MissingEmitterConfig_status_for_missing_languages()
        {
            // When a required language has no emitter configuration in the TypeSpec project,
            // the tool must set ReleaseExclusionStatus to "MissingEmitterConfig" (not "Requested")
            // so that the dashboard can display a distinct "Missing emitter configuration" label.
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var project = TypeSpecProject.ParseTypeSpecConfig(testCodeFilePath);
            project.Packages = new List<PackageInfo>
            {
                new() { PackageName = "Azure.ResourceManager.Contoso", Language = SdkLanguage.DotNet },
                new() { PackageName = "@azure/arm-contoso", Language = SdkLanguage.JavaScript }
            };

            Dictionary<string, string>? capturedFields = null;
            var mockDevOps = new Mock<IDevOpsService>();
            var releasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 100,
                ReleasePlanId = 1,
                IsManagementPlane = true
            };
            mockDevOps.Setup(x => x.ResolveReleasePlanByIdAsync(100, It.IsAny<CancellationToken>())).ReturnsAsync(releasePlan);
            mockDevOps.Setup(x => x.UpdateReleasePlanSDKDetailsAsync(It.IsAny<int>(), It.IsAny<List<SDKInfo>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            mockDevOps.Setup(x => x.UpdateWorkItemAsync(It.IsAny<int>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
                .Callback<int, Dictionary<string, string>, CancellationToken>((_, fields, _) => capturedFields = fields)
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem { Id = 100 });

            var mockTypeSpecHelper = new Mock<ITypeSpecHelper>();
            mockTypeSpecHelper.Setup(x => x.IsValidTypeSpecProjectPath(testCodeFilePath)).Returns(true);
            mockTypeSpecHelper.Setup(x => x.ParseTypeSpecProjectAsync(testCodeFilePath, It.IsAny<INpxHelper>(), It.IsAny<ILogger>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(project);

            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, mockTypeSpecHelper.Object, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());
            var updateStatus = await tool.UpdateSDKDetailsInReleasePlan(100, testCodeFilePath, CancellationToken.None);

            Assert.That(updateStatus.ResponseError, Is.Null);
            Assert.That(updateStatus.Message, Does.Contain("missing emitter configuration"));
            // The work item must be updated with "MissingEmitterConfig" (not "Requested") for languages
            // that do not have an emitter entry in the TypeSpec project.
            Assert.IsNotNull(capturedFields, "UpdateWorkItemAsync should have been called");
            Assert.That(capturedFields!.Values, Has.All.EqualTo("MissingEmitterConfig"));
            Assert.That(capturedFields.Values, Does.Not.Contain("Requested"));
        }

        [Test]
        public async Task Test_Update_SDK_Details_preserves_requested_and_approved_exclusion_status_for_missing_languages()
        {
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var project = TypeSpecProject.ParseTypeSpecConfig(testCodeFilePath);
            project.Packages = new List<PackageInfo>
            {
                new() { PackageName = "Azure.ResourceManager.Contoso", Language = SdkLanguage.DotNet },
                new() { PackageName = "@azure/arm-contoso", Language = SdkLanguage.JavaScript }
            };

            Dictionary<string, string>? capturedFields = null;
            var mockDevOps = new Mock<IDevOpsService>();
            var releasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 100,
                ReleasePlanId = 1,
                IsManagementPlane = true,
                SDKInfo =
                [
                    new SDKInfo { Language = "Python", ReleaseExclusionStatus = "Requested" },
                    new SDKInfo { Language = "Go", ReleaseExclusionStatus = "Approved" }
                ]
            };
            mockDevOps.Setup(x => x.ResolveReleasePlanByIdAsync(100, It.IsAny<CancellationToken>())).ReturnsAsync(releasePlan);
            mockDevOps.Setup(x => x.UpdateReleasePlanSDKDetailsAsync(It.IsAny<int>(), It.IsAny<List<SDKInfo>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            mockDevOps.Setup(x => x.UpdateWorkItemAsync(It.IsAny<int>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
                .Callback<int, Dictionary<string, string>, CancellationToken>((_, fields, _) => capturedFields = fields)
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem { Id = 100 });

            var mockTypeSpecHelper = new Mock<ITypeSpecHelper>();
            mockTypeSpecHelper.Setup(x => x.IsValidTypeSpecProjectPath(testCodeFilePath)).Returns(true);
            mockTypeSpecHelper.Setup(x => x.ParseTypeSpecProjectAsync(testCodeFilePath, It.IsAny<INpxHelper>(), It.IsAny<ILogger>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(project);

            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, mockTypeSpecHelper.Object, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());
            var updateStatus = await tool.UpdateSDKDetailsInReleasePlan(100, testCodeFilePath, CancellationToken.None);

            Assert.That(updateStatus.ResponseError, Is.Null);
            Assert.That(updateStatus.Message, Does.Contain("[Java]"));
            Assert.IsNotNull(capturedFields, "UpdateWorkItemAsync should have been called");
            Assert.That(capturedFields, Has.Count.EqualTo(1));
            Assert.That(capturedFields, Contains.Key("Custom.ReleaseExclusionStatusForJava"));
            Assert.That(capturedFields!["Custom.ReleaseExclusionStatusForJava"], Is.EqualTo("MissingEmitterConfig"));
            Assert.That(capturedFields.ContainsKey("Custom.ReleaseExclusionStatusForPython"), Is.False);
            Assert.That(capturedFields.ContainsKey("Custom.ReleaseExclusionStatusForGo"), Is.False);
        }

        [Test]
        public async Task Test_Update_SDK_Details_marks_empty_package_name_as_missing_emitter_config()
        {
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var project = TypeSpecProject.ParseTypeSpecConfig(testCodeFilePath);
            project.Packages = new List<PackageInfo>
            {
                new() { PackageName = "Azure.ResourceManager.Contoso", Language = SdkLanguage.DotNet },
                new() { PackageName = "", Language = SdkLanguage.Java },
                new() { PackageName = "azure-mgmt-contoso", Language = SdkLanguage.Python },
                new() { PackageName = "@azure/arm-contoso", Language = SdkLanguage.JavaScript },
                new() { PackageName = "sdk/resourcemanager/contoso/armcontoso", Language = SdkLanguage.Go }
            };

            Dictionary<string, string>? capturedFields = null;
            List<SDKInfo>? capturedSdkInfos = null;
            var mockDevOps = new Mock<IDevOpsService>();
            var releasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 100,
                ReleasePlanId = 1,
                IsManagementPlane = true
            };
            mockDevOps.Setup(x => x.ResolveReleasePlanByIdAsync(100, It.IsAny<CancellationToken>())).ReturnsAsync(releasePlan);
            mockDevOps.Setup(x => x.UpdateReleasePlanSDKDetailsAsync(It.IsAny<int>(), It.IsAny<List<SDKInfo>>(), It.IsAny<CancellationToken>()))
                .Callback<int, List<SDKInfo>, CancellationToken>((_, sdkInfos, _) => capturedSdkInfos = sdkInfos)
                .ReturnsAsync(true);
            mockDevOps.Setup(x => x.UpdateWorkItemAsync(It.IsAny<int>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
                .Callback<int, Dictionary<string, string>, CancellationToken>((_, fields, _) => capturedFields = fields)
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem { Id = 100 });

            var mockTypeSpecHelper = new Mock<ITypeSpecHelper>();
            mockTypeSpecHelper.Setup(x => x.IsValidTypeSpecProjectPath(testCodeFilePath)).Returns(true);
            mockTypeSpecHelper.Setup(x => x.ParseTypeSpecProjectAsync(testCodeFilePath, It.IsAny<INpxHelper>(), It.IsAny<ILogger>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(project);

            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, mockTypeSpecHelper.Object, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());
            var updateStatus = await tool.UpdateSDKDetailsInReleasePlan(100, testCodeFilePath, CancellationToken.None);

            Assert.That(updateStatus.ResponseError, Is.Null);
            Assert.That(updateStatus.Message, Does.Contain("[Java]"));
            Assert.That(capturedSdkInfos, Has.Count.EqualTo(4));
            Assert.That(capturedSdkInfos!.Select(x => x.Language), Does.Not.Contain("Java"));
            Assert.IsNotNull(capturedFields, "UpdateWorkItemAsync should have been called");
            Assert.That(capturedFields, Has.Count.EqualTo(1));
            Assert.That(capturedFields, Contains.Key("Custom.ReleaseExclusionStatusForJava"));
            Assert.That(capturedFields!["Custom.ReleaseExclusionStatusForJava"], Is.EqualTo("MissingEmitterConfig"));
        }

        [Test]
        public async Task Test_Update_SDK_Details_marks_all_required_languages_missing_emitter_config_when_no_package_names_are_resolved()
        {
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var project = TypeSpecProject.ParseTypeSpecConfig(testCodeFilePath);
            project.Packages = new List<PackageInfo>
            {
                new() { PackageName = "", Language = SdkLanguage.DotNet },
                new() { PackageName = "", Language = SdkLanguage.Java },
                new() { PackageName = "", Language = SdkLanguage.Python },
                new() { PackageName = "", Language = SdkLanguage.JavaScript },
                new() { PackageName = "", Language = SdkLanguage.Go }
            };

            Dictionary<string, string>? capturedFields = null;
            var mockDevOps = new Mock<IDevOpsService>();
            var releasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 100,
                ReleasePlanId = 1,
                IsManagementPlane = true,
                SDKInfo = []
            };
            mockDevOps.Setup(x => x.ResolveReleasePlanByIdAsync(100, It.IsAny<CancellationToken>())).ReturnsAsync(releasePlan);
            mockDevOps.Setup(x => x.UpdateWorkItemAsync(It.IsAny<int>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
                .Callback<int, Dictionary<string, string>, CancellationToken>((_, fields, _) => capturedFields = fields)
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem { Id = 100 });

            var mockTypeSpecHelper = new Mock<ITypeSpecHelper>();
            mockTypeSpecHelper.Setup(x => x.IsValidTypeSpecProjectPath(testCodeFilePath)).Returns(true);
            mockTypeSpecHelper.Setup(x => x.ParseTypeSpecProjectAsync(testCodeFilePath, It.IsAny<INpxHelper>(), It.IsAny<ILogger>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(project);

            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, mockTypeSpecHelper.Object, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());
            var updateStatus = await tool.UpdateSDKDetailsInReleasePlan(100, testCodeFilePath, CancellationToken.None);

            Assert.That(updateStatus.ResponseError, Is.Null);
            Assert.That(updateStatus.Message, Does.Contain("missing emitter configuration"));
            Assert.IsNotNull(capturedFields, "UpdateWorkItemAsync should have been called");
            Assert.That(capturedFields, Has.Count.EqualTo(5));
            Assert.That(capturedFields!.Values, Has.All.EqualTo("MissingEmitterConfig"));
            mockDevOps.Verify(x => x.UpdateReleasePlanSDKDetailsAsync(It.IsAny<int>(), It.IsAny<List<SDKInfo>>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Test]
        public async Task Test_Update_SDK_Details_Data_optional_go()
        {
            // Data plane only requires .NET, Java, Python and JavaScript, but Go is optional.
            // When a data plane TypeSpec project also emits Go, the tool must not fail with an
            // "Unsupported SDK language" error and should still update the Go package name.
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var project = TypeSpecProject.ParseTypeSpecConfig(testCodeFilePath);
            project.Packages = new List<PackageInfo>
            {
                new() { PackageName = "Azure.Contoso", Language = SdkLanguage.DotNet },
                new() { PackageName = "azure-contoso", Language = SdkLanguage.Python },
                new() { PackageName = "com.azure.contoso", Language = SdkLanguage.Java },
                new() { PackageName = "@azure/contoso", Language = SdkLanguage.JavaScript },
                new() { PackageName = "sdk/contoso/azcontoso", Language = SdkLanguage.Go }
            };
            var tool = CreateReleasePlanToolWithMockedTypeSpec(testCodeFilePath, project);
            var updateStatus = await tool.UpdateSDKDetailsInReleasePlan(1001, testCodeFilePath, CancellationToken.None);
            Assert.That(updateStatus.ResponseError, Is.Null);
            Assert.That(updateStatus.Message, Does.Contain("Updated SDK details in release plan"));
            Assert.That(updateStatus.Message, Does.Contain("Language: Go, Package name: sdk/contoso/azcontoso"));
            // Go is optional for data plane, so it must not be reported as an excluded language.
            Assert.That(updateStatus.Message, Does.Not.Contain("excluded"));
        }

        [Test]
        public async Task Test_Update_SDK_Details_Data_skips_untracked_language()
        {
            // A data plane TypeSpec project may also emit packages for languages the release plan
            // does not track (e.g. Rust). The tool must not fail; it should update the supported
            // languages and skip the untracked ones, reporting them in the message.
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var project = TypeSpecProject.ParseTypeSpecConfig(testCodeFilePath);
            project.Packages = new List<PackageInfo>
            {
                new() { PackageName = "Azure.Contoso", Language = SdkLanguage.DotNet },
                new() { PackageName = "azure-contoso", Language = SdkLanguage.Python },
                new() { PackageName = "com.azure.contoso", Language = SdkLanguage.Java },
                new() { PackageName = "@azure/contoso", Language = SdkLanguage.JavaScript },
                new() { PackageName = "sdk/contoso/azcontoso", Language = SdkLanguage.Go },
                new() { PackageName = "azure_contoso", Language = SdkLanguage.Rust }
            };
            var tool = CreateReleasePlanToolWithMockedTypeSpec(testCodeFilePath, project);
            var updateStatus = await tool.UpdateSDKDetailsInReleasePlan(1001, testCodeFilePath, CancellationToken.None);
            Assert.That(updateStatus.ResponseError, Is.Null);
            Assert.That(updateStatus.Message, Does.Contain("Updated SDK details in release plan"));
            Assert.That(updateStatus.Message, Does.Contain("Language: Go, Package name: sdk/contoso/azcontoso"));
            // Rust is not tracked by the data plane release plan and must be skipped, not fail.
            Assert.That(updateStatus.Message, Does.Contain("skipped: Rust"));
            Assert.That(updateStatus.Message, Does.Not.Contain("Language: Rust"));
        }

        [TestCase("Javascript", "@contoso/ai-content-safety", "JavaScript")]
        [TestCase("Go", "contoso/ai-content-safety", "Go")]
        [Test]
        public async Task Test_Update_SDK_Details_uses_TypeSpec_package_name_without_prefix_validation(string language, string package, string expectedLanguage)
        {
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var project = TypeSpecProject.ParseTypeSpecConfig(testCodeFilePath);
            var sdkLanguage = SdkLanguageHelpers.GetSdkLanguage(language);
            project.Packages = new List<PackageInfo>
            {
                new() { PackageName = package, Language = sdkLanguage }
            };
            var tool = CreateReleasePlanToolWithMockedTypeSpec(testCodeFilePath, project);
            var updateStatus = await tool.UpdateSDKDetailsInReleasePlan(100, testCodeFilePath, CancellationToken.None);
            Assert.That(updateStatus.ResponseError, Is.Null);
            Assert.That(updateStatus.Message, Does.Contain($"Language: {expectedLanguage}, Package name: {package}"));
        }

        [Test]
        public async Task Test_Update_SDK_Details_invalid_typespec_path()
        {
            var mockTypeSpecHelper = new Mock<ITypeSpecHelper>();
            mockTypeSpecHelper.Setup(x => x.IsValidTypeSpecProjectPath(It.IsAny<string>())).Returns(false);
            var tool = new ReleasePlanTool(devOpsService, gitHelper, mockTypeSpecHelper.Object, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());
            var updateStatus = await tool.UpdateSDKDetailsInReleasePlan(100, "/nonexistent/path", CancellationToken.None);
            Assert.That(updateStatus.ResponseError, Does.Contain("invalid"));
        }

        [Test]
        public async Task Test_Update_SDK_Details_parse_failure()
        {
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var mockTypeSpecHelper = new Mock<ITypeSpecHelper>();
            mockTypeSpecHelper.Setup(x => x.IsValidTypeSpecProjectPath(It.IsAny<string>())).Returns(true);
            mockTypeSpecHelper.Setup(x => x.ParseTypeSpecProjectAsync(It.IsAny<string>(), It.IsAny<INpxHelper>(), It.IsAny<ILogger>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((TypeSpecProject?)null);
            var tool = new ReleasePlanTool(devOpsService, gitHelper, mockTypeSpecHelper.Object, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());
            var updateStatus = await tool.UpdateSDKDetailsInReleasePlan(100, testCodeFilePath, CancellationToken.None);
            Assert.That(updateStatus.ResponseError, Does.Contain("Failed to parse TypeSpec project"));
        }

        [Test]
        public async Task Test_Update_SDK_Details_skips_update_when_no_packages_resolved()
        {
            // When the TypeSpec project resolves zero packages, the tool must skip the update entirely
            // to avoid incorrectly marking languages as having missing emitter configuration. It should
            // return an informational message and never touch the release plan work item.
            var testCodeFilePath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var project = TypeSpecProject.ParseTypeSpecConfig(testCodeFilePath);
            project.Packages = new List<PackageInfo>();

            var mockDevOps = new Mock<IDevOpsService>();
            var mockTypeSpecHelper = new Mock<ITypeSpecHelper>();
            mockTypeSpecHelper.Setup(x => x.IsValidTypeSpecProjectPath(testCodeFilePath)).Returns(true);
            mockTypeSpecHelper.Setup(x => x.ParseTypeSpecProjectAsync(testCodeFilePath, It.IsAny<INpxHelper>(), It.IsAny<ILogger>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(project);

            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, mockTypeSpecHelper.Object, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());
            var updateStatus = await tool.UpdateSDKDetailsInReleasePlan(100, testCodeFilePath, CancellationToken.None);

            Assert.That(updateStatus.ResponseError, Is.Null);
            Assert.That(updateStatus.Message, Does.Contain("No package details were identified"));
            // No release plan reads or writes should happen when there are no packages to update.
            mockDevOps.Verify(x => x.ResolveReleasePlanByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
            mockDevOps.Verify(x => x.UpdateReleasePlanSDKDetailsAsync(It.IsAny<int>(), It.IsAny<List<SDKInfo>>(), It.IsAny<CancellationToken>()), Times.Never);
            mockDevOps.Verify(x => x.UpdateWorkItemAsync(It.IsAny<int>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        
        [Test]
        public async Task Test_update_language_exclusion_justification()
        {
            var updateStatus = await releasePlanTool.UpdateLanguageExclusionJustification(100, "This is a test justification for excluding certain languages.");
            Assert.That(updateStatus.Message, Does.Contain("Updated language exclusion justification in release plan"));
        }

        [TestCase("Python", "https://github.com/Azure/azure-sdk-for-python/pull/12345")]
        [TestCase(".NET", "https://github.com/Azure/azure-sdk-for-net/pull/12345")]
        [TestCase("dotnet", "https://github.com/Azure/azure-sdk-for-net/pull/12345")]
        [TestCase("Dotnet", "https://github.com/Azure/azure-sdk-for-net/pull/12345")]
        [TestCase("DotNet", "https://github.com/Azure/azure-sdk-for-net/pull/12345")]
        [TestCase("csharp", "https://github.com/Azure/azure-sdk-for-net/pull/12345")]
        [TestCase("Javascript", "https://github.com/Azure/azure-sdk-for-js/pull/12345")]
        [TestCase("typescript", "https://github.com/Azure/azure-sdk-for-js/pull/12345")]
        [TestCase("Java", "https://github.com/Azure/azure-sdk-for-java/pull/12345")]
        [TestCase("Go", "https://github.com/Azure/azure-sdk-for-go/pull/12345")]
        [Test]
        public async Task Test_link_sdk_pull_request_to_release_plan(string language, string pullRequestUrl)
        {
            var response = await releasePlanTool.LinkSdkPullRequestToReleasePlan(language, pullRequestUrl, 1, 1);
            Assert.That(response.Details, Has.Some.Contains("Successfully linked pull request to release plan"), $"Assertion failed for language '{language}' and PR '{pullRequestUrl}'.");
            Assert.That(response.Language, Is.Not.EqualTo(SdkLanguage.Unknown), $"Language property should be set for '{language}'.");
        }

        [Test]
        public async Task Test_link_sdk_pull_request_with_missing_work_item_and_release_plan()
        {
            var response = await releasePlanTool.LinkSdkPullRequestToReleasePlan("Python", "https://github.com/Azure/azure-sdk-for-python/pull/12345", 0, 0);
            Assert.IsNotNull(response.ResponseError);
            Assert.That(response.ResponseError, Does.Contain("Either work item ID or release plan ID is required"));
            Assert.That(response.Language, Is.EqualTo(SdkLanguage.Python));
        }

        [Test]
        public async Task Test_link_sdk_pull_request_with_invalid_language()
        {
            var response = await releasePlanTool.LinkSdkPullRequestToReleasePlan("InvalidLanguage", "https://github.com/Azure/azure-sdk-for-python/pull/12345", 1, 0);
            Assert.IsNotNull(response.ResponseError);
            Assert.That(response.ResponseError, Does.Contain("Unsupported language"));
            Assert.That(response.Language, Is.EqualTo(SdkLanguage.Unknown));
        }

        [Test]
        public async Task Test_link_sdk_pull_request_with_empty_pull_request_url()
        {
            var response = await releasePlanTool.LinkSdkPullRequestToReleasePlan("Python", "", 1, 0);
            Assert.IsNotNull(response.ResponseError);
            Assert.That(response.ResponseError, Does.Contain("SDK pull request URL is required"));
            Assert.That(response.Language, Is.EqualTo(SdkLanguage.Python));
        }

        [Test]
        public async Task Test_link_sdk_pull_request_with_mismatched_language_and_repo()
        {
            // Trying to link a Java repo PR with Python language
            var response = await releasePlanTool.LinkSdkPullRequestToReleasePlan("Python", "https://github.com/Azure/azure-sdk-for-java/pull/12345", 1, 0);
            Assert.IsNotNull(response.ResponseError);
            Assert.That(response.ResponseError, Does.Contain("Invalid pull request link"));
            Assert.That(response.ResponseError, Does.Contain("azure-sdk-for-python"));
            Assert.That(response.Language, Is.EqualTo(SdkLanguage.Python));
        }

        [Test]
        public async Task Test_update_spec_pull_request_with_work_item_id()
        {
            var response = await releasePlanTool.UpdateSpecPullRequestInReleasePlan("https://github.com/Azure/azure-rest-api-specs/pull/12345", workItemId: 100);
            Assert.IsNotNull(response);
            Assert.That(response.Status, Is.EqualTo("Success"));
            Assert.That(response.Details, Has.Some.Contains("Successfully updated spec pull request URL"));
            Assert.That(response.NextSteps, Has.Some.Contains("SDK generation should be triggered"));
        }

        [Test]
        public async Task Test_update_spec_pull_request_with_release_plan_id()
        {
            var response = await releasePlanTool.UpdateSpecPullRequestInReleasePlan("https://github.com/Azure/azure-rest-api-specs/pull/12345", releasePlanId: 1);
            Assert.IsNotNull(response);
            Assert.That(response.Status, Is.EqualTo("Success"));
            Assert.That(response.Details, Has.Some.Contains("Successfully updated spec pull request URL"));
            Assert.That(response.NextSteps, Has.Some.Contains("SDK generation should be triggered"));
        }

        [TestCase(false, "", "closed", true)]
        [TestCase(true, "", "closed", true)]
        [TestCase(false, "https://github.com/Azure/azure-rest-api-specs-pr/pull/11111", "closed", true)]
        [TestCase(false, "https://github.com/Azure/azure-rest-api-specs-pr/pull/11111", "open", false)]
        [TestCase(false, "https://github.com/Azure/azure-rest-api-specs-pr/pull/11111", "closed", false)]
        public async Task Test_update_spec_pull_request_private_preview_checks_new_link(bool useReleasePlanId, string previousPr, string prState, bool merged)
        {
            const string specPr = "https://github.com/Azure/azure-rest-api-specs-pr/pull/12345";
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 100,
                ReleasePlanId = 1,
                Status = "In Progress",
                ApiReleaseType = ApiReleaseType.PrivatePreview,
                ActiveSpecPullRequest = previousPr
            };
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            if (useReleasePlanId)
            {
                service.Setup(s => s.GetReleasePlanAsync(1, It.IsAny<CancellationToken>(), false)).ReturnsAsync(plan);
            }
            else
            {
                service.Setup(s => s.GetReleasePlanForWorkItemAsync(100, It.IsAny<CancellationToken>())).ReturnsAsync(plan);
            }
            var linked = false;
            service.Setup(s => s.UpdateSpecPullRequestAsync(100, specPr, It.IsAny<CancellationToken>()))
                .Callback(() => linked = true)
                .ReturnsAsync(true);
            var github = new Mock<IGitHubService>(MockBehavior.Strict);
            github.Setup(g => g.GetPullRequestAsync("Azure", "azure-rest-api-specs-pr", 12345, It.IsAny<CancellationToken>()))
                .Callback(() => Assert.That(linked, Is.True, "Persist the new PR link before checking completion."))
                .ReturnsAsync(CreateMaintenancePullRequest(prState, merged));
            if (merged)
            {
                service.Setup(s => s.UpdateWorkItemAsync(100,
                    It.Is<Dictionary<string, string>>(fields => fields.Count == 1 && fields["System.State"] == "Finished"),
                    It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem { Id = 100 });
            }
            var tool = new ReleasePlanTool(service.Object, gitHelper, typeSpecHelper, logger, userHelper,
                github.Object, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(),
                Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), _timeProvider);

            var response = await tool.UpdateSpecPullRequestInReleasePlan(specPr,
                workItemId: useReleasePlanId ? 0 : 100, releasePlanId: useReleasePlanId ? 1 : 0);

            Assert.That(response.ResponseError, Is.Null);
            Assert.That(response.Status, Is.EqualTo("Success"));
            Assert.That(plan.Status, Is.EqualTo(merged ? "Finished" : "In Progress"));
            Assert.That(plan.ActiveSpecPullRequest, Is.EqualTo(specPr));
            Assert.That(response.NextSteps ?? [], Has.None.Contains("SDK"));
            if (merged)
            {
                Assert.That(response.Details, Has.Some.Contains("Finished"));
                Assert.That(response.NextSteps ?? [], Is.Empty);
            }
            else
            {
                Assert.That(response.NextSteps, Has.Some.Contains("Merge the linked specification pull request"));
            }
            github.Verify(g => g.GetPullRequestAsync("Azure", "azure-rest-api-specs-pr", 12345, It.IsAny<CancellationToken>()), Times.Once);
            service.Verify(s => s.UpdateWorkItemAsync(100, It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()),
                merged ? Times.Once() : Times.Never());
        }

        [TestCase(ApiReleaseType.PublicPreview)]
        [TestCase(ApiReleaseType.GA)]
        public async Task Test_update_spec_pull_request_public_plan_preserves_sdk_next_steps(ApiReleaseType releaseType)
        {
            const string specPr = "https://github.com/Azure/azure-rest-api-specs/pull/12345";
            var plan = new ReleasePlanWorkItem { WorkItemId = 100, ApiReleaseType = releaseType, Status = "In Progress" };
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(s => s.GetReleasePlanForWorkItemAsync(100, It.IsAny<CancellationToken>())).ReturnsAsync(plan);
            service.Setup(s => s.UpdateSpecPullRequestAsync(100, specPr, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var github = new Mock<IGitHubService>(MockBehavior.Strict);
            var tool = new ReleasePlanTool(service.Object, gitHelper, typeSpecHelper, logger, userHelper,
                github.Object, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(),
                Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), _timeProvider);

            var response = await tool.UpdateSpecPullRequestInReleasePlan(specPr, workItemId: 100);

            Assert.That(response.ResponseError, Is.Null);
            Assert.That(plan.Status, Is.EqualTo("In Progress"));
            Assert.That(response.NextSteps, Has.Some.Contains("SDK generation should be triggered"));
            service.Verify(s => s.UpdateWorkItemAsync(It.IsAny<int>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()), Times.Never);
            github.VerifyNoOtherCalls();
        }

        [TestCase("link")]
        [TestCase("lookup")]
        [TestCase("completion")]
        public async Task Test_update_spec_pull_request_private_preview_reports_failure_without_claiming_finished(string failure)
        {
            const string specPr = "https://github.com/Azure/azure-rest-api-specs-pr/pull/12345";
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 100,
                ApiReleaseType = ApiReleaseType.PrivatePreview,
                Status = "In Progress"
            };
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(s => s.GetReleasePlanForWorkItemAsync(100, It.IsAny<CancellationToken>())).ReturnsAsync(plan);
            service.Setup(s => s.UpdateSpecPullRequestAsync(100, specPr, It.IsAny<CancellationToken>())).ReturnsAsync(failure != "link");
            var github = new Mock<IGitHubService>(MockBehavior.Strict);
            if (failure == "lookup")
            {
                github.Setup(g => g.GetPullRequestAsync("Azure", "azure-rest-api-specs-pr", 12345, It.IsAny<CancellationToken>()))
                    .ThrowsAsync(new InvalidOperationException("Cannot read specification PR."));
            }
            else if (failure == "completion")
            {
                github.Setup(g => g.GetPullRequestAsync("Azure", "azure-rest-api-specs-pr", 12345, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(CreateMaintenancePullRequest("closed", true));
                service.Setup(s => s.UpdateWorkItemAsync(100, It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
                    .ThrowsAsync(new InvalidOperationException("Cannot persist Finished state."));
            }
            var tool = new ReleasePlanTool(service.Object, gitHelper, typeSpecHelper, logger, userHelper,
                github.Object, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(),
                Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), _timeProvider);

            var response = await tool.UpdateSpecPullRequestInReleasePlan(specPr, workItemId: 100);

            Assert.That(response.ResponseError, Is.Not.Null);
            Assert.That(response.Status, Is.Not.EqualTo("Success"));
            Assert.That(plan.Status, Is.EqualTo("In Progress"));
            if (failure != "completion")
            {
                service.Verify(s => s.UpdateWorkItemAsync(It.IsAny<int>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()), Times.Never);
            }
            if (failure == "link")
            {
                github.VerifyNoOtherCalls();
            }
        }

        [Test]
        public async Task Test_update_spec_pull_request_with_no_identifiers()
        {
            var response = await releasePlanTool.UpdateSpecPullRequestInReleasePlan("https://github.com/Azure/azure-rest-api-specs/pull/12345");
            Assert.IsNotNull(response);
            Assert.IsNotNull(response.ResponseError);
            Assert.That(response.ResponseError, Does.Contain("Either work item ID or release plan ID must be provided"));
        }

        [Test]
        public async Task Test_update_spec_pull_request_with_invalid_url()
        {
            var response = await releasePlanTool.UpdateSpecPullRequestInReleasePlan("invalid-url", workItemId: 100);
            Assert.IsNotNull(response);
            Assert.IsNotNull(response.ResponseError);
            Assert.That(response.ResponseError, Does.Contain("Invalid spec pull request URL"));
        }

        [Test]
        public async Task Test_update_spec_pull_request_with_non_specs_repo()
        {
            var response = await releasePlanTool.UpdateSpecPullRequestInReleasePlan("https://github.com/Azure/azure-sdk-for-python/pull/12345", workItemId: 100);
            Assert.IsNotNull(response);
            Assert.IsNotNull(response.ResponseError);
            Assert.That(response.ResponseError, Does.Contain("Invalid spec pull request URL"));
            Assert.That(response.ResponseError, Does.Contain("azure-rest-api-specs"));
        }

        [Test]
        public async Task Test_list_overdue_release_plans_notify_without_emailer_uri()
        {
            var response = await releasePlanTool.ListOverdueReleasePlans(notifyOwners: true, emailerUri: "");
            Assert.IsNotNull(response);
            Assert.IsNotNull(response.ResponseError);
            Assert.That(response.ResponseError, Does.Contain("Emailer URI is required"));
        }

        [Test]
        public async Task Test_abandon_overdue_release_plans_protect_approved_merged_or_released_work()
        {
            var mockDevOps = new Mock<IDevOpsService>();
            var noPullRequest = new ReleasePlanWorkItem
            {
                WorkItemId = 204,
                ReleasePlanId = 204,
                Owner = "Test Owner",
                ReleasePlanSubmittedByEmail = "owner@microsoft.com"
            };
            var closedPullRequest = new ReleasePlanWorkItem
            {
                WorkItemId = 205,
                SDKInfo = [new SDKInfo { SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-net/pull/1", PullRequestStatus = "Closed" }]
            };
            var mergedPullRequest = new ReleasePlanWorkItem
            {
                WorkItemId = 206,
                SDKInfo = [new SDKInfo { SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-python/pull/2", PullRequestStatus = "Merged" }]
            };
            var openPullRequest = new ReleasePlanWorkItem
            {
                WorkItemId = 207,
                SDKInfo = [new SDKInfo { SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-java/pull/3", PullRequestStatus = "Open" }]
            };
            var inProgressPullRequest = new ReleasePlanWorkItem
            {
                WorkItemId = 208,
                SDKInfo = [new SDKInfo { SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-js/pull/4", PullRequestStatus = "InProgress" }]
            };
            var unknownPullRequestStatus = new ReleasePlanWorkItem
            {
                WorkItemId = 209,
                SDKInfo = [new SDKInfo { SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-go/pull/5" }]
            };
            var mixedPullRequestStatuses = new ReleasePlanWorkItem
            {
                WorkItemId = 210,
                SDKInfo =
                [
                    new SDKInfo { SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-net/pull/6", PullRequestStatus = "Closed" },
                    new SDKInfo { SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-python/pull/7", PullRequestStatus = "Open" }
                ]
            };
            var partiallyReleased = new ReleasePlanWorkItem
            {
                WorkItemId = 214,
                SDKInfo =
                [
                    new SDKInfo { Language = "Python", ReleaseStatus = "Released" },
                    new SDKInfo { Language = "Java", SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-java/pull/8", PullRequestStatus = "Closed" }
                ]
            };
            List<ReleasePlanWorkItem> plans = [noPullRequest, closedPullRequest, mergedPullRequest, openPullRequest,
                inProgressPullRequest, unknownPullRequestStatus, mixedPullRequestStatuses, partiallyReleased];
            foreach (var plan in plans)
            {
                plan.ApiReleaseType = ApiReleaseType.GA;
                plan.SDKReleaseMonth = "September 2026";
                plan.Revision = 7;
                plan.ChangedDate = _inactiveMaintenanceDate;
            }
            mockDevOps.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
                plans);

            var updatedWorkItemIds = new List<int>();
            mockDevOps.Setup(x => x.UpdateWorkItemAsync(
                    It.IsAny<int>(),
                    It.Is<Dictionary<string, string>>(fields => fields["System.State"] == "Abandoned"),
                    7,
                    It.IsAny<CancellationToken>()))
                .Callback<int, Dictionary<string, string>, int, CancellationToken>((workItemId, _, _, _) => updatedWorkItemIds.Add(workItemId))
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem());

            var mockNotificationService = new Mock<INotificationService>();
            var mockGitHub = new Mock<IGitHubService>();
            mockGitHub.Setup(x => x.GetPullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateMaintenancePullRequest("open", merged: false));
            mockGitHub.Setup(x => x.GetPullRequestAsync("Azure", "azure-sdk-for-net", 1, It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateMaintenancePullRequest("closed", merged: false));
            mockGitHub.Setup(x => x.GetPullRequestAsync("Azure", "azure-sdk-for-python", 2, It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateMaintenancePullRequest("closed", merged: true));
            mockGitHub.Setup(x => x.GetPullRequestAsync("Azure", "azure-sdk-for-net", 6, It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateMaintenancePullRequest("closed", merged: false));
            mockGitHub.Setup(x => x.IsPullRequestApprovedAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(false);
            mockGitHub.Setup(x => x.IsPullRequestApprovedAsync("Azure", "azure-sdk-for-java", 3, It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            var tool = CreateOverdueMaintenanceTool(mockDevOps.Object, mockGitHub.Object, mockNotificationService.Object);

            var preview = await tool.AbandonOverdueReleasePlans(dryRun: true);

            Assert.That(preview.ExitCode, Is.Zero);
            Assert.That(preview.ReleasePlanDetailsList, Is.EqualTo(new[] { noPullRequest, closedPullRequest, inProgressPullRequest, unknownPullRequestStatus, mixedPullRequestStatuses }));
            Assert.That(updatedWorkItemIds, Is.Empty);
            Assert.That(plans.All(plan => plan.Status != "Abandoned"), Is.True);
            AssertDryRunHasNoSideEffects(mockDevOps, mockNotificationService);

            var response = await tool.AbandonOverdueReleasePlans();

            Assert.That(response.ResponseError, Is.Null);
            Assert.That(updatedWorkItemIds, Is.EqualTo(new[] { 204, 205, 208, 209, 210 }));
            Assert.That(response.ReleasePlanDetailsList, Is.EqualTo(new[] { noPullRequest, closedPullRequest, inProgressPullRequest, unknownPullRequestStatus, mixedPullRequestStatuses }));
            mockNotificationService.Verify(x => x.SendEmailNotificationAsync(It.IsAny<EmailPayload>(), It.IsAny<CancellationToken>()), Times.Exactly(5));
            mockGitHub.Verify(x => x.GetPullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Exactly(14));
            mockGitHub.Verify(x => x.IsPullRequestApprovedAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Exactly(8));
            mockGitHub.Verify(x => x.GetPullRequestAsync("Azure", "azure-sdk-for-java", 8, It.IsAny<CancellationToken>()), Times.Never);
        }

        [TestCase(0, true)]
        [TestCase(43199, true)]
        [TestCase(43200, true)]
        [TestCase(43201, false)]
        public async Task Test_abandon_overdue_release_plans_protects_recent_plan_activity(
            int minutesSinceActivity, bool expectedProtection)
        {
            var now = new DateTimeOffset(2026, 11, 9, 12, 0, 0, TimeSpan.Zero);
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 700,
                Revision = 7,
                ApiReleaseType = ApiReleaseType.GA,
                SDKReleaseMonth = "September 2026",
                ChangedDate = now.AddMinutes(-minutesSinceActivity).UtcDateTime
            };
            var mockDevOps = new Mock<IDevOpsService>();
            mockDevOps.Setup(service => service.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync([plan]);
            mockDevOps.Setup(service => service.UpdateWorkItemAsync(plan.WorkItemId,
                    It.IsAny<Dictionary<string, string>>(), plan.Revision, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem());
            var notification = new Mock<INotificationService>();
            var tool = CreateOverdueMaintenanceTool(mockDevOps.Object, notification: notification.Object, now: now);

            var preview = await tool.AbandonOverdueReleasePlans(dryRun: true);

            Assert.That(preview.ExitCode, Is.Zero);
            Assert.That(preview.ReleasePlanDetailsList, Has.Count.EqualTo(expectedProtection ? 0 : 1));
            AssertDryRunHasNoSideEffects(mockDevOps, notification);
            if (expectedProtection)
            {
                Assert.That(preview.PreviewSummary!.SkippedByReason["recent_plan_activity"], Is.EqualTo(1));
                Assert.That(preview.EligibilityReasons![plan.WorkItemId], Does.Contain("30 days"));
            }

            var actual = await tool.AbandonOverdueReleasePlans();

            Assert.That(actual.ExitCode, Is.Zero);
            Assert.That(actual.ReleasePlanDetailsList, Has.Count.EqualTo(expectedProtection ? 0 : 1));
            mockDevOps.Verify(service => service.UpdateWorkItemAsync(plan.WorkItemId,
                    It.IsAny<Dictionary<string, string>>(), plan.Revision, It.IsAny<CancellationToken>()),
                Times.Exactly(expectedProtection ? 0 : 1));
            notification.Verify(service => service.SendEmailNotificationAsync(
                    It.IsAny<EmailPayload>(), It.IsAny<CancellationToken>()),
                Times.Exactly(expectedProtection ? 0 : 1));
            if (expectedProtection)
            {
                Assert.That(actual.EligibilityReasons![plan.WorkItemId], Does.Contain("30 days"));
            }
        }

        [Test]
        public async Task Test_each_recorded_reminder_delays_abandonment()
        {
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 720,
                Revision = 7,
                ApiReleaseType = ApiReleaseType.GA,
                SDKReleaseMonth = "January 2027",
                ReleasePlanSubmittedByEmail = "owner@example.com",
                ChangedDate = new DateTime(2027, 1, 15, 0, 0, 0, DateTimeKind.Utc)
            };
            var devOps = new Mock<IDevOpsService>();
            devOps.Setup(service => service.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);
            devOps.Setup(service => service.UpdateWorkItemAsync(plan.WorkItemId,
                    It.Is<Dictionary<string, string>>(fields => fields.ContainsKey(ReleasePlanWorkItem.OverdueLastNotifiedDateField)),
                    It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Callback<int, Dictionary<string, string>, int, CancellationToken>((_, fields, expectedRevision, _) =>
                {
                    Assert.That(expectedRevision, Is.EqualTo(plan.Revision));
                    plan.OverdueLastNotifiedDate = DateTime.Parse(fields[ReleasePlanWorkItem.OverdueLastNotifiedDateField],
                        CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                    plan.ChangedDate = plan.OverdueLastNotifiedDate.Value;
                    plan.Revision++;
                })
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem { Id = plan.WorkItemId });
            devOps.Setup(service => service.UpdateWorkItemAsync(plan.WorkItemId,
                    It.Is<Dictionary<string, string>>(fields => fields.GetValueOrDefault("System.State") == "Abandoned"),
                    It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem { Id = plan.WorkItemId });
            var notification = new Mock<INotificationService>();
            var clock = new MaintenanceTimeProvider(new DateTimeOffset(2027, 2, 1, 0, 0, 0, TimeSpan.Zero));
            var sends = 0;
            using var client = CreateReminderClient(() => { sends++; return System.Net.HttpStatusCode.OK; });
            var tool = CreateOverdueMaintenanceTool(devOps.Object, notification: notification.Object, client: client, clock: clock);

            var first = await tool.ListOverdueReleasePlans(true, "https://notifications.example.com/send");
            Assert.That(first.ExitCode, Is.Zero);
            Assert.That(plan.OverdueLastNotifiedDate, Is.EqualTo(new DateTime(2027, 2, 1, 0, 0, 0, DateTimeKind.Utc)));

            clock.UtcNow = new DateTimeOffset(2027, 3, 1, 0, 0, 0, TimeSpan.Zero);
            var protectedPlan = await tool.AbandonOverdueReleasePlans();
            Assert.That(protectedPlan.ExitCode, Is.Zero);
            Assert.That(protectedPlan.ReleasePlanDetailsList, Is.Empty);
            Assert.That(protectedPlan.EligibilityReasons![plan.WorkItemId], Does.Contain("within the last 30 days"));

            var laterReminder = await tool.ListOverdueReleasePlans(true, "https://notifications.example.com/send");
            Assert.That(laterReminder.ExitCode, Is.Zero);
            Assert.That(sends, Is.EqualTo(2));
            Assert.That(plan.OverdueLastNotifiedDate, Is.EqualTo(new DateTime(2027, 3, 1, 0, 0, 0, DateTimeKind.Utc)));
            devOps.Verify(service => service.UpdateWorkItemAsync(plan.WorkItemId,
                It.Is<Dictionary<string, string>>(fields => fields.ContainsKey(ReleasePlanWorkItem.OverdueLastNotifiedDateField)),
                It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Exactly(2));

            clock.UtcNow = new DateTimeOffset(2027, 3, 4, 0, 0, 0, TimeSpan.Zero);
            var stillProtected = await tool.AbandonOverdueReleasePlans();
            Assert.That(stillProtected.ExitCode, Is.Zero);
            Assert.That(stillProtected.ReleasePlanDetailsList, Is.Empty);
            devOps.Verify(service => service.UpdateWorkItemAsync(plan.WorkItemId,
                It.Is<Dictionary<string, string>>(fields => fields.GetValueOrDefault("System.State") == "Abandoned"),
                It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);

            clock.UtcNow = new DateTimeOffset(2027, 4, 1, 0, 0, 0, TimeSpan.Zero);
            var cleanup = await tool.AbandonOverdueReleasePlans();
            Assert.That(cleanup.ExitCode, Is.Zero);
            Assert.That(cleanup.ReleasePlanDetailsList, Has.Count.EqualTo(1));
            devOps.Verify(service => service.UpdateWorkItemAsync(plan.WorkItemId,
                It.Is<Dictionary<string, string>>(fields => fields.GetValueOrDefault("System.State") == "Abandoned"),
                plan.Revision, It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestCase(0, true)]
        [TestCase(43199, true)]
        [TestCase(43200, true)]
        [TestCase(43201, false)]
        public async Task Test_abandon_overdue_release_plans_protects_recent_sdk_pr_activity(
            int minutesSinceActivity, bool expectedProtection)
        {
            var now = new DateTimeOffset(2026, 11, 9, 12, 0, 0, TimeSpan.Zero);
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 701,
                Revision = 7,
                ApiReleaseType = ApiReleaseType.GA,
                SDKReleaseMonth = "September 2026",
                ChangedDate = now.AddDays(-90).UtcDateTime,
                SDKInfo =
                [
                    new SDKInfo { SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-python/pull/42" },
                    new SDKInfo { SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-python/pull/43" }
                ]
            };
            var service = new Mock<IDevOpsService>();
            service.Setup(item => item.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);
            service.Setup(item => item.UpdateWorkItemAsync(plan.WorkItemId,
                    It.IsAny<Dictionary<string, string>>(), plan.Revision, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem());
            var github = new Mock<IGitHubService>();
            github.Setup(item => item.GetPullRequestAsync("Azure", "azure-sdk-for-python", It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateMaintenancePullRequest("open", merged: false));
            var notification = new Mock<INotificationService>();
            var tool = CreateOverdueMaintenanceTool(service.Object, github.Object, notification.Object, now: now);
            github.Setup(item => item.GetPullRequestLatestActivityAsync("Azure", "azure-sdk-for-python", 42, It.IsAny<CancellationToken>()))
                .ReturnsAsync((now.AddDays(-90), "commit"));
            github.Setup(item => item.GetPullRequestLatestActivityAsync("Azure", "azure-sdk-for-python", 43, It.IsAny<CancellationToken>()))
                .ReturnsAsync((now.AddMinutes(-minutesSinceActivity), "review"));

            var preview = await tool.AbandonOverdueReleasePlans(dryRun: true);

            Assert.That(preview.ExitCode, Is.Zero);
            Assert.That(preview.ReleasePlanDetailsList, Has.Count.EqualTo(expectedProtection ? 0 : 1));
            AssertDryRunHasNoSideEffects(service, notification);
            if (expectedProtection)
            {
                Assert.That(preview.PreviewSummary!.SkippedByReason["recent_sdk_pr_activity"], Is.EqualTo(1));
                Assert.That(preview.EligibilityReasons![plan.WorkItemId], Does.Contain("/pull/43").And.Contain("review").And.Contain("30 days"));
            }

            var actual = await tool.AbandonOverdueReleasePlans();

            Assert.That(actual.ExitCode, Is.Zero);
            Assert.That(actual.ReleasePlanDetailsList, Has.Count.EqualTo(expectedProtection ? 0 : 1));
            service.Verify(item => item.UpdateWorkItemAsync(plan.WorkItemId,
                    It.IsAny<Dictionary<string, string>>(), plan.Revision, It.IsAny<CancellationToken>()),
                Times.Exactly(expectedProtection ? 0 : 1));
            notification.Verify(item => item.SendEmailNotificationAsync(It.IsAny<EmailPayload>(), It.IsAny<CancellationToken>()),
                Times.Exactly(expectedProtection ? 0 : 1));
            github.Verify(item => item.GetPullRequestLatestActivityAsync("Azure", "azure-sdk-for-python", 43, It.IsAny<CancellationToken>()), Times.Exactly(2));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task Test_abandon_overdue_release_plans_skips_unknown_activity(bool missingPlanTimestamp)
        {
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 702,
                Revision = 7,
                ApiReleaseType = ApiReleaseType.GA,
                SDKReleaseMonth = "September 2026",
                ChangedDate = missingPlanTimestamp ? default : new DateTime(2026, 8, 25, 0, 0, 0, DateTimeKind.Utc),
                SDKInfo = [new SDKInfo { SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-python/pull/42" }]
            };
            var service = new Mock<IDevOpsService>();
            service.Setup(item => item.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);
            var github = new Mock<IGitHubService>();
            github.Setup(item => item.GetPullRequestAsync("Azure", "azure-sdk-for-python", 42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateMaintenancePullRequest("open", merged: false));
            var notification = new Mock<INotificationService>();
            var tool = CreateOverdueMaintenanceTool(service.Object, github.Object, notification.Object);
            github.Setup(item => item.GetPullRequestLatestActivityAsync("Azure", "azure-sdk-for-python", 42, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("Activity history unavailable."));

            var preview = await tool.AbandonOverdueReleasePlans(dryRun: true);
            var actual = await tool.AbandonOverdueReleasePlans();

            Assert.That(preview.ExitCode, Is.EqualTo(1));
            Assert.That(actual.ExitCode, Is.EqualTo(1));
            Assert.That(preview.PreviewSummary!.EvaluationErrors, Is.EqualTo(1));
            Assert.That(preview.ReleasePlanDetailsList, Is.Empty);
            Assert.That(actual.ReleasePlanDetailsList, Is.Empty);
            service.Verify(item => item.UpdateWorkItemAsync(It.IsAny<int>(), It.IsAny<Dictionary<string, string>>(),
                It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
            notification.VerifyNoOtherCalls();
        }

        [TestCase(ApiReleaseType.PublicPreview, "September 2026", "2026-10-01", false)]
        [TestCase(ApiReleaseType.PublicPreview, "September 2026", "2026-10-31", false)]
        [TestCase(ApiReleaseType.PublicPreview, "September 2026", "2026-11-01", true)]
        [TestCase(ApiReleaseType.GA, "September 2026", "2026-11-01", true)]
        [TestCase(ApiReleaseType.PrivatePreview, "September 2026", "2026-10-01", false)]
        [TestCase(ApiReleaseType.PrivatePreview, "September 2026", "2026-11-01", true)]
        [TestCase(ApiReleaseType.GA, "December 2026", "2027-01-01", false)]
        [TestCase(ApiReleaseType.GA, "December 2026", "2027-01-31", false)]
        [TestCase(ApiReleaseType.GA, "December 2026", "2027-02-01", true)]
        [TestCase(ApiReleaseType.GA, "Sep 2026", "2026-11-01", true)]
        [TestCase(ApiReleaseType.GA, "November 2026", "2026-11-01", false)]
        [TestCase(ApiReleaseType.GA, "December 2026", "2026-11-01", false)]
        [TestCase(ApiReleaseType.GA, "", "2026-11-01", false)]
        [TestCase(ApiReleaseType.GA, "invalid", "2026-11-01", false)]
        [TestCase(ApiReleaseType.Unknown, "September 2026", "2026-11-01", false)]
        public async Task Test_abandon_overdue_release_plans_requires_calendar_month_grace_period(
            ApiReleaseType releaseType, string targetMonth, string today, bool expectedAbandonment)
        {
            var plan = new ReleasePlanWorkItem { WorkItemId = 300, Revision = 7, ApiReleaseType = releaseType, SDKReleaseMonth = targetMonth, ChangedDate = _inactiveMaintenanceDate };
            var mockDevOps = new Mock<IDevOpsService>();
            mockDevOps.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);
            mockDevOps.Setup(x => x.UpdateWorkItemAsync(plan.WorkItemId, It.IsAny<Dictionary<string, string>>(), 7, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem());
            var mockNotification = new Mock<INotificationService>();
            var now = DateTimeOffset.Parse(today, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal);
            var tool = CreateOverdueMaintenanceTool(mockDevOps.Object, notification: mockNotification.Object, now: now);

            var preview = await tool.AbandonOverdueReleasePlans(dryRun: true);

            Assert.That(preview.ExitCode, Is.Zero);
            Assert.That(preview.ReleasePlanDetailsList, Has.Count.EqualTo(expectedAbandonment ? 1 : 0));
            AssertDryRunHasNoSideEffects(mockDevOps, mockNotification);

            var response = await tool.AbandonOverdueReleasePlans();

            Assert.That(response.ExitCode, Is.Zero);
            Assert.That(response.ReleasePlanDetailsList, Has.Count.EqualTo(expectedAbandonment ? 1 : 0));
            mockDevOps.Verify(x => x.UpdateWorkItemAsync(It.IsAny<int>(), It.IsAny<Dictionary<string, string>>(), 7, It.IsAny<CancellationToken>()), Times.Exactly(expectedAbandonment ? 1 : 0));
            mockNotification.Verify(x => x.SendEmailNotificationAsync(It.IsAny<EmailPayload>(), It.IsAny<CancellationToken>()), Times.Exactly(expectedAbandonment ? 1 : 0));
        }

        [TestCase("open", false, true)]
        [TestCase("closed", false, true)]
        [TestCase("closed", true, false)]
        public async Task Test_abandon_overdue_private_preview_uses_spec_merge_status(string state, bool merged, bool expectedAbandonment)
        {
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 301,
                Revision = 7,
                ChangedDate = _inactiveMaintenanceDate,
                ApiReleaseType = ApiReleaseType.PrivatePreview,
                SDKReleaseMonth = "September 2026",
                ActiveSpecPullRequest = "https://github.com/Azure/azure-rest-api-specs-pr/pull/42",
                IsSpecApproved = true
            };
            var mockDevOps = new Mock<IDevOpsService>();
            mockDevOps.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);
            mockDevOps.Setup(x => x.UpdateWorkItemAsync(plan.WorkItemId, It.IsAny<Dictionary<string, string>>(), 7, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem());
            var mockGitHub = new Mock<IGitHubService>();
            mockGitHub.Setup(x => x.GetPullRequestAsync("Azure", "azure-rest-api-specs-pr", 42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateMaintenancePullRequest(state, merged));
            var mockNotification = new Mock<INotificationService>();
            var tool = CreateOverdueMaintenanceTool(mockDevOps.Object, mockGitHub.Object, mockNotification.Object);

            var preview = await tool.AbandonOverdueReleasePlans(dryRun: true);

            Assert.That(preview.ExitCode, Is.Zero);
            Assert.That(preview.ReleasePlanDetailsList, Has.Count.EqualTo(expectedAbandonment ? 1 : 0));
            AssertDryRunHasNoSideEffects(mockDevOps, mockNotification);

            var response = await tool.AbandonOverdueReleasePlans();

            Assert.That(response.ExitCode, Is.Zero);
            Assert.That(response.ReleasePlanDetailsList, Has.Count.EqualTo(expectedAbandonment ? 1 : 0));
            mockGitHub.VerifyAll();
            mockNotification.Verify(x => x.SendEmailNotificationAsync(
                It.Is<EmailPayload>(email => email.Body.Contains("specification pull request linked to this Private Preview Release Plan has not been merged")),
                It.IsAny<CancellationToken>()), Times.Exactly(expectedAbandonment ? 1 : 0));
            mockGitHub.Verify(x => x.IsPullRequestApprovedAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [TestCase("open", false, false)]
        [TestCase("closed", true, false)]
        [TestCase("open", false, true)]
        [TestCase("closed", true, true)]
        public async Task Test_abandon_overdue_release_plans_rechecks_cached_closed_sdk_pr(string state, bool merged, bool dryRun)
        {
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 302,
                ApiReleaseType = ApiReleaseType.PublicPreview,
                SDKReleaseMonth = "September 2026",
                SDKInfo = [new SDKInfo { SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-java/pull/42", PullRequestStatus = "Closed" }]
            };
            var mockDevOps = new Mock<IDevOpsService>();
            mockDevOps.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);
            var mockGitHub = new Mock<IGitHubService>();
            mockGitHub.Setup(x => x.GetPullRequestAsync("Azure", "azure-sdk-for-java", 42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateMaintenancePullRequest(state, merged));
            mockGitHub.Setup(x => x.IsPullRequestApprovedAsync("Azure", "azure-sdk-for-java", 42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);

            var notification = new Mock<INotificationService>();
            var response = await CreateOverdueMaintenanceTool(mockDevOps.Object, mockGitHub.Object, notification.Object)
                .AbandonOverdueReleasePlans(dryRun);

            Assert.That(response.ExitCode, Is.Zero);
            Assert.That(response.ReleasePlanDetailsList, Is.Empty);
            AssertDryRunHasNoSideEffects(mockDevOps, notification);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task Test_abandon_overdue_private_preview_skips_failed_github_lookup_and_continues(bool dryRun)
        {
            var unreadable = new ReleasePlanWorkItem
            {
                WorkItemId = 303, ApiReleaseType = ApiReleaseType.PrivatePreview, SDKReleaseMonth = "September 2026",
                ActiveSpecPullRequest = "https://github.com/Azure/azure-rest-api-specs-pr/pull/42"
            };
            var inactive = new ReleasePlanWorkItem { WorkItemId = 304, Revision = 7, ApiReleaseType = ApiReleaseType.GA, SDKReleaseMonth = "September 2026", ChangedDate = _inactiveMaintenanceDate };
            var mockDevOps = new Mock<IDevOpsService>();
            mockDevOps.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([unreadable, inactive]);
            mockDevOps.Setup(x => x.UpdateWorkItemAsync(inactive.WorkItemId, It.IsAny<Dictionary<string, string>>(), 7, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem());
            var mockGitHub = new Mock<IGitHubService>();
            mockGitHub.Setup(x => x.GetPullRequestAsync("Azure", "azure-rest-api-specs-pr", 42, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("GitHub unavailable"));

            var notification = new Mock<INotificationService>();
            var response = await CreateOverdueMaintenanceTool(mockDevOps.Object, mockGitHub.Object, notification.Object)
                .AbandonOverdueReleasePlans(dryRun);

            Assert.That(response.ExitCode, Is.EqualTo(1));
            Assert.That(response.ResponseErrors, Has.Some.Contains("303"));
            Assert.That(response.ReleasePlanDetailsList, Is.EqualTo(new[] { inactive }));
            mockDevOps.Verify(x => x.UpdateWorkItemAsync(unreadable.WorkItemId, It.IsAny<Dictionary<string, string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
            if (dryRun)
            {
                AssertDryRunHasNoSideEffects(mockDevOps, notification);
                Assert.That(response.ToString(), Does.Contain("Dry run:").And.Contain("eligible list is incomplete"));
                Assert.That(response.ToString(), Does.Contain("Release Plan ID: 304").And.Contain(inactive.ReleasePlanLink));
                Assert.That(response.ToString(), Does.Contain("Eligibility Reason:").And.Contain("GitHub unavailable"));
                Assert.That(response.EligibilityReasons!.Keys, Is.EquivalentTo(new[] { 304 }));
            }
        }

        [Test]
        public async Task Test_abandon_overdue_revision_conflict_skips_plan_without_notification_and_continues()
        {
            var changed = new ReleasePlanWorkItem { WorkItemId = 320, Revision = 7, Status = "In Progress", ApiReleaseType = ApiReleaseType.GA, SDKReleaseMonth = "September 2026", ChangedDate = _inactiveMaintenanceDate };
            var unchanged = new ReleasePlanWorkItem { WorkItemId = 321, Revision = 9, ApiReleaseType = ApiReleaseType.GA, SDKReleaseMonth = "September 2026", ChangedDate = _inactiveMaintenanceDate };
            var mockDevOps = new Mock<IDevOpsService>();
            mockDevOps.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([changed, unchanged]);
            mockDevOps.Setup(x => x.UpdateWorkItemAsync(changed.WorkItemId, It.IsAny<Dictionary<string, string>>(), changed.Revision, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("Work item revision conflict."));
            mockDevOps.Setup(x => x.UpdateWorkItemAsync(unchanged.WorkItemId, It.IsAny<Dictionary<string, string>>(), unchanged.Revision, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem());
            var notification = new Mock<INotificationService>();

            var response = await CreateOverdueMaintenanceTool(mockDevOps.Object, notification: notification.Object).AbandonOverdueReleasePlans();

            Assert.That(response.ExitCode, Is.EqualTo(1));
            Assert.That(response.ResponseErrors, Has.Some.Contains("320").And.Contains("revision conflict"));
            Assert.That(response.ReleasePlanDetailsList, Is.EqualTo(new[] { unchanged }));
            Assert.That(changed.Status, Is.EqualTo("In Progress"));
            mockDevOps.Verify(x => x.UpdateWorkItemAsync(changed.WorkItemId, It.IsAny<Dictionary<string, string>>(), changed.Revision, It.IsAny<CancellationToken>()), Times.Once);
            mockDevOps.Verify(x => x.UpdateWorkItemAsync(It.IsAny<int>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()), Times.Never);
            notification.Verify(x => x.SendEmailNotificationAsync(It.Is<EmailPayload>(email => email.Subject.Contains("(321)")), It.IsAny<CancellationToken>()), Times.Once);
            notification.Verify(x => x.SendEmailNotificationAsync(It.IsAny<EmailPayload>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestCase(ApiReleaseType.PrivatePreview, false, false)]
        [TestCase(ApiReleaseType.PublicPreview, false, false)]
        [TestCase(ApiReleaseType.PrivatePreview, true, false)]
        [TestCase(ApiReleaseType.PublicPreview, true, false)]
        [TestCase(ApiReleaseType.PrivatePreview, false, true)]
        [TestCase(ApiReleaseType.PublicPreview, false, true)]
        public async Task Test_overdue_maintenance_cancellation_does_not_wait_for_stalled_github(ApiReleaseType releaseType, bool notifyOnly, bool dryRun)
        {
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 322, Revision = 7, ApiReleaseType = releaseType, SDKReleaseMonth = "September 2026",
                ReleasePlanSubmittedByEmail = "owner@microsoft.com",
                ActiveSpecPullRequest = "https://github.com/Azure/azure-rest-api-specs-pr/pull/42",
                SDKInfo = [new SDKInfo { SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-python/pull/42", PullRequestStatus = "Closed" }]
            };
            var mockDevOps = new Mock<IDevOpsService>();
            mockDevOps.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);
            var github = new Mock<IGitHubService>();
            var pendingRead = new TaskCompletionSource<Octokit.PullRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            github.Setup(x => x.GetPullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), 42, It.IsAny<CancellationToken>()))
                .Returns(pendingRead.Task); // Emulate an Octokit request that ignores cancellation.
            var notifications = new Mock<INotificationService>();
            var captured = new List<JsonElement>();
            using var client = CreateMaintenanceEmailClient(captured);
            using var cts = new CancellationTokenSource();
            var tool = CreateOverdueMaintenanceTool(mockDevOps.Object, github.Object, notifications.Object, client: client);
            var operation = notifyOnly
                ? tool.ListOverdueReleasePlans(notifyOwners: true, emailerUri: "https://notifications.example.com/send", ct: cts.Token)
                : tool.AbandonOverdueReleasePlans(dryRun, ct: cts.Token);
            try
            {
                github.Verify(x => x.GetPullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), 42, cts.Token), Times.Once);
                cts.Cancel();
                Assert.That(async () => await operation.WaitAsync(TimeSpan.FromSeconds(5)), Throws.InstanceOf<OperationCanceledException>());
                Assert.That(pendingRead.Task.IsCompleted, Is.False);
                Assert.That(captured, Is.Empty);
                mockDevOps.Verify(x => x.UpdateWorkItemAsync(It.IsAny<int>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
                notifications.Verify(x => x.SendEmailNotificationAsync(It.IsAny<EmailPayload>(), It.IsAny<CancellationToken>()), Times.Never);
            }
            finally
            {
                pendingRead.TrySetResult(CreateMaintenancePullRequest("closed", merged: false));
                await operation.ContinueWith(_ => { }, TaskScheduler.Default);
            }
        }

        [TestCase("--dry-run", true)]
        [TestCase("--dry-run true", true)]
        [TestCase("--dry-run false", false)]
        [TestCase("", false)]
        [TestCase("--dry-run --inactivity-days 30", true)]
        [TestCase("--inactivity-days 30", false)]
        public async Task Test_abandon_overdue_command_routes_dry_run_flag(string arguments, bool dryRun)
        {
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 350, Revision = 7, Status = "In Progress",
                ChangedDate = _inactiveMaintenanceDate,
                ApiReleaseType = ApiReleaseType.GA, SDKReleaseMonth = "September 2026"
            };
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);
            var notification = new Mock<INotificationService>(MockBehavior.Strict);
            if (!dryRun)
            {
                service.Setup(x => x.UpdateWorkItemAsync(plan.WorkItemId,
                        It.Is<Dictionary<string, string>>(fields => fields["System.State"] == "Abandoned"), 7, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem());
                notification.Setup(x => x.SendEmailNotificationAsync(It.IsAny<EmailPayload>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(NotificationResult.Sent);
            }
            var tool = CreateOverdueMaintenanceTool(service.Object, notification: notification.Object);
            var command = tool.GetCommandInstances().Single(command => command.Name == "abandon-overdue");
            var parsed = command.Parse(arguments);
            Assert.That(parsed.Errors, Is.Empty);

            var response = (ReleasePlanListResponse)await tool.HandleCommand(parsed, CancellationToken.None);

            Assert.That(response.ExitCode, Is.Zero);
            Assert.That(response.DryRun, Is.EqualTo(dryRun));
            Assert.That(response.ReleasePlanDetailsList, Is.EqualTo(new[] { plan }));
            Assert.That(plan.Status, Is.EqualTo(dryRun ? "In Progress" : "Abandoned"));
            Assert.That(response.EligibilityReasons![plan.WorkItemId], Does.Contain("September 2026").And.Contain("no SDK pull requests are linked"));
            Assert.That(response.ToString(), Does.Contain(plan.ReleasePlanLink).And.Contain("Release Plan ID: 350"));
            if (dryRun)
            {
                AssertDryRunHasNoSideEffects(service, notification);
            }
            else
            {
                service.VerifyAll();
                notification.VerifyAll();
                using var json = JsonDocument.Parse(JsonSerializer.Serialize(response));
                Assert.That(json.RootElement.TryGetProperty("dry_run", out _), Is.False);
                Assert.That(json.RootElement.GetProperty("eligibility_reasons").GetProperty("350").GetString(),
                    Is.EqualTo(response.EligibilityReasons[350]));
            }
        }

        [TestCase(14, false)]
        [TestCase(30, true)]
        public async Task Test_abandon_overdue_command_routes_inactivity_window(int days, bool expectedProtection)
        {
            var now = new DateTimeOffset(2026, 11, 9, 12, 0, 0, TimeSpan.Zero);
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 703,
                Revision = 7,
                ApiReleaseType = ApiReleaseType.GA,
                SDKReleaseMonth = "September 2026",
                ChangedDate = now.AddDays(-20).UtcDateTime
            };
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(item => item.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);
            var notification = new Mock<INotificationService>(MockBehavior.Strict);
            var tool = CreateOverdueMaintenanceTool(service.Object, notification: notification.Object, now: now);
            var parsed = tool.GetCommandInstances().Single(command => command.Name == "abandon-overdue")
                .Parse($"--dry-run --inactivity-days {days}");

            Assert.That(parsed.Errors, Is.Empty);
            var response = (ReleasePlanListResponse)await tool.HandleCommand(parsed, CancellationToken.None);

            Assert.That(response.ExitCode, Is.Zero);
            Assert.That(response.ReleasePlanDetailsList, Has.Count.EqualTo(expectedProtection ? 0 : 1));
            AssertDryRunHasNoSideEffects(service, notification);
        }

        [TestCase(0)]
        [TestCase(-1)]
        public async Task Test_abandon_overdue_rejects_nonpositive_inactivity_window_before_io(int days)
        {
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            var notification = new Mock<INotificationService>(MockBehavior.Strict);

            var response = await CreateOverdueMaintenanceTool(service.Object, notification: notification.Object)
                .AbandonOverdueReleasePlans(inactivityDays: days);

            Assert.That(response.ExitCode, Is.EqualTo(1));
            Assert.That(response.ResponseError, Does.Contain("positive"));
            service.VerifyNoOtherCalls();
            notification.VerifyNoOtherCalls();
        }

        [TestCase(ApiReleaseType.GA, "none", "no SDK pull requests are linked")]
        [TestCase(ApiReleaseType.PublicPreview, "none", "no SDK pull requests are linked")]
        [TestCase(ApiReleaseType.GA, "closed", "all linked SDK pull requests are closed without being merged")]
        [TestCase(ApiReleaseType.PublicPreview, "closed", "all linked SDK pull requests are closed without being merged")]
        [TestCase(ApiReleaseType.PrivatePreview, "none", "No specification pull request is linked")]
        [TestCase(ApiReleaseType.PrivatePreview, "open", "specification pull request linked to this Private Preview Release Plan has not been merged")]
        [TestCase(ApiReleaseType.PrivatePreview, "closed", "specification pull request linked to this Private Preview Release Plan has not been merged")]
        public async Task Test_abandon_overdue_dry_run_reports_ids_links_and_reasons_without_mutation(
            ApiReleaseType releaseType, string state, string expectedReason)
        {
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 351, ReleasePlanId = 35, Revision = 7, Status = "In Progress",
                ChangedDate = _inactiveMaintenanceDate,
                ApiReleaseType = releaseType, SDKReleaseMonth = "September 2026"
            };
            var github = new Mock<IGitHubService>(MockBehavior.Strict);
            if (state != "none")
            {
                var repo = releaseType == ApiReleaseType.PrivatePreview ? "azure-rest-api-specs-pr" : "azure-sdk-for-python";
                var url = $"https://github.com/Azure/{repo}/pull/42";
                if (releaseType == ApiReleaseType.PrivatePreview)
                {
                    plan.ActiveSpecPullRequest = url;
                }
                else
                {
                    plan.SDKInfo.Add(new SDKInfo { SdkPullRequestUrl = url, PullRequestStatus = "Closed" });
                }
                github.Setup(x => x.GetPullRequestAsync("Azure", repo, 42, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(CreateMaintenancePullRequest(state, merged: false));
            }
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);
            var notification = new Mock<INotificationService>(MockBehavior.Strict);
            var captured = new List<JsonElement>();
            using var client = CreateMaintenanceEmailClient(captured);
            var tool = CreateOverdueMaintenanceTool(service.Object, github.Object, notification.Object, client: client);
            var originalPlan = JsonSerializer.Serialize(plan);

            var response = await tool.AbandonOverdueReleasePlans(dryRun: true);

            Assert.That(response.ExitCode, Is.Zero);
            Assert.That(response.DryRun, Is.True);
            Assert.That(response.ReleasePlanDetailsList, Is.EqualTo(new[] { plan }));
            Assert.That(JsonSerializer.Serialize(plan), Is.EqualTo(originalPlan));
            Assert.That(response.EligibilityReasons![351], Does.Contain(expectedReason).And.Contain("September 2026"));
            Assert.That(response.ToString(), Does.Contain("Dry run: 1").And.Contain("No plans were changed or notifications sent"));
            Assert.That(response.ToString(), Does.Contain("Release Plan ID: 35").And.Contain(plan.ReleasePlanLink));
            Assert.That(response.ToString(), Does.Contain("Status: In Progress").And.Contain(expectedReason));
            Assert.That(response.NextSteps, Has.Some.Contains("point-in-time preview"));
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(response));
            Assert.That(json.RootElement.GetProperty("dry_run").GetBoolean(), Is.True);
            Assert.That(json.RootElement.GetProperty("release_plans")[0].GetProperty("ReleasePlanId").GetInt32(), Is.EqualTo(35));
            Assert.That(json.RootElement.GetProperty("release_plans")[0].GetProperty("ReleasePlanLink").GetString(), Is.EqualTo(plan.ReleasePlanLink));
            Assert.That(json.RootElement.GetProperty("eligibility_reasons").GetProperty("351").GetString(), Is.EqualTo(response.EligibilityReasons[351]));
            AssertDryRunHasNoSideEffects(service, notification);
            Assert.That(captured, Is.Empty);
            github.VerifyAll();
        }

        [TestCase("grace", "grace_period")]
        [TestCase("current_month", "not_overdue")]
        [TestCase("invalid_month", "invalid_target_month")]
        [TestCase("auto_month", "auto_target_month_not_due")]
        [TestCase("unknown_type", "unknown_release_type")]
        [TestCase("released", "sdk_released")]
        [TestCase("active_pr", "sdk_pr_approved")]
        [TestCase("merged_pr", "sdk_pr_merged")]
        [TestCase("merged_spec", "spec_pr_merged")]
        public async Task Test_abandon_overdue_preview_explains_skipped_plan_without_changing_policy(string scenario, string category)
        {
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 500, ReleasePlanId = 50, Revision = 7, Status = "In Progress",
                Title = "Contoso release", ApiReleaseType = ApiReleaseType.GA, SDKReleaseMonth = "September 2026"
            };
            var github = new Mock<IGitHubService>(MockBehavior.Strict);
            switch (scenario)
            {
                case "grace":
                    plan.SDKReleaseMonth = "October 2026";
                    // The first exclusion wins; reporting must not read PRs after a date-based skip.
                    plan.SDKInfo = [new SDKInfo { ReleaseStatus = "Released", SdkPullRequestUrl = "not-a-pr-url" }];
                    break;
                case "current_month":
                    plan.SDKReleaseMonth = "November 2026";
                    break;
                case "invalid_month":
                    plan.SDKReleaseMonth = "invalid";
                    break;
                case "auto_month":
                    plan.SDKReleaseMonth = "Auto";
                    plan.CreatedDate = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
                    break;
                case "unknown_type":
                    plan.ReleasePlanType = "Unknown";
                    break;
                case "released":
                    plan.SDKInfo = [new SDKInfo { ReleaseStatus = "Released", SdkPullRequestUrl = "not-a-pr-url" }];
                    break;
                case "active_pr":
                case "merged_pr":
                    plan.SDKInfo = [new SDKInfo { SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-python/pull/42" }];
                    github.Setup(x => x.GetPullRequestAsync("Azure", "azure-sdk-for-python", 42, It.IsAny<CancellationToken>()))
                        .ReturnsAsync(CreateMaintenancePullRequest(scenario == "active_pr" ? "open" : "closed", scenario == "merged_pr"));
                    if (scenario == "active_pr")
                    {
                        github.Setup(x => x.IsPullRequestApprovedAsync("Azure", "azure-sdk-for-python", 42, It.IsAny<CancellationToken>()))
                            .ReturnsAsync(true);
                    }
                    break;
                case "merged_spec":
                    plan.ApiReleaseType = ApiReleaseType.PrivatePreview;
                    plan.ActiveSpecPullRequest = "https://github.com/Azure/azure-rest-api-specs-pr/pull/42";
                    github.Setup(x => x.GetPullRequestAsync("Azure", "azure-rest-api-specs-pr", 42, It.IsAny<CancellationToken>()))
                        .ReturnsAsync(CreateMaintenancePullRequest("closed", merged: true));
                    break;
            }
            var originalPlan = JsonSerializer.Serialize(plan);
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);
            var notification = new Mock<INotificationService>(MockBehavior.Strict);
            var tool = CreateOverdueMaintenanceTool(service.Object, github.Object, notification.Object);

            var preview = await tool.AbandonOverdueReleasePlans(dryRun: true);

            Assert.That(preview.ExitCode, Is.Zero);
            Assert.That(preview.ReleasePlanDetailsList, Is.Empty);
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(preview));
            var summary = json.RootElement.GetProperty("preview_summary");
            Assert.That(summary.GetProperty("scanned").GetInt32(), Is.EqualTo(1));
            Assert.That(summary.GetProperty("eligible").GetInt32(), Is.Zero);
            Assert.That(summary.GetProperty("skipped").GetInt32(), Is.EqualTo(1));
            Assert.That(summary.GetProperty("evaluation_errors").GetInt32(), Is.Zero);
            Assert.That(summary.GetProperty("skipped_by_reason").GetProperty(category).GetInt32(), Is.EqualTo(1));
            var skipped = json.RootElement.GetProperty("skipped_plans");
            Assert.That(skipped.EnumerateObject().Count(), Is.EqualTo(1));
            Assert.That(skipped.GetProperty("50").GetString(), Is.EqualTo(plan.ReleasePlanLink));
            Assert.That(preview.ToString(), Does.Contain("Scanned: 1").And.Contain("Skipped: 1").And.Contain("Evaluation errors: 0"));
            Assert.That(preview.ToString(), Does.Contain(plan.ReleasePlanLink).And.Contain("Release Plan ID: 50"));
            Assert.That(JsonSerializer.Serialize(plan), Is.EqualTo(originalPlan));
            AssertDryRunHasNoSideEffects(service, notification);

            var actual = await tool.AbandonOverdueReleasePlans();

            Assert.That(actual.ExitCode, Is.Zero);
            Assert.That(actual.ReleasePlanDetailsList, Is.Empty);
            Assert.That(JsonSerializer.Serialize(plan), Is.EqualTo(originalPlan));
            using var actualJson = JsonDocument.Parse(JsonSerializer.Serialize(actual));
            Assert.That(actualJson.RootElement.TryGetProperty("preview_summary", out _), Is.False);
            Assert.That(actualJson.RootElement.TryGetProperty("skipped_plans", out _), Is.False);
            service.Verify(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
            service.VerifyNoOtherCalls();
            notification.VerifyNoOtherCalls();
            github.Verify(x => x.GetPullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
                Times.Exactly(scenario is "active_pr" or "merged_pr" or "merged_spec" ? 2 : 0));
        }

        private static readonly DateTimeOffset _autoMaintenanceNow = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

        private static ReleasePlanWorkItem CreateAutoMaintenancePlan(int workItemId, int ageInDays)
        {
            var created = _autoMaintenanceNow.UtcDateTime.AddDays(-ageInDays);
            return new ReleasePlanWorkItem
            {
                WorkItemId = workItemId, ReleasePlanId = workItemId / 10, Revision = 7, Status = "In Progress",
                Title = "Contoso release", ApiReleaseType = ApiReleaseType.GA, SDKReleaseMonth = "auto",
                CreatedDate = created, ChangedDate = created
            };
        }

        [Test]
        public async Task Test_list_overdue_warns_auto_plans_from_30_days_after_creation()
        {
            var youngPlan = CreateAutoMaintenancePlan(610, 29);
            var duePlan = CreateAutoMaintenancePlan(620, 30);
            var openPrPlan = CreateAutoMaintenancePlan(630, 45);
            openPrPlan.SDKInfo = [new SDKInfo { Language = "Python", SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-python/pull/42" }];
            var monthPlan = new ReleasePlanWorkItem { WorkItemId = 640, ReleasePlanId = 64, SDKReleaseMonth = "September 2026" };
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync([youngPlan, duePlan, openPrPlan, monthPlan]);
            var github = new Mock<IGitHubService>(MockBehavior.Strict);
            github.Setup(x => x.GetPullRequestAsync("Azure", "azure-sdk-for-python", 42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateMaintenancePullRequest("open", merged: false));
            var tool = CreateOverdueMaintenanceTool(service.Object, github.Object, now: _autoMaintenanceNow);

            var response = await tool.ListOverdueReleasePlans();

            Assert.That(response.ResponseError, Is.Null);
            Assert.That(response.ReleasePlanDetailsList, Is.EqualTo(new[] { duePlan, openPrPlan, monthPlan }));
            Assert.That(response.PlanWarnings!.Keys, Is.EquivalentTo(new[] { 620, 630 }));
            Assert.That(response.PlanWarnings[620], Does.Contain("Release plan 62").And.Contain("no target release month")
                .And.Contain("October 2, 2026").And.Contain("abandoned in 30 more days").And.Contain("December 1, 2026"));
            Assert.That(response.PlanWarnings[630], Does.Contain("It has no SDK release and no merged SDK pull request.")
                .And.Contain("abandoned in 15 more days"));
            Assert.That(response.ToString(), Does.Contain("Warning: Release plan 62"));
        }

        [TestCase("released")]
        [TestCase("merged_pr")]
        public async Task Test_auto_plan_with_release_or_merged_pr_is_not_warned_or_abandoned(string scenario)
        {
            var listPlan = CreateAutoMaintenancePlan(710, 45);
            var abandonPlan = CreateAutoMaintenancePlan(720, 90);
            var github = new Mock<IGitHubService>(MockBehavior.Strict);
            foreach (var plan in new[] { listPlan, abandonPlan })
            {
                plan.SDKInfo = scenario == "released"
                    ? [new SDKInfo { ReleaseStatus = "Released", SdkPullRequestUrl = "not-a-pr-url" }]
                    : [new SDKInfo { Language = "Python", SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-python/pull/42" }];
            }
            github.Setup(x => x.GetPullRequestAsync("Azure", "azure-sdk-for-python", 42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateMaintenancePullRequest("closed", merged: true));
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.SetupSequence(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync([listPlan])
                .ReturnsAsync([abandonPlan]);
            var tool = CreateOverdueMaintenanceTool(service.Object, github.Object, now: _autoMaintenanceNow);

            var list = await tool.ListOverdueReleasePlans();
            var preview = await tool.AbandonOverdueReleasePlans(dryRun: true);

            Assert.That(list.ReleasePlanDetailsList, Is.Empty);
            Assert.That(list.PlanWarnings, Is.Null);
            Assert.That(preview.ExitCode, Is.Zero);
            Assert.That(preview.ReleasePlanDetailsList, Is.Empty);
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(preview));
            var expectedCategory = scenario == "released" ? "sdk_released" : "sdk_pr_merged";
            Assert.That(json.RootElement.GetProperty("preview_summary").GetProperty("skipped_by_reason")
                .GetProperty(expectedCategory).GetInt32(), Is.EqualTo(1));
        }

        [TestCase(59, false)]
        [TestCase(60, true)]
        public async Task Test_abandon_overdue_auto_plan_is_eligible_from_60_days_after_creation(int ageInDays, bool eligible)
        {
            var plan = CreateAutoMaintenancePlan(810, ageInDays);
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);
            var notification = new Mock<INotificationService>(MockBehavior.Strict);
            var tool = CreateOverdueMaintenanceTool(service.Object, new Mock<IGitHubService>(MockBehavior.Strict).Object,
                notification.Object, now: _autoMaintenanceNow);

            var preview = await tool.AbandonOverdueReleasePlans(dryRun: true);

            Assert.That(preview.ExitCode, Is.Zero);
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(preview));
            var summary = json.RootElement.GetProperty("preview_summary");
            if (eligible)
            {
                Assert.That(preview.ReleasePlanDetailsList, Is.EqualTo(new[] { plan }));
                Assert.That(preview.EligibilityReasons![810], Does.Contain("no target month").And.Contain("at least 60 days ago"));
            }
            else
            {
                Assert.That(preview.ReleasePlanDetailsList, Is.Empty);
                Assert.That(summary.GetProperty("skipped_by_reason").GetProperty("auto_target_month_not_due").GetInt32(), Is.EqualTo(1));
            }
            AssertDryRunHasNoSideEffects(service, notification);
        }

        [Test]
        public async Task Test_abandon_overdue_auto_plan_with_recent_activity_is_not_abandoned()
        {
            var plan = CreateAutoMaintenancePlan(910, 90);
            plan.ChangedDate = _autoMaintenanceNow.UtcDateTime.AddDays(-5);
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);
            var notification = new Mock<INotificationService>(MockBehavior.Strict);
            var tool = CreateOverdueMaintenanceTool(service.Object, new Mock<IGitHubService>(MockBehavior.Strict).Object,
                notification.Object, now: _autoMaintenanceNow);

            var response = await tool.AbandonOverdueReleasePlans();

            Assert.That(response.ExitCode, Is.Zero);
            Assert.That(response.ReleasePlanDetailsList, Is.Empty);
            Assert.That(response.EligibilityReasons![910], Does.Contain("within the last 30 days"));
            service.Verify(x => x.UpdateWorkItemAsync(It.IsAny<int>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Test]
        public async Task Test_abandon_overdue_reports_error_for_auto_plan_without_created_date()
        {
            var plan = CreateAutoMaintenancePlan(920, 90);
            plan.CreatedDate = default;
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);
            var tool = CreateOverdueMaintenanceTool(service.Object, new Mock<IGitHubService>(MockBehavior.Strict).Object,
                new Mock<INotificationService>(MockBehavior.Strict).Object, now: _autoMaintenanceNow);

            var preview = await tool.AbandonOverdueReleasePlans(dryRun: true);

            Assert.That(preview.ExitCode, Is.EqualTo(1));
            Assert.That(preview.ReleasePlanDetailsList, Is.Empty);
            Assert.That(preview.ResponseErrors, Has.Some.Contains("creation date"));
        }

        [Test]
        public async Task Test_abandon_overdue_preview_counts_each_plan_once_and_separates_errors()
        {
            var eligible = new ReleasePlanWorkItem { WorkItemId = 501, ReleasePlanType = "APEX GA" };
            var grace = new ReleasePlanWorkItem { WorkItemId = 502 };
            var released = new ReleasePlanWorkItem { WorkItemId = 503, SDKInfo = [new SDKInfo { ReleaseStatus = "Released" }] };
            var alsoReleased = new ReleasePlanWorkItem { WorkItemId = 504, SDKInfo = [new SDKInfo { ReleaseStatus = "Released" }] };
            var unknown = new ReleasePlanWorkItem { WorkItemId = 505 };
            var invalidRevision = new ReleasePlanWorkItem { WorkItemId = 506 };
            var unreadable = new ReleasePlanWorkItem
            {
                WorkItemId = 507,
                SDKInfo = [new SDKInfo { SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-python/pull/42" }]
            };
            List<ReleasePlanWorkItem> plans = [eligible, grace, released, alsoReleased, unknown, invalidRevision, unreadable];
            foreach (var plan in plans)
            {
                if (plan.WorkItemId != eligible.WorkItemId)
                {
                    plan.ApiReleaseType = ApiReleaseType.GA;
                }
                plan.Revision = 7;
                plan.ChangedDate = _inactiveMaintenanceDate;
                plan.Status = "In Progress";
                plan.SDKReleaseMonth = "September 2026";
            }
            grace.SDKReleaseMonth = "October 2026";
            unknown.ReleasePlanType = "Unknown";
            invalidRevision.Revision = 0;
            var originalPlans = JsonSerializer.Serialize(plans);
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync(plans);
            service.Setup(x => x.UpdateWorkItemAsync(eligible.WorkItemId, It.IsAny<Dictionary<string, string>>(), 7, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem());
            var github = new Mock<IGitHubService>(MockBehavior.Strict);
            github.Setup(x => x.GetPullRequestAsync("Azure", "azure-sdk-for-python", 42, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException("GitHub unavailable"));
            var notification = new Mock<INotificationService>();
            var tool = CreateOverdueMaintenanceTool(service.Object, github.Object, notification.Object);

            var preview = await tool.AbandonOverdueReleasePlans(dryRun: true);

            Assert.That(preview.ExitCode, Is.EqualTo(1));
            Assert.That(preview.ReleasePlanDetailsList, Is.EqualTo(new[] { eligible }));
            Assert.That(preview.ResponseErrors, Has.Count.EqualTo(2));
            Assert.That(JsonSerializer.Serialize(plans), Is.EqualTo(originalPlans));
            AssertDryRunHasNoSideEffects(service, notification);
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(preview));
            var summary = json.RootElement.GetProperty("preview_summary");
            Assert.That(summary.GetProperty("scanned").GetInt32(), Is.EqualTo(7));
            Assert.That(summary.GetProperty("eligible").GetInt32(), Is.EqualTo(1));
            Assert.That(summary.GetProperty("skipped").GetInt32(), Is.EqualTo(4));
            Assert.That(summary.GetProperty("evaluation_errors").GetInt32(), Is.EqualTo(2));
            Assert.That(summary.GetProperty("skipped_by_reason").GetProperty("sdk_released").GetInt32(), Is.EqualTo(2));
            var skippedIds = json.RootElement.GetProperty("skipped_plans").EnumerateObject()
                .Select(item => int.Parse(item.Name)).ToArray();
            Assert.That(skippedIds, Is.EquivalentTo(new[] { 502, 503, 504, 505 }));
            Assert.That(preview.ToString(), Does.Contain("Scanned: 7").And.Contain("Eligible: 1").And.Contain("Skipped: 4").And.Contain("Evaluation errors: 2"));
            Assert.That(preview.ToString(), Does.Contain("Release Plan ID: 502").And.Contain(grace.ReleasePlanLink));
            Assert.That(preview.ToString(), Does.Contain("eligible list is incomplete").And.Contain("GitHub unavailable"));

            var actual = await tool.AbandonOverdueReleasePlans();

            Assert.That(actual.ReleasePlanDetailsList, Is.EqualTo(new[] { eligible }));
            Assert.That(actual.ExitCode, Is.EqualTo(1));
            service.Verify(x => x.UpdateWorkItemAsync(eligible.WorkItemId, It.IsAny<Dictionary<string, string>>(), 7, It.IsAny<CancellationToken>()), Times.Once);
            notification.Verify(x => x.SendEmailNotificationAsync(It.IsAny<EmailPayload>(), It.IsAny<CancellationToken>()), Times.Once);
            github.Verify(x => x.GetPullRequestAsync("Azure", "azure-sdk-for-python", 42, It.IsAny<CancellationToken>()), Times.Exactly(2));
        }

        [TestCase(0, 508)]
        [TestCase(-1, 508)]
        [TestCase(51, 51)]
        public async Task Test_abandon_overdue_preview_skipped_links_use_release_id_with_work_item_fallback(int releasePlanId, int expectedId)
        {
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 508, ReleasePlanId = releasePlanId, Revision = 7,
                ApiReleaseType = ApiReleaseType.GA, SDKReleaseMonth = "October 2026"
            };
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);
            var notification = new Mock<INotificationService>(MockBehavior.Strict);

            var response = await CreateOverdueMaintenanceTool(service.Object, notification: notification.Object)
                .AbandonOverdueReleasePlans(dryRun: true);

            Assert.That(response.ExitCode, Is.Zero);
            Assert.That(response.SkippedPlans, Has.Count.EqualTo(1));
            Assert.That(response.SkippedPlans![expectedId], Is.EqualTo(plan.ReleasePlanLink));
            Assert.That(response.PreviewSummary!.Skipped, Is.EqualTo(1));
            AssertDryRunHasNoSideEffects(service, notification);
        }

        [Test]
        public async Task Test_abandon_overdue_dry_run_reports_empty_result()
        {
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
            var notification = new Mock<INotificationService>(MockBehavior.Strict);

            var response = await CreateOverdueMaintenanceTool(service.Object, notification: notification.Object)
                .AbandonOverdueReleasePlans(dryRun: true);

            Assert.That(response.ExitCode, Is.Zero);
            Assert.That(response.ReleasePlanDetailsList, Is.Empty);
            Assert.That(response.EligibilityReasons, Is.Empty);
            Assert.That(response.ToString(), Does.Contain("Dry run: 0").And.Contain("No eligible release plans found"));
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(response));
            Assert.That(json.RootElement.GetProperty("preview_summary").GetProperty("scanned").GetInt32(), Is.Zero);
            Assert.That(json.RootElement.GetProperty("skipped_plans").EnumerateObject(), Is.Empty);
            AssertDryRunHasNoSideEffects(service, notification);
        }

        [Test]
        public async Task Test_abandon_overdue_dry_run_reports_initial_scan_failure()
        {
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("Work item 200 not found"));
            var notification = new Mock<INotificationService>(MockBehavior.Strict);

            var response = await CreateOverdueMaintenanceTool(service.Object, notification: notification.Object)
                .AbandonOverdueReleasePlans(dryRun: true);

            Assert.That(response.ExitCode, Is.EqualTo(1));
            Assert.That(response.DryRun, Is.True);
            Assert.That(response.ReleasePlanDetailsList, Is.Null);
            Assert.That(response.ToString(), Does.Contain("Dry run failed").And.Contain("No plans were changed or notifications sent"));
            Assert.That(response.ResponseError, Does.Contain("Work item 200 not found"));
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(response));
            Assert.That(json.RootElement.TryGetProperty("preview_summary", out _), Is.False, "Do not imply a completed empty scan after an initial failure.");
            Assert.That(json.RootElement.TryGetProperty("skipped_plans", out _), Is.False);
            AssertDryRunHasNoSideEffects(service, notification);
        }

        [TestCase(0, false)]
        [TestCase(-1, false)]
        [TestCase(0, true)]
        [TestCase(-1, true)]
        public async Task Test_abandon_overdue_requires_valid_revision_in_both_modes(int revision, bool dryRun)
        {
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 352, Revision = revision, Status = "In Progress",
                ApiReleaseType = ApiReleaseType.GA, SDKReleaseMonth = "September 2026"
            };
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);
            var notification = new Mock<INotificationService>(MockBehavior.Strict);

            var response = await CreateOverdueMaintenanceTool(service.Object, notification: notification.Object)
                .AbandonOverdueReleasePlans(dryRun);

            Assert.That(response.ExitCode, Is.EqualTo(1));
            Assert.That(response.ResponseErrors, Has.One.Contains("352").And.Contains("Revision"));
            Assert.That(response.ReleasePlanDetailsList, Is.Empty);
            Assert.That(plan.Status, Is.EqualTo("In Progress"));
            AssertDryRunHasNoSideEffects(service, notification);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Test_abandon_overdue_dry_run_propagates_cancellation_during_scan(bool hasPlans)
        {
            using var cts = new CancellationTokenSource();
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(cts.Token))
                .Callback(cts.Cancel)
                .ReturnsAsync(hasPlans
                    ? [new ReleasePlanWorkItem { WorkItemId = 353, Revision = 7, ApiReleaseType = ApiReleaseType.GA, SDKReleaseMonth = "September 2026" }]
                    : []);
            var notification = new Mock<INotificationService>(MockBehavior.Strict);
            var tool = CreateOverdueMaintenanceTool(service.Object, notification: notification.Object);

            Assert.CatchAsync<OperationCanceledException>(async () => await tool.AbandonOverdueReleasePlans(dryRun: true, ct: cts.Token));

            AssertDryRunHasNoSideEffects(service, notification);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task Test_abandon_overdue_recognizes_legacy_ga_without_weakening_protection(bool dryRun)
        {
            var inactive = new ReleasePlanWorkItem { WorkItemId = 360, ReleasePlanType = "APEX GA" };
            var released = new ReleasePlanWorkItem
            {
                WorkItemId = 361, ReleasePlanType = "APEX GA",
                SDKInfo = [new SDKInfo { Language = ".NET", ReleaseStatus = "Released" }]
            };
            var active = new ReleasePlanWorkItem
            {
                WorkItemId = 362, ReleasePlanType = "APEX GA",
                SDKInfo = [new SDKInfo { SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-python/pull/42", PullRequestStatus = "Closed" }]
            };
            var closed = new ReleasePlanWorkItem
            {
                WorkItemId = 363, ReleasePlanType = "APEX GA",
                SDKInfo = [new SDKInfo { SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-java/pull/43" }]
            };
            var merged = new ReleasePlanWorkItem
            {
                WorkItemId = 364, ReleasePlanType = "APEX GA",
                SDKInfo = [new SDKInfo { SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-net/pull/44", PullRequestStatus = "ready for review" }]
            };
            var grace = new ReleasePlanWorkItem { WorkItemId = 365, ReleasePlanType = "APEX GA" };
            List<ReleasePlanWorkItem> plans = [inactive, released, active, closed, merged, grace];
            foreach (var plan in plans)
            {
                plan.Revision = 7;
                plan.ChangedDate = _inactiveMaintenanceDate;
                plan.Status = "In Progress";
                plan.SDKReleaseMonth = "September 2026";
            }
            grace.SDKReleaseMonth = "October 2026";
            var snapshot = JsonSerializer.Serialize(plans);
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync(plans);
            var notification = new Mock<INotificationService>(MockBehavior.Strict);
            if (!dryRun)
            {
                service.Setup(x => x.UpdateWorkItemAsync(It.Is<int>(id => id == 360 || id == 363),
                        It.Is<Dictionary<string, string>>(fields => fields.Count == 1 && fields["System.State"] == "Abandoned"),
                        7, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem());
                notification.Setup(x => x.SendEmailNotificationAsync(It.IsAny<EmailPayload>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(NotificationResult.Sent);
            }
            var github = new Mock<IGitHubService>(MockBehavior.Strict);
            github.Setup(x => x.GetPullRequestAsync("Azure", "azure-sdk-for-python", 42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateMaintenancePullRequest("open", merged: false));
            github.Setup(x => x.IsPullRequestApprovedAsync("Azure", "azure-sdk-for-python", 42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            github.Setup(x => x.GetPullRequestAsync("Azure", "azure-sdk-for-java", 43, It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateMaintenancePullRequest("closed", merged: false));
            github.Setup(x => x.GetPullRequestAsync("Azure", "azure-sdk-for-net", 44, It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateMaintenancePullRequest("closed", merged: true));

            var response = await CreateOverdueMaintenanceTool(service.Object, github.Object, notification.Object)
                .AbandonOverdueReleasePlans(dryRun);

            Assert.That(response.ExitCode, Is.Zero);
            Assert.That(response.ReleasePlanDetailsList, Is.EqualTo(new[] { inactive, closed }));
            Assert.That(plans.All(plan => plan.ReleasePlanType == "APEX GA"), Is.True);
            Assert.That(new[] { released, active, merged, grace }.All(plan => plan.Status == "In Progress"), Is.True);
            github.VerifyAll();
            if (dryRun)
            {
                Assert.That(JsonSerializer.Serialize(plans), Is.EqualTo(snapshot));
                AssertDryRunHasNoSideEffects(service, notification);
            }
            else
            {
                service.Verify(x => x.UpdateWorkItemAsync(It.IsAny<int>(), It.IsAny<Dictionary<string, string>>(), 7,
                    It.IsAny<CancellationToken>()), Times.Exactly(2));
                notification.Verify(x => x.SendEmailNotificationAsync(It.IsAny<EmailPayload>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
            }
        }

        [TestCase("", "closed", false, true)]
        [TestCase("Open", "closed", false, true)]
        [TestCase("ready for review", "closed", false, true)]
        [TestCase("Merged", "closed", false, true)]
        [TestCase("Failed to generate SDK.", "closed", false, true)]
        [TestCase("Closed", "open", false, true)]
        [TestCase("ready for review", "closed", true, false)]
        [TestCase("", "closed", true, false)]
        [TestCase("", "open", false, true)]
        public async Task Test_abandon_overdue_uses_live_pr_state_in_both_modes(
            string storedState, string liveState, bool merged, bool expectedEligible)
        {
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 370, Revision = 7, Status = "In Progress", ApiReleaseType = ApiReleaseType.GA,
                ChangedDate = _inactiveMaintenanceDate,
                SDKReleaseMonth = "September 2026",
                SDKInfo = [new SDKInfo { SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-python/pull/42", PullRequestStatus = storedState }]
            };
            var snapshot = JsonSerializer.Serialize(plan);
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);
            service.Setup(x => x.UpdateWorkItemAsync(plan.WorkItemId, It.IsAny<Dictionary<string, string>>(), 7, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem());
            var notification = new Mock<INotificationService>();
            var github = new Mock<IGitHubService>(MockBehavior.Strict);
            github.Setup(x => x.GetPullRequestAsync("Azure", "azure-sdk-for-python", 42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateMaintenancePullRequest(liveState, merged));
            github.Setup(x => x.IsPullRequestApprovedAsync("Azure", "azure-sdk-for-python", 42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(false);
            var tool = CreateOverdueMaintenanceTool(service.Object, github.Object, notification.Object);

            var preview = await tool.AbandonOverdueReleasePlans(dryRun: true);

            Assert.That(preview.ExitCode, Is.Zero);
            Assert.That(preview.ReleasePlanDetailsList, Has.Count.EqualTo(expectedEligible ? 1 : 0));
            Assert.That(JsonSerializer.Serialize(plan), Is.EqualTo(snapshot));
            AssertDryRunHasNoSideEffects(service, notification);

            var response = await tool.AbandonOverdueReleasePlans();

            Assert.That(response.ExitCode, Is.Zero);
            Assert.That(response.ReleasePlanDetailsList, Has.Count.EqualTo(expectedEligible ? 1 : 0));
            Assert.That(plan.Status, Is.EqualTo(expectedEligible ? "Abandoned" : "In Progress"));
            Assert.That(plan.SDKInfo.Single().PullRequestStatus, Is.EqualTo(storedState));
            service.Verify(x => x.UpdateWorkItemAsync(plan.WorkItemId, It.IsAny<Dictionary<string, string>>(), 7,
                It.IsAny<CancellationToken>()), Times.Exactly(expectedEligible ? 1 : 0));
            notification.Verify(x => x.SendEmailNotificationAsync(It.IsAny<EmailPayload>(), It.IsAny<CancellationToken>()),
                Times.Exactly(expectedEligible ? 1 : 0));
            github.Verify(x => x.GetPullRequestAsync("Azure", "azure-sdk-for-python", 42, It.IsAny<CancellationToken>()), Times.Exactly(2));
        }

        [TestCase("Closed", "error")]
        [TestCase("ready for review", "null")]
        [TestCase("", "invalid")]
        [TestCase("", "timeout")]
        [TestCase("Merged", "unrecognized")]
        public async Task Test_abandon_overdue_unverified_sdk_pr_never_authorizes_cleanup(string storedState, string failure)
        {
            var blocked = new ReleasePlanWorkItem
            {
                WorkItemId = 371, Revision = 7, Status = "In Progress", ApiReleaseType = ApiReleaseType.PublicPreview,
                SDKReleaseMonth = "September 2026",
                SDKInfo = [new SDKInfo
                {
                    SdkPullRequestUrl = failure == "invalid" ? "not-a-pr-url" : "https://github.com/Azure/azure-sdk-for-python/pull/42",
                    PullRequestStatus = storedState
                }]
            };
            var eligible = new ReleasePlanWorkItem
            {
                WorkItemId = 372, Revision = 7, Status = "In Progress", ApiReleaseType = ApiReleaseType.GA,
                ChangedDate = _inactiveMaintenanceDate,
                SDKReleaseMonth = "September 2026"
            };
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([blocked, eligible]);
            service.Setup(x => x.UpdateWorkItemAsync(eligible.WorkItemId, It.IsAny<Dictionary<string, string>>(), 7, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem());
            var github = new Mock<IGitHubService>(MockBehavior.Strict);
            var lookup = github.Setup(x => x.GetPullRequestAsync("Azure", "azure-sdk-for-python", 42, It.IsAny<CancellationToken>()));
            if (failure is "error" or "timeout")
            {
                lookup.ThrowsAsync(failure == "timeout" ? new TaskCanceledException("GitHub request timed out")
                    : new HttpRequestException("GitHub unavailable"));
            }
            else
            {
                lookup.ReturnsAsync(failure == "null" ? null! : CreateMaintenancePullRequest("unrecognized", merged: false));
            }
            var notification = new Mock<INotificationService>();
            var tool = CreateOverdueMaintenanceTool(service.Object, github.Object, notification.Object);

            var preview = await tool.AbandonOverdueReleasePlans(dryRun: true);

            Assert.That(preview.ReleasePlanDetailsList, Is.EqualTo(new[] { eligible }));
            AssertDryRunHasNoSideEffects(service, notification);

            var response = await tool.AbandonOverdueReleasePlans();

            Assert.That(response.ReleasePlanDetailsList, Is.EqualTo(new[] { eligible }));
            Assert.That(blocked.Status, Is.EqualTo("In Progress"));
            Assert.That(preview.ExitCode, Is.EqualTo(1));
            Assert.That(response.ExitCode, Is.EqualTo(1));
            Assert.That(response.ResponseErrors, Has.Some.Contains("371"));
            service.Verify(x => x.UpdateWorkItemAsync(blocked.WorkItemId, It.IsAny<Dictionary<string, string>>(),
                It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
            notification.Verify(x => x.SendEmailNotificationAsync(It.Is<EmailPayload>(email => email.Subject.Contains("(372)")),
                It.IsAny<CancellationToken>()), Times.Once);
            notification.Verify(x => x.SendEmailNotificationAsync(It.IsAny<EmailPayload>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestCase("GA")]
        [TestCase("APEX GA")]
        public async Task Test_overdue_notifications_use_ga_policy_for_legacy_alias(string releaseType)
        {
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 380, ReleasePlanType = releaseType, SDKReleaseMonth = "September 2026",
                ReleasePlanSubmittedByEmail = "owner@microsoft.com"
            };
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);
            var notification = new Mock<INotificationService>(MockBehavior.Strict);
            var captured = new List<JsonElement>();
            using var client = CreateMaintenanceEmailClient(captured);

            AllowReminderTimestampUpdate(service, plan.WorkItemId);
            var response = await CreateOverdueMaintenanceTool(service.Object, notification: notification.Object, client: client)
                .ListOverdueReleasePlans(notifyOwners: true, emailerUri: "https://notifications.example.com/send");

            Assert.That(response.ExitCode, Is.Zero);
            Assert.That(captured, Has.Count.EqualTo(1));
            var body = captured.Single().GetProperty("Body").GetString();
            Assert.That(body, Does.Contain("Abandon Release Plan 380").And.Contain("the inactivity checks also pass"));
            Assert.That(body, Does.Not.Contain("eligible for automatic abandonment now"));
            notification.VerifyNoOtherCalls();
        }

        [TestCase(ApiReleaseType.GA, "error", false)]
        [TestCase(ApiReleaseType.PublicPreview, "error", false)]
        [TestCase(ApiReleaseType.PrivatePreview, "error", false)]
        [TestCase(ApiReleaseType.GA, "null", false)]
        [TestCase(ApiReleaseType.PrivatePreview, "null", false)]
        [TestCase(ApiReleaseType.PublicPreview, "timeout", false)]
        [TestCase(ApiReleaseType.PrivatePreview, "timeout", false)]
        [TestCase(ApiReleaseType.GA, "invalid", false)]
        [TestCase(ApiReleaseType.PrivatePreview, "invalid", false)]
        [TestCase(ApiReleaseType.GA, "error", true)]
        public async Task Test_overdue_notifications_send_generic_reminder_after_lookup_failure(
            ApiReleaseType releaseType, string failure, bool failFirstSend)
        {
            var url = failure == "invalid" ? "not-a-pr-url"
                : releaseType == ApiReleaseType.PrivatePreview
                    ? "https://github.com/Azure/azure-rest-api-specs-pr/pull/42"
                    : "https://github.com/Azure/azure-sdk-for-python/pull/42";
            var unknown = new ReleasePlanWorkItem
            {
                WorkItemId = 381, ReleasePlanId = 38, ApiReleaseType = releaseType,
                SDKReleaseMonth = "September 2026", ReleasePlanSubmittedByEmail = "owner@microsoft.com",
                ActiveSpecPullRequest = url,
                SDKInfo = [new SDKInfo { SdkPullRequestUrl = url, PullRequestStatus = "Closed" }]
            };
            var next = new ReleasePlanWorkItem
            {
                WorkItemId = 382, ApiReleaseType = ApiReleaseType.GA,
                SDKReleaseMonth = "September 2026", ReleasePlanSubmittedByEmail = "next@microsoft.com"
            };
            List<ReleasePlanWorkItem> plans = [unknown, next];
            var snapshot = JsonSerializer.Serialize(plans);
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync(plans);
            var github = new Mock<IGitHubService>(MockBehavior.Strict);
            var lookup = github.Setup(x => x.GetPullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), 42, It.IsAny<CancellationToken>()));
            if (failure == "null")
            {
                lookup.ReturnsAsync((Octokit.PullRequest)null!);
            }
            else
            {
                lookup.ThrowsAsync(failure == "timeout" ? new TaskCanceledException("GitHub request timed out")
                    : new HttpRequestException("GitHub unavailable"));
            }
            var notification = new Mock<INotificationService>(MockBehavior.Strict);
            var captured = new List<JsonElement>();
            using var client = CreateMaintenanceEmailClient(captured, failFirst: failFirstSend);

            AllowReminderTimestampUpdate(service, unknown.WorkItemId);
            AllowReminderTimestampUpdate(service, next.WorkItemId);
            var response = await CreateOverdueMaintenanceTool(service.Object, github.Object, notification.Object, client: client)
                .ListOverdueReleasePlans(notifyOwners: true, emailerUri: "https://notifications.example.com/send");

            Assert.That(response.ExitCode, Is.EqualTo(failFirstSend ? 1 : 0));
            Assert.That(response.ResponseErrors ?? [], Has.Count.EqualTo(failFirstSend ? 1 : 0));
            Assert.That(captured, Has.Count.EqualTo(2));
            var genericBody = captured[0].GetProperty("Body").GetString()!;
            Assert.That(genericBody, Does.Contain("This is a verification issue, not confirmation that your release is inactive"));
            Assert.That(genericBody, Does.Contain("Update the target release month").And.Contain(unknown.ReleasePlanLink));
            Assert.That(genericBody, Does.Not.Contain("automatically abandoned").And.Not.Contain("Abandon the release plan"));
            Assert.That(genericBody, Does.Not.Contain("Merge the spec PR").And.Not.Contain("has not been merged"));
            Assert.That(genericBody, Does.Not.Contain("Complete remaining SDK release activities").And.Not.Contain("GitHub unavailable"));
            Assert.That(captured[1].GetProperty("EmailTo").GetString(), Is.EqualTo("next@microsoft.com"));
            Assert.That(JsonSerializer.Serialize(plans), Is.EqualTo(snapshot));
            notification.VerifyNoOtherCalls();
            github.Verify(x => x.GetPullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), 42, It.IsAny<CancellationToken>()),
                Times.Exactly(failure == "invalid" ? 0 : 1));
        }

        [TestCase(ApiReleaseType.GA)]
        [TestCase(ApiReleaseType.PrivatePreview)]
        public void Test_overdue_notifications_cancellation_during_failed_lookup_does_not_send_fallback(ApiReleaseType releaseType)
        {
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 383, ApiReleaseType = releaseType, SDKReleaseMonth = "September 2026",
                ReleasePlanSubmittedByEmail = "owner@microsoft.com",
                ActiveSpecPullRequest = "https://github.com/Azure/azure-rest-api-specs-pr/pull/42",
                SDKInfo = [new SDKInfo { SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-python/pull/42" }]
            };
            using var cts = new CancellationTokenSource();
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(cts.Token)).ReturnsAsync([plan]);
            var github = new Mock<IGitHubService>(MockBehavior.Strict);
            github.Setup(x => x.GetPullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), 42, cts.Token))
                .Callback(cts.Cancel)
                .ThrowsAsync(new HttpRequestException("Request stopped"));
            var notification = new Mock<INotificationService>(MockBehavior.Strict);
            var captured = new List<JsonElement>();
            using var client = CreateMaintenanceEmailClient(captured);
            var tool = CreateOverdueMaintenanceTool(service.Object, github.Object, notification.Object, client: client);

            Assert.CatchAsync<OperationCanceledException>(async () => await tool.ListOverdueReleasePlans(
                notifyOwners: true, emailerUri: "https://notifications.example.com/send", ct: cts.Token));

            Assert.That(captured, Is.Empty);
            AssertDryRunHasNoSideEffects(service, notification);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task Test_overdue_notifications_fallback_mail_timeout_only_stops_batch_on_caller_cancellation(bool cancelCaller)
        {
            var unknown = new ReleasePlanWorkItem
            {
                WorkItemId = 384, ApiReleaseType = ApiReleaseType.GA, SDKReleaseMonth = "September 2026",
                ReleasePlanSubmittedByEmail = "owner@microsoft.com",
                SDKInfo = [new SDKInfo { SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-python/pull/42" }]
            };
            var next = new ReleasePlanWorkItem
            {
                WorkItemId = 385, ApiReleaseType = ApiReleaseType.GA, SDKReleaseMonth = "September 2026",
                ReleasePlanSubmittedByEmail = "next@microsoft.com"
            };
            using var cts = new CancellationTokenSource();
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(cts.Token)).ReturnsAsync([unknown, next]);
            AllowReminderTimestampUpdate(service, next.WorkItemId);
            var github = new Mock<IGitHubService>(MockBehavior.Strict);
            github.Setup(x => x.GetPullRequestAsync("Azure", "azure-sdk-for-python", 42, cts.Token))
                .ThrowsAsync(new HttpRequestException("GitHub unavailable"));
            var notification = new Mock<INotificationService>(MockBehavior.Strict);
            var captured = new List<JsonElement>();
            var handler = new Mock<HttpMessageHandler>();
            handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .Returns(async (HttpRequestMessage request, CancellationToken ct) =>
                {
                    using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                    captured.Add(document.RootElement.Clone());
                    if (captured.Count == 1)
                    {
                        if (cancelCaller)
                        {
                            cts.Cancel();
                        }
                        throw new TaskCanceledException("Email request timed out");
                    }
                    return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
                });
            using var client = new HttpClient(handler.Object);
            var tool = CreateOverdueMaintenanceTool(service.Object, github.Object, notification.Object, client: client);

            if (cancelCaller)
            {
                Assert.CatchAsync<OperationCanceledException>(async () => await tool.ListOverdueReleasePlans(
                    notifyOwners: true, emailerUri: "https://notifications.example.com/send", ct: cts.Token));
                Assert.That(captured, Has.Count.EqualTo(1));
            }
            else
            {
                var response = await tool.ListOverdueReleasePlans(
                    notifyOwners: true, emailerUri: "https://notifications.example.com/send", ct: cts.Token);

                Assert.That(response.ExitCode, Is.EqualTo(1));
                Assert.That(response.ResponseErrors, Has.Count.EqualTo(1));
                Assert.That(response.ResponseErrors, Has.Some.Contains("384").And.Contains("Email request timed out"));
                Assert.That(captured, Has.Count.EqualTo(2));
                Assert.That(captured[1].GetProperty("EmailTo").GetString(), Is.EqualTo("next@microsoft.com"));
            }
            Assert.That(captured[0].GetProperty("Body").GetString(), Does.Contain("This is a verification issue, not confirmation that your release is inactive"));
            if (cancelCaller)
            {
                AssertDryRunHasNoSideEffects(service, notification);
            }
            else
            {
                notification.VerifyNoOtherCalls();
            }
        }

        [TestCase("all_open", -1, -1, false, true)]
        [TestCase("drafts", -1, -1, false, true)]
        [TestCase("mixed", -1, -1, false, true)]
        [TestCase("all_closed", -1, -1, false, true)]
        [TestCase("all_open", 0, -1, false, false)]
        [TestCase("all_open", 1, -1, false, false)]
        [TestCase("all_open", 2, -1, false, false)]
        [TestCase("drafts", 1, -1, false, false)]
        [TestCase("mixed", 2, -1, false, false)]
        [TestCase("all_open", -1, 0, false, false)]
        [TestCase("all_open", -1, 1, false, false)]
        [TestCase("all_open", -1, 2, false, false)]
        [TestCase("drafts", -1, 2, false, false)]
        [TestCase("mixed", -1, 2, false, false)]
        [TestCase("all_open", -1, -1, true, false)]
        public async Task Test_approval_policy_is_shared_by_preview_cleanup_and_reminders(
            string scenario, int approvedIndex, int mergedIndex, bool released, bool eligible)
        {
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 600, ReleasePlanId = 60, Revision = 7, Status = "In Progress",
                ChangedDate = _inactiveMaintenanceDate,
                ApiReleaseType = ApiReleaseType.PublicPreview, SDKReleaseMonth = "September 2026",
                ReleasePlanSubmittedByEmail = "owner@microsoft.com"
            };
            var github = new Mock<IGitHubService>(MockBehavior.Strict);
            for (var index = 0; index < 3; index++)
            {
                var number = index + 1;
                var merged = index == mergedIndex;
                var state = scenario == "all_closed" || (scenario == "mixed" && index == 0) || merged ? "closed" : "open";
                plan.SDKInfo.Add(new SDKInfo
                {
                    SdkPullRequestUrl = $"https://github.com/Azure/azure-sdk-for-python/pull/{number}",
                    PullRequestStatus = "stale cached state",
                    ReleaseStatus = released && index == 2 ? "Released" : string.Empty
                });
                github.Setup(x => x.GetPullRequestAsync("Azure", "azure-sdk-for-python", number, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(CreateMaintenancePullRequest(state, merged, draft: scenario == "drafts"));
                github.Setup(x => x.IsPullRequestApprovedAsync("Azure", "azure-sdk-for-python", number, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(index == approvedIndex);
            }
            // Duplicate language links must not trigger additional GitHub lookups.
            plan.SDKInfo.Add(new SDKInfo { SdkPullRequestUrl = plan.SDKInfo[0].SdkPullRequestUrl });
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);
            service.Setup(x => x.UpdateWorkItemAsync(600, It.IsAny<Dictionary<string, string>>(), 7, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem());
            var notification = new Mock<INotificationService>();
            var captured = new List<JsonElement>();
            using var client = CreateMaintenanceEmailClient(captured);
            var tool = CreateOverdueMaintenanceTool(service.Object, github.Object, notification.Object, client: client);

            var preview = await tool.AbandonOverdueReleasePlans(dryRun: true);

            Assert.That(preview.ExitCode, Is.Zero);
            Assert.That(preview.ReleasePlanDetailsList, Has.Count.EqualTo(eligible ? 1 : 0));
            Assert.That(plan.Status, Is.EqualTo("In Progress"));
            AssertDryRunHasNoSideEffects(service, notification);
            if (!eligible)
            {
                var category = released ? "sdk_released" : approvedIndex >= 0 ? "sdk_pr_approved" : "sdk_pr_merged";
                Assert.That(preview.PreviewSummary!.SkippedByReason[category], Is.EqualTo(1));
            }

            AllowReminderTimestampUpdate(service, plan.WorkItemId);
            var reminder = await tool.ListOverdueReleasePlans(notifyOwners: true, emailerUri: "https://notifications.example.com/send");

            Assert.That(reminder.ExitCode, Is.Zero);
            var body = captured.Single().GetProperty("Body").GetString()!;
            Assert.That(body, Does.Not.Contain("eligible for automatic abandonment now"));
            Assert.That(body.Contains("the inactivity checks also pass"), Is.EqualTo(eligible));
            Assert.That(body, Does.Contain("Automatic abandonment also requires verified inactivity for the configured window."));
            if (eligible)
            {
                Assert.That(preview.EligibilityReasons![600], Does.Contain(scenario == "all_closed"
                    ? "all linked SDK pull requests are closed without being merged"
                    : "all open SDK pull requests are awaiting approval"));
                Assert.That(body, Does.Contain(scenario == "all_closed" ? "closed without being merged" : "awaiting approval"));
            }

            var actual = await tool.AbandonOverdueReleasePlans();

            Assert.That(actual.ExitCode, Is.Zero);
            Assert.That(actual.ReleasePlanDetailsList, Has.Count.EqualTo(eligible ? 1 : 0));
            Assert.That(actual.EligibilityReasons, Is.EquivalentTo(preview.EligibilityReasons));
            service.Verify(x => x.UpdateWorkItemAsync(600, It.Is<Dictionary<string, string>>(fields => fields.ContainsKey("System.State")), 7,
                It.IsAny<CancellationToken>()), Times.Exactly(eligible ? 1 : 0));
            notification.Verify(x => x.SendEmailNotificationAsync(It.Is<EmailPayload>(email =>
                email.Subject == "Your Azure SDK Release Plan (60) has been abandoned"
                && email.Body.Contains(scenario == "all_closed" ? "closed without being merged" : "awaiting approval")),
                It.IsAny<CancellationToken>()), Times.Exactly(eligible ? 1 : 0));
            if (released)
            {
                github.VerifyNoOtherCalls();
            }
            else
            {
                var lastIndex = approvedIndex >= 0 ? approvedIndex : mergedIndex >= 0 ? mergedIndex : 2;
                github.Verify(x => x.GetPullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
                    Times.Exactly((lastIndex + 1) * 3));
            }
        }

        [TestCase("failure")]
        [TestCase("timeout")]
        public async Task Test_approval_lookup_failure_blocks_cleanup_but_sends_neutral_reminder(string failure)
        {
            var blocked = new ReleasePlanWorkItem
            {
                WorkItemId = 601, Revision = 7, Status = "In Progress", ApiReleaseType = ApiReleaseType.GA,
                SDKReleaseMonth = "September 2026", ReleasePlanSubmittedByEmail = "owner@microsoft.com",
                SDKInfo = [new SDKInfo { SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-python/pull/42" }]
            };
            var next = new ReleasePlanWorkItem { WorkItemId = 602, Revision = 7, ApiReleaseType = ApiReleaseType.GA, SDKReleaseMonth = "September 2026", ChangedDate = _inactiveMaintenanceDate };
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([blocked, next]);
            service.Setup(x => x.UpdateWorkItemAsync(602, It.IsAny<Dictionary<string, string>>(), 7, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem());
            var github = new Mock<IGitHubService>(MockBehavior.Strict);
            github.Setup(x => x.GetPullRequestAsync("Azure", "azure-sdk-for-python", 42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateMaintenancePullRequest("open", false));
            github.Setup(x => x.IsPullRequestApprovedAsync("Azure", "azure-sdk-for-python", 42, It.IsAny<CancellationToken>()))
                .ThrowsAsync(failure == "timeout" ? new TaskCanceledException("Approval timed out") : new InvalidOperationException("No review decision"));
            var notification = new Mock<INotificationService>();
            var captured = new List<JsonElement>();
            using var client = CreateMaintenanceEmailClient(captured);
            var tool = CreateOverdueMaintenanceTool(service.Object, github.Object, notification.Object, client: client);

            var preview = await tool.AbandonOverdueReleasePlans(dryRun: true);
            Assert.That(preview.ExitCode, Is.EqualTo(1));
            Assert.That(preview.ReleasePlanDetailsList, Is.EqualTo(new[] { next }));
            Assert.That(preview.PreviewSummary!.EvaluationErrors, Is.EqualTo(1));
            AssertDryRunHasNoSideEffects(service, notification);

            var actual = await tool.AbandonOverdueReleasePlans();
            Assert.That(actual.ExitCode, Is.EqualTo(1));
            Assert.That(actual.ReleasePlanDetailsList, Is.EqualTo(new[] { next }));
            Assert.That(blocked.Status, Is.EqualTo("In Progress"));
            service.Verify(x => x.UpdateWorkItemAsync(601, It.IsAny<Dictionary<string, string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);

            AllowReminderTimestampUpdate(service, blocked.WorkItemId);
            var reminder = await tool.ListOverdueReleasePlans(notifyOwners: true, emailerUri: "https://notifications.example.com/send");
            Assert.That(reminder.ExitCode, Is.Zero);
            Assert.That(reminder.ResponseErrors, Is.Null.Or.Empty);
            service.Verify(x => x.UpdateWorkItemAsync(blocked.WorkItemId,
                It.Is<Dictionary<string, string>>(fields => fields.ContainsKey(ReleasePlanWorkItem.OverdueLastNotifiedDateField)),
                blocked.Revision, It.IsAny<CancellationToken>()), Times.Once);
            Assert.That(captured.Single().GetProperty("Body").GetString(), Does.Contain("verification issue").And.Not.Contain("eligible for automatic abandonment now"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Test_approval_lookup_cancellation_does_not_mutate_or_send_reminders(bool reminder)
        {
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 603, Revision = 7, ApiReleaseType = ApiReleaseType.GA, SDKReleaseMonth = "September 2026",
                ReleasePlanSubmittedByEmail = "owner@microsoft.com",
                SDKInfo = [new SDKInfo { SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-python/pull/42" }]
            };
            using var cts = new CancellationTokenSource();
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(cts.Token)).ReturnsAsync([plan]);
            var github = new Mock<IGitHubService>(MockBehavior.Strict);
            github.Setup(x => x.GetPullRequestAsync("Azure", "azure-sdk-for-python", 42, cts.Token))
                .ReturnsAsync(CreateMaintenancePullRequest("open", false));
            var neverCompletes = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            github.Setup(x => x.IsPullRequestApprovedAsync("Azure", "azure-sdk-for-python", 42, cts.Token))
                .Callback(cts.Cancel).Returns(neverCompletes.Task);
            var notification = new Mock<INotificationService>(MockBehavior.Strict);
            var captured = new List<JsonElement>();
            using var client = CreateMaintenanceEmailClient(captured);
            var tool = CreateOverdueMaintenanceTool(service.Object, github.Object, notification.Object, client: client);

            Assert.CatchAsync<OperationCanceledException>(async () =>
            {
                if (reminder)
                {
                    await tool.ListOverdueReleasePlans(true, "https://notifications.example.com/send", cts.Token);
                }
                else
                {
                    await tool.AbandonOverdueReleasePlans(ct: cts.Token);
                }
            });

            Assert.That(captured, Is.Empty);
            AssertDryRunHasNoSideEffects(service, notification);
        }

        [Test]
        public async Task Test_confirmation_uses_successful_update_date_not_scan_start()
        {
            var plan = new ReleasePlanWorkItem { WorkItemId = 604, Revision = 7, ApiReleaseType = ApiReleaseType.GA, SDKReleaseMonth = "August 2026", ChangedDate = _inactiveMaintenanceDate };
            var clock = new Mock<TimeProvider>();
            clock.SetupSequence(x => x.GetUtcNow())
                .Returns(new DateTimeOffset(2026, 10, 31, 23, 59, 59, TimeSpan.Zero))
                .Returns(new DateTimeOffset(2026, 11, 1, 0, 0, 1, TimeSpan.Zero));
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);
            service.Setup(x => x.UpdateWorkItemAsync(604, It.IsAny<Dictionary<string, string>>(), 7, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem());
            var notification = new Mock<INotificationService>();
            var tool = new ReleasePlanTool(service.Object, gitHelper, typeSpecHelper, logger, userHelper, gitHubService,
                environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), notification.Object, clock.Object);

            var response = await tool.AbandonOverdueReleasePlans();

            Assert.That(response.ExitCode, Is.Zero);
            notification.Verify(x => x.SendEmailNotificationAsync(It.Is<EmailPayload>(email =>
                email.Body.Contains("during the November 1, 2026 monthly cleanup")
                && !email.Body.Contains("during the October 31")), It.IsAny<CancellationToken>()), Times.Once);
        }

        private static readonly DateTime _inactiveMaintenanceDate = new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private static void AssertDryRunHasNoSideEffects(Mock<IDevOpsService> service, Mock<INotificationService> notification)
        {
            service.Verify(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>()), Times.Once);
            service.VerifyNoOtherCalls();
            notification.VerifyNoOtherCalls();
        }

        private ReleasePlanTool CreateOverdueMaintenanceTool(IDevOpsService service, IGitHubService? github = null,
            INotificationService? notification = null, DateTimeOffset? now = null, HttpClient? client = null, TimeProvider? clock = null)
        {
            if (github is IMocked<IGitHubService> mockedGitHub)
            {
                mockedGitHub.Mock.Setup(service => service.GetPullRequestLatestActivityAsync(
                        It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero), "commit"))
                    .Verifiable(Times.AtMost(int.MaxValue));
            }
            return new ReleasePlanTool(service, gitHelper, typeSpecHelper, logger, userHelper, github ?? gitHubService,
                environmentHelper, inputSanitizer, client ?? httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(),
                notification ?? Mock.Of<INotificationService>(), clock ?? new MaintenanceTimeProvider(now ?? new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero)));
        }

        private sealed class MaintenanceTimeProvider(DateTimeOffset now) : TimeProvider
        {
            public DateTimeOffset UtcNow { get; set; } = now;
            public override DateTimeOffset GetUtcNow() => UtcNow;
        }

        private static Octokit.PullRequest CreateMaintenancePullRequest(string state, bool merged, bool draft = false)
        {
            return new Octokit.Internal.SimpleJsonSerializer().Deserialize<Octokit.PullRequest>(
            JsonSerializer.Serialize(new { number = 42, state, merged, draft, merged_at = merged ? "2026-09-01T00:00:00Z" : null }));
        }

        [TestCase(ApiReleaseType.PublicPreview, "none", true, true)]
        [TestCase(ApiReleaseType.PublicPreview, "closed", true, true)]
        [TestCase(ApiReleaseType.PublicPreview, "open", true, false)]
        [TestCase(ApiReleaseType.PublicPreview, "merged", true, false)]
        [TestCase(ApiReleaseType.PublicPreview, "partial", true, false)]
        [TestCase(ApiReleaseType.GA, "none", true, true)]
        [TestCase(ApiReleaseType.GA, "closed", true, true)]
        [TestCase(ApiReleaseType.GA, "open", true, false)]
        [TestCase(ApiReleaseType.GA, "merged", true, false)]
        [TestCase(ApiReleaseType.GA, "partial", true, false)]
        [TestCase(ApiReleaseType.PrivatePreview, "none", true, true)]
        [TestCase(ApiReleaseType.PrivatePreview, "open", true, true)]
        [TestCase(ApiReleaseType.PrivatePreview, "closed", true, true)]
        [TestCase(ApiReleaseType.PrivatePreview, "merged", false, false)]
        public async Task Test_overdue_notification_matches_release_work_state(
            ApiReleaseType releaseType, string state, bool expectEmail, bool expectAbandonWarning)
        {
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 310, ReleasePlanId = 31, ApiReleaseType = releaseType,
                SDKReleaseMonth = "September 2026", ReleasePlanSubmittedByEmail = "owner@microsoft.com"
            };
            if (state != "none")
            {
                if (releaseType == ApiReleaseType.PrivatePreview)
                {
                    plan.ActiveSpecPullRequest = "https://github.com/Azure/azure-rest-api-specs-pr/pull/42";
                }
                else
                {
                    plan.SDKInfo.Add(new SDKInfo
                    {
                        Language = "Python", SdkPullRequestUrl = "https://github.com/Azure/azure-sdk-for-python/pull/42",
                        PullRequestStatus = state == "partial" ? "Closed" : state,
                        ReleaseStatus = state == "partial" ? "Released" : ""
                    });
                    plan.SDKInfo.Add(new SDKInfo { Language = "Java" });
                }
            }
            var mockDevOps = new Mock<IDevOpsService>();
            mockDevOps.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);
            AllowReminderTimestampUpdate(mockDevOps, plan.WorkItemId);
            var mockGitHub = new Mock<IGitHubService>();
            mockGitHub.Setup(x => x.GetPullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), 42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateMaintenancePullRequest(state == "merged" ? "closed" : state, state == "merged"));
            mockGitHub.Setup(x => x.IsPullRequestApprovedAsync(It.IsAny<string>(), It.IsAny<string>(), 42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            var captured = new List<JsonElement>();
            using var client = CreateMaintenanceEmailClient(captured);
            var tool = CreateOverdueMaintenanceTool(mockDevOps.Object, mockGitHub.Object,
                now: new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero), client: client);

            var response = await tool.ListOverdueReleasePlans(notifyOwners: true, emailerUri: "https://notifications.example.com/send");

            Assert.That(response.ExitCode, Is.Zero);
            Assert.That(captured, Has.Count.EqualTo(expectEmail ? 1 : 0));
            mockDevOps.Verify(x => x.UpdateWorkItemAsync(plan.WorkItemId,
                It.Is<Dictionary<string, string>>(fields => fields.Count == 1 && fields.ContainsKey("Custom.OverdueLastNotifiedDate")),
                It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Exactly(expectEmail ? 1 : 0));
            if (expectEmail)
            {
                var body = captured.Single().GetProperty("Body").GetString()!;
                Assert.That(captured.Single().GetProperty("EmailTo").GetString(), Is.EqualTo(plan.ReleasePlanSubmittedByEmail));
                Assert.That(body, Does.Contain("Update the target release month"));
                Assert.That(body, Does.Not.Contain("has been marked as abandoned"));
                Assert.That(body.Contains("Please take action before November 1, 2026"), Is.EqualTo(expectAbandonWarning));
                if (releaseType == ApiReleaseType.PrivatePreview)
                {
                    Assert.That(body, Does.Contain("Complete the required reviews and merge the pull request"));
                    Assert.That(body, Does.Not.Contain("publish the remaining SDKs"));
                }
                else if (!expectAbandonWarning)
                {
                    Assert.That(body, Does.Contain("not currently eligible for automatic abandonment"));
                    Assert.That(body, Does.Not.Contain("Please take action before"));
                    var expectedReason = state switch
                    {
                        "merged" => "A linked SDK pull request has been merged.",
                        "partial" => "At least one SDK is recorded as released.",
                        _ => "A linked SDK pull request is approved but has not yet been merged."
                    };
                    Assert.That(body, Does.Contain(expectedReason));
                }
            }
        }

        [Test]
        public async Task Test_overdue_notifications_continue_after_send_failure()
        {
            var plans = new[] { 311, 312 }.Select(id => new ReleasePlanWorkItem
            {
                WorkItemId = id, ApiReleaseType = ApiReleaseType.GA, ReleasePlanSubmittedByEmail = "owner@microsoft.com"
            }).ToList();
            var mockDevOps = new Mock<IDevOpsService>();
            mockDevOps.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync(plans);
            AllowReminderTimestampUpdate(mockDevOps, 312);
            var captured = new List<JsonElement>();
            using var client = CreateMaintenanceEmailClient(captured, failFirst: true);

            var response = await CreateOverdueMaintenanceTool(mockDevOps.Object, client: client)
                .ListOverdueReleasePlans(notifyOwners: true, emailerUri: "https://notifications.example.com/send");

            Assert.That(response.ExitCode, Is.EqualTo(1));
            Assert.That(response.ResponseErrors, Has.Count.EqualTo(1));
            Assert.That(response.ResponseErrors, Has.Some.Contains("311"));
            Assert.That(captured, Has.Count.EqualTo(2));
            Assert.That(logger.Logs.Select(log => log.ToString()), Has.Some.Contains(
                "Reminder summary: selected 2; accepted 1; skipped 0; failed 1; timestamp save failures 0"));
        }

        private static void AllowReminderTimestampUpdate(Mock<IDevOpsService> service, int workItemId)
        {
            service.Setup(x => x.UpdateWorkItemAsync(workItemId,
                    It.Is<Dictionary<string, string>>(fields => fields.Count == 1 && fields.ContainsKey("Custom.OverdueLastNotifiedDate")),
                    It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem { Id = workItemId });
        }

        [Test]
        public async Task Test_overdue_reminder_last_notified_date_is_updated_on_later_sends()
        {
            const string field = "Custom.OverdueLastNotifiedDate";
            var plan = new ReleasePlanWorkItem { WorkItemId = 451, ReleasePlanId = 45, ReleasePlanSubmittedByEmail = "owner@example.com" };
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);
            var clock = new MaintenanceTimeProvider(new DateTimeOffset(2026, 11, 1, 7, 0, 0, TimeSpan.Zero));
            var storedFields = new Dictionary<string, string>();
            service.Setup(x => x.UpdateWorkItemAsync(plan.WorkItemId, It.IsAny<Dictionary<string, string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Callback<int, Dictionary<string, string>, int, CancellationToken>((_, fields, _, _) =>
                {
                    Assert.That(fields.Keys, Is.EqualTo(new[] { field }));
                    storedFields[field] = fields[field];
                    plan.OverdueLastNotifiedDate = DateTime.Parse(fields[field], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                })
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem { Id = plan.WorkItemId });
            var sends = 0;
            using var client = CreateReminderClient(() =>
            {
                sends++;
                clock.UtcNow = clock.UtcNow.AddSeconds(3);
                return sends == 1 ? System.Net.HttpStatusCode.Accepted : System.Net.HttpStatusCode.OK;
            });
            var tool = CreateOverdueMaintenanceTool(service.Object, client: client, clock: clock);

            var first = await tool.ListOverdueReleasePlans(true, "https://notifications.example.com/send");
            Assert.That(first.ExitCode, Is.Zero);
            Assert.That(storedFields[field], Is.EqualTo("2026-11-01T07:00:03.0000000Z"));

            clock.UtcNow = clock.UtcNow.AddDays(30);
            var next = await tool.ListOverdueReleasePlans(true, "https://notifications.example.com/send");
            Assert.That(next.ExitCode, Is.Zero);
            Assert.That(next.ResponseErrors, Is.Null.Or.Empty);
            Assert.That(storedFields[field], Is.EqualTo("2026-12-01T07:00:06.0000000Z"));
            Assert.That(sends, Is.EqualTo(2));
            service.Verify(x => x.UpdateWorkItemAsync(plan.WorkItemId, It.IsAny<Dictionary<string, string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        }

        [Test]
        public async Task Test_overdue_reminder_updates_existing_overdue_last_notified_date()
        {
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 452,
                ReleasePlanId = 46,
                Revision = 7,
                ReleasePlanSubmittedByEmail = "owner@example.com",
                OverdueLastNotifiedDate = new DateTime(2026, 10, 1, 7, 0, 0, DateTimeKind.Utc)
            };
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);
            string? recordedDate = null;
            service.Setup(x => x.UpdateWorkItemAsync(plan.WorkItemId, It.IsAny<Dictionary<string, string>>(), plan.Revision, It.IsAny<CancellationToken>()))
                .Callback<int, Dictionary<string, string>, int, CancellationToken>((_, fields, _, _) =>
                {
                    Assert.That(fields.Keys, Is.EqualTo(new[] { ReleasePlanWorkItem.OverdueLastNotifiedDateField }));
                    recordedDate = fields[ReleasePlanWorkItem.OverdueLastNotifiedDateField];
                })
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem { Id = plan.WorkItemId });
            var sends = 0;
            using var client = CreateReminderClient(() =>
            {
                sends++;
                return System.Net.HttpStatusCode.OK;
            });
            var tool = CreateOverdueMaintenanceTool(service.Object, client: client);

            var result = await tool.ListOverdueReleasePlans(true, "https://notifications.example.com/send");

            Assert.That(result.ExitCode, Is.Zero);
            Assert.That(result.ResponseErrors, Is.Null.Or.Empty);
            Assert.That(sends, Is.EqualTo(1));
            Assert.That(recordedDate, Is.EqualTo("2026-11-01T00:00:00.0000000Z"));
            service.Verify(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>()), Times.Once);
            service.Verify(x => x.UpdateWorkItemAsync(plan.WorkItemId, It.IsAny<Dictionary<string, string>>(), plan.Revision, It.IsAny<CancellationToken>()), Times.Once);
            service.VerifyNoOtherCalls();
        }

        [TestCase("rejected")]
        [TestCase("timeout")]
        [TestCase("invalid recipient")]
        [TestCase("listing only")]
        public async Task Test_overdue_reminder_timestamp_does_not_patch_blank_or_populated_fields_without_acceptance(string outcome)
        {
            // Both work items are in the batch; no PATCH means either existing field state is preserved.
            var plans = new List<ReleasePlanWorkItem>
            {
                new() { WorkItemId = 451, ReleasePlanSubmittedByEmail = outcome == "invalid recipient" ? "invalid" : "one@example.com" },
                new() { WorkItemId = 452, ReleasePlanSubmittedByEmail = outcome == "invalid recipient" ? "" : "two@example.com",
                    OverdueLastNotifiedDate = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc) }
            };
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync(plans);
            var sends = 0;
            using var client = CreateReminderClient(() =>
            {
                sends++;
                return outcome == "timeout" ? throw new TaskCanceledException("Unconfirmed acceptance") : System.Net.HttpStatusCode.ServiceUnavailable;
            });
            var tool = CreateOverdueMaintenanceTool(service.Object, client: client);

            var response = await tool.ListOverdueReleasePlans(outcome != "listing only", "https://notifications.example.com/send");

            var attempted = outcome is "rejected" or "timeout";
            Assert.That(sends, Is.EqualTo(attempted ? 2 : 0));
            Assert.That(response.ExitCode, Is.EqualTo(attempted ? 1 : 0));
            if (attempted)
            {
                Assert.That(response.ResponseErrors, Has.Count.EqualTo(2).And.All.Contains("Failed to notify"));
            }
            Assert.That(plans[1].OverdueLastNotifiedDate, Is.EqualTo(new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc)));
            service.Verify(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>()), Times.Once);
            service.VerifyNoOtherCalls();
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task Test_overdue_reminder_timestamp_write_failure_is_distinct_and_does_not_resend(bool unconfirmedWrite, bool hasPreviousTimestamp)
        {
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 451, ReleasePlanId = 45, ReleasePlanSubmittedByEmail = "owner@example.com",
                OverdueLastNotifiedDate = hasPreviousTimestamp ? new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc) : null
            };
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);
            var update = service.Setup(x => x.UpdateWorkItemAsync(plan.WorkItemId, It.IsAny<Dictionary<string, string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()));
            if (unconfirmedWrite)
            {
                update.ReturnsAsync((Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem)null!);
            }
            else
            {
                update.ThrowsAsync(new InvalidOperationException("Field unavailable"));
            }
            var sends = 0;
            using var client = CreateReminderClient(() =>
            {
                sends++;
                return System.Net.HttpStatusCode.Accepted;
            });
            var tool = CreateOverdueMaintenanceTool(service.Object, client: client);

            var response = await tool.ListOverdueReleasePlans(true, "https://notifications.example.com/send");

            Assert.That(sends, Is.EqualTo(1));
            Assert.That(response.ExitCode, Is.EqualTo(1));
            Assert.That(response.ResponseErrors!.Single(), Does.Contain("Overdue reminder accepted for release-plan work item 451")
                .And.Contain("2026-11-01T00:00:00.0000000Z").And.Contain("could not be recorded")
                .And.Contain(unconfirmedWrite ? "did not confirm the update" : "Field unavailable"));
            Assert.That(logger.Logs.Select(log => log.ToString()), Has.Some.Contains(
                "Reminder summary: selected 1; accepted 1; skipped 0; failed 0; timestamp save failures 1"));
            service.Verify(x => x.UpdateWorkItemAsync(plan.WorkItemId, It.IsAny<Dictionary<string, string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Test]
        public async Task Test_overdue_reminder_from_a_stale_read_keeps_the_saved_last_notified_date()
        {
            // Two overlapping runs both read the existing date at revision 7.
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new List<ReleasePlanWorkItem>
                {
                    new() { WorkItemId = 453, ReleasePlanId = 47, Revision = 7, ReleasePlanSubmittedByEmail = "owner@example.com",
                        OverdueLastNotifiedDate = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc) }
                });
            var storedRevision = 7;
            string? storedDate = "2026-10-01T00:00:00.0000000Z";
            Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem Save(Dictionary<string, string> fields, int? expectedRevision)
            {
                // Azure DevOps refuses a revision-checked save once the work item has moved past that revision.
                if (expectedRevision != null && expectedRevision != storedRevision)
                {
                    throw new InvalidOperationException("The work item was changed after it was read.");
                }
                storedDate = fields[ReleasePlanWorkItem.OverdueLastNotifiedDateField];
                storedRevision++;
                return new() { Id = 453, Rev = storedRevision };
            }
            service.Setup(x => x.UpdateWorkItemAsync(453, It.IsAny<Dictionary<string, string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((int _, Dictionary<string, string> fields, int expectedRevision, CancellationToken _) => Save(fields, expectedRevision));
            // A save without a revision always lands, which is the overwrite this test guards against.
            service.Setup(x => x.UpdateWorkItemAsync(453, It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((int _, Dictionary<string, string> fields, CancellationToken _) => Save(fields, null));
            var clock = new MaintenanceTimeProvider(new DateTimeOffset(2026, 11, 1, 7, 0, 0, TimeSpan.Zero));
            var sends = 0;
            using var client = CreateReminderClient(() =>
            {
                sends++;
                return System.Net.HttpStatusCode.Accepted;
            });
            var tool = CreateOverdueMaintenanceTool(service.Object, client: client, clock: clock);

            var first = await tool.ListOverdueReleasePlans(true, "https://notifications.example.com/send");
            Assert.That(first.ExitCode, Is.Zero);
            Assert.That(storedDate, Is.EqualTo("2026-11-01T07:00:00.0000000Z"));

            clock.UtcNow = clock.UtcNow.AddMinutes(2);
            var second = await tool.ListOverdueReleasePlans(true, "https://notifications.example.com/send");

            Assert.That(storedDate, Is.EqualTo("2026-11-01T07:00:00.0000000Z"));
            Assert.That(sends, Is.EqualTo(2));
            Assert.That(second.ExitCode, Is.EqualTo(1));
            Assert.That(second.ResponseErrors!.Single(), Does.Contain("Overdue reminder accepted for release-plan work item 453 at 2026-11-01T07:02:00.0000000Z")
                .And.Contain("could not be recorded").And.Contain("changed after it was read"));
        }

        private static HttpClient CreateReminderClient(Func<System.Net.HttpStatusCode> send)
        {
            var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
            handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .Returns(() => Task.FromResult(new HttpResponseMessage(send())));
            handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
            return new HttpClient(handler.Object);
        }

        private static HttpClient CreateMaintenanceEmailClient(List<JsonElement> captured, bool failFirst = false)
        {
            var handler = new Mock<HttpMessageHandler>();
            handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .Returns(async (HttpRequestMessage request, CancellationToken ct) =>
                {
                    using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                    captured.Add(document.RootElement.Clone());
                    return new HttpResponseMessage(failFirst && captured.Count == 1
                        ? System.Net.HttpStatusCode.ServiceUnavailable : System.Net.HttpStatusCode.OK);
                });
            return new HttpClient(handler.Object);
        }

        [Test]
        public async Task Test_abandon_overdue_release_plans_reports_partial_failures()
        {
            var mockDevOps = new Mock<IDevOpsService>();
            var failedPlan = new ReleasePlanWorkItem { WorkItemId = 211, Revision = 7, ApiReleaseType = ApiReleaseType.GA, SDKReleaseMonth = "September 2026", ChangedDate = _inactiveMaintenanceDate };
            var abandonedPlan = new ReleasePlanWorkItem { WorkItemId = 212, Revision = 7, ApiReleaseType = ApiReleaseType.GA, SDKReleaseMonth = "September 2026", ChangedDate = _inactiveMaintenanceDate };
            mockDevOps.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([failedPlan, abandonedPlan]);
            mockDevOps.Setup(x => x.UpdateWorkItemAsync(failedPlan.WorkItemId, It.IsAny<Dictionary<string, string>>(), 7, It.IsAny<CancellationToken>()))
                .ReturnsAsync((Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem)null!);
            mockDevOps.Setup(x => x.UpdateWorkItemAsync(abandonedPlan.WorkItemId, It.IsAny<Dictionary<string, string>>(), 7, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem());

            var tool = CreateOverdueMaintenanceTool(mockDevOps.Object);

            var response = await tool.AbandonOverdueReleasePlans();

            Assert.That(response.ExitCode, Is.EqualTo(1));
            Assert.That(response.ResponseErrors, Has.One.Contains("211"));
            Assert.That(response.ReleasePlanDetailsList, Is.EqualTo(new[] { abandonedPlan }));
            Assert.That(response.EligibilityReasons!.Keys, Is.EquivalentTo(new[] { abandonedPlan.WorkItemId }));
            Assert.That(response.ToString(), Does.Contain("Abandoned 1").And.Contain("Some plans could not be fully processed"));
            Assert.That(response.ToString(), Does.Contain("Release Plan ID: 212").And.Contain(abandonedPlan.ReleasePlanLink));
            Assert.That(response.ToString(), Does.Contain("Abandonment Reason:").And.Contain("211"));
            Assert.That(response.ToString(), Does.Not.Contain("eligible list is incomplete").And.Not.Contain("No plans were changed"));
        }

        [Test]
        public async Task Test_abandon_overdue_confirmation_failure_keeps_successful_update_visible()
        {
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 404, Revision = 7, Status = "In Progress", ApiReleaseType = ApiReleaseType.GA,
                ChangedDate = _inactiveMaintenanceDate,
                SDKReleaseMonth = "September 2026"
            };
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            service.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);
            service.Setup(x => x.UpdateWorkItemAsync(plan.WorkItemId, It.IsAny<Dictionary<string, string>>(), plan.Revision,
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem());
            var notifications = new Mock<INotificationService>(MockBehavior.Strict);
            notifications.Setup(x => x.SendEmailNotificationAsync(It.IsAny<EmailPayload>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("Notification failed."));

            var response = await CreateOverdueMaintenanceTool(service.Object, notification: notifications.Object)
                .AbandonOverdueReleasePlans();

            Assert.That(response.ExitCode, Is.EqualTo(1));
            Assert.That(plan.Status, Is.EqualTo("Abandoned"));
            Assert.That(response.ReleasePlanDetailsList, Is.EqualTo(new[] { plan }));
            Assert.That(response.EligibilityReasons![plan.WorkItemId], Does.Contain("no SDK pull requests are linked"));
            Assert.That(response.ToString(), Does.Contain("Abandoned 1").And.Contain("Status: Abandoned"));
            Assert.That(response.ToString(), Does.Contain(plan.ReleasePlanLink).And.Contain("Abandonment Reason:"));
            Assert.That(response.ToString(), Does.Contain("Some plans could not be fully processed").And.Contain("Notification failed."));
        }

        [Test]
        public void Test_abandon_overdue_release_plans_propagates_cancellation()
        {
            var mockDevOps = new Mock<IDevOpsService>();
            var plan = new ReleasePlanWorkItem { WorkItemId = 213, Revision = 7, ApiReleaseType = ApiReleaseType.GA, SDKReleaseMonth = "September 2026", ChangedDate = _inactiveMaintenanceDate };
            mockDevOps.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);
            mockDevOps.Setup(x => x.UpdateWorkItemAsync(plan.WorkItemId, It.IsAny<Dictionary<string, string>>(), 7, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new OperationCanceledException());

            var tool = CreateOverdueMaintenanceTool(mockDevOps.Object);

            Assert.ThrowsAsync<OperationCanceledException>(async () => await tool.AbandonOverdueReleasePlans());
        }

        [Test]
        public async Task Test_notification_reports_released_sdk_protection_without_an_obsolete_language_list()
        {
            var mockDevOps = new Mock<IDevOpsService>();
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 200,
                ApiReleaseType = ApiReleaseType.GA,
                Owner = "Test Owner",
                ReleasePlanSubmittedByEmail = "valid@example.com",
                IsManagementPlane = true,
                IsDataPlane = false,
                SDKReleaseMonth = "January 2026",
                ReleasePlanId = 200,
                SDKInfo =
                [
                    new SDKInfo { Language = "Java", ReleaseStatus = "", ReleaseExclusionStatus = "Not applicable" },
                    new SDKInfo { Language = "Python", ReleaseStatus = "Released", ReleaseExclusionStatus = "Not applicable" },
                    new SDKInfo { Language = ".NET", ReleaseStatus = "", ReleaseExclusionStatus = "Not applicable" }
                ]
            };
            mockDevOps.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);

            var mockHttpMessageHandler = new Mock<HttpMessageHandler>();
            var capturedBody = "";
            mockHttpMessageHandler.Protected()
                .Setup<Task<HttpResponseMessage>>(
                    "SendAsync",
                    ItExpr.IsAny<HttpRequestMessage>(),
                    ItExpr.IsAny<CancellationToken>())
                .ReturnsAsync((HttpRequestMessage request, CancellationToken token) =>
                {
                    var content = request.Content?.ReadAsStringAsync(token).Result ?? "";
                    var payload = JsonSerializer.Deserialize<JsonElement>(content);
                    capturedBody = payload.GetProperty("Body").GetString() ?? "";
                    return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
                });

            var testHttpClient = new HttpClient(mockHttpMessageHandler.Object);
            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, testHttpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());

            await tool.ListOverdueReleasePlans(notifyOwners: true, emailerUri: "https://test.com/email");

            Assert.That(capturedBody, Does.Contain("At least one SDK is recorded as released"));
            Assert.That(capturedBody, Does.Contain("not currently eligible for automatic abandonment"));
            Assert.That(capturedBody, Does.Not.Contain("SDKs not yet published"));
        }

        [Test]
        public async Task Test_notification_does_not_confuse_language_exclusions_with_pr_approval()
        {
            var mockDevOps = new Mock<IDevOpsService>();
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 201,
                ApiReleaseType = ApiReleaseType.GA,
                Owner = "Test Owner",
                ReleasePlanSubmittedByEmail = "valid@example.com",
                IsManagementPlane = true,
                IsDataPlane = false,
                SDKReleaseMonth = "January 2026",
                ReleasePlanId = 201,
                SDKInfo =
                [
                    new SDKInfo { Language = "Java", ReleaseStatus = "", ReleaseExclusionStatus = "Not applicable" },
                    new SDKInfo { Language = "Python", ReleaseStatus = "", ReleaseExclusionStatus = "Approved" },
                    new SDKInfo { Language = ".NET", ReleaseStatus = "", ReleaseExclusionStatus = "Requested" }
                ]
            };
            mockDevOps.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);

            var mockHttpMessageHandler = new Mock<HttpMessageHandler>();
            var capturedBody = "";
            mockHttpMessageHandler.Protected()
                .Setup<Task<HttpResponseMessage>>(
                    "SendAsync",
                    ItExpr.IsAny<HttpRequestMessage>(),
                    ItExpr.IsAny<CancellationToken>())
                .ReturnsAsync((HttpRequestMessage request, CancellationToken token) =>
                {
                    var content = request.Content?.ReadAsStringAsync(token).Result ?? "";
                    var payload = JsonSerializer.Deserialize<JsonElement>(content);
                    capturedBody = payload.GetProperty("Body").GetString() ?? "";
                    return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
                });

            var testHttpClient = new HttpClient(mockHttpMessageHandler.Object);
            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, testHttpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());

            await tool.ListOverdueReleasePlans(notifyOwners: true, emailerUri: "https://test.com/email");

            Assert.That(capturedBody, Does.Contain("no SDK pull requests are linked to this Release Plan"));
            Assert.That(capturedBody, Does.Not.Contain("A linked SDK pull request is approved"));
            Assert.That(capturedBody, Does.Not.Contain("SDKs not yet published"));
        }

        [Test]
        public async Task Test_notification_missing_emitter_config_uses_the_assessed_reason()
        {
            var mockDevOps = new Mock<IDevOpsService>();
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 203,
                ApiReleaseType = ApiReleaseType.GA,
                Owner = "Test Owner",
                ReleasePlanSubmittedByEmail = "valid@example.com",
                IsManagementPlane = true,
                IsDataPlane = false,
                SDKReleaseMonth = "January 2026",
                ReleasePlanId = 203,
                SDKInfo =
                [
                    new SDKInfo { Language = "Java", ReleaseStatus = "", ReleaseExclusionStatus = "Not applicable" },
                    new SDKInfo { Language = "Python", ReleaseStatus = "", ReleaseExclusionStatus = "MissingEmitterConfig" },
                    new SDKInfo { Language = ".NET", ReleaseStatus = "", ReleaseExclusionStatus = "MissingEmitterConfig" }
                ]
            };
            mockDevOps.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);

            var mockHttpMessageHandler = new Mock<HttpMessageHandler>();
            var capturedBody = "";
            mockHttpMessageHandler.Protected()
                .Setup<Task<HttpResponseMessage>>(
                    "SendAsync",
                    ItExpr.IsAny<HttpRequestMessage>(),
                    ItExpr.IsAny<CancellationToken>())
                .Returns(async (HttpRequestMessage request, CancellationToken token) =>
                {
                    var content = request.Content is not null
                        ? await request.Content.ReadAsStringAsync(token).ConfigureAwait(false)
                        : "";
                    var payload = JsonSerializer.Deserialize<JsonElement>(content);
                    capturedBody = payload.GetProperty("Body").GetString() ?? "";
                    return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
                });

            var testHttpClient = new HttpClient(mockHttpMessageHandler.Object);
            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, testHttpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());

            await tool.ListOverdueReleasePlans(notifyOwners: true, emailerUri: "https://test.com/email");

            Assert.That(capturedBody, Does.Contain("no SDK pull requests are linked to this Release Plan"));
            Assert.That(capturedBody, Does.Contain("guide you through generating or locating the required SDK pull requests"));
            Assert.That(capturedBody, Does.Not.Contain("SDKs not yet published"));
        }

        [Test]
        public async Task Test_notification_uses_reviewed_data_plane_guidance()
        {
            var mockDevOps = new Mock<IDevOpsService>();
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 202,
                ApiReleaseType = ApiReleaseType.GA,
                Owner = "Test Owner",
                ReleasePlanSubmittedByEmail = "valid@example.com",
                IsDataPlane = true,
                IsManagementPlane = false,
                SDKReleaseMonth = "January 2026",
                ReleasePlanId = 202,
                SDKInfo =
                [
                    new SDKInfo { Language = "Java", ReleaseStatus = "", ReleaseExclusionStatus = "Not applicable" },
                    new SDKInfo { Language = "Go", ReleaseStatus = "", ReleaseExclusionStatus = "Not applicable" }
                ]
            };
            mockDevOps.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);

            var mockHttpMessageHandler = new Mock<HttpMessageHandler>();
            var capturedBody = "";
            mockHttpMessageHandler.Protected()
                .Setup<Task<HttpResponseMessage>>(
                    "SendAsync",
                    ItExpr.IsAny<HttpRequestMessage>(),
                    ItExpr.IsAny<CancellationToken>())
                .ReturnsAsync((HttpRequestMessage request, CancellationToken token) =>
                {
                    var content = request.Content?.ReadAsStringAsync(token).Result ?? "";
                    var payload = JsonSerializer.Deserialize<JsonElement>(content);
                    capturedBody = payload.GetProperty("Body").GetString() ?? "";
                    return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
                });

            var testHttpClient = new HttpClient(mockHttpMessageHandler.Object);
            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, testHttpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());

            await tool.ListOverdueReleasePlans(notifyOwners: true, emailerUri: "https://test.com/email");

            Assert.That(capturedBody, Does.Contain("Data plane"));
            Assert.That(capturedBody, Does.Contain("publish the remaining SDKs and confirm their release status"));
            Assert.That(capturedBody, Does.Not.Contain("SDKs not yet published"));
        }

        [Test]
        public async Task Test_notification_uses_reviewed_management_plane_guidance()
        {
            var mockDevOps = new Mock<IDevOpsService>();
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 203,
                ApiReleaseType = ApiReleaseType.GA,
                Owner = "Test Owner",
                ReleasePlanSubmittedByEmail = "valid@example.com",
                IsManagementPlane = true,
                IsDataPlane = false,
                SDKReleaseMonth = "January 2026",
                ReleasePlanId = 203,
                SDKInfo =
                [
                    new SDKInfo { Language = "Java", ReleaseStatus = "", ReleaseExclusionStatus = "Not applicable" },
                    new SDKInfo { Language = "Go", ReleaseStatus = "", ReleaseExclusionStatus = "Not applicable" }
                ]
            };
            mockDevOps.Setup(x => x.ListOverdueReleasePlansAsync(It.IsAny<CancellationToken>())).ReturnsAsync([plan]);

            var mockHttpMessageHandler = new Mock<HttpMessageHandler>();
            var capturedBody = "";
            mockHttpMessageHandler.Protected()
                .Setup<Task<HttpResponseMessage>>(
                    "SendAsync",
                    ItExpr.IsAny<HttpRequestMessage>(),
                    ItExpr.IsAny<CancellationToken>())
                .ReturnsAsync((HttpRequestMessage request, CancellationToken token) =>
                {
                    var content = request.Content?.ReadAsStringAsync(token).Result ?? "";
                    var payload = JsonSerializer.Deserialize<JsonElement>(content);
                    capturedBody = payload.GetProperty("Body").GetString() ?? "";
                    return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
                });

            var testHttpClient = new HttpClient(mockHttpMessageHandler.Object);
            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, testHttpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());

            await tool.ListOverdueReleasePlans(notifyOwners: true, emailerUri: "https://test.com/email");

            Assert.That(capturedBody, Does.Contain("Management (ARM) plane"));
            Assert.That(capturedBody, Does.Contain("publish the remaining SDKs and confirm their release status"));
            Assert.That(capturedBody, Does.Not.Contain("SDKs not yet published"));
        }

        [Test]
        public async Task Test_FindProduct_with_valid_typespec_path()
        {
            // Arrange
            var typeSpecProjectPath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";

            // Act
            var result = await releasePlanTool.GetProductByTypeSpecPath(typeSpecProjectPath);

            // Assert
            Assert.IsNotNull(result);
            Assert.IsNotNull(result.ProductInfo);
            Assert.That(result.ProductInfo.ProductServiceTreeId, Is.EqualTo("12345678-1234-5678-9012-123456789012"));
            Assert.That(result.ProductInfo.ServiceId, Is.EqualTo("87654321-4321-8765-1234-210987654321"));
            Assert.IsNull(result.ResponseError);
        }

        [Test]
        public async Task Test_FindProduct_with_nonexistent_typespec_path()
        {
            // Arrange
            var typeSpecProjectPath = "specification/nonexistent/Service";

            // Act
            var result = await releasePlanTool.GetProductByTypeSpecPath(typeSpecProjectPath);

            // Assert
            Assert.IsNotNull(result);
            Assert.IsNull(result.ProductInfo);
            Assert.That(result.ResponseError, Does.Contain("Invalid TypeSpec project path. tspconfig.yaml is not found in the path specification/nonexistent/Service."));
        }

        [Test]
        public async Task Test_FindProduct_with_empty_typespec_path()
        {
            // Arrange
            var typeSpecProjectPath = "";

            // Act
            var result = await releasePlanTool.GetProductByTypeSpecPath(typeSpecProjectPath);

            // Assert
            Assert.IsNotNull(result);
            Assert.IsNull(result.ProductInfo);
            Assert.IsNotNull(result.ResponseError);
            Assert.That(result.ResponseError, Does.Contain("TypeSpec project path cannot be empty"));
        }

        [Test]
        public void AbandonContract_OnlyAcceptsReleasePlanId()
        {
            var command = releasePlanTool.GetCommandInstances().Single(c => c.Name == "abandon");
            Assert.That(command.Parse("--release-plan-id 123").Errors, Is.Empty);
            Assert.That(command.Parse("--work-item-id 100").Errors, Is.Not.Empty);
            var parameters = typeof(ReleasePlanTool).GetMethod(nameof(ReleasePlanTool.AbandonReleasePlan))!.GetParameters();
            Assert.That(parameters.Select(p => p.Name), Is.EqualTo(new[] { "releasePlanId", "ct" }));
            var method = typeof(ReleasePlanTool).GetMethod(nameof(ReleasePlanTool.AbandonReleasePlan))!;
            var schema = ModelContextProtocol.Server.McpServerTool.Create(method, _ => releasePlanTool).ProtocolTool.InputSchema;
            Assert.That(schema.GetProperty("properties").EnumerateObject().Select(p => p.Name), Is.EqualTo(new[] { "releasePlanId" }));
        }

        [Test]
        public async Task Test_Abandon_ReleasePlan_With_WorkItemNumber_DoesNotFallBack()
        {
            releasePlanTool = CreateManualAbandonmentTool();
            var result = await releasePlanTool.AbandonReleasePlan(100);
            Assert.That(result.ResponseError, Is.Not.Null);
        }

        [Test]
        public async Task Test_Abandon_ReleasePlan_With_ReleasePlanId_Success()
        {
            releasePlanTool = CreateManualAbandonmentTool();
            // Act
            var result = await releasePlanTool.AbandonReleasePlan(releasePlanId: 123);

            // Assert
            Assert.IsNull(result.ResponseError, $"Unexpected error: {result.ResponseError}");
            Assert.IsNotNull(result.Details);
            Assert.That(result.Details.Count, Is.GreaterThan(0));
            Assert.That(result.Details[0], Does.Contain("abandoned"));
        }

        [Test]
        public async Task Test_Abandon_ReleasePlan_Without_Ids_ReturnsError()
        {
            // Act
            var result = await releasePlanTool.AbandonReleasePlan();

            // Assert
            Assert.IsNotNull(result.ResponseError);
            Assert.That(result.ResponseError, Does.Contain("positive Release Plan ID"));
        }

        [Test]
        public async Task Test_Abandon_ReleasePlan_WriterOwnsSavedStatus()
        {
            releasePlanTool = CreateManualAbandonmentTool();
            var result = await releasePlanTool.AbandonReleasePlan(123);

            // Assert
            Assert.IsNull(result.ResponseError, $"Unexpected error: {result.ResponseError}");
            Assert.IsNotNull(result.Details);
            Assert.That(result.Details.Count, Is.GreaterThan(0));
            Assert.That(result.Details[0], Does.Contain("abandoned"));
        }

        private ReleasePlanTool CreateManualAbandonmentTool()
        {
            // Manual abandonment uses one snapshot and the revision-guarded writer.
            // Keep these fixtures local rather than changing the shared mock's unrelated behavior.
            var service = new Mock<IDevOpsService>(MockBehavior.Strict);
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 100, ReleasePlanId = 123, Revision = 1, Status = "New", SDKInfo = []
            };
            service.Setup(s => s.GetReleasePlanAsync(123, It.IsAny<CancellationToken>(), true)).ReturnsAsync(plan);
            service.Setup(s => s.UpdateWorkItemAsync(100, It.IsAny<Dictionary<string, string>>(), 1, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem
                {
                });
            return new ReleasePlanTool(service.Object, gitHelper, typeSpecHelper, logger, userHelper,
                gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(),
                Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), _timeProvider);
        }

        // ======================== UpdateReleasePlan Tests ========================

        [Test]
        public async Task Test_UpdateReleasePlan_with_invalid_SDK_type()
        {
            var result = await releasePlanTool.UpdateReleasePlan(
                typeSpecProjectPath: "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                sdkReleaseType: "invalid-type",
                specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446",
                workItemId: 100);

            Assert.IsNotNull(result.ResponseError);
            Assert.That(result.ResponseError, Does.Contain("Invalid SDK release type"));
        }

        [Test]
        public async Task Test_UpdateReleasePlan_with_invalid_pull_request_url()
        {
            var result = await releasePlanTool.UpdateReleasePlan(
                typeSpecProjectPath: "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                sdkReleaseType: "beta",
                specPullRequestUrl: "https://github.com/Azure/invalid-repo/pull/35446",
                workItemId: 100);

            Assert.IsNotNull(result.ResponseError);
            Assert.That(result.ResponseError, Does.Contain("Invalid spec pull request URL"));
        }

        [Test]
        public async Task Test_UpdateReleasePlan_with_empty_typespec_path()
        {
            var result = await releasePlanTool.UpdateReleasePlan(
                typeSpecProjectPath: "",
                sdkReleaseType: "beta",
                specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446",
                workItemId: 100);

            Assert.IsNotNull(result.ResponseError);
            Assert.That(result.ResponseError, Does.Contain("TypeSpec project path is required"));
        }

        [Test]
        public async Task Test_UpdateReleasePlan_with_tspconfig_path_success()
        {
            var relativeConfigPath = "TypeSpecTestData/specification/testcontoso/Contoso.Management/tspconfig.yaml";
            var absoluteConfigPath = Path.GetFullPath(relativeConfigPath);

            var relativeResult = await releasePlanTool.UpdateReleasePlan(
                typeSpecProjectPath: relativeConfigPath,
                sdkReleaseType: "beta",
                specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446",
                workItemId: 100);

            var absoluteResult = await releasePlanTool.UpdateReleasePlan(
                typeSpecProjectPath: absoluteConfigPath,
                sdkReleaseType: "beta",
                specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446",
                workItemId: 100);

            Assert.Multiple(() =>
            {
                Assert.IsNull(relativeResult.ResponseError, $"Unexpected error for relative tspconfig path: {relativeResult.ResponseError}");
                Assert.IsNull(absoluteResult.ResponseError, $"Unexpected error for absolute tspconfig path: {absoluteResult.ResponseError}");
                Assert.That(relativeResult.TypeSpecProject, Is.EqualTo("specification/testcontoso/Contoso.Management"));
                Assert.That(absoluteResult.TypeSpecProject, Is.EqualTo("specification/testcontoso/Contoso.Management"));
            });
        }

        [Test]
        public async Task Test_UpdateReleasePlan_with_invalid_service_tree_id()
        {
            var result = await releasePlanTool.UpdateReleasePlan(
                typeSpecProjectPath: "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                sdkReleaseType: "beta",
                specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446",
                workItemId: 100,
                serviceTreeId: "not-a-guid");

            Assert.IsNotNull(result.ResponseError);
            Assert.That(result.ResponseError, Does.Contain("Service tree ID 'not-a-guid' is not a valid GUID"));
        }

        [Test]
        public async Task Test_UpdateReleasePlan_with_invalid_product_tree_id()
        {
            var result = await releasePlanTool.UpdateReleasePlan(
                typeSpecProjectPath: "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                sdkReleaseType: "beta",
                specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446",
                workItemId: 100,
                productTreeId: "not-a-guid");

            Assert.IsNotNull(result.ResponseError);
            Assert.That(result.ResponseError, Does.Contain("Product tree ID 'not-a-guid' is not a valid GUID"));
        }

        [Test]
        public async Task Test_UpdateReleasePlan_with_work_item_id_success()
        {
            var result = await releasePlanTool.UpdateReleasePlan(
                typeSpecProjectPath: "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                sdkReleaseType: "beta",
                specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446",
                workItemId: 100);

            Assert.IsNull(result.ResponseError, $"Unexpected error: {result.ResponseError}");
            Assert.That(result.Message, Does.Contain("Successfully updated release plan"));
            Assert.IsNotNull(result.ReleasePlanDetails);
            Assert.That(result.TypeSpecProject, Does.Contain("specification/testcontoso/Contoso.Management"));
        }

        [Test]
        public async Task Test_UpdateReleasePlan_without_spec_pr()
        {
            var result = await releasePlanTool.UpdateReleasePlan(
                typeSpecProjectPath: "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                sdkReleaseType: "beta",
                workItemId: 100);

            Assert.IsNull(result.ResponseError, $"Unexpected error: {result.ResponseError}");
            Assert.That(result.Message, Does.Contain("Successfully updated release plan"));
            Assert.IsNotNull(result.ReleasePlanDetails);
            Assert.That(result.TypeSpecProject, Does.Contain("specification/testcontoso/Contoso.Management"));
        }

        [TestCase("GA", "stable")]
        [TestCase("Preview", "beta")]
        [TestCase("beta", "beta")]
        [TestCase("stable", "stable")]
        [Test]
        public async Task Test_UpdateReleasePlan_maps_sdk_release_type(string inputType, string expectedMapped)
        {
            var result = await releasePlanTool.UpdateReleasePlan(
                typeSpecProjectPath: "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                sdkReleaseType: inputType,
                specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446",
                workItemId: 100);

            Assert.IsNull(result.ResponseError, $"Unexpected error: {result.ResponseError}");
            Assert.That(result.Message, Does.Contain("Successfully updated release plan"));
        }

        [TestCase("", null, "Offering", ProductType.Unknown, false, false, "Offering")]
        [TestCase("", "Feature", "Offering", ProductType.Unknown, false, false, "Feature")]
        [TestCase("Feature", null, "Offering", ProductType.Unknown, true, false, "Feature")]
        [TestCase("Feature", null, "Offering", ProductType.Unknown, false, false, "Feature")]
        [TestCase("Feature", null, "Offering", ProductType.Sku, true, false, "Sku")]
        [TestCase("", null, null, ProductType.Unknown, false, false, null)]
        [TestCase("", null, " ", ProductType.Unknown, true, false, null)]
        [TestCase("Feature", "Feature", "Sku", ProductType.Unknown, true, true, "Sku")]
        [TestCase("Feature", "Feature", null, ProductType.Unknown, true, true, null)]
        [TestCase("", null, null, ProductType.Sku, false, false, "Sku")]
        public async Task UpdateReleasePlan_ResolvesProductTypeBeforeSaving(
            string savedType, string? previousType, string? triageType, ProductType explicitType,
            bool supplyProductId, bool changeProduct, string? expectedType)
        {
            const string productId = "22222222-2222-2222-2222-222222222222";
            const string oldProductId = "33333333-3333-3333-3333-333333333333";
            var service = new Mock<IDevOpsService>();
            var plan = new ReleasePlanWorkItem
            {
                WorkItemId = 42,
                Revision = 7,
                ProductTreeId = changeProduct ? oldProductId : productId,
                ProductType = savedType
            };
            service.Setup(s => s.GetReleasePlanForWorkItemAsync(42, It.IsAny<CancellationToken>())).ReturnsAsync(plan);
            service.Setup(s => s.GetProductTypeFromPreviousReleasePlansAsync(productId, 42, false, It.IsAny<CancellationToken>()))
                .ReturnsAsync(changeProduct ? string.Empty : previousType ?? string.Empty);
            service.Setup(s => s.GetProductInfoFromTriageWorkItemAsync(productId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(triageType == null ? null : new ProductInfo
                {
                    ProductType = triageType,
                    ProductName = "Updated product",
                    ProductLifecycle = "GA"
                });
            Dictionary<string, string>? writtenFields = null;
            service.Setup(s => s.UpdateWorkItemAsync(42, It.IsAny<Dictionary<string, string>>(), 7, It.IsAny<CancellationToken>()))
                .Callback<int, Dictionary<string, string>, int, CancellationToken>((_, fields, _, _) => writtenFields = fields)
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem { Id = 42 });
            service.Setup(s => s.UpdateReleasePlanSDKDetailsAsync(42, It.IsAny<List<SDKInfo>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            var tool = new ReleasePlanTool(service.Object, gitHelper, typeSpecHelper, logger, userHelper,
                gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(),
                Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), _timeProvider);

            var response = await tool.UpdateReleasePlan(
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", sdkReleaseType: "beta",
                workItemId: 42, productTreeId: supplyProductId ? productId : "", productType: explicitType);

            if (expectedType == null)
            {
                Assert.That(response.ResponseError, Does.Contain("Product type could not be determined"));
                Assert.That(response.NextSteps, Has.Some.Contains("Ask the user"));
                service.Verify(s => s.UpdateWorkItemAsync(It.IsAny<int>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
                service.Verify(s => s.UpdateReleasePlanSDKDetailsAsync(It.IsAny<int>(), It.IsAny<List<SDKInfo>>(), It.IsAny<CancellationToken>()), Times.Never);
            }
            else
            {
                Assert.That(response.ResponseError, Is.Null);
                Assert.That(writtenFields, Is.Not.Null);
                Assert.That(writtenFields!["Custom.ProductType"], Is.EqualTo(expectedType));
                Assert.That(writtenFields.ContainsKey("Custom.ProductServiceTreeID"), Is.EqualTo(supplyProductId));
                if (supplyProductId && triageType != null)
                {
                    Assert.That(writtenFields["Custom.ProductName"], Is.EqualTo("Updated product"));
                    Assert.That(writtenFields["Custom.ProductLifecycle"], Is.EqualTo("GA"));
                }
            }

            if (explicitType != ProductType.Unknown)
            {
                service.Verify(s => s.GetProductInfoByTypeSpecProjectPathAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
                service.Verify(s => s.GetProductTypeFromPreviousReleasePlansAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
            }
            var needsTriage = supplyProductId || (explicitType == ProductType.Unknown &&
                ProductTypeExtensions.FromAdoFieldValue(savedType) == ProductType.Unknown &&
                ProductTypeExtensions.FromAdoFieldValue(previousType) == ProductType.Unknown);
            service.Verify(s => s.GetProductInfoFromTriageWorkItemAsync(productId, It.IsAny<CancellationToken>()),
                needsTriage ? Times.Once() : Times.Never());
        }

        [Test]
        public async Task Test_UpdateReleasePlan_with_optional_service_and_product_ids()
        {
            var mockDevOps = new Mock<IDevOpsService>();
            var releasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 200,
                Revision = 7,
                ReleasePlanId = 10,
                IsManagementPlane = true,
                IsDataPlane = false
            };
            mockDevOps.Setup(x => x.GetReleasePlanForWorkItemAsync(200, It.IsAny<CancellationToken>())).ReturnsAsync(releasePlan);
            mockDevOps.Setup(x => x.ResolveReleasePlanByIdAsync(200, It.IsAny<CancellationToken>())).ReturnsAsync(releasePlan);
            mockDevOps.Setup(x => x.UpdateWorkItemAsync(200, It.IsAny<Dictionary<string, string>>(), 7, It.IsAny<CancellationToken>()))
                .Callback<int, Dictionary<string, string>, int, CancellationToken>((id, fields, _, _) =>
                {
                    // Verify the service and product IDs are included
                    Assert.That(fields.ContainsKey("Custom.ServiceTreeID"));
                    Assert.That(fields["Custom.ServiceTreeID"], Is.EqualTo("11111111-1111-1111-1111-111111111111"));
                    Assert.That(fields.ContainsKey("Custom.ProductServiceTreeID"));
                    Assert.That(fields["Custom.ProductServiceTreeID"], Is.EqualTo("22222222-2222-2222-2222-222222222222"));
                    Assert.That(fields.ContainsKey("Custom.ApiSpecProjectPath"));
                    // Verify product details copied from the triage work item
                    Assert.That(fields["Custom.ProductName"], Is.EqualTo("Contoso Product"));
                    Assert.That(fields["Custom.ProductType"], Is.EqualTo("Offering"));
                    Assert.That(fields["Custom.ProductLifecycle"], Is.EqualTo("GA"));
                })
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem { Id = 200 });
            mockDevOps.Setup(x => x.UpdateSpecPullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            mockDevOps.Setup(x => x.UpdateApiSpecVersionAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            mockDevOps.Setup(x => x.UpdateReleasePlanSDKDetailsAsync(It.IsAny<int>(), It.IsAny<List<SDKInfo>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            mockDevOps.Setup(x => x.GetProductInfoFromTriageWorkItemAsync("22222222-2222-2222-2222-222222222222", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ProductInfo { ProductServiceTreeId = "22222222-2222-2222-2222-222222222222", ProductName = "Contoso Product", ProductType = "Offering", ProductLifecycle = "GA" });

            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());

            var result = await tool.UpdateReleasePlan(
                typeSpecProjectPath: "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                sdkReleaseType: "beta",
                specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446",
                workItemId: 200,
                serviceTreeId: "11111111-1111-1111-1111-111111111111",
                productTreeId: "22222222-2222-2222-2222-222222222222");

            Assert.IsNull(result.ResponseError, $"Unexpected error: {result.ResponseError}");
            Assert.That(result.Message, Does.Contain("Successfully updated release plan"));

            mockDevOps.Verify(x => x.UpdateWorkItemAsync(200, It.IsAny<Dictionary<string, string>>(), 7, It.IsAny<CancellationToken>()), Times.Once);
            mockDevOps.Verify(x => x.UpdateSpecPullRequestAsync(200, "https://github.com/Azure/azure-rest-api-specs/pull/35446", It.IsAny<CancellationToken>()), Times.Once);
        }

        [Test]
        public async Task Test_UpdateReleasePlan_with_product_id_and_no_triage_asks_for_product_type()
        {
            var mockDevOps = new Mock<IDevOpsService>();
            var releasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 210,
                ReleasePlanId = 11,
                IsManagementPlane = true,
                IsDataPlane = false
            };
            mockDevOps.Setup(x => x.ResolveReleasePlanByIdAsync(210, It.IsAny<CancellationToken>())).ReturnsAsync(releasePlan);
            mockDevOps.Setup(x => x.GetReleasePlanForWorkItemAsync(210, It.IsAny<CancellationToken>())).ReturnsAsync(releasePlan);
            // No triage work item found for the product ID
            mockDevOps.Setup(x => x.GetProductInfoFromTriageWorkItemAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((ProductInfo?)null);

            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());

            var result = await tool.UpdateReleasePlan(
                typeSpecProjectPath: "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                sdkReleaseType: "beta",
                workItemId: 210,
                productTreeId: "22222222-2222-2222-2222-222222222222");

            Assert.IsNotNull(result.ResponseError);
            Assert.That(result.ResponseError, Does.Contain("Product type could not be determined"));
            // The release plan should not be updated until the product type is provided
            mockDevOps.Verify(x => x.UpdateWorkItemAsync(It.IsAny<int>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Test]
        public async Task Test_UpdateReleasePlan_with_explicit_product_type_proceeds()
        {
            var mockDevOps = new Mock<IDevOpsService>();
            var releasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 220,
                Revision = 7,
                ReleasePlanId = 12,
                IsManagementPlane = true,
                IsDataPlane = false
            };
            mockDevOps.Setup(x => x.ResolveReleasePlanByIdAsync(220, It.IsAny<CancellationToken>())).ReturnsAsync(releasePlan);
            mockDevOps.Setup(x => x.GetReleasePlanForWorkItemAsync(220, It.IsAny<CancellationToken>())).ReturnsAsync(releasePlan);
            mockDevOps.Setup(x => x.GetProductInfoFromTriageWorkItemAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((ProductInfo?)null);
            mockDevOps.Setup(x => x.UpdateWorkItemAsync(220, It.IsAny<Dictionary<string, string>>(), 7, It.IsAny<CancellationToken>()))
                .Callback<int, Dictionary<string, string>, int, CancellationToken>((id, fields, _, _) =>
                {
                    Assert.That(fields["Custom.ProductServiceTreeID"], Is.EqualTo("22222222-2222-2222-2222-222222222222"));
                    Assert.That(fields["Custom.ProductType"], Is.EqualTo("Feature"));
                })
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem { Id = 220 });
            mockDevOps.Setup(x => x.UpdateReleasePlanSDKDetailsAsync(It.IsAny<int>(), It.IsAny<List<SDKInfo>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());

            var result = await tool.UpdateReleasePlan(
                typeSpecProjectPath: "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                sdkReleaseType: "beta",
                workItemId: 220,
                productTreeId: "22222222-2222-2222-2222-222222222222",
                productType: ProductType.Feature);

            Assert.IsNull(result.ResponseError, $"Unexpected error: {result.ResponseError}");
            Assert.That(result.Message, Does.Contain("Successfully updated release plan"));
            mockDevOps.Verify(x => x.UpdateWorkItemAsync(220, It.IsAny<Dictionary<string, string>>(), 7, It.IsAny<CancellationToken>()), Times.Once);
        }

        [Test]
        public async Task Test_UpdateReleasePlan_without_service_and_product_ids_does_not_include_them()
        {
            var mockDevOps = new Mock<IDevOpsService>();
            var releasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 300,
                Revision = 7,
                ReleasePlanId = 10,
                IsDataPlane = true
            };
            mockDevOps.Setup(x => x.GetReleasePlanForWorkItemAsync(300, It.IsAny<CancellationToken>())).ReturnsAsync(releasePlan);
            mockDevOps.Setup(x => x.ResolveReleasePlanByIdAsync(300, It.IsAny<CancellationToken>())).ReturnsAsync(releasePlan);
            mockDevOps.Setup(x => x.UpdateWorkItemAsync(300, It.IsAny<Dictionary<string, string>>(), 7, It.IsAny<CancellationToken>()))
                .Callback<int, Dictionary<string, string>, int, CancellationToken>((id, fields, _, _) =>
                {
                    Assert.That(fields.ContainsKey("Custom.ServiceTreeID"), Is.False);
                    Assert.That(fields.ContainsKey("Custom.ProductServiceTreeID"), Is.False);
                })
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem { Id = 300 });
            mockDevOps.Setup(x => x.UpdateSpecPullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            mockDevOps.Setup(x => x.UpdateApiSpecVersionAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            mockDevOps.Setup(x => x.UpdateReleasePlanSDKDetailsAsync(It.IsAny<int>(), It.IsAny<List<SDKInfo>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());

            var result = await tool.UpdateReleasePlan(
                typeSpecProjectPath: "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                sdkReleaseType: "stable",
                specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446",
                workItemId: 300);

            Assert.IsNull(result.ResponseError, $"Unexpected error: {result.ResponseError}");
            mockDevOps.Verify(x => x.UpdateWorkItemAsync(300, It.IsAny<Dictionary<string, string>>(), 7, It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestCase("")]
        [TestCase("https://github.com/Azure/azure-rest-api-specs/pull/99999")]
        public async Task Test_UpdateReleasePlan_without_work_item_id_does_not_lookup_by_path_or_pr(string specPullRequestUrl)
        {
            var mockDevOps = new Mock<IDevOpsService>(MockBehavior.Strict);
            var mockTypeSpecHelper = new Mock<ITypeSpecHelper>(MockBehavior.Strict);
            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, mockTypeSpecHelper.Object, logger,
                userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient,
                Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());

            var result = await tool.UpdateReleasePlan(
                typeSpecProjectPath: "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                sdkReleaseType: "beta",
                specPullRequestUrl: specPullRequestUrl);

            Assert.That(result.ResponseError, Does.Contain("positive work item ID is required"));
            mockDevOps.VerifyNoOtherCalls();
            mockTypeSpecHelper.VerifyNoOtherCalls();
        }

        [Test]
        public async Task Test_UpdateReleasePlan_with_url_based_typespec_path()
        {
            var result = await releasePlanTool.UpdateReleasePlan(
                typeSpecProjectPath: "https://github.com/Azure/azure-rest-api-specs/blob/main/specification/dell/Dell.Storage.Management",
                sdkReleaseType: "stable",
                specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/39310",
                workItemId: 100);

            Assert.IsNull(result.ResponseError, $"Unexpected error: {result.ResponseError}");
            Assert.That(result.Message, Does.Contain("Successfully updated release plan"));
            Assert.IsNotNull(result.TypeSpecProject);
        }

        // ======================== Target Month Validation Tests ========================

        [TestCase("2026-10")]
        [TestCase("10/2026")]
        [TestCase("September")]
        [TestCase("September 26")]
        [TestCase("September 0000")]
        [TestCase("September 10000")]
        [TestCase("NotAMonth 2026")]
        [TestCase("Sep 2026")]
        [TestCase("September 17, 2026")]
        [TestCase("2026-09-17")]
        [TestCase("September 2026 extra")]
        [TestCase("automatic")]
        public async Task Test_ReleasePlanTools_reject_malformed_target_month_before_side_effects(string? targetMonth)
        {
            var now = new DateTimeOffset(2026, 9, 17, 12, 0, 0, TimeSpan.Zero);
            var expectedError = "Month YYYY";

            await AssertTargetReleaseMonthRejected(targetMonth, now, expectedError);
        }

        [TestCase("2026-09-17T12:00:00Z", "September 2025")]
        [TestCase("2026-09-17T12:00:00Z", "August 2026")]
        [TestCase("2026-09-01T00:00:00Z", "August 2026")]
        [TestCase("2027-01-01T00:00:00Z", "December 2026")]
        [TestCase("2026-12-31T23:59:59Z", "January 2026")]
        [TestCase("2028-02-29T23:59:59Z", "January 2028")]
        [SetCulture("fr-FR")]
        public async Task Test_ReleasePlanTools_reject_past_target_month_before_side_effects(string utcNow, string targetMonth)
        {
            var now = DateTimeOffset.Parse(utcNow, CultureInfo.InvariantCulture);
            var expectedError = $"{now.ToString("MMMM yyyy", CultureInfo.InvariantCulture)} or later";

            await AssertTargetReleaseMonthRejected(targetMonth, now, expectedError);
        }

        private async Task AssertTargetReleaseMonthRejected(string? targetMonth, DateTimeOffset now, string expectedError)
        {
            var mockDevOps = new Mock<IDevOpsService>();
            var mockTypeSpec = new Mock<ITypeSpecHelper>();
            var mockNotification = new Mock<INotificationService>();
            var mockProgress = new Mock<IProgress<ProgressNotificationValue>>();
            var localTimeZone = TimeZoneInfo.CreateCustomTimeZone("UTC-08", TimeSpan.FromHours(-8), "UTC-08", "UTC-08");
            var clock = new FixedTimeProvider(now, localTimeZone);
            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, mockTypeSpec.Object, logger, userHelper, gitHubService,
                environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), mockNotification.Object, clock);

            var createResponse = await tool.CreateReleasePlan(mockProgress.Object,
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", targetMonth!, "GA");
            var testCreateResponse = await tool.CreateReleasePlan(mockProgress.Object,
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", targetMonth!, "GA", isTestReleasePlan: true);
            var updateResponse = await tool.UpdateReleasePlanTarget(36557, targetMonth!);

            Assert.Multiple(() =>
            {
                Assert.That(createResponse.ResponseError, Does.Contain(expectedError), "Create must reject the target month.");
                Assert.That(testCreateResponse.ResponseError, Does.Contain(expectedError), "Test plans must use the same validation.");
                Assert.That(updateResponse.ResponseError, Does.Contain(expectedError), "Update must reject the target month.");
                Assert.That(createResponse.ReleasePlanDetails, Is.Null);
                Assert.That(testCreateResponse.ReleasePlanDetails, Is.Null);
                Assert.That(updateResponse.ReleasePlanDetails, Is.Null);
                Assert.That(mockDevOps.Invocations, Is.Empty, "Invalid targets must not trigger work-item reads or writes.");
                Assert.That(mockTypeSpec.Invocations, Is.Empty, "Invalid targets must not trigger TypeSpec processing.");
                Assert.That(mockNotification.Invocations, Is.Empty, "Invalid targets must not send notifications.");
                Assert.That(mockProgress.Invocations, Is.Empty, "Invalid targets must not report creation progress.");
                Assert.That(Mock.Get(userHelper).Invocations, Is.Empty, "Invalid targets must not require authentication.");
            });
        }

        [TestCase("2026-09-01T00:00:00Z", "September 2026")]
        [TestCase("2026-09-17T12:00:00Z", "October 2026")]
        [TestCase("2026-09-30T23:59:59Z", "September 2026")]
        [TestCase("2026-09-30T23:59:59Z", "October 2026")]
        [TestCase("2026-12-31T23:59:59Z", "December 2026")]
        [TestCase("2026-12-31T23:59:59Z", "January 2027")]
        [TestCase("2027-01-01T00:00:00Z", "January 2027")]
        [TestCase("2027-01-01T00:00:00Z", "December 2027")]
        [TestCase("2028-02-29T23:59:59Z", "February 2028")]
        [TestCase("2028-02-29T23:59:59Z", "March 2028")]
        [SetCulture("fr-FR")]
        public async Task Test_ReleasePlanTools_accept_current_or_future_target_month(string utcNow, string targetMonth)
        {
            var now = DateTimeOffset.Parse(utcNow, CultureInfo.InvariantCulture);
            var localTimeZone = TimeZoneInfo.CreateCustomTimeZone("UTC+14", TimeSpan.FromHours(14), "UTC+14", "UTC+14");
            var clock = new FixedTimeProvider(now, localTimeZone);
            var createTool = new ReleasePlanTool(devOpsService, gitHelper, typeSpecHelper, logger, userHelper, gitHubService,
                environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), clock);

            var createResponse = await createTool.CreateReleasePlan(null,
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", targetMonth, "GA", isTestReleasePlan: true);

            Assert.That(createResponse.ResponseError, Is.Null);
            Assert.That(createResponse.ReleasePlanDetails?.SDKReleaseMonth, Is.EqualTo(targetMonth), "Creation must preserve the requested target.");

            var mockDevOps = new Mock<IDevOpsService>();
            var existingPlan = new ReleasePlanWorkItem { WorkItemId = 36557, ReleasePlanId = 57, SDKReleaseMonth = "September 2025" };
            mockDevOps.Setup(s => s.ResolveReleasePlanByIdAsync(57, It.IsAny<CancellationToken>())).ReturnsAsync(existingPlan);
            mockDevOps.Setup(s => s.UpdateWorkItemAsync(36557, It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
                .Callback<int, Dictionary<string, string>, CancellationToken>((_, fields, _) => existingPlan.SDKReleaseMonth = fields["Custom.SDKReleasemonth"])
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem { Id = 36557 });
            mockDevOps.Setup(s => s.GetReleasePlanForWorkItemAsync(36557, It.IsAny<CancellationToken>())).ReturnsAsync(existingPlan);
            var updateTool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper, gitHubService,
                environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), clock);

            var updateResponse = await updateTool.UpdateReleasePlanTarget(57, targetMonth);

            Assert.That(updateResponse.ResponseError, Is.Null);
            Assert.That(updateResponse.ReleasePlanDetails?.SDKReleaseMonth, Is.EqualTo(targetMonth), "An existing past-due plan must be repairable.");
            mockDevOps.Verify(s => s.UpdateWorkItemAsync(36557,
                It.Is<Dictionary<string, string>>(fields => fields.Count == 1 && fields["Custom.SDKReleasemonth"] == targetMonth),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        // ======================== UpdateReleasePlanTarget Tests ========================

        [Test]
        public async Task Test_UpdateReleasePlanTarget_with_valid_inputs()
        {
            var result = await releasePlanTool.UpdateReleasePlanTarget(workItemId: 100, targetReleaseMonthYear: "January 2026");

            Assert.IsNull(result.ResponseError, $"Unexpected error: {result.ResponseError}");
            Assert.That(result.Message, Does.Contain("Successfully updated SDK release target month to January 2026"));
        }

        [Test]
        public async Task Test_UpdateReleasePlanTarget_with_invalid_work_item_id()
        {
            var result = await releasePlanTool.UpdateReleasePlanTarget(workItemId: 0, targetReleaseMonthYear: "January 2026");

            Assert.IsNotNull(result.ResponseError);
            Assert.That(result.ResponseError, Does.Contain("valid work item ID"));
        }

        [Test]
        public async Task Test_UpdateReleasePlanTarget_with_empty_target_month()
        {
            var result = await releasePlanTool.UpdateReleasePlanTarget(workItemId: 100, targetReleaseMonthYear: "");

            Assert.IsNull(result.ResponseError, $"Unexpected error: {result.ResponseError}");
            Assert.That(result.Message, Does.Contain("Successfully updated SDK release target month to auto"));
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase(" \t ")]
        [TestCase("auto")]
        [TestCase("AUTO")]
        [TestCase(" Auto ")]
        public async Task Test_ReleasePlanTools_store_auto_for_blank_or_auto_target_month(string? targetMonth)
        {
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 9, 17, 12, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc);
            var createTool = new ReleasePlanTool(devOpsService, gitHelper, typeSpecHelper, logger, userHelper, gitHubService,
                environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), clock);

            var createResponse = await createTool.CreateReleasePlan(null,
                "TypeSpecTestData/specification/testcontoso/Contoso.Management", targetMonth!, "GA", isTestReleasePlan: true);

            Assert.That(createResponse.ResponseError, Is.Null);
            Assert.That(createResponse.ReleasePlanDetails?.SDKReleaseMonth, Is.EqualTo("auto"));

            var mockDevOps = new Mock<IDevOpsService>();
            var existingPlan = new ReleasePlanWorkItem { WorkItemId = 36557, ReleasePlanId = 57, SDKReleaseMonth = "September 2025" };
            mockDevOps.Setup(s => s.ResolveReleasePlanByIdAsync(57, It.IsAny<CancellationToken>())).ReturnsAsync(existingPlan);
            mockDevOps.Setup(s => s.UpdateWorkItemAsync(36557, It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem { Id = 36557 });
            mockDevOps.Setup(s => s.GetReleasePlanForWorkItemAsync(36557, It.IsAny<CancellationToken>())).ReturnsAsync(existingPlan);
            var updateTool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper, gitHubService,
                environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), clock);

            var updateResponse = await updateTool.UpdateReleasePlanTarget(57, targetMonth!);

            Assert.That(updateResponse.ResponseError, Is.Null);
            mockDevOps.Verify(s => s.UpdateWorkItemAsync(36557,
                It.Is<Dictionary<string, string>>(fields => fields.Count == 1 && fields["Custom.SDKReleasemonth"] == "auto"),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        [Test]
        public async Task Test_UpdateReleasePlanTarget_when_release_plan_not_found()
        {
            var mockDevOps = new Mock<IDevOpsService>();
            mockDevOps
                .Setup(s => s.GetReleasePlanForWorkItemAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((ReleasePlanWorkItem?)null!);

            var tool = new ReleasePlanTool(
                mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper,
                gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>(), _timeProvider);

            var result = await tool.UpdateReleasePlanTarget(workItemId: 999, targetReleaseMonthYear: "January 2026");

            Assert.IsNotNull(result.ResponseError);
            Assert.That(result.ResponseError, Does.Contain("No release plan found"));
            mockDevOps.Verify(s => s.UpdateWorkItemAsync(It.IsAny<int>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        // ======================== RunTypeSpecMetadataEmitterAsync Tests ========================

        [Test]
        public async Task Test_UpdateReleasePlan_url_path_skips_emitter()
        {
            // When TypeSpec path is a URL, the emitter should be skipped (returns null)
            // but the update should still succeed
            var mockDevOps = new Mock<IDevOpsService>();
            var releasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 400,
                ReleasePlanId = 40,
                IsManagementPlane = true
            };
            mockDevOps.Setup(x => x.GetReleasePlanForWorkItemAsync(400, It.IsAny<CancellationToken>())).ReturnsAsync(releasePlan);
            mockDevOps.Setup(x => x.ResolveReleasePlanByIdAsync(400, It.IsAny<CancellationToken>())).ReturnsAsync(releasePlan);
            mockDevOps.Setup(x => x.UpdateWorkItemAsync(It.IsAny<int>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem { Id = 400 });
            mockDevOps.Setup(x => x.UpdateSpecPullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            mockDevOps.Setup(x => x.UpdateApiSpecVersionAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());

            var result = await tool.UpdateReleasePlan(
                typeSpecProjectPath: "https://github.com/Azure/azure-rest-api-specs/blob/main/specification/contoso/Contoso.Management",
                sdkReleaseType: "beta",
                specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446",
                workItemId: 400);

            Assert.IsNull(result.ResponseError, $"Unexpected error: {result.ResponseError}");
            // Emitter not called, so UpdateReleasePlanSDKDetailsAsync should not be called
            mockDevOps.Verify(x => x.UpdateReleasePlanSDKDetailsAsync(It.IsAny<int>(), It.IsAny<List<SDKInfo>>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Test]
        public async Task Test_UpdateReleasePlan_emitter_failure_still_succeeds()
        {
            // When the emitter fails (ParseTypeSpecProjectAsync returns null), the update should still
            // succeed but UpdateReleasePlanSDKDetailsAsync must not be called (no packages to update).
            var mockNpxHelper = new Mock<INpxHelper>();
            mockNpxHelper.Setup(x => x.Run(It.IsAny<NpxOptions>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ProcessResult { ExitCode = 1 });

            // Override the Setup() mock: return null to simulate emitter failure for this test only.
            var failingTypeSpecHelper = new Mock<ITypeSpecHelper>();
            failingTypeSpecHelper.Setup(x => x.IsValidTypeSpecProjectPath(It.IsAny<string>())).Returns(true);
            failingTypeSpecHelper.Setup(x => x.IsTypeSpecProjectForMgmtPlane(It.IsAny<string>())).Returns(false);
            failingTypeSpecHelper.Setup(x => x.IsUrl(It.IsAny<string>())).Returns(false);
            failingTypeSpecHelper.Setup(x => x.IsValidTypeSpecProjectUrl(It.IsAny<string>())).Returns(false);
            failingTypeSpecHelper.Setup(x => x.GetTypeSpecProjectRelativePath(It.IsAny<string>()))
                .Returns((string p) => p.Contains("specification") ? p.Substring(p.IndexOf("specification")) : p);
            failingTypeSpecHelper.Setup(x => x.IsRepoPathForSpecRepoAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            failingTypeSpecHelper.Setup(x => x.GetSpecRepoRootPath(It.IsAny<string>())).Returns(string.Empty);
            failingTypeSpecHelper.Setup(x => x.ParseTypeSpecProjectAsync(It.IsAny<string>(), It.IsAny<INpxHelper>(), It.IsAny<ILogger>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((TypeSpecProject?)null);

            var mockDevOps = new Mock<IDevOpsService>();
            var releasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 600,
                ReleasePlanId = 60,
                IsDataPlane = true
            };
            mockDevOps.Setup(x => x.GetReleasePlanForWorkItemAsync(600, It.IsAny<CancellationToken>())).ReturnsAsync(releasePlan);
            mockDevOps.Setup(x => x.ResolveReleasePlanByIdAsync(600, It.IsAny<CancellationToken>())).ReturnsAsync(releasePlan);
            mockDevOps.Setup(x => x.UpdateWorkItemAsync(It.IsAny<int>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem { Id = 600 });
            mockDevOps.Setup(x => x.UpdateSpecPullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            mockDevOps.Setup(x => x.UpdateApiSpecVersionAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, failingTypeSpecHelper.Object, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient, mockNpxHelper.Object, Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());

            var result = await tool.UpdateReleasePlan(
                typeSpecProjectPath: "TypeSpecTestData/specification/testcontoso/Contoso.Management",
                sdkReleaseType: "beta",
                specPullRequestUrl: "https://github.com/Azure/azure-rest-api-specs/pull/35446",
                workItemId: 600);

            // Update should still succeed even though emitter failed
            Assert.IsNull(result.ResponseError, $"Unexpected error: {result.ResponseError}");
            Assert.That(result.Message, Does.Contain("Successfully updated release plan"));
            mockDevOps.Verify(x => x.UpdateReleasePlanSDKDetailsAsync(It.IsAny<int>(), It.IsAny<List<SDKInfo>>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task Test_UpdateReleasePlan_filters_unsupported_emitter_languages_without_validating_package_names(bool isManagementPlane)
        {
            var typeSpecPath = "TypeSpecTestData/specification/testcontoso/Contoso.Management";
            var releasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 700,
                ReleasePlanId = 70,
                IsManagementPlane = isManagementPlane,
                IsDataPlane = !isManagementPlane
            };
            var project = TypeSpecProject.ParseTypeSpecConfig(typeSpecPath);
            project.Packages =
            [
                new PackageInfo { Language = SdkLanguage.Python, PackageName = "azure-contoso" },
                new PackageInfo { Language = SdkLanguage.Go, PackageName = "sdk/contoso" },
                new PackageInfo { Language = SdkLanguage.JavaScript, PackageName = "@contoso/ai-content-safety" },
                new PackageInfo { Language = SdkLanguage.Rust, PackageName = "azure_contoso" },
                new PackageInfo { Language = SdkLanguage.Cpp, PackageName = "azure-contoso-cpp" }
            ];

            var mockDevOps = new Mock<IDevOpsService>();
            mockDevOps.Setup(x => x.ResolveReleasePlanByIdAsync(700, It.IsAny<CancellationToken>()))
                .ReturnsAsync(releasePlan);
            mockDevOps.Setup(x => x.GetReleasePlanForWorkItemAsync(700, It.IsAny<CancellationToken>()))
                .ReturnsAsync(releasePlan);
            mockDevOps.Setup(x => x.UpdateWorkItemAsync(700, It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem { Id = 700 });
            mockDevOps.Setup(x => x.UpdateReleasePlanSDKDetailsAsync(
                    700,
                    It.Is<List<SDKInfo>>(sdkInfos =>
                        sdkInfos.Count == 3 &&
                        sdkInfos.Any(sdk => sdk.Language == "Python" && sdk.PackageName == "azure-contoso") &&
                        sdkInfos.Any(sdk => sdk.Language == "Go" && sdk.PackageName == "sdk/contoso") &&
                        sdkInfos.Any(sdk => sdk.Language == "JavaScript" && sdk.PackageName == "@contoso/ai-content-safety") &&
                        sdkInfos.All(sdk => sdk.Language != "Rust" && sdk.Language != "C++")),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);

            var mockTypeSpecHelper = new Mock<ITypeSpecHelper>();
            mockTypeSpecHelper.Setup(x => x.IsUrl(typeSpecPath)).Returns(false);
            mockTypeSpecHelper.Setup(x => x.GetTypeSpecProjectRelativePath(typeSpecPath))
                .Returns("specification/testcontoso/Contoso.Management");
            mockTypeSpecHelper.Setup(x => x.IsTypeSpecProjectForMgmtPlane(typeSpecPath))
                .Returns(isManagementPlane);
            mockTypeSpecHelper.Setup(x => x.ParseTypeSpecProjectAsync(
                    typeSpecPath,
                    It.IsAny<INpxHelper>(),
                    It.IsAny<ILogger>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(project);

            var tool = new ReleasePlanTool(
                mockDevOps.Object,
                gitHelper,
                mockTypeSpecHelper.Object,
                logger,
                userHelper,
                gitHubService,
                environmentHelper,
                inputSanitizer,
                httpClient,
                Mock.Of<INpxHelper>(),
                Mock.Of<IRawOutputHelper>(),
                Mock.Of<INotificationService>());

            var result = await tool.UpdateReleasePlan(
                typeSpecProjectPath: typeSpecPath,
                sdkReleaseType: "beta",
                workItemId: 700);

            Assert.That(result.ResponseError, Is.Null);
            mockDevOps.Verify(x => x.UpdateReleasePlanSDKDetailsAsync(
                700,
                It.IsAny<List<SDKInfo>>(),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        // ==================== KPI Attestation Tests ====================

        [Test]
        public async Task Test_GetKPIAttestationStatus_NoInputs_ReturnsError()
        {
            var result = await releasePlanTool.GetKPIAttestationStatus("", "", "");
            Assert.That(result.ResponseError, Does.Contain("Either provide both product ID and release plan type"));

            var badLifecycle = await releasePlanTool.GetKPIAttestationStatus("product-123", "InvalidLifecycle");
            Assert.That(badLifecycle.ResponseError, Does.Contain("Invalid release plan type"));
        }

        [Test]
        public async Task Test_GetKPIAttestationStatus_WithProductAndLifecycle_ReturnsNoError()
        {
            var result = await releasePlanTool.GetKPIAttestationStatus("product-123", "Private Preview");
            Assert.IsNull(result.ResponseError);
            Assert.That(result.Message, Does.Contain("No release plans found"));
        }

        [Test]
        public async Task Test_GetKPIAttestationStatus_WithTypeSpecPath_ResolvesProductInfo()
        {
            var result = await releasePlanTool.GetKPIAttestationStatus(typeSpecProjectPath: "specification/testcontoso/Contoso.Management");
            Assert.IsNull(result.ResponseError);
            Assert.That(result.Message, Does.Contain("12345678-1234-5678-9012-123456789012"));
            Assert.That(result.Message, Does.Contain("GA"));
        }

        [Test]
        public async Task Test_GetKPIAttestationStatus_WithTypeSpecPathFindsFinishedPlanAfterReplacement()
        {
            const string projectPath = "specification/testcontoso/Contoso.Management";
            const string productId = "12345678-1234-5678-9012-123456789012";
            var replacement = new ReleasePlanWorkItem
            {
                WorkItemId = 200,
                ProductTreeId = productId,
                ApiReleaseType = ApiReleaseType.GA,
                Status = "In Progress"
            };
            var finishedPlan = new ReleasePlanWorkItem
            {
                WorkItemId = 100,
                ProductTreeId = productId,
                ApiReleaseType = ApiReleaseType.GA,
                Status = "Finished",
                AttestationStatus = "Completed"
            };
            var mockDevOps = new Mock<IDevOpsService>();
            mockDevOps.Setup(x => x.GetReleasePlanByTypeSpecProjectPathAsync(
                    projectPath, true, ApiReleaseType.Unknown, false, It.IsAny<CancellationToken>()))
                .ReturnsAsync(replacement);
            mockDevOps.Setup(x => x.GetReleasePlansByProductAndLifecycleAsync(
                    productId, "GA", false, It.IsAny<CancellationToken>()))
                .ReturnsAsync([replacement, finishedPlan]);
            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper,
                gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(),
                Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());

            var response = await tool.GetKPIAttestationStatus(typeSpecProjectPath: projectPath);

            Assert.That(response.ResponseError, Is.Null);
            Assert.That(response.Message, Does.Contain("attestation is completed"));
            Assert.That(response.ReleasePlanDetailsList!.Select(plan => plan.WorkItemId), Does.Contain(100));
            mockDevOps.Verify(x => x.GetReleasePlansByProductAndLifecycleAsync(
                productId, "GA", false, It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestCase("", "GA")]
        [TestCase("12345678-1234-5678-9012-123456789012", "")]
        public async Task Test_GetKPIAttestationStatus_WithTypeSpecPathReturnsErrorWithoutProductOrType(string productId, string releasePlanType)
        {
            const string projectPath = "specification/testcontoso/Contoso.Management";
            var finishedPlan = new ReleasePlanWorkItem
            {
                WorkItemId = 100,
                ProductTreeId = productId,
                ReleasePlanType = releasePlanType,
                Status = "Finished",
                AttestationStatus = "Completed"
            };
            var mockDevOps = new Mock<IDevOpsService>();
            mockDevOps.Setup(x => x.GetReleasePlanByTypeSpecProjectPathAsync(
                    projectPath, true, ApiReleaseType.Unknown, false, It.IsAny<CancellationToken>()))
                .ReturnsAsync(finishedPlan);
            var tool = new ReleasePlanTool(mockDevOps.Object, gitHelper, typeSpecHelper, logger, userHelper,
                gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(),
                Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());

            var response = await tool.GetKPIAttestationStatus(typeSpecProjectPath: projectPath);

            Assert.That(response.ResponseError, Does.Contain("no product ID or release plan type"));
            mockDevOps.Verify(x => x.GetReleasePlansByProductAndLifecycleAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        private ReleasePlanTool CreateReleasePlanToolWithMockedTypeSpec(string typeSpecPath, TypeSpecProject typeSpecProject)
        {
            var mockTypeSpecHelper = new Mock<ITypeSpecHelper>();
            mockTypeSpecHelper.Setup(x => x.IsValidTypeSpecProjectPath(typeSpecPath)).Returns(true);
            mockTypeSpecHelper.Setup(x => x.ParseTypeSpecProjectAsync(typeSpecPath, It.IsAny<INpxHelper>(), It.IsAny<ILogger>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(typeSpecProject);
            return new ReleasePlanTool(devOpsService, gitHelper, mockTypeSpecHelper.Object, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), Mock.Of<INotificationService>());
        }

        private ReleasePlanTool CreateReleasePlanToolWithNotificationService(INotificationService notificationService)
        {
            return new ReleasePlanTool(devOpsService, gitHelper, typeSpecHelper, logger, userHelper, gitHubService, environmentHelper, inputSanitizer, httpClient, Mock.Of<INpxHelper>(), Mock.Of<IRawOutputHelper>(), notificationService, _timeProvider);
        }

        /// <summary>
        /// Creates a dummy TypeSpecProject with widget service metadata to stand in for the real
        /// npx emitter output in tests that do not need accurate per-package data.
        /// </summary>
        private static TypeSpecProject CreateDummyTypeSpecProject()
        {
            var project = TypeSpecProject.ParseTypeSpecConfig("TypeSpecTestData/specification/testcontoso/Contoso.Management");
            project.Packages =
            [
                new PackageInfo { PackageName = "azure-mgmt-widgetservice", Language = SdkLanguage.Python, ApiVersion = "2026-05-02-preview", TypeSpecSdkType = "preview" },
                new PackageInfo { PackageName = "com.azure.resourcemanager:azure-resourcemanager-widgetservice", Language = SdkLanguage.Java, ApiVersion = "2026-05-02-preview", TypeSpecSdkType = "preview" },
                new PackageInfo { PackageName = "sdk/resourcemanager/widgetservice/armwidgetservice", Language = SdkLanguage.Go, ApiVersion = "2026-05-02-preview", TypeSpecSdkType = "preview" },
                new PackageInfo { PackageName = "@azure/arm-widgetservice", Language = SdkLanguage.JavaScript, ApiVersion = "2026-05-02-preview", TypeSpecSdkType = "preview" },
                new PackageInfo { PackageName = "Azure.ResourceManager.WidgetService", Language = SdkLanguage.DotNet, ApiVersion = "2026-05-02-preview", TypeSpecSdkType = "preview" },
            ];
            return project;
        }
    }
}
