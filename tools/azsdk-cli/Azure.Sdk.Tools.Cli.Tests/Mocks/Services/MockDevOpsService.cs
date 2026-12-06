// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Sdk.Tools.Cli.Models;
using Azure.Sdk.Tools.Cli.Models.AzureDevOps;
using Azure.Sdk.Tools.Cli.Models.Pipeline;
using Azure.Sdk.Tools.Cli.Models.Responses.Package;
using Azure.Sdk.Tools.Cli.Services;
using Microsoft.TeamFoundation.Build.WebApi;
using Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models;

namespace Azure.Sdk.Tools.Cli.Tests.Mocks.Services
{
    internal class MockDevOpsService : IDevOpsService
    {
        // Configurable properties for testing
        public Build? ConfiguredPipelineRun { get; set; }
        public ReleasePlanWorkItem? ConfiguredReleasePlanForWorkItem { get; set; }
        public ReleasePlanWorkItem? ConfiguredReleasePlanForSpecPrUrl { get; set; }
        public ReleasePlanWorkItem? ConfiguredReleasePlanForTypeSpecPath { get; set; }
        public string? ConfiguredReleasePlanForTypeSpecPathKey { get; set; }
        public List<ReleasePlanWorkItem> ConfiguredActiveReleasePlansForTypeSpecPath { get; set; } = [];
        public ReleasePlanWorkItem? ConfiguredReleasePlanForTypeSpecPathAndApiVersion { get; set; }
        public string? ConfiguredReleasePlanForTypeSpecPathAndApiVersionKey { get; set; }
        public string? ConfiguredApiVersionForTypeSpecPathAndApiVersion { get; set; }
        public ApiReleaseType? LastApiReleaseTypeForTypeSpecPathAndApiVersion { get; private set; }
        public string? ConfiguredSDKPullRequest { get; set; }
        public Build? ConfiguredRunSDKGenerationPipeline { get; set; }
        public string ConfiguredAPIViewStatus { get; set; } = "Approved";
        public string ConfiguredPackageVersion { get; set; } = "1.0.0";
        public SdkType ConfiguredPackageType { get; set; } = SdkType.Unknown;
        public string ConfiguredPackageNameStatus { get; set; } = "Approved";
        public List<SDKReleaseInfo>? ConfiguredPlannedReleases { get; set; }

        // Captures the release plan passed to CreateReleasePlanWorkItemAsync so that a subsequent
        // GetReleasePlanForWorkItemAsync (used to refresh the plan) returns the same details.
        private ReleasePlanWorkItem? createdReleasePlan;

        public Task<List<PackageWorkitemResponse>> ListPartialPackageWorkItemAsync(string packageName, string language, CancellationToken ct)
        {
            throw new NotImplementedException();
        }

        public Task<List<int>> FindPackageWorkItemIdsAsync(string packageName, string language, string packageVersionMajorMinor, CancellationToken ct = default)
        {
            return Task.FromResult(new List<int> { 12345 });
        }

        Task<List<ReleasePlanWorkItem>> IDevOpsService.ListOverdueReleasePlansAsync(CancellationToken ct)
        {
            return Task.FromResult(new List<ReleasePlanWorkItem>());
        }

        public Task<PackageWorkitemResponse> GetPackageWorkItemAsync(string packageName, string language, string packageVersion = "", CancellationToken ct = default)
        {
            var sdkLanguage = SdkLanguageHelpers.GetSdkLanguage(language);
            var version = string.IsNullOrEmpty(packageVersion) ? ConfiguredPackageVersion : packageVersion;

            return Task.FromResult(
                new PackageWorkitemResponse
                {
                    PackageName = packageName,
                    Language = sdkLanguage,
                    ResponseError = null,
                    PipelineDefinitionUrl = "https://dev.azure.com/fake-org/fake-project/_build?definitionId=1",
                    WorkItemId = 0,
                    changeLogStatus = "Approved",
                    APIViewStatus = ConfiguredAPIViewStatus,
                    PackageNameStatus = ConfiguredPackageNameStatus,
                    PackageRepoPath = "template",
                    LatestPipelineRun = "https://dev.azure.com/fake-org/fake-project/_build/results?buildId=1",
                    LatestPipelineStatus = "Succeeded",
                    WorkItemUrl = "https://dev.azure.com/fake-org/fake-project/_workitems/edit/12345",
                    State = "Active",
                    PlannedReleaseDate = "06/30/2025",
                    DisplayName = packageName,
                    Version = version,
                    PackageType = ConfiguredPackageType,
                    PlannedReleases = ConfiguredPlannedReleases ?? new List<SDKReleaseInfo>
                    {
                        new() {
                            Version = version,
                            ReleaseDate = "06/30/2025",
                            ReleaseType = "GA"
                        }
                    },
                }
            );
        }

        public Task<Build> RunPipelineAsync(int pipelineDefinitionId, Dictionary<string, string> templateParams, string apiSpecBranchRef = "main", CancellationToken ct = default)
        {
            LastRunPipelineTemplateParams = templateParams;
            return Task.FromResult(new Build
            {
                Id = 1,
                Status = BuildStatus.InProgress,
                Result = BuildResult.None,
                Url = "https://dev.azure.com/fake-org/fake-project/_build/results?buildId=1"
            });
        }

        public Dictionary<string, string>? LastRunPipelineTemplateParams { get; private set; }

        Task<bool> IDevOpsService.AddSdkInfoInReleasePlanAsync(int workItemId, string language, string sdkGenerationPipelineUrl, string sdkPullRequestUrl, string generationStatus, bool isProvisioning, CancellationToken ct) =>
            ((IDevOpsService)this).AddSdkInfoInReleasePlanAsync(workItemId, language, sdkGenerationPipelineUrl, sdkPullRequestUrl, generationStatus, ct);

        Task<List<ReleasePlanWorkItem>> IDevOpsService.GetReleasePlansForPackageAsync(string packageName, string language, bool isTestReleasePlan, bool isProvisioning, CancellationToken ct) =>
            ((IDevOpsService)this).GetReleasePlansForPackageAsync(packageName, language, isTestReleasePlan, ct);

        Task<List<ReleasePlanWorkItem>> IDevOpsService.GetReleasePlansBySdkPullRequestAsync(string sdkPullRequest, string language, bool isTestReleasePlan, bool isProvisioning, CancellationToken ct) =>
            ((IDevOpsService)this).GetReleasePlansBySdkPullRequestAsync(sdkPullRequest, language, isTestReleasePlan, ct);

        Task<string> IDevOpsService.GetSDKPullRequestFromPipelineRunAsync(int buildId, string language, int workItemId, bool isProvisioning, CancellationToken ct) =>
            ((IDevOpsService)this).GetSDKPullRequestFromPipelineRunAsync(buildId, language, workItemId, ct);

        Task<Build> IDevOpsService.RunSDKGenerationPipelineAsync(string apiSpecBranchRef, string typespecProjectRoot, string apiVersion, string sdkReleaseType, string language, int workItemId, string sdkRepoBranch, string? specCommitSha, bool isProvisioning, CancellationToken ct) =>
            ((IDevOpsService)this).RunSDKGenerationPipelineAsync(apiSpecBranchRef, typespecProjectRoot, apiVersion, sdkReleaseType, language, workItemId, sdkRepoBranch, specCommitSha, ct);
        public Task<(ReleasePlanWorkItem Plan, ApiSpecWorkItem Specification, List<WorkItemUpdate> PlanUpdates, List<WorkItemUpdate> SpecificationUpdates)?> GetReleasePlanReadinessAsync(
            string sdkPullRequest, string language, CancellationToken ct = default)
        {
            return Task.FromResult<(ReleasePlanWorkItem Plan, ApiSpecWorkItem Specification, List<WorkItemUpdate> PlanUpdates, List<WorkItemUpdate> SpecificationUpdates)?>(null);
        }

        Task<bool> IDevOpsService.AddSdkInfoInReleasePlanAsync(int workItemId, string language, string sdkGenerationPipelineUrl, string sdkPullRequestUrl, string generationStatus, CancellationToken ct)
        {
            return Task.FromResult(true);
        }

        Task<WorkItem> IDevOpsService.CreateReleasePlanWorkItemAsync(ReleasePlanWorkItem releasePlan, CancellationToken ct)
        {
            createdReleasePlan = releasePlan;
            var workItem = new WorkItem
            {
                Id = 1,
                Fields = new Dictionary<string, object>
                {
                    { "System.Title", releasePlan.Title },
                    { "System.Description", releasePlan.Description },
                    { "System.State", "In Progress" },
                    { "Custom.ReleasePlanID", "100" }
                }
            };
            return Task.FromResult(workItem);
        }

        Task<Build> IDevOpsService.GetPipelineRunAsync(int buildId, CancellationToken ct)
        {
            return Task.FromResult(ConfiguredPipelineRun);
        }

        Task<ReleasePlanWorkItem> IDevOpsService.GetReleasePlanAsync(int releasePlanId, CancellationToken ct, bool includeAbandoned)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(releasePlanId);
            ct.ThrowIfCancellationRequested();
            var releasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 1,
                ReleasePlanId = releasePlanId,
                Title = "Mock Release Plan",
                Description = "This is a mock release plan for testing purposes."
            };
            return Task.FromResult(releasePlan);
        }

        Task<ReleasePlanWorkItem> IDevOpsService.GetReleasePlanAsync(string pullRequestUrl, ApiReleaseType apiReleaseType, CancellationToken ct, bool includeFinishedPlans, bool? isTestReleasePlan)
        {
            if (ConfiguredReleasePlanForSpecPrUrl != null
                && (apiReleaseType == ApiReleaseType.Unknown || ConfiguredReleasePlanForSpecPrUrl.ApiReleaseType == apiReleaseType)
                && (includeFinishedPlans || !ConfiguredReleasePlanForSpecPrUrl.Status.Equals("Finished", StringComparison.OrdinalIgnoreCase)))
            {
                return Task.FromResult(ConfiguredReleasePlanForSpecPrUrl);
            }

            var releasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = 0, // Release plan does not exists
                ReleasePlanId = 1,
                Title = "Mock Release Plan",
                Description = "This is a mock release plan for testing purposes.",
                SpecPullRequests = new List<string> { pullRequestUrl },
            };
            return Task.FromResult(releasePlan);
        }

        Task<List<ReleasePlanWorkItem>> IDevOpsService.GetReleasePlansForPackageAsync(string packageName, string language, bool isTestReleasePlan, CancellationToken ct)
        {
            return Task.FromResult(new List<ReleasePlanWorkItem>());
        }

        Task<List<ReleasePlanWorkItem>> IDevOpsService.GetReleasePlansBySdkPullRequestAsync(string sdkPullRequest, string language, bool isTestReleasePlan, CancellationToken ct)
        {
            return Task.FromResult(new List<ReleasePlanWorkItem>());
        }

        Task<List<ReleasePlanWorkItem>> IDevOpsService.GetReleasePlansByProductAndLifecycleAsync(string productTreeId, string productLifecycle, bool isTestReleasePlan, CancellationToken ct)
        {
            return Task.FromResult(new List<ReleasePlanWorkItem>());
        }

        Task<ReleasePlanWorkItem> IDevOpsService.GetReleasePlanForWorkItemAsync(int workItemId, CancellationToken ct)
        {
            if (ConfiguredReleasePlanForWorkItem != null)
            {
                return Task.FromResult(ConfiguredReleasePlanForWorkItem);
            }

            // When a release plan was created earlier in the same test, a refresh should return
            // the same plan (with its populated details) rather than a bare placeholder.
            if (createdReleasePlan != null)
            {
                createdReleasePlan.WorkItemId = workItemId;
                return Task.FromResult(createdReleasePlan);
            }

            var releasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = workItemId,
                Revision = 1,
                ReleasePlanId = 1,
                Title = "Mock Release Plan",
                Description = "This is a mock release plan for testing purposes."
            };
            releasePlan.IsDataPlane = workItemId > 1000;
            releasePlan.IsManagementPlane = !releasePlan.IsDataPlane;
            return Task.FromResult(releasePlan);
        }

        Task<ReleasePlanWorkItem?> IDevOpsService.ResolveReleasePlanByIdAsync(int id, CancellationToken ct)
        {
            if (ConfiguredReleasePlanForWorkItem != null)
            {
                // A resolved release plan always carries its work item ID; default it to the
                // requested id when the test did not set one explicitly.
                if (ConfiguredReleasePlanForWorkItem.WorkItemId == 0)
                {
                    ConfiguredReleasePlanForWorkItem.WorkItemId = id;
                }
                return Task.FromResult<ReleasePlanWorkItem?>(ConfiguredReleasePlanForWorkItem);
            }

            var releasePlan = new ReleasePlanWorkItem
            {
                WorkItemId = id,
                ReleasePlanId = 1,
                Title = "Mock Release Plan",
                Description = "This is a mock release plan for testing purposes."
            };
            releasePlan.IsDataPlane = id > 1000;
            releasePlan.IsManagementPlane = !releasePlan.IsDataPlane;
            return Task.FromResult<ReleasePlanWorkItem?>(releasePlan);
        }

        Task<string> IDevOpsService.GetSDKPullRequestFromPipelineRunAsync(int buildId, string language, int workItemId, CancellationToken ct)
        {
            if (ConfiguredSDKPullRequest != null)
            {
                return Task.FromResult(ConfiguredSDKPullRequest);
            }

            // Simulate fetching a pull request URL based on the build ID and language
            return Task.FromResult($"https://github.com/Azure/azure-sdk-for-{language}/pull/1");
        }

        Task<bool> IDevOpsService.LinkNamespaceApprovalIssueAsync(int releasePlanWorkItemId, string url, CancellationToken ct)
        {
            return Task.FromResult(true);
        }

        Task<Build> IDevOpsService.RunSDKGenerationPipelineAsync(string apiSpecBranchRef, string typespecProjectRoot, string apiVersion, string sdkReleaseType, string language, int workItemId, string sdkRepoBranch, string? specCommitSha, CancellationToken ct)
        {
            if (ConfiguredRunSDKGenerationPipeline != null)
            {
                return Task.FromResult(ConfiguredRunSDKGenerationPipeline);
            }
            throw new NotImplementedException();
        }

        Task<bool> IDevOpsService.UpdateApiSpecStatusAsync(int workItemId, string status, CancellationToken ct)
        {
            return Task.FromResult(true);
        }

        Task<bool> IDevOpsService.UpdateReleasePlanSDKDetailsAsync(int workItemId, List<SDKInfo> sdkLanguages, CancellationToken ct)
        {
            return Task.FromResult(true);
        }

        Task<bool> IDevOpsService.UpdateSpecPullRequestAsync(int releasePlanWorkItemId, string specPullRequest, CancellationToken ct)
        {
            return Task.FromResult(true);
        }

        Task<bool> IDevOpsService.UpdateApiSpecVersionAsync(int releasePlanWorkItemId, string apiVersion, CancellationToken ct)
        {
            return Task.FromResult(true);
        }

        Task<Dictionary<string, List<string>>> IDevOpsService.GetPipelineLlmArtifacts(string project, int buildId, CancellationToken ct)
        {
            return Task.FromResult(new Dictionary<string, List<string>>());
        }

        Task<Build> IDevOpsService.GetBuildDetailsAsync(int buildId, string? project, CancellationToken ct)
        {
            return Task.FromResult(ConfiguredPipelineRun
                ?? throw new InvalidOperationException(
                    $"{nameof(ConfiguredPipelineRun)} was not set on the mock before {nameof(IDevOpsService.GetBuildDetailsAsync)} was called."));
        }

        Task<Timeline> IDevOpsService.GetBuildTimelineAsync(string project, int buildId, CancellationToken ct)
        {
            // Timeline has no public constructor; the non-public parameterless ctor initializes an empty
            // (non-null) Records list, giving a benign "no failed tasks" timeline for tests.
            var timeline = (Timeline)Activator.CreateInstance(typeof(Timeline), nonPublic: true)!;
            return Task.FromResult(timeline);
        }

        Task<List<string>> IDevOpsService.GetBuildLogLinesAsync(string project, int buildId, int logId, CancellationToken ct)
        {
            return Task.FromResult(new List<string>());
        }

        Task<WorkItem> IDevOpsService.UpdateWorkItemAsync(int workItemId, Dictionary<string, string> fields, CancellationToken ct)
        {
            return ((IDevOpsService)this).UpdateWorkItemAsync(workItemId, fields, new Dictionary<string, string>(), ct);
        }

        Task<WorkItem> IDevOpsService.UpdateWorkItemAsync(int workItemId, Dictionary<string, string> fields, int expectedRevision, CancellationToken ct)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(expectedRevision);
            return ((IDevOpsService)this).UpdateWorkItemAsync(workItemId, fields, ct);
        }

        Task<WorkItem> IDevOpsService.UpdateWorkItemAsync(int workItemId, Dictionary<string, string> fields, Dictionary<string, string> multilineFieldFormats, CancellationToken ct)
        {
            var workItem = new WorkItem
            {
                Id = workItemId,
                Fields = new Dictionary<string, object>
                {
                    { "System.Title", "Updated work item" },
                    { "System.State", "In Progress" }
                }
            };
            return Task.FromResult(workItem);
        }

        Task<List<GitHubLableWorkItem>> IDevOpsService.GetGitHubLableWorkItemsAsync(CancellationToken ct)
        {
            return Task.FromResult(new List<GitHubLableWorkItem>());
        }

        Task<GitHubLableWorkItem> IDevOpsService.CreateGitHubLableWorkItemAsync(string label, CancellationToken ct)
        {
            return Task.FromResult(new GitHubLableWorkItem
            {
                Label = label,
                WorkItemId = 1,
                WorkItemUrl = $"https://dev.azure.com/azure-sdk/release/_workitems/edit/1"
            });
        }

        Task<ProductInfo?> IDevOpsService.GetProductInfoByTypeSpecProjectPathAsync(string typeSpecProjectPath, CancellationToken ct)
        {
            // Return mock data for testing
            if (typeSpecProjectPath == "specification/testcontoso/Contoso.Management")
            {
                return Task.FromResult<ProductInfo?>(new ProductInfo
                {
                    WorkItemId = 12345,
                    Title = "Contoso Management Product",
                    ProductServiceTreeId = "12345678-1234-5678-9012-123456789012",
                    ServiceId = "87654321-4321-8765-1234-210987654321",
                    PackageDisplayName = "Contoso Management",
                    ProductServiceTreeLink = "https://servicetree.msftcloudes.com/main.html#/ServiceModel/Service/12345678-1234-5678-9012-123456789012",
                    ProductName = "Contoso Management Product Name",
                    ProductType = "Offering",
                    ProductLifecycle = "GA"
                });
            }

            // Return null for paths without release plans
            return Task.FromResult<ProductInfo?>(null);
        }

        public ProductInfo? ConfiguredTriageProductInfo { get; set; }

        Task<string> IDevOpsService.GetProductTypeFromPreviousReleasePlansAsync(string productTreeId, int excludedWorkItemId, bool isTestReleasePlan, CancellationToken ct)
        {
            return Task.FromResult(productTreeId == "12345678-1234-5678-9012-123456789012" ? "Offering" : string.Empty);
        }

        Task<ProductInfo?> IDevOpsService.GetProductInfoFromTriageWorkItemAsync(string productServiceTreeId, CancellationToken ct)
        {
            return Task.FromResult(ConfiguredTriageProductInfo);
        }

        Task<ReleasePlanWorkItem?> IDevOpsService.GetReleasePlanByTypeSpecProjectPathAsync(string typeSpecProjectPath, bool includeFinishedPlans, ApiReleaseType apiReleaseType, CancellationToken ct, bool? isTestReleasePlan)
        {
            if (ConfiguredReleasePlanForTypeSpecPath != null && typeSpecProjectPath == ConfiguredReleasePlanForTypeSpecPathKey)
            {
                return Task.FromResult<ReleasePlanWorkItem?>(ConfiguredReleasePlanForTypeSpecPath);
            }

            // Only return for includeFinishedPlans=true (used by GetServiceDetails/GetProductInfo lookup)
            if (includeFinishedPlans && typeSpecProjectPath == "specification/testcontoso/Contoso.Management")
            {
                return Task.FromResult<ReleasePlanWorkItem?>(new ReleasePlanWorkItem
                {
                    ProductTreeId = "12345678-1234-5678-9012-123456789012",
                    ReleasePlanType = "GA",
                    Title = "Contoso Management Release Plan",
                });
            }

            return Task.FromResult<ReleasePlanWorkItem?>(null);
        }

        Task<List<ReleasePlanWorkItem>> IDevOpsService.GetActiveReleasePlansByTypeSpecProjectPathAsync(string typeSpecProjectPath, ApiReleaseType apiReleaseType, CancellationToken ct)
        {
            return Task.FromResult(ConfiguredActiveReleasePlansForTypeSpecPath);
        }

        Task<ReleasePlanWorkItem?> IDevOpsService.GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(string typeSpecProjectPath, string apiVersion, ApiReleaseType apiReleaseType, CancellationToken ct, bool includeFinishedPlans, bool? isTestReleasePlan)
        {
            LastApiReleaseTypeForTypeSpecPathAndApiVersion = apiReleaseType;
            if (ConfiguredReleasePlanForTypeSpecPathAndApiVersion != null
                && typeSpecProjectPath == ConfiguredReleasePlanForTypeSpecPathAndApiVersionKey
                && apiVersion == ConfiguredApiVersionForTypeSpecPathAndApiVersion
                && (includeFinishedPlans || !ConfiguredReleasePlanForTypeSpecPathAndApiVersion.Status.Equals("Finished", StringComparison.OrdinalIgnoreCase)))
            {
                return Task.FromResult<ReleasePlanWorkItem?>(ConfiguredReleasePlanForTypeSpecPathAndApiVersion);
            }

            return Task.FromResult<ReleasePlanWorkItem?>(null);
        }

        public Task<List<WorkItem>> FetchWorkItemsPagedAsync(string query, int top = 100000, int batchSize = 200, WorkItemExpand expand = WorkItemExpand.All, CancellationToken ct = default)
        {
            return Task.FromResult(new List<WorkItem>());
        }

        public Task<List<WorkItem>> QueryWorkItemsByTypeAndFieldAsync(string type, string field, string value, WorkItemExpand expand = WorkItemExpand.All, CancellationToken ct = default)
        {
            throw new NotImplementedException();
        }

        public Task<List<WorkItem>> GetWorkItemsByIdsAsync(IEnumerable<int> ids, int batchSize = 200, WorkItemExpand expand = WorkItemExpand.All, CancellationToken ct = default)
        {
            return Task.FromResult(new List<WorkItem>());
        }

        public Task<List<WorkItemUpdate>> GetWorkItemUpdatesAsync(int workItemId, CancellationToken ct = default)
        {
            return Task.FromResult(new List<WorkItemUpdate>());
        }

        public Task<WorkItem> CreateWorkItemAsync(WorkItemBase workItem, string workItemType, string title, int? parentId = null, int? relatedId = null, CancellationToken ct = default)
        {
            throw new NotImplementedException();
        }
        public Task<WorkItem> CreateWorkItemRelationAsync(int id, string relationType, int? targetId = null, string? targetUrl = null, CancellationToken ct = default)
        {
            throw new NotImplementedException();
        }
        public Task RemoveWorkItemRelationAsync(int id, string relationType, int targetId, CancellationToken ct = default)
        {
            throw new NotImplementedException();
        }

        public Task EnsureReleasePlanAutomationRelationAsync(int releasePlanWorkItemId, int completedReleasePlanWorkItemId, CancellationToken ct)
        {
            return Task.CompletedTask;
        }

        public Task DeleteWorkItemAsync(int workItemId, CancellationToken ct)
        {
            throw new NotImplementedException();
        }

        public async Task<ProductOnboardingWorkItem?> GetProductOnboardingAsync(Guid productId, Guid serviceId, CancellationToken ct, bool isTest)
        {
            if (productId == serviceId)
            {
                return null;
            }

            var status = new ProductOnboardingStatus
            {
                ProductId = productId,
                ProductName = "Product Name",
                ProductType = ProductType.Sku,
                ProductLifecycle = ProductLifecycle.InDev,
                ServiceId = serviceId,
                ServiceName = "Service Name",
                DataPlane = DataPlaneApplicability.No,
                ManagementPlane = ManagementPlaneApplicability.No,
                Submitter = "@handle",
            };

            var wi = new ProductOnboardingWorkItem { WorkItemId = 456 };
            wi.SetFromProductOnboardingStatus(status);
            wi.IsTestProductOnboarding = isTest;
            wi.DataPlaneAttestationStatus = "Not applicable";
            wi.ManagementPlaneAttestationStatus = "Not applicable";
            return wi;
        }

        public async Task<ProductOnboardingWorkItem> CreateProductOnboardingAsync(ProductOnboardingStatus status, CancellationToken ct, bool isTest)
        {
            var wi = new ProductOnboardingWorkItem { WorkItemId = 456 };
            wi.SetFromProductOnboardingStatus(status);
            wi.IsTestProductOnboarding = isTest;
            wi.DataPlaneAttestationStatus = ProductOnboardingWorkItem.PendingAttestationValue;
            wi.ManagementPlaneAttestationStatus = ProductOnboardingWorkItem.PendingAttestationValue;
            return wi;
        }

        public async Task<ProductOnboardingWorkItem> UpdateProductOnboardingAsync(ProductOnboardingWorkItem existingWorkItem, ProductOnboardingStatus status, CancellationToken ct, bool isTest)
        {
            var wi = new ProductOnboardingWorkItem { WorkItemId = existingWorkItem.WorkItemId };
            wi.SetFromProductOnboardingStatus(status);
            wi.IsTestProductOnboarding = isTest;

            wi.DataPlaneAttestationStatus
                = (existingWorkItem.DataPlane == wi.DataPlane)
                    ? existingWorkItem.DataPlaneAttestationStatus
                    : ProductOnboardingWorkItem.PendingAttestationValue
                ;

            wi.ManagementPlaneAttestationStatus
                = (existingWorkItem.ManagementPlane == wi.ManagementPlane)
                    ? existingWorkItem.ManagementPlaneAttestationStatus
                    : ProductOnboardingWorkItem.PendingAttestationValue
                ;

            return wi;
        }

        public Task<GitHubCommitRef?> ResolveBuildCommitRefAsync(int buildId, string? project, CancellationToken ct)
        {
            return Task.FromResult<GitHubCommitRef?>(null);
        }
    }
}
