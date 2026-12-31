// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure.Core;
using Azure.Identity;
using Azure.Sdk.Tools.Cli.Attributes;
using Azure.Sdk.Tools.Cli.Configuration;
using Azure.Sdk.Tools.Cli.Models;
using Azure.Sdk.Tools.Cli.Models.AzureDevOps;
using Azure.Sdk.Tools.Cli.Models.Pipeline;
using Azure.Sdk.Tools.Cli.Models.Responses.Package;
using Microsoft.TeamFoundation.Build.WebApi;
using Microsoft.TeamFoundation.Common;
using Microsoft.TeamFoundation.Core.WebApi;
using Microsoft.TeamFoundation.WorkItemTracking.WebApi;
using Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.OAuth;
using Microsoft.VisualStudio.Services.WebApi;
using Microsoft.VisualStudio.Services.WebApi.Patch.Json;

namespace Azure.Sdk.Tools.Cli.Services
{
    public interface IDevOpsConnection
    {
        public BuildHttpClient GetBuildClient(CancellationToken ct);
        public BuildHttpClient GetAnonymousBuildClient();
        public WorkItemTrackingHttpClient GetWorkItemClient(CancellationToken ct);
        public ProjectHttpClient GetProjectClient(CancellationToken ct);

        public AccessToken GetToken(CancellationToken ct);
    }

    public class DevOpsConnection(IAzureService azureService) : IDevOpsConnection
    {
        private BuildHttpClient _buildClient;
        private BuildHttpClient _anonymousBuildClient;
        private WorkItemTrackingHttpClient _workItemClient;
        private ProjectHttpClient _projectClient;
        private AccessToken? _token;

        private static readonly TimeSpan InteractiveLoginTimeout = TimeSpan.FromMinutes(3);

        private void RefreshConnection(CancellationToken ct)
        {
            if (_token != null && _token?.ExpiresOn > DateTimeOffset.Now.AddMinutes(5))
            {
                return;
            }

            var credential = azureService.GetCredential();
            try
            {
                _token = credential.GetToken(new TokenRequestContext([Constants.AZURE_DEVOPS_TOKEN_SCOPE]), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                try
                {
                    credential = new InteractiveBrowserCredential(new InteractiveBrowserCredentialOptions { TenantId = null });
                    // Retry with interactive browser credential if the initial credential fails
                    using var interactiveLoginCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    interactiveLoginCts.CancelAfter(InteractiveLoginTimeout);
                    _token = credential.GetToken(new TokenRequestContext([Constants.AZURE_DEVOPS_TOKEN_SCOPE]), interactiveLoginCts.Token);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    throw new Exception(GetAuthenticationFailureMessage(), ex);
                }
            }
            // If we still don't have a token, throw an exception
            if (_token == null)
            {
                throw new Exception(GetAuthenticationFailureMessage());
            }

            var connection = new VssConnection(new Uri(Constants.AZURE_SDK_DEVOPS_BASE_URL), new VssOAuthAccessTokenCredential(_token?.Token));
            _buildClient = connection.GetClient<BuildHttpClient>();
            _workItemClient = connection.GetClient<WorkItemTrackingHttpClient>();
            _projectClient = connection.GetClient<ProjectHttpClient>();
        }

        private static string GetAuthenticationFailureMessage()
        {
            return "Failed to authenticate with Azure DevOps. " +
                   "The azsdk tool can only access Azure DevOps work items and Azure resources when you are signed in with the default Microsoft tenant (microsoft.onmicrosoft.com). " +
                   "If you are signed in with a different tenant, sign in again with the Azure CLI using the default tenant: " +
                   "`az login --tenant microsoft.onmicrosoft.com`. " +
                   "Also ensure you have access to the azure-sdk DevOps project (https://aka.ms/azsdk/access).";
        }

        public BuildHttpClient GetBuildClient(CancellationToken ct)
        {
            RefreshConnection(ct);
            return _buildClient;
        }

        /// <summary>
        /// An unauthenticated Build client suitable for read-only access to public Azure SDK pipeline runs.
        /// </summary>
        public BuildHttpClient GetAnonymousBuildClient() =>
            _anonymousBuildClient ??= new VssConnection(
                new Uri(Constants.AZURE_SDK_DEVOPS_BASE_URL),
                new VssBasicCredential())
                .GetClient<BuildHttpClient>();

        public WorkItemTrackingHttpClient GetWorkItemClient(CancellationToken ct)
        {
            RefreshConnection(ct);
            return _workItemClient;
        }

        public ProjectHttpClient GetProjectClient(CancellationToken ct)
        {
            RefreshConnection(ct);
            return _projectClient;
        }

        public AccessToken GetToken(CancellationToken ct)
        {
            RefreshConnection(ct);
            return _token!.Value;
        }
    }

    public interface IDevOpsService
    {
        public Task<List<ReleasePlanWorkItem>> ListOverdueReleasePlansAsync(CancellationToken ct);
        /// <summary>
        /// Resolves a unique positive Release Plan ID, optionally including Abandoned plans.
        /// Closed and Duplicate plans remain excluded; Abandoned plans are excluded by default.
        /// </summary>
        public Task<ReleasePlanWorkItem> GetReleasePlanAsync(int releasePlanId, CancellationToken ct, bool includeAbandoned = false);
        public Task<ReleasePlanWorkItem> GetReleasePlanForWorkItemAsync(int workItemId, CancellationToken ct);
        public Task<ReleasePlanWorkItem> GetReleasePlanAsync(string pullRequestUrl, ApiReleaseType apiReleaseType = ApiReleaseType.Unknown, bool includeFinishedPlans = true, bool? isTestReleasePlan = null, CancellationToken ct = default);
        public Task<ReleasePlanWorkItem?> ResolveReleasePlanByIdAsync(int id, CancellationToken ct);
        public Task<List<ReleasePlanWorkItem>> GetReleasePlansForPackageAsync(string packageName, string language, bool isTestReleasePlan = false, CancellationToken ct = default);
        public Task<List<ReleasePlanWorkItem>> GetReleasePlansForPackageAsync(string packageName, string language, bool isTestReleasePlan, bool isProvisioning, CancellationToken ct);
        public Task<List<ReleasePlanWorkItem>> GetReleasePlansBySdkPullRequestAsync(string sdkPullRequest, string language, bool isTestReleasePlan = false, CancellationToken ct = default);
        public Task<List<ReleasePlanWorkItem>> GetReleasePlansBySdkPullRequestAsync(string sdkPullRequest, string language, bool isTestReleasePlan, bool isProvisioning, CancellationToken ct);
        public Task<(ReleasePlanWorkItem Plan, ApiSpecWorkItem Specification, List<WorkItemUpdate> PlanUpdates, List<WorkItemUpdate> SpecificationUpdates)?> GetReleasePlanReadinessAsync(string sdkPullRequest, string language, CancellationToken ct = default);
        public Task<List<ReleasePlanWorkItem>> GetReleasePlansByProductAndLifecycleAsync(string productTreeId, string releasePlanType, bool isTestReleasePlan = false, CancellationToken ct = default);
        public Task<WorkItem> CreateReleasePlanWorkItemAsync(ReleasePlanWorkItem releasePlan, CancellationToken ct);
        public Task<Build> RunSDKGenerationPipelineAsync(string apiSpecBranchRef, string typespecProjectRoot, string apiVersion, string sdkReleaseType, string language, int workItemId, string sdkRepoBranch = "", string? specCommitSha = null, CancellationToken ct = default);
        public Task<Build> RunSDKGenerationPipelineAsync(string apiSpecBranchRef, string typespecProjectRoot, string apiVersion, string sdkReleaseType, string language, int workItemId, string sdkRepoBranch, string? specCommitSha, bool isProvisioning, CancellationToken ct);
        public Task<Build> GetPipelineRunAsync(int buildId, CancellationToken ct);
        public Task<string> GetSDKPullRequestFromPipelineRunAsync(int buildId, string language, int workItemId, CancellationToken ct);
        public Task<string> GetSDKPullRequestFromPipelineRunAsync(int buildId, string language, int workItemId, bool isProvisioning, CancellationToken ct);
        public Task<bool> AddSdkInfoInReleasePlanAsync(int workItemId, string language, string sdkGenerationPipelineUrl, string sdkPullRequestUrl, string generationStatus = "", CancellationToken ct = default);
        public Task<bool> AddSdkInfoInReleasePlanAsync(int workItemId, string language, string sdkGenerationPipelineUrl, string sdkPullRequestUrl, string generationStatus, bool isProvisioning, CancellationToken ct);
        public Task<bool> UpdateReleasePlanSDKDetailsAsync(int workItemId, List<SDKInfo> sdkLanguages, CancellationToken ct);
        public Task<bool> UpdateApiSpecStatusAsync(int workItemId, string status, CancellationToken ct);
        public Task<bool> UpdateSpecPullRequestAsync(int releasePlanWorkItemId, string specPullRequest, CancellationToken ct);
        public Task<bool> UpdateApiSpecVersionAsync(int releasePlanWorkItemId, string apiVersion, CancellationToken ct);
        public Task<bool> LinkNamespaceApprovalIssueAsync(int releasePlanWorkItemId, string url, CancellationToken ct);
        public Task<PackageWorkitemResponse> GetPackageWorkItemAsync(string packageName, string language, string packageVersion = "", CancellationToken ct = default);
        public Task<List<int>> FindPackageWorkItemIdsAsync(string packageName, string language, string packageVersionMajorMinor, CancellationToken ct = default);
        public Task<List<PackageWorkitemResponse>> ListPartialPackageWorkItemAsync(string packageName, string language, CancellationToken ct);
        public Task<Build> RunPipelineAsync(int pipelineDefinitionId, Dictionary<string, string> templateParams, string apiSpecBranchRef = "main", CancellationToken ct = default);
        public Task<Dictionary<string, List<string>>> GetPipelineLlmArtifacts(string project, int buildId, CancellationToken ct);
        public Task<Build> GetBuildDetailsAsync(int buildId, string? project, CancellationToken ct);
        public Task<Timeline> GetBuildTimelineAsync(string project, int buildId, CancellationToken ct);
        public Task<List<string>> GetBuildLogLinesAsync(string project, int buildId, int logId, CancellationToken ct);
        public Task<WorkItem> UpdateWorkItemAsync(int workItemId, Dictionary<string, string> fields, CancellationToken ct);
        public Task<WorkItem> UpdateWorkItemAsync(int workItemId, Dictionary<string, string> fields, int expectedRevision, CancellationToken ct);
        public Task<WorkItem> UpdateWorkItemAsync(int workItemId, Dictionary<string, string> fields, Dictionary<string, string> multilineFieldFormats, CancellationToken ct);
        public Task<List<GitHubLableWorkItem>> GetGitHubLableWorkItemsAsync(CancellationToken ct);
        public Task<GitHubLableWorkItem> CreateGitHubLableWorkItemAsync(string label, CancellationToken ct);
        public Task<ProductInfo?> GetProductInfoByTypeSpecProjectPathAsync(string typeSpecProjectPath, CancellationToken ct);
        public Task<string> GetProductTypeFromPreviousReleasePlansAsync(string productTreeId, int excludedWorkItemId, bool isTestReleasePlan, CancellationToken ct);
        public Task<ProductInfo?> GetProductInfoFromTriageWorkItemAsync(string productServiceTreeId, CancellationToken ct);
        public Task<ReleasePlanWorkItem?> GetReleasePlanByTypeSpecProjectPathAsync(string typeSpecProjectPath, bool includeFinishedPlans = false, ApiReleaseType apiReleaseType = ApiReleaseType.Unknown, bool? isTestReleasePlan = null, CancellationToken ct = default);
        public Task<List<ReleasePlanWorkItem>> GetActiveReleasePlansByTypeSpecProjectPathAsync(string typeSpecProjectPath, ApiReleaseType apiReleaseType = ApiReleaseType.Unknown, CancellationToken ct = default);
        public Task<ReleasePlanWorkItem?> GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(string typeSpecProjectPath, string apiVersion, ApiReleaseType apiReleaseType, bool includeFinishedPlans = true, bool? isTestReleasePlan = null, CancellationToken ct = default);
        Task<List<WorkItem>> FetchWorkItemsPagedAsync(string query, int top = 100000, int batchSize = 200, WorkItemExpand expand = WorkItemExpand.All, CancellationToken ct = default);
        Task<List<WorkItem>> QueryWorkItemsByTypeAndFieldAsync(string workItemType, string fieldName, string fieldValue, WorkItemExpand expand = WorkItemExpand.Relations, CancellationToken ct = default);
        Task<List<WorkItem>> GetWorkItemsByIdsAsync(IEnumerable<int> ids, int batchSize = 200, WorkItemExpand expand = WorkItemExpand.All, CancellationToken ct = default);
        Task<List<WorkItemUpdate>> GetWorkItemUpdatesAsync(int workItemId, CancellationToken ct = default);
        Task<WorkItem> CreateWorkItemAsync(WorkItemBase workItem, string workItemType, string title, int? parentId = null, int? relatedId = null, CancellationToken ct = default);
        Task<WorkItem> CreateWorkItemRelationAsync(int id, string relationType, int? targetId = null, string? targetUrl = null, CancellationToken ct = default);
        Task EnsureReleasePlanAutomationRelationAsync(int releasePlanWorkItemId, int completedReleasePlanWorkItemId, CancellationToken ct);
        Task RemoveWorkItemRelationAsync(int id, string relationType, int targetId, CancellationToken ct);
        Task DeleteWorkItemAsync(int workItemId, CancellationToken ct);
        Task<ProductOnboardingWorkItem?> GetProductOnboardingAsync(Guid productId, Guid serviceId, CancellationToken ct, bool isTest);
        Task<ProductOnboardingWorkItem> CreateProductOnboardingAsync(ProductOnboardingStatus status, CancellationToken ct, bool isTest);
        Task<ProductOnboardingWorkItem> UpdateProductOnboardingAsync(ProductOnboardingWorkItem existingWorkItem, ProductOnboardingStatus status, CancellationToken ct, bool isTest);
        Task<GitHubCommitRef?> ResolveBuildCommitRefAsync(int buildId, string? project, CancellationToken ct);
    }

    public partial class DevOpsService(ILogger<DevOpsService> logger, IDevOpsConnection connection) : IDevOpsService
    {
        private static readonly HttpClient _noRedirectClient = new(new HttpClientHandler { AllowAutoRedirect = false });
        private static readonly HttpClient _downloadClient = new();

        private static readonly string RELEASE_PLANNER_APP_TEST = "Release Planner App Test";
        private static readonly string MISSING_EMITTER_CONFIG = "MissingEmitterConfig";
        private static readonly string NOT_APPLICABLE = "Not applicable";

        private List<WorkItemRelationType>? _cachedRelationTypes;

        // Azure DevOps field reference names require "Dotnet", not the CLI's "DotNet" casing.
        private static readonly string[] SUPPORTED_SDK_LANGUAGES = { "Dotnet", "JavaScript", "Python", "Java", "Go" };
        private static readonly string[] SUPPORTED_PROVISIONING_SDK_LANGUAGES = { "Dotnet", "JavaScript" };

        private static bool IsAuthException(HttpStatusCode status) =>
            status is HttpStatusCode.Unauthorized            // 401
                   or HttpStatusCode.Forbidden               // 403
                   or HttpStatusCode.Found                    // 302 (sign-in redirect)
                   or HttpStatusCode.NonAuthoritativeInformation; // 203 (DevOps anonymous-needs-auth)

        // Accept any release-type label, but require a numeric version (optionally v-prefixed)
        // so the production "Type | Version | Date" header and separator are not releases.
        // Keep fields within their cells and rows; callers classify preview/stable by version.
        [GeneratedRegex(@"\|[ \t]+([^\s|]+)[ \t]+\|[ \t]+([vV]?[0-9][^\s|]*)[ \t]+\|[ \t]+([^\s|]+)[ \t]+\|")]
        private static partial Regex SdkReleaseDetailsRegex();

        private async Task<List<WorkItemRelationType>> GetCachedRelationTypes(CancellationToken ct)
        {
            return _cachedRelationTypes ??= await connection.GetWorkItemClient(ct).GetRelationTypesAsync(cancellationToken: ct);
        }

        public async Task<List<WorkItemUpdate>> GetWorkItemUpdatesAsync(int workItemId, CancellationToken ct = default)
        {
            const int pageSize = 200;
            var updates = new List<WorkItemUpdate>();
            while (true)
            {
                var page = await connection.GetWorkItemClient(ct).GetUpdatesAsync(workItemId,
                    top: pageSize, skip: updates.Count, cancellationToken: ct);
                updates.AddRange(page);
                if (page.Count < pageSize)
                {
                    return updates;
                }
            }
        }

        private bool IsAgentTesting => Environment.GetEnvironmentVariable("AZSDKTOOLS_AGENT_TESTING") == "true";

        private static string GetReleasePlanTypeFilter(ApiReleaseType releaseType) =>
            releaseType == ApiReleaseType.GA
                ? $"[Custom.ReleasePlanType] IN ('{releaseType.ToAdoFieldValue()}','{ApiReleaseTypeExtensions.LegacyAdoGA}')"
                : $"[Custom.ReleasePlanType] = '{releaseType.ToAdoFieldValue()}'";

        public async Task<List<ReleasePlanWorkItem>> ListOverdueReleasePlansAsync(CancellationToken ct)
        {
            try
            {
                var query = $"SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = '{Constants.AZURE_SDK_DEVOPS_RELEASE_PROJECT}'";
                query += $" AND [System.Tags] NOT CONTAINS '{RELEASE_PLANNER_APP_TEST}'";
                query += " AND [System.WorkItemType] = 'Release Plan'";
                query += " AND [System.State] IN ('In Progress','Not Started','New')";
                query += " AND [Custom.SDKReleasemonth] <> ''";
                query += $" AND ([Custom.SDKReleasemonth] <> '{ReleasePlanWorkItem.AutoSDKReleaseMonth}' OR [System.CreatedDate] <= @Today - {ReleasePlanWorkItem.AutoTargetMonthWarningDays})";

                var releasePlanWorkItems = await FetchWorkItemsPagedAsync(query, ct: ct);
                var releasePlans = await Task.WhenAll(releasePlanWorkItems.Select(workItem => MapWorkItemToReleasePlanAsync(workItem, ct, requireSpecDetails: true)));

                var utcNow = DateTime.UtcNow;
                var today = new DateTime(utcNow.Year, utcNow.Month, 1);
                var overduePlans = releasePlans.Where(releasePlan =>
                {
                    if (ReleasePlanWorkItem.IsAutoSDKReleaseMonth(releasePlan.SDKReleaseMonth))
                    {
                        return releasePlan.IsAutoTargetMonthPastDays(utcNow, ReleasePlanWorkItem.AutoTargetMonthWarningDays);
                    }
                    if (DateTime.TryParseExact(releasePlan.SDKReleaseMonth, ["MMMM yyyy", "MMM yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var releaseDate))
                    {
                        var normalizedReleaseDate = new DateTime(releaseDate.Year, releaseDate.Month, 1);
                        return normalizedReleaseDate < today;
                    }
                    return false;
                }).ToList();
                return overduePlans;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to list overdue release plans");
                throw new Exception($"Failed to list overdue release plans. Error: {ex.Message}", ex);
            }
        }

        public async Task<ReleasePlanWorkItem> GetReleasePlanForWorkItemAsync(int workItemId, CancellationToken ct)
        {
            logger.LogInformation("Fetching release plan work with id {workItemId}", workItemId);
            var workItem = await connection.GetWorkItemClient(ct).GetWorkItemAsync(workItemId, expand: WorkItemExpand.All, cancellationToken: ct);
            if (workItem?.Id == null)
            {
                throw new InvalidOperationException($"Work item {workItemId} not found.");
            }

            // Other work item types share the same numeric ID space, so guard against mapping a
            // non-Release-Plan work item to a release plan with empty fields.
            var workItemType = workItem.Fields != null && workItem.Fields.TryGetValue("System.WorkItemType", out var typeValue)
                ? typeValue?.ToString()
                : null;
            if (!string.Equals(workItemType, "Release Plan", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Work item {workItemId} is not a Release Plan (type '{workItemType ?? "unknown"}').");
            }

            var releasePlan = await MapWorkItemToReleasePlanAsync(workItem, ct);
            releasePlan.WorkItemUrl = workItem.Url;
            releasePlan.WorkItemId = workItem?.Id ?? 0;
            return releasePlan;
        }

        /// <inheritdoc cref="IDevOpsService.GetReleasePlanAsync(int, CancellationToken, bool)" />
        public async Task<ReleasePlanWorkItem> GetReleasePlanAsync(int releasePlanId, CancellationToken ct, bool includeAbandoned = false)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(releasePlanId);
            var excludedStates = includeAbandoned ? "'Closed','Duplicate'" : "'Closed','Duplicate','Abandoned'";
            var query = $"SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = '{Constants.AZURE_SDK_DEVOPS_RELEASE_PROJECT}' AND [Custom.ReleasePlanID] = '{releasePlanId}' AND [System.WorkItemType] = 'Release Plan' AND [System.State] NOT IN ({excludedStates})";
            if (IsAgentTesting)
            {
                query += $" AND [System.Tags] CONTAINS '{RELEASE_PLANNER_APP_TEST}'";
            }
            var releasePlanWorkItems = await FetchWorkItemsAsync(query, ct);
            if (releasePlanWorkItems.Count == 0)
            {
                throw new Exception($"Failed to find release plan work item with release plan Id {releasePlanId}");
            }
            if (releasePlanWorkItems.Count != 1)
            {
                throw new InvalidOperationException($"Expected exactly one release plan with ID {releasePlanId}; found {releasePlanWorkItems.Count}. Candidate work item IDs: {string.Join(", ", releasePlanWorkItems.Select(item => item.Id))}.");
            }
            return await MapWorkItemToReleasePlanAsync(releasePlanWorkItems[0], ct);
        }

        /// <summary>
        /// Resolves a release plan from an ID that may be either the user-facing Release Plan ID or the
        /// Azure DevOps work item ID. The Release Plan ID is tried first (that is the number users have);
        /// if that fails, the number is treated as a work item ID, accepted only when it is a Release Plan.
        /// Returns null if neither lookup resolves.
        /// </summary>
        public async Task<ReleasePlanWorkItem?> ResolveReleasePlanByIdAsync(int id, CancellationToken ct)
        {
            if (id <= 0)
            {
                return null;
            }

            // Try the number as a Release Plan ID first (already filtered to Release Plan work items).
            try
            {
                var releasePlan = await GetReleasePlanAsync(id, ct);
                if (releasePlan != null)
                {
                    return releasePlan;
                }
            }
            catch (Exception ex)
            {
                logger.LogInformation(ex, "Could not resolve {id} as a Release Plan ID; trying it as a work item ID instead.", id);
            }

            // Fall back to treating the number as a work item ID, accepted only when it is a Release Plan.
            try
            {
                return await GetReleasePlanForWorkItemAsync(id, ct);
            }
            catch (Exception ex)
            {
                logger.LogInformation(ex, "Could not resolve {id} as a work item ID.", id);
                return null;
            }
        }

        public async Task<List<ReleasePlanWorkItem>> GetReleasePlansByProductAndLifecycleAsync(string productTreeId, string releasePlanType, bool isTestReleasePlan = false, CancellationToken ct = default)
        {
            try
            {
                var query = $"SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = '{Constants.AZURE_SDK_DEVOPS_RELEASE_PROJECT}'";
                query += $" AND [System.Tags] {(isTestReleasePlan ? "CONTAINS" : "NOT CONTAINS")} '{RELEASE_PLANNER_APP_TEST}'";
                query += $" AND [Custom.ProductServiceTreeID] = '{productTreeId}'";
                query += " AND [System.WorkItemType] = 'Release Plan'";
                query += " AND [System.State] IN ('New','Not Started','In Progress','Finished')";
                query += ApiReleaseTypeExtensions.FromAdoFieldValue(releasePlanType) == ApiReleaseType.GA
                    ? $" AND {GetReleasePlanTypeFilter(ApiReleaseType.GA)}"
                    : $" AND [Custom.ReleasePlanType] = '{releasePlanType}'";
                var releasePlanWorkItems = await FetchWorkItemsPagedAsync(query, ct: ct);
                if (releasePlanWorkItems.Count == 0)
                {
                    logger.LogInformation("Release plan does not exist for the given product id {productTreeId}", productTreeId);
                    return new List<ReleasePlanWorkItem>();
                }

                var releasePlans = new List<ReleasePlanWorkItem>();

                foreach (var workItem in releasePlanWorkItems)
                {
                    var releasePlan = await MapWorkItemToReleasePlanAsync(workItem, ct);
                    releasePlans.Add(releasePlan);
                }

                return releasePlans;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to get release plans for product id {productTreeId}", productTreeId);
                throw new Exception($"Failed to get release plans for product id {productTreeId}. Error: {ex.Message}");
            }
        }

        // Transitional legacy lookup, used only when a release provides neither a plan ID nor an SDK PR.
        public Task<List<ReleasePlanWorkItem>> GetReleasePlansForPackageAsync(string packageName, string language, bool isTestReleasePlan = false, CancellationToken ct = default) =>
            GetReleasePlansForPackageAsync(packageName, language, isTestReleasePlan, false, ct);

        public async Task<List<ReleasePlanWorkItem>> GetReleasePlansForPackageAsync(string packageName, string language, bool isTestReleasePlan, bool isProvisioning, CancellationToken ct)
        {
            try
            {
                var languageId = GetSdkFieldId(language, isProvisioning);
                var escapedPackageName = packageName?.Replace("'", "''");
                var query = $"SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = '{Constants.AZURE_SDK_DEVOPS_RELEASE_PROJECT}'";
                query += $" AND [System.Tags] {(isTestReleasePlan ? "CONTAINS" : "NOT CONTAINS")} '{RELEASE_PLANNER_APP_TEST}'";
                query += $" AND [Custom.{languageId}PackageName] = '{escapedPackageName}'";
                query += $" AND [Custom.ReleaseStatusFor{languageId}] <> 'Released'";
                query += " AND [System.WorkItemType] = 'Release Plan'";
                query += " AND [System.State] = 'In Progress'";
                var releasePlanWorkItems = await FetchWorkItemsAsync(query, ct);
                if (releasePlanWorkItems.Count == 0)
                {
                    logger.LogInformation("No in-progress release plans found for package {packageName} in {language}", packageName, language);
                    return [];
                }

                var releasePlans = new List<ReleasePlanWorkItem>();
                foreach (var workItem in releasePlanWorkItems)
                {
                    var releasePlan = await MapWorkItemToReleasePlanAsync(workItem, ct);
                    releasePlans.Add(releasePlan);
                }

                return releasePlans;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to get release plans for package {packageName} in {language}", packageName, language);
                throw new Exception($"Failed to get release plans for package {packageName} in {language}. Error: {ex.Message}", ex);
            }
        }

        public Task<List<ReleasePlanWorkItem>> GetReleasePlansBySdkPullRequestAsync(string sdkPullRequest, string language, bool isTestReleasePlan = false, CancellationToken ct = default) =>
            GetReleasePlansBySdkPullRequestAsync(sdkPullRequest, language, isTestReleasePlan, false, ct);

        public async Task<List<ReleasePlanWorkItem>> GetReleasePlansBySdkPullRequestAsync(string sdkPullRequest, string language, bool isTestReleasePlan, bool isProvisioning, CancellationToken ct)
        {
            if (IsAgentTesting)
            {
                isTestReleasePlan = true;
            }
            var workItems = await FindReleasePlansBySdkPullRequestAsync(sdkPullRequest, language, isTestReleasePlan, isProvisioning, ct);
            var plans = new List<ReleasePlanWorkItem>();
            foreach (var workItem in workItems)
            {
                plans.Add(await MapWorkItemToReleasePlanAsync(workItem, ct));
            }
            return plans;
        }

        public async Task<(ReleasePlanWorkItem Plan, ApiSpecWorkItem Specification, List<WorkItemUpdate> PlanUpdates, List<WorkItemUpdate> SpecificationUpdates)?> GetReleasePlanReadinessAsync(
            string sdkPullRequest, string language, CancellationToken ct = default)
        {
            var plans = await FindReleasePlansBySdkPullRequestAsync(sdkPullRequest, language, IsAgentTesting, false, ct);
            if (plans.Count != 1)
            {
                return null;
            }
            var plan = plans[0];
            if (!plan.Fields.TryGetValue("System.WorkItemType", out var workItemType) || !Equals(workItemType, "Release Plan"))
            {
                return null;
            }
            var specification = await GetApiSpecWorkItemAsync(plan, ct);
            var planUpdates = await GetWorkItemUpdatesAsync(plan.Id!.Value, ct);
            var specificationUpdates = await GetWorkItemUpdatesAsync(specification.Id!.Value, ct);
            var mappedSpecification = MapWorkItemToApiSpec(specification)!;
            var mappedPlan = await MapWorkItemToReleasePlanAsync(plan, ct, specification: mappedSpecification);
            return (mappedPlan, mappedSpecification, planUpdates, specificationUpdates);
        }

        private async Task<List<WorkItem>> FindReleasePlansBySdkPullRequestAsync(string sdkPullRequest, string language, bool isTestReleasePlan, bool isProvisioning, CancellationToken ct)
        {
            var normalizedUrl = NormalizeSdkPullRequestUrl(sdkPullRequest, language);
            var languageId = GetSdkFieldId(SdkLanguageHelpers.GetSdkLanguage(language).ToWorkItemString(), isProvisioning);
            var query = $"SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = '{Constants.AZURE_SDK_DEVOPS_RELEASE_PROJECT}'";
            query += " AND [System.WorkItemType] = 'Release Plan' AND [System.State] = 'In Progress'";
            query += $" AND [Custom.SDKPullRequestFor{languageId}] = '{normalizedUrl}'";
            query += $" AND [System.Tags] {(isTestReleasePlan ? "CONTAINS" : "NOT CONTAINS")} '{RELEASE_PLANNER_APP_TEST}'";
            return await FetchWorkItemsAsync(query, ct);
        }

        internal static string NormalizeSdkPullRequestUrl(string sdkPullRequest, string language)
        {
            var repo = SdkLanguageHelpers.GetRepoName(SdkLanguageHelpers.GetSdkLanguage(language));
            if (!string.IsNullOrWhiteSpace(sdkPullRequest) && Uri.TryCreate(sdkPullRequest, UriKind.Absolute, out var uri) &&
                uri.Scheme == Uri.UriSchemeHttps && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
                uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment))
            {
                var parts = uri.AbsolutePath.Trim('/').Split('/');
                if (parts.Length == 4 && parts[0].Equals("Azure", StringComparison.OrdinalIgnoreCase) &&
                    repo != null && parts[1].Equals(repo, StringComparison.OrdinalIgnoreCase) && parts[2] == "pull" &&
                    int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0)
                {
                    return $"https://github.com/Azure/{repo}/pull/{number.ToString(CultureInfo.InvariantCulture)}";
                }
            }
            throw new ArgumentException("SDK pull request must be a full HTTPS GitHub PR URL in the Azure SDK repository for the supplied language.", nameof(sdkPullRequest));
        }

        private async Task<ReleasePlanWorkItem> MapWorkItemToReleasePlanAsync(WorkItem workItem, CancellationToken ct,
            bool requireSpecDetails = false, ApiSpecWorkItem? specification = null, bool failOnSpecError = false)
        {
            var releasePlan = new ReleasePlanWorkItem()
            {
                WorkItemId = workItem.Id ?? 0,
                Revision = workItem.Rev ?? 0,
                WorkItemUrl = workItem.Url,
                WorkItemHtmlUrl = workItem.Url?.Replace("_apis/wit/workItems", "_workitems/edit") ?? string.Empty,
                Title = workItem.Fields.TryGetValue("System.Title", out object? value) ? value?.ToString() ?? string.Empty : string.Empty,
                Status = workItem.Fields.TryGetValue("System.State", out value) ? value?.ToString() ?? string.Empty : string.Empty,
                CreatedDate = workItem.Fields.TryGetValue("System.CreatedDate", out value) && value is DateTime createdDate ? createdDate : default,
                ChangedDate = workItem.Fields.TryGetValue("System.ChangedDate", out value) && value is DateTime changedDate ? changedDate : default,
                ServiceTreeId = workItem.Fields.TryGetValue("Custom.ServiceTreeID", out value) ? value?.ToString() ?? string.Empty : string.Empty,
                ProductTreeId = workItem.Fields.TryGetValue("Custom.ProductServiceTreeID", out value) ? value?.ToString() ?? string.Empty : string.Empty,
                ProductName = workItem.Fields.TryGetValue("Custom.ProductName", out value) ? value?.ToString() ?? string.Empty : string.Empty,
                ProductType = workItem.Fields.TryGetValue("Custom.ProductType", out value) ? value?.ToString() ?? string.Empty : string.Empty,
                ProductLifecycle = workItem.Fields.TryGetValue("Custom.ProductLifecycle", out value) ? value?.ToString() ?? string.Empty : string.Empty,
                SDKReleaseMonth = workItem.Fields.TryGetValue("Custom.SDKReleasemonth", out value) ? value?.ToString() ?? string.Empty : string.Empty,
                IsManagementPlane = workItem.Fields.TryGetValue("Custom.MgmtScope", out value) ? value?.ToString() == "Yes" : false,
                IsDataPlane = workItem.Fields.TryGetValue("Custom.DataScope", out value) ? value?.ToString() == "Yes" : false,
                CreatedUsing = workItem.Fields.TryGetValue("Custom.CreatedUsing", out value) ? value?.ToString() ?? string.Empty : string.Empty,
                ReleasePlanId = workItem.Fields.TryGetValue("Custom.ReleasePlanID", out value) ? int.Parse(value?.ToString() ?? "0") : 0,
                SDKReleaseType = workItem.Fields.TryGetValue("Custom.SDKtypetobereleased", out value) ? value?.ToString() ?? string.Empty : string.Empty,
                IsCreatedByAgent = workItem.Fields.TryGetValue("Custom.IsCreatedByAgent", out value) && "Copilot".Equals(value?.ToString()),
                ReleasePlanSubmittedByEmail = workItem.Fields.TryGetValue("Custom.ReleasePlanSubmittedby", out value) ? value?.ToString() ?? string.Empty : string.Empty,
                SDKLanguages = workItem.Fields.TryGetValue("Custom.SDKLanguages", out value) ? value?.ToString() ?? string.Empty : string.Empty,
                IsSpecApproved = workItem.Fields.TryGetValue("Custom.APISpecApprovalStatus", out value) && "Approved".Equals(value?.ToString()),
                LanguageExclusionRequesterNote = workItem.Fields.TryGetValue("Custom.ReleaseExclusionRequestNote", out value) ? value?.ToString() ?? string.Empty : string.Empty,
                LanguageExclusionApproverNote = workItem.Fields.TryGetValue("Custom.ReleaseExclusionApprovalNote", out value) ? value?.ToString() ?? string.Empty : string.Empty,
                APISpecProjectPath = workItem.Fields.TryGetValue(ReleasePlanWorkItem.ApiSpecProjectPathField, out value) ? value?.ToString() ?? string.Empty : string.Empty,
                OverdueLastNotifiedDate = workItem.Fields.TryGetValue(ReleasePlanWorkItem.OverdueLastNotifiedDateField, out value) && value is DateTime overdueLastNotifiedDate ? overdueLastNotifiedDate : null,
                SpecCommitSHA = workItem.Fields.TryGetValue(ReleasePlanWorkItem.SpecCommitSHAField, out value) ? value?.ToString() ?? string.Empty : string.Empty,
                ServiceReadinessStatus = workItem.Fields.TryGetValue(ReleasePlanWorkItem.ServiceReadinessStatusField, out value) ? value?.ToString() ?? string.Empty : string.Empty,
                ServiceReadinessCheckedAt = workItem.Fields.TryGetValue(ReleasePlanWorkItem.ServiceReadinessCheckedAtField, out value)
                    ? ReadWorkItemTimestamp(value) : null,
                ServiceReadinessDetails = workItem.Fields.TryGetValue(ReleasePlanWorkItem.ServiceReadinessDetailsField, out value) ? value?.ToString() ?? string.Empty : string.Empty,
                AttestationStatus = workItem.Fields.TryGetValue("Custom.AttestationStatus", out value) ? value?.ToString() ?? string.Empty : string.Empty,
                ReleasePlanType = workItem.Fields.TryGetValue("Custom.ReleasePlanType", out value) ? value?.ToString() ?? string.Empty : string.Empty,
                Owner = workItem.Fields.TryGetValue("Custom.PrimaryPM", out value) ? value?.ToString() ?? string.Empty : string.Empty,
                IsTestReleasePlan = workItem.Fields.TryGetValue("System.Tags", out value) && value is String tags && tags.Contains(RELEASE_PLANNER_APP_TEST)
            };

            var sdkSlots = SUPPORTED_SDK_LANGUAGES.Select(language => (Language: language, IsProvisioning: false));
            if (releasePlan.IsManagementPlane)
            {
                sdkSlots = sdkSlots.Concat(SUPPORTED_PROVISIONING_SDK_LANGUAGES.Select(language => (Language: language, IsProvisioning: true)));
            }
            foreach (var slot in sdkSlots)
            {
                var lang = GetSdkFieldId(slot.Language, slot.IsProvisioning);
                var sdkGenPipelineUrl = workItem.Fields.TryGetValue($"Custom.SDKGenerationPipelineFor{lang}", out value) ? value?.ToString() ?? string.Empty : string.Empty;
                var sdkPullRequestUrl = workItem.Fields.TryGetValue($"Custom.SDKPullRequestFor{lang}", out value) ? value?.ToString() ?? string.Empty : string.Empty;
                var packageName = workItem.Fields.TryGetValue($"Custom.{lang}PackageName", out value) ? value?.ToString() ?? string.Empty : string.Empty;
                var generationStatus = workItem.Fields.TryGetValue($"Custom.GenerationStatusFor{lang}", out value) ? value?.ToString() ?? string.Empty : string.Empty;
                var releaseStatus = workItem.Fields.TryGetValue($"Custom.ReleaseStatusFor{lang}", out value) ? value?.ToString() ?? string.Empty : string.Empty;
                var pullRequestStatus = workItem.Fields.TryGetValue($"Custom.SDKPullRequestStatusFor{lang}", out value) ? value?.ToString() ?? string.Empty : string.Empty;
                var exclusionStatus = workItem.Fields.TryGetValue($"Custom.ReleaseExclusionStatusFor{lang}", out value) ? value?.ToString() ?? string.Empty : string.Empty;

                if (slot.IsProvisioning && string.IsNullOrWhiteSpace(packageName)
                    && string.IsNullOrWhiteSpace(sdkGenPipelineUrl) && string.IsNullOrWhiteSpace(sdkPullRequestUrl))
                {
                    continue;
                }

                releasePlan.SDKInfo.Add(
                    new SDKInfo()
                    {
                        Language = MapLanguageIdToName(slot.Language),
                        IsProvisioning = slot.IsProvisioning,
                        GenerationPipelineUrl = sdkGenPipelineUrl,
                        SdkPullRequestUrl = sdkPullRequestUrl,
                        GenerationStatus = generationStatus,
                        ReleaseStatus = releaseStatus,
                        ReleasedVersion = workItem.Fields.TryGetValue($"Custom.ReleasedVersionFor{lang}", out value) ? value?.ToString() ?? string.Empty : string.Empty,
                        PullRequestStatus = pullRequestStatus,
                        PackageName = packageName,
                        ReleaseExclusionStatus = exclusionStatus
                    }
                );
            }

            // The overdue query expands relations, so no child link means there is no linked spec.
            // Do not confuse an unreadable child with a missing spec when deciding abandonment.
            if (requireSpecDetails && releasePlan.ApiReleaseType == ApiReleaseType.PrivatePreview
                && workItem.Relations?.Any(relation => relation.Rel == "System.LinkTypes.Hierarchy-Forward") != true)
            {
                return releasePlan;
            }

            // Get details from API spec work item
            try
            {
                var apiSpecWorkItem = specification ?? MapWorkItemToApiSpec(await GetApiSpecWorkItemAsync(releasePlan.WorkItemId, ct));
                if (apiSpecWorkItem != null)
                {
                    releasePlan.ApiSpecWorkItemId = apiSpecWorkItem.WorkItemId;
                    releasePlan.ActiveSpecPullRequest = apiSpecWorkItem.ActiveSpecPullRequest;
                    releasePlan.SpecAPIVersion = apiSpecWorkItem.SpecAPIVersion;
                    releasePlan.SpecType = apiSpecWorkItem.SpecType;
                }
                else
                {
                    logger.LogWarning("API spec work item not found for release plan work item {workItemId}", releasePlan.WorkItemId);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to get API spec work item for release plan work item {WorkItemId}", releasePlan.WorkItemId);
                if (failOnSpecError || (requireSpecDetails && releasePlan.ApiReleaseType == ApiReleaseType.PrivatePreview))
                {
                    throw;
                }
            }

            return releasePlan;
        }

        private static ApiSpecWorkItem? MapWorkItemToApiSpec(WorkItem? workItem)
        {
            if (workItem?.Fields is null)
            {
                return null;
            }
            return new ApiSpecWorkItem
            {
                WorkItemId = workItem.Id ?? 0,
                Revision = workItem.Rev ?? 0,
                WorkItemUrl = workItem.Url,
                Status = workItem.Fields.TryGetValue("System.State", out var value) ? value?.ToString() ?? string.Empty : string.Empty,
                SpecAPIVersion = workItem.Fields.TryGetValue(ApiSpecWorkItem.SpecAPIVersionField, out value) ? value?.ToString() ?? string.Empty : string.Empty,
                SpecType = workItem.Fields.TryGetValue("Custom.APISpecDefinitionType", out value) ? value?.ToString() ?? string.Empty : string.Empty,
                ActiveSpecPullRequest = workItem.Fields.TryGetValue("Custom.ActiveSpecPullRequestUrl", out value) ? value?.ToString() ?? string.Empty : string.Empty
            };
        }

        internal static DateTimeOffset? ReadWorkItemTimestamp(object? value)
        {
            return value switch
            {
                DateTimeOffset time => time,
                DateTime time => new DateTimeOffset(time.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : time),
                _ => DateTimeOffset.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var time) ? time : null
            };
        }

        public async Task<ReleasePlanWorkItem> GetReleasePlanAsync(string pullRequestUrl, ApiReleaseType apiReleaseType = ApiReleaseType.Unknown, bool includeFinishedPlans = true, bool? isTestReleasePlan = null, CancellationToken ct = default)
        {
            // First find the API spec work item
            try
            {
                var query = $"SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = '{Constants.AZURE_SDK_DEVOPS_RELEASE_PROJECT}' AND [Custom.ActiveSpecPullRequestUrl] = '{pullRequestUrl}' AND [System.WorkItemType] = 'API Spec' AND [System.State] NOT IN ('Closed','Duplicate','Abandoned','Finished')";
                var apiSpecWorkItems = await FetchWorkItemsAsync(query, ct);
                if (apiSpecWorkItems.Count == 0)
                {
                    logger.LogInformation("Release plan does not exist for the given pull request URL.");
                    return null;
                }

                foreach (var workItem in apiSpecWorkItems)
                {
                    if (workItem.Relations != null && workItem.Relations.Any())
                    {
                        var parent = workItem.Relations.FirstOrDefault(w => w.Rel.Equals("System.LinkTypes.Hierarchy-Reverse"));
                        if (parent == null)
                        {
                            continue;
                        }
                        // Get parent work item and make sure it is release plan work item
                        var parentWorkItemId = int.Parse(parent.Url.Split('/').Last());
                        var parentWorkItem = await connection.GetWorkItemClient(ct).GetWorkItemAsync(parentWorkItemId, cancellationToken: ct);
                        if (parentWorkItem == null || !parentWorkItem.Fields.TryGetValue("System.WorkItemType", out Object? parentType))
                        {
                            continue;
                        }

                        var parentIsTestReleasePlan = parentWorkItem.Fields.TryGetValue("System.Tags", out Object? value) && value is String tags && tags.Contains(RELEASE_PLANNER_APP_TEST);
                        var searchTestReleasePlans = isTestReleasePlan ?? IsAgentTesting;
                        if (searchTestReleasePlans != parentIsTestReleasePlan)
                        {
                            logger.LogInformation(
                                "Skipping release plan work item {WorkItemId}: IsTestReleasePlan={IsTestReleasePlan}, requested test plans={SearchTestReleasePlans}",
                                parentWorkItemId,
                                parentIsTestReleasePlan,
                                searchTestReleasePlans);
                            continue;
                        }

                        if (parentType.Equals("Release Plan"))
                        {
                            // Finished parents remain eligible for ordinary lookups.
                            if (parentWorkItem.Fields.TryGetValue("System.State", out Object? parentState))
                            {
                                var state = parentState?.ToString();
                                if (state != null && (state.Equals("Abandoned", StringComparison.OrdinalIgnoreCase) ||
                                                      state.Equals("Closed", StringComparison.OrdinalIgnoreCase) ||
                                                      state.Equals("Duplicate", StringComparison.OrdinalIgnoreCase) ||
                                                      (!includeFinishedPlans && state.Equals("Finished", StringComparison.OrdinalIgnoreCase))))
                                {
                                    logger.LogInformation("Skipping release plan work item {WorkItemId} in {State} state", parentWorkItemId, state);
                                    continue;
                                }
                            }
                            var mappedPlan = await MapWorkItemToReleasePlanAsync(parentWorkItem, ct);
                            if (apiReleaseType != ApiReleaseType.Unknown && mappedPlan.ApiReleaseType != apiReleaseType)
                            {
                                logger.LogInformation("Skipping release plan work item {WorkItemId} because API release type {Actual} does not match requested {Requested}", parentWorkItemId, mappedPlan.ApiReleaseType, apiReleaseType);
                                continue;
                            }
                            return mappedPlan;
                        }
                    }
                }
                return null;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to get release plan for pull request URL {PullRequestUrl}", pullRequestUrl);
                throw new Exception($"Failed to get release plan for pull request URL {pullRequestUrl}.", ex);
            }

        }

        public async Task<WorkItem> CreateReleasePlanWorkItemAsync(ReleasePlanWorkItem releasePlan, CancellationToken ct)
        {
            int releasePlanWorkItemId = 0;
            int apiSpecWorkItemId = 0;
            var workItemClient = connection.GetWorkItemClient(ct);
            try
            {
                // Create release plan work item
                var titleLabel = releasePlan.ApiReleaseType.ToDisplayLabel();
                var releasePlanTypeLabel = string.IsNullOrEmpty(titleLabel) ? "" : $"{titleLabel} ";
                var releasePlanTitle = $"{releasePlanTypeLabel}release plan for {releasePlan.ProductName ?? releasePlan.ProductTreeId}";
                logger.LogInformation("Creating release plan with title: {releasePlanTitle}", releasePlanTitle);
                var releasePlanWorkItem = await CreateWorkItemAsync(releasePlan, "Release Plan", releasePlanTitle, ct: ct);
                releasePlanWorkItemId = releasePlanWorkItem?.Id ?? 0;
                if (releasePlanWorkItemId == 0)
                {
                    throw new Exception("Failed to create release plan work item");
                }

                // Create API spec work item
                var apiSpecTitle = $"API spec for {releasePlan.ProductName ?? releasePlan.ProductTreeId} - version {releasePlan.SpecAPIVersion}";
                logger.LogInformation("Creating api spec with title: {apiSpecTitle}", apiSpecTitle);
                var apiSpecWorkItem = await CreateWorkItemAsync(releasePlan.ToApiSpecWorkItem(), "API Spec", apiSpecTitle, parentId: releasePlanWorkItemId, ct: ct);
                apiSpecWorkItemId = apiSpecWorkItem.Id ?? 0;
                if (apiSpecWorkItemId == 0)
                {
                    throw new Exception("Failed to create API spec work item");
                }

                // Update release plan status to in progress and set ReleasePlanId to the work item's own ID
                releasePlanWorkItem = await UpdateWorkItemAsync(releasePlanWorkItemId, new Dictionary<string, string>
                {
                    { "System.State", "In Progress" },
                    { "Custom.ReleasePlanID", releasePlanWorkItemId.ToString() }
                }, ct);

                if (releasePlanWorkItem != null)
                {
                    return releasePlanWorkItem;
                }

                throw new Exception("Failed to create API spec work item");
            }
            catch (Exception ex)
            {
                const string errorMessage = "Failed to create release plan and API spec work items";
                logger.LogError(ex, errorMessage);
                // Delete created work items if both release plan and API spec work items were not created and linked
                if (releasePlanWorkItemId != 0)
                {
                    await workItemClient.DeleteWorkItemAsync(releasePlanWorkItemId, cancellationToken: ct);
                }
                if (apiSpecWorkItemId != 0)
                {
                    await workItemClient.DeleteWorkItemAsync(apiSpecWorkItemId, cancellationToken: ct);
                }
                throw new Exception(errorMessage, ex);
            }
        }

        public async Task<WorkItem> CreateWorkItemAsync(WorkItemBase workItem, string workItemType, string title, int? parentId = null, int? relatedId = null, CancellationToken ct = default)
        {
            workItem.Title = title;
            var workItemsFieldJson = JsonSerializer.Serialize(workItem);
            logger.LogDebug("Input work item json: {releasePlanJson}", workItemsFieldJson);
            var specDocument = workItem.GetPatchDocument();

            logger.LogDebug("Creating {workItemType} work item", workItemType);
            logger.LogDebug("Sending work item request to DevOps: {@specDocument}", specDocument);
            var createdWorkItem = await connection.GetWorkItemClient(ct).CreateWorkItemAsync(specDocument, Constants.AZURE_SDK_DEVOPS_RELEASE_PROJECT, workItemType, cancellationToken: ct);
            if (createdWorkItem == null)
            {
                throw new Exception("Failed to create Work Item");
            }

            if (createdWorkItem.Id != null)
            {
                if (parentId != null)
                {
                    // Create parent-child relation
                    await CreateWorkItemRelationAsync(createdWorkItem.Id.Value, "parent", targetId: parentId, ct: ct);
                }

                if (relatedId != null)
                {
                    await CreateWorkItemRelationAsync(createdWorkItem.Id.Value, "related", targetId: relatedId, ct: ct);
                }
            }

            return createdWorkItem;
        }

        public async Task<WorkItem> CreateWorkItemRelationAsync(int id, string relationType, int? targetId = null, string? targetUrl = null, CancellationToken ct = default)
        {
            // Create generic work item relation(s) based on target ID and/or URL
            if (targetId == null && string.IsNullOrWhiteSpace(targetUrl))
            {
                throw new Exception("To create work item relation, either Target ID or Target URL must be provided.");
            }

            var workItemClient = connection.GetWorkItemClient(ct);

            // Resolve relation type system name/reference
            // ex: Child, Parent, Related, etc map to the appropriate name.
            var relationTypeSystemName = await ResolveRelationTypeSystemName(relationType, ct);

            var patchDocument = new Microsoft.VisualStudio.Services.WebApi.Patch.Json.JsonPatchDocument();

            // Handle target ID
            if (targetId != null)
            {
                var targetWorkItem = await connection.GetWorkItemClient(ct).GetWorkItemAsync(targetId.Value, cancellationToken: ct);

                // Ensure the target work item exists before creating the relation
                if (targetWorkItem == null)
                {
                    throw new Exception($"Work item with ID {targetId} does not exist.");
                }

                // targetWorkItem contains only Id + Url; URL is enough to create relation
                patchDocument.Add(new JsonPatchOperation
                {
                    Operation = Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Add,
                    Path = "/relations/-",
                    Value = new WorkItemRelation
                    {
                        Rel = relationTypeSystemName,
                        Url = targetWorkItem.Url
                    }
                });
            }
            // Handle target URLs (comma-separated)
            else if (!string.IsNullOrWhiteSpace(targetUrl))
            {
                patchDocument.Add(new JsonPatchOperation
                {
                    Operation = Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Add,
                    Path = "/relations/-",
                    Value = new WorkItemRelation
                    {
                        Rel = relationTypeSystemName,
                        Url = targetUrl
                    }
                });
            }

            return await workItemClient.UpdateWorkItemAsync(patchDocument, id, cancellationToken: ct);
        }

        public async Task EnsureReleasePlanAutomationRelationAsync(int releasePlanWorkItemId, int completedReleasePlanWorkItemId, CancellationToken ct)
        {
            const string relatedRelation = "System.LinkTypes.Related";
            var client = connection.GetWorkItemClient(ct);
            var completedPlan = await client.GetWorkItemAsync(completedReleasePlanWorkItemId, cancellationToken: ct);
            var pendingPlan = await client.GetWorkItemAsync(releasePlanWorkItemId, expand: WorkItemExpand.Relations, cancellationToken: ct);

            bool HasRelation(WorkItem plan) => plan.Relations?.Any(relation =>
                relation.Rel == relatedRelation
                && string.Equals(relation.Url, completedPlan.Url, StringComparison.OrdinalIgnoreCase)) == true;

            if (HasRelation(pendingPlan))
            {
                return;
            }

            var patch = new Microsoft.VisualStudio.Services.WebApi.Patch.Json.JsonPatchDocument
            {
                new JsonPatchOperation
                {
                    Operation = Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Add,
                    Path = "/relations/-",
                    Value = new WorkItemRelation
                    {
                        Rel = relatedRelation,
                        Url = completedPlan.Url,
                        Attributes = new Dictionary<string, object>
                        {
                            ["comment"] = "Automatic SDK generation requested after this related release plan completed."
                        }
                    }
                }
            };

            try
            {
                await client.UpdateWorkItemAsync(patch, releasePlanWorkItemId, cancellationToken: ct);
            }
            catch (VssServiceException ex)
            {
                // Concurrent completion callbacks may have already added the same relation.
                pendingPlan = await client.GetWorkItemAsync(releasePlanWorkItemId, expand: WorkItemExpand.Relations, cancellationToken: ct);
                if (!HasRelation(pendingPlan))
                {
                    throw;
                }
                logger.LogInformation(ex, "Release plan {releasePlanWorkItemId} is already related to completed plan {completedReleasePlanWorkItemId}.",
                    releasePlanWorkItemId, completedReleasePlanWorkItemId);
            }
        }

        public async Task RemoveWorkItemRelationAsync(int id, string relationType, int targetId, CancellationToken ct = default)
        {
            var workItemClient = connection.GetWorkItemClient(ct);

            var relationTypeSystemName = await ResolveRelationTypeSystemName(relationType, ct);

            var workItem = await workItemClient.GetWorkItemAsync(id, expand: WorkItemExpand.Relations, cancellationToken: ct);
            var targetWorkItem = await workItemClient.GetWorkItemAsync(targetId, cancellationToken: ct);

            if (workItem == null)
            {
                throw new Exception($"Work item {id} not found.");
            }
            if (targetWorkItem == null)
            {
                throw new Exception($"Target work item {targetId} not found.");
            }
            if (workItem.Relations == null || !workItem.Relations.Any())
            {
                throw new Exception($"Work item {id} has no relations.");
            }

            var targetRelation = workItem.Relations.FirstOrDefault(r =>
                r.Rel.Equals(relationTypeSystemName, StringComparison.OrdinalIgnoreCase) &&
                r.Url.Equals(targetWorkItem.Url, StringComparison.OrdinalIgnoreCase)
            );

            if (targetRelation == null)
            {
                throw new Exception($"Relation of type '{relationType}' to target work item ID {targetId} not found in work item {id}.");
            }

            var patchDocument = new Microsoft.VisualStudio.Services.WebApi.Patch.Json.JsonPatchDocument();
            var relationIndex = workItem.Relations.IndexOf(targetRelation);
            patchDocument.Add(new JsonPatchOperation
            {
                Operation = Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Remove,
                Path = $"/relations/{relationIndex}"
            });
            await workItemClient.UpdateWorkItemAsync(patchDocument, id, cancellationToken: ct);
        }

        private async Task<string> ResolveRelationTypeSystemName(string relationType, CancellationToken ct)
        {
            var relationTypes = await GetCachedRelationTypes(ct);

            // Match service-provided relation type by display name (case-insensitive)
            var match = relationTypes.FirstOrDefault(rt => string.Equals(rt.Name, relationType, StringComparison.OrdinalIgnoreCase));
            if (match != null && match.ReferenceName != null)
            {
                return match.ReferenceName;
            }

            throw new Exception($"Relation Type '{relationType}' is not valid.");
        }

        public static string MapLanguageToId(string language)
        {
            var lang = language.ToLower();
            return lang switch
            {
                ".net" => "Dotnet",
                "csharp" => "Dotnet",
                "js" => "JavaScript",
                "javascript" => "JavaScript",
                "python" => "Python",
                "java" => "Java",
                "go" => "Go",
                _ => language
            };
        }

        public static string MapLanguageIdToName(string language)
        {
            var lang = language.ToLower();
            return lang switch
            {
                "dotnet" => ".NET",
                "csharp" => ".NET",
                ".net" => ".NET",
                "typescript" => "JavaScript",
                "python" => "Python",
                "javascript" => "JavaScript",
                "java" => "Java",
                "go" => "Go",
                _ => language
            };
        }

        public static string GetSdkFieldId(string language, bool isProvisioning = false)
        {
            var sdkLanguage = SdkLanguageHelpers.GetSdkLanguage(language.Trim());
            var languageId = MapLanguageToId(sdkLanguage == SdkLanguage.Unknown ? language : sdkLanguage.ToWorkItemString());
            if (isProvisioning && languageId is not ("Dotnet" or "JavaScript"))
            {
                throw new ArgumentException("Provisioning SDKs are supported only for .NET and JavaScript.", nameof(language));
            }
            return isProvisioning ? $"{languageId}Provisioning" : languageId;
        }

        public static void ValidateProvisioningSdk(string language, bool isProvisioning, bool isManagementPlane)
        {
            _ = GetSdkFieldId(language, isProvisioning);
            if (isProvisioning && !isManagementPlane)
            {
                throw new ArgumentException("Provisioning SDKs are supported only for management-plane release plans.");
            }
        }

        public Task<bool> AddSdkInfoInReleasePlanAsync(int workItemId, string language, string sdkGenerationPipelineUrl, string sdkPullRequestUrl, string generationStatus = "", CancellationToken ct = default) =>
            AddSdkInfoInReleasePlanAsync(workItemId, language, sdkGenerationPipelineUrl, sdkPullRequestUrl, generationStatus, false, ct);

        public async Task<bool> AddSdkInfoInReleasePlanAsync(int workItemId, string language, string sdkGenerationPipelineUrl, string sdkPullRequestUrl, string generationStatus, bool isProvisioning, CancellationToken ct)
        {
            // Adds SDK generation and pull request link in release plan work item.
            try
            {
                if (string.IsNullOrEmpty(language) || workItemId == 0 || (string.IsNullOrEmpty(sdkGenerationPipelineUrl) && string.IsNullOrEmpty(sdkPullRequestUrl)))
                {
                    logger.LogError("Please provide the language, work item ID, and either the SDK generation pipeline URL or the SDK pull request URL to add SDK info to a work item.");
                    return false;
                }

                var workItem = await connection.GetWorkItemClient(ct).GetWorkItemAsync(workItemId, cancellationToken: ct);
                if (workItem == null)
                {
                    throw new Exception($"Work item {workItemId} not found.");
                }

                ValidateProvisioningSdk(language, isProvisioning,
                    workItem.Fields.TryGetValue("Custom.MgmtScope", out var managementScope) && managementScope?.ToString() == "Yes");
                var languageId = GetSdkFieldId(language, isProvisioning);
                var fieldOperations = new List<JsonPatchOperation>();
                if (!string.IsNullOrEmpty(sdkGenerationPipelineUrl))
                {
                    fieldOperations.Add(
                        new JsonPatchOperation
                        {
                            Operation = Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Add,
                            Path = $"/fields/Custom.SDKGenerationPipelineFor{languageId}",
                            Value = sdkGenerationPipelineUrl
                        });
                }
                if (!string.IsNullOrEmpty(generationStatus))
                {
                    fieldOperations.Add(
                        new JsonPatchOperation
                        {
                            Operation = Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Add,
                            Path = $"/fields/Custom.GenerationStatusFor{languageId}",
                            Value = generationStatus
                        });
                }
                if (!string.IsNullOrEmpty(sdkPullRequestUrl))
                {
                    fieldOperations.Add(
                        new JsonPatchOperation
                        {
                            Operation = Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Add,
                            Path = $"/fields/Custom.SDKPullRequestFor{languageId}",
                            Value = sdkPullRequestUrl
                        });
                }
                int maxTryCount = 5, retryCount = 0;

                while (retryCount < maxTryCount)
                {
                    try
                    {
                        // DevOps SDK internally caches the revision number of the work item and throws conflict error if it is outdated.
                        // Work around is to fetch the work item again before updating it.
                        workItem = await connection.GetWorkItemClient(ct).GetWorkItemAsync(workItemId, cancellationToken: ct);
                        if (workItem.Fields.TryGetValue("System.State", out var state)
                            && string.Equals(state?.ToString(), "Finished", StringComparison.OrdinalIgnoreCase))
                        {
                            logger.LogError("SDK generation runs and pull requests cannot be linked to Finished release plan {workItemId}.", workItemId);
                            return false;
                        }
                        if (workItem.Rev is not > 0)
                        {
                            throw new InvalidOperationException($"Work item {workItemId} has no valid revision.");
                        }

                        // Rebuilt per attempt so the state check above and this write use the same revision.
                        var jsonLinkDocument = new Microsoft.VisualStudio.Services.WebApi.Patch.Json.JsonPatchDocument
                        {
                            new JsonPatchOperation
                            {
                                Operation = Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Test,
                                Path = "/rev",
                                Value = workItem.Rev.Value
                            }
                        };
                        jsonLinkDocument.AddRange(fieldOperations);
                        await connection.GetWorkItemClient(ct).UpdateWorkItemAsync(jsonLinkDocument, workItemId, cancellationToken: ct);
                        return true;
                    }
                    catch (Exception ex)
                    {
                        // Retry once if there is a conflict error
                        logger.LogWarning("Conflict error while updating work item {workItemId}, retrying update work item again.", workItemId);
                        retryCount++;
                        if (retryCount == maxTryCount)
                        {
                            throw new Exception($"Failed to update DevOps work item after multiple retries. Error: {ex.Message}");
                        }
                        await Task.Delay(1000 * retryCount, ct); // Exponential backoff
                    }
                }
                return false;
            }
            catch (Exception ex)
            {
                throw new Exception($"Failed to update SDK generation details to work item [{workItemId}]. Error: {ex.Message}");
            }
        }
        private async Task<List<WorkItem>> FetchWorkItemsAsync(string query, CancellationToken ct)
        {
            try
            {
                var workItemClient = connection.GetWorkItemClient(ct);
                var result = await workItemClient.QueryByWiqlAsync(new Wiql { Query = query }, cancellationToken: ct);
                if (result != null && result.WorkItems != null && result.WorkItems.Any())
                {
                    var ids = result.WorkItems.Select(wi => wi.Id).ToList();
                    logger.LogInformation("Fetching work item details: {workItemIds}", string.Join(',', ids));
                    return await workItemClient.GetWorkItemsAsync(ids, expand: WorkItemExpand.All, cancellationToken: ct);
                }
                else
                {
                    logger.LogWarning("No work items found.");
                    return [];
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new Exception($"Failed to get work item. Error: {ex.Message}", ex);
            }
        }

        private async Task<List<int>> FetchWorkItemIdsAsync(string query, CancellationToken ct)
        {
            try
            {
                var workItemClient = connection.GetWorkItemClient(ct);
                var result = await workItemClient.QueryByWiqlAsync(new Wiql { Query = query }, cancellationToken: ct);
                return result?.WorkItems?.Select(workItem => workItem.Id).ToList() ?? [];
            }
            catch (Exception ex)
            {
                throw new Exception($"Failed to get work item IDs. Error: {ex.Message}", ex);
            }
        }

        public async Task<List<WorkItem>> FetchWorkItemsPagedAsync(string query, int top = 100000, int batchSize = 200, WorkItemExpand expand = WorkItemExpand.All, CancellationToken ct = default)
        {
            try
            {
                var workItemClient = connection.GetWorkItemClient(ct);
                var result = await workItemClient.QueryByWiqlAsync(new Wiql { Query = query }, top: top, cancellationToken: ct);
                logger.LogInformation("Work item query result: {result}", result);
                if (result != null && result.WorkItems != null && result.WorkItems.Any())
                {
                    var ids = result.WorkItems.Select(wi => wi.Id).ToList();
                    logger.LogInformation("Work item query returned {workItemIdCount} ids", ids.Count);
                    logger.LogInformation("Fetching work item details: {workItemIds}", string.Join(',', ids));

                    var workItems = new List<WorkItem>();
                    for (int i = 0; i < ids.Count; i += batchSize)
                    {
                        var batchIds = ids.Skip(i).Take(batchSize).ToList();
                        var batch = await workItemClient.GetWorkItemsAsync(batchIds, expand: expand, cancellationToken: ct);
                        workItems.AddRange(batch);
                    }
                    return workItems;
                }
                else
                {
                    logger.LogWarning("No work items found.");
                    return [];
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new Exception($"Failed to get work item. Error: {ex.Message}", ex);
            }
        }

        public static int GetSdkGenerationPipelineDefinitionId(string language, bool isProvisioning = false)
        {
            if (isProvisioning)
            {
                return GetSdkFieldId(language, true) switch
                {
                    "DotnetProvisioning" => 8473,
                    "JavaScriptProvisioning" => 8472,
                    _ => 0
                };
            }
            language = MapLanguageToId(language);
            return language.ToLower() switch
            {
                "python" => 7423,
                "javascript" => 7422,
                "go" => 7426,
                "java" => 7421,
                "dotnet" => 7412,
                _ => 0,
            };
        }

        public static bool IsSDKGenerationSupported(string language)
        {
            language = MapLanguageToId(language);
            return language.ToLower() switch
            {
                "python" => true,
                "dotnet" => true,
                "javascript" => true,
                "java" => true,
                "go" => true,
                _ => false,
            };
        }

        public Task<Build> RunSDKGenerationPipelineAsync(string apiSpecBranchRef, string typespecProjectRoot, string apiVersion, string sdkReleaseType, string language, int workItemId, string sdkRepoBranch = "", string? specCommitSha = null, CancellationToken ct = default) =>
            RunSDKGenerationPipelineAsync(apiSpecBranchRef, typespecProjectRoot, apiVersion, sdkReleaseType, language, workItemId, sdkRepoBranch, specCommitSha, false, ct);

        public async Task<Build> RunSDKGenerationPipelineAsync(string apiSpecBranchRef, string typespecProjectRoot, string apiVersion, string sdkReleaseType, string language, int workItemId, string sdkRepoBranch, string? specCommitSha, bool isProvisioning, CancellationToken ct)
        {
            if (workItemId != 0 || isProvisioning)
            {
                var releasePlan = await GetReleasePlanForWorkItemAsync(workItemId, ct);
                ValidateProvisioningSdk(language, isProvisioning, releasePlan.IsManagementPlane);
                if (string.Equals(releasePlan.Status, "Finished", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("SDK generation is not supported for a Finished release plan.");
                }
            }
            int pipelineDefinitionId = GetSdkGenerationPipelineDefinitionId(language, isProvisioning);
            if (pipelineDefinitionId == 0)
            {
                throw new Exception($"Failed to get SDK generation pipeline for {language}.");
            }

            var isRunningInAzurePipelines = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SYSTEM_TEAMPROJECTID"));
            var templateParams = BuildSdkGenerationTemplateParams(typespecProjectRoot, workItemId, sdkReleaseType, apiVersion, sdkRepoBranch, isRunningInAzurePipelines);

            // SourceVersion selects the immutable input; the ref preserves draft/auto-release classification.
            var build = await QueuePipelineAsync(pipelineDefinitionId, templateParams, apiSpecBranchRef, specCommitSha, ct);
            var pipelineRunUrl = GetPipelineUrl(build.Id);
            logger.LogInformation("Started pipeline run {pipelineRunUrl} to generate SDK.", pipelineRunUrl);
            if (workItemId != 0)
            {
                logger.LogInformation("Adding SDK generation pipeline link to release plan");
                if (!await AddSdkInfoInReleasePlanAsync(workItemId, language, pipelineRunUrl, "", "In progress", isProvisioning, ct))
                {
                    throw new InvalidOperationException($"SDK generation pipeline {pipelineRunUrl} was started, but its release-plan link could not be saved.");
                }
            }

            return build;
        }

        private static Dictionary<string, string> BuildSdkGenerationTemplateParams(string typespecProjectRoot, int workItemId, string sdkReleaseType, string apiVersion, string sdkRepoBranch, bool isRunningInAzurePipelines)
        {
            var templateParams = new Dictionary<string, string>
            {
                 { "ConfigType", "TypeSpec"},
                 { "ConfigPath", $"{typespecProjectRoot}/tspconfig.yaml" },
                 { "CreatePullRequest", "true" },
                 { "ReleasePlanWorkItemId", $"{workItemId}"},
                 { "TriggerSource", "sdk-release" }
            };

            if (!isRunningInAzurePipelines)
            {
                templateParams["SdkReleaseType"] = sdkReleaseType;

                if (!string.IsNullOrEmpty(apiVersion))
                {
                    templateParams["ApiVersion"] = apiVersion;
                }
            }

            if (!string.IsNullOrEmpty(sdkRepoBranch))
            {
                templateParams["SdkRepoBranch"] = sdkRepoBranch;
            }

            return templateParams;
        }

        public Task<Build> RunPipelineAsync(int pipelineDefinitionId, Dictionary<string, string> templateParams, string apiSpecBranchRef = "main", CancellationToken ct = default)
        {
            return QueuePipelineAsync(pipelineDefinitionId, templateParams, apiSpecBranchRef, null, ct);
        }

        private async Task<Build> QueuePipelineAsync(int pipelineDefinitionId, Dictionary<string, string> templateParams, string sourceBranch, string? sourceVersion, CancellationToken ct)
        {
            if (pipelineDefinitionId == 0)
            {
                throw new ArgumentException($"Invalid pipeline definition ID.");
            }

            var buildClient = connection.GetBuildClient(ct);
            var projectClient = connection.GetProjectClient(ct);
            var definition = await buildClient.GetDefinitionAsync(Constants.AZURE_SDK_DEVOPS_INTERNAL_PROJECT, pipelineDefinitionId, cancellationToken: ct);
            var project = await projectClient.GetProject(Constants.AZURE_SDK_DEVOPS_INTERNAL_PROJECT);

            // Queue SDK generation pipeline
            logger.LogInformation("Queueing pipeline {pipelineName}.", definition.Name);
            var build = await buildClient.QueueBuildAsync(new Build()
            {
                Definition = definition,
                Project = project,
                SourceBranch = sourceBranch,
                SourceVersion = sourceVersion,
                TemplateParameters = templateParams
            }, cancellationToken: ct);
            return build;
        }


        public async Task<Build> GetPipelineRunAsync(int buildId, CancellationToken ct)
        {
            var buildClient = connection.GetBuildClient(ct);
            return await buildClient.GetBuildAsync(Constants.AZURE_SDK_DEVOPS_INTERNAL_PROJECT, buildId, cancellationToken: ct);
        }

        /// <summary>
        /// Reads build details (project, status, result) for a single run. When project is
        /// null or empty the build is probed in the public project first and then the internal project, so a bare
        /// build id resolves without the caller knowing which project owns it. Public runs are read anonymously
        /// (no sign-in required); internal runs fall back to the authenticated client.
        /// </summary>
        public async Task<Build> GetBuildDetailsAsync(int buildId, string? project, CancellationToken ct)
        {
            string[] candidates = string.IsNullOrEmpty(project)
                ? [Constants.AZURE_SDK_DEVOPS_PUBLIC_PROJECT, Constants.AZURE_SDK_DEVOPS_INTERNAL_PROJECT]
                : [project];

            foreach (var candidate in candidates)
            {
                try
                {
                    try
                    {
                        return await connection.GetAnonymousBuildClient().GetBuildAsync(candidate, buildId, cancellationToken: ct);
                    }
                    catch (VssException ex) when (ex is not BuildException)
                    {
                        ct.ThrowIfCancellationRequested();
                        return await connection.GetBuildClient(ct).GetBuildAsync(candidate, buildId, cancellationToken: ct);
                    }
                }
                catch (BuildNotFoundException)
                {
                    // The build does not live in this project; try the next candidate.
                }
            }

            throw new BuildNotFoundException(
                $"Build {buildId} was not found in any of the following projects: {string.Join(", ", candidates)}.");
        }

        /// <summary>
        /// Reads the timeline (task and job records) for a build. Public runs are read anonymously
        /// (no sign-in required); internal runs fall back to the authenticated client.
        /// </summary>
        public async Task<Timeline> GetBuildTimelineAsync(string project, int buildId, CancellationToken ct)
        {
            try
            {
                return await connection.GetAnonymousBuildClient().GetBuildTimelineAsync(project, buildId, cancellationToken: ct);
            }
            catch (VssException ex) when (ex is not BuildException)
            {
                ct.ThrowIfCancellationRequested();
                return await connection.GetBuildClient(ct).GetBuildTimelineAsync(project, buildId, cancellationToken: ct);
            }
        }

        /// <summary>
        /// Reads the lines of a single build log. A public run is fetched anonymously; a private or internal run
        /// answers the anonymous request with a redirect to a sign-in page, so it is retried once with a bearer
        /// token.
        /// </summary>
        public async Task<List<string>> GetBuildLogLinesAsync(string project, int buildId, int logId, CancellationToken ct)
        {
            var logUrl = $"{Constants.AZURE_SDK_DEVOPS_BASE_URL}/{project}/_apis/build/builds/{buildId}/logs/{logId}?api-version=7.1";

            using var anonymousResponse = await _noRedirectClient.GetAsync(logUrl, ct);

            string content;
            // Check the auth-challenge statuses before IsSuccessStatusCode: a needs-auth 203 is itself a 2xx,
            // so a success-first check would read the sign-in page as content instead of retrying with a token.
            if (IsAuthException(anonymousResponse.StatusCode))
            {
                var request = new HttpRequestMessage(HttpMethod.Get, logUrl);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.GetToken(ct).Token);
                using var authenticatedResponse = await _noRedirectClient.SendAsync(request, ct);
                if (IsAuthException(authenticatedResponse.StatusCode))
                {
                    var body = await authenticatedResponse.Content.ReadAsStringAsync(ct);
                    throw new HttpRequestException(
                        $"Authenticated request to {logUrl} still returned an authentication status {(int)authenticatedResponse.StatusCode} ({authenticatedResponse.StatusCode}) after a bearer token was supplied; the token may be expired, lack the required scope, or target the wrong tenant: {body}");
                }
                authenticatedResponse.EnsureSuccessStatusCode();
                content = await authenticatedResponse.Content.ReadAsStringAsync(ct);
            }
            else if (anonymousResponse.IsSuccessStatusCode)
            {
                content = await anonymousResponse.Content.ReadAsStringAsync(ct);
            }
            else
            {
                var body = await anonymousResponse.Content.ReadAsStringAsync(ct);
                throw new HttpRequestException(
                    $"Anonymous request to {logUrl} failed with status {(int)anonymousResponse.StatusCode} ({anonymousResponse.StatusCode}): {body}");
            }

            return string.IsNullOrEmpty(content) ? [] : content.Replace("\r\n", "\n").TrimEnd('\n').Split('\n').ToList();
        }

        public Task<string> GetSDKPullRequestFromPipelineRunAsync(int buildId, string language, int workItemId, CancellationToken ct) =>
            GetSDKPullRequestFromPipelineRunAsync(buildId, language, workItemId, false, ct);

        public async Task<string> GetSDKPullRequestFromPipelineRunAsync(int buildId, string language, int workItemId, bool isProvisioning, CancellationToken ct)
        {
            var buildClient = connection.GetBuildClient(ct);
            var timeLine = await buildClient.GetBuildTimelineAsync(Constants.AZURE_SDK_DEVOPS_INTERNAL_PROJECT, buildId, cancellationToken: ct);
            var createPrJob = timeLine.Records.FirstOrDefault(r => r.Name == "Create pull request") ?? null;
            if (createPrJob == null)
            {
                return $"Failed to generate SDK. SDK pull request link is not available for pipeline run, Pipeline link {timeLine.Url}";
            }

            // Get SDK pull request from create pull request job attachment
            if (createPrJob.Result == TaskResult.Succeeded)
            {
                var contentStream = await buildClient.GetAttachmentAsync(Constants.AZURE_SDK_DEVOPS_INTERNAL_PROJECT, buildId, timeLine.Id, createPrJob.Id, "Distributedtask.Core.Summary", "Pull Request Created", cancellationToken: ct);
                if (contentStream != null)
                {
                    var content = new StreamReader(contentStream);
                    var pullRequestUrl = ParseSDKPullRequestUrl(content.ReadToEnd());
                    if (workItemId != 0)
                    {
                        logger.LogInformation("Adding SDK pull request to release plan");
                        if (!await AddSdkInfoInReleasePlanAsync(workItemId, language, GetPipelineUrl(buildId), pullRequestUrl.FullUrl, "Completed", isProvisioning, ct))
                        {
                            throw new InvalidOperationException($"SDK pull request {pullRequestUrl.FullUrl} was generated, but its release-plan link could not be saved.");
                        }
                    }
                    return pullRequestUrl.FullUrl;
                }
            }

            // Check if there is any warning related to Generate SDK or create pr jobs. Ignore all 1ES jobs to avoid showing irrelevant warning.
            StringBuilder sb = new($"Failed to generate SDK pull request for {language}.");
            foreach (var job in timeLine.Records.Where(t => !t.Name.Contains("1ES")))
            {
                if (job.Issues.Count > 0)
                {
                    job.Issues.ForEach(issue => sb.AppendLine(issue.Message));
                }
            }
            return sb.ToString();
        }

        public static string GetPipelineUrl(int buildId)
        {
            return $"{Constants.AZURE_SDK_DEVOPS_BASE_URL}/internal/_build/results?buildId={buildId}";
        }

        public static ParsedSdkPullRequest ParseSDKPullRequestUrl(string sdkGenerationSummary)
        {
            Regex regex = new Regex("https:\\/\\/github.com\\/([Aa]zure)\\/(azure-sdk-for-[a-z]+)\\/pull\\/([0-9]+)");
            var match = regex.Match(sdkGenerationSummary);
            if (match.Success)
            {
                return new ParsedSdkPullRequest
                {
                    RepoOwner = match.Groups[1].Value,
                    RepoName = match.Groups[2].Value,
                    PrNumber = int.Parse(match.Groups[3].Value),
                    FullUrl = match.Value
                };
            }
            return new ParsedSdkPullRequest();
        }

        /// <summary>
        /// Add the list of SDK languages to release plan. Release plan uses this language list to track SDK release.
        /// </summary>
        /// <param name="workItemId"></param>
        /// <param name="sdkLanguages"></param>
        /// <returns>bool</returns>
        /// <exception cref="ArgumentException"></exception>
        /// <exception cref="Exception"></exception>
        public async Task<bool> UpdateReleasePlanSDKDetailsAsync(int workItemId, List<SDKInfo> sdkLanguages, CancellationToken ct)
        {
            // Adds SDK languages in release plan work item.
            try
            {
                if (workItemId == 0 || sdkLanguages == null || sdkLanguages.Count == 0)
                {
                    throw new ArgumentException("Please provide the work item ID and a list of languages to add SDK info to a work item.");
                }

                HashSet<string> languageNames = [.. sdkLanguages.Select(s => s.Language)];
                var releasePlan = await GetReleasePlanForWorkItemAsync(workItemId, ct);
                foreach (var sdk in sdkLanguages)
                {
                    ValidateProvisioningSdk(sdk.Language, sdk.IsProvisioning, releasePlan.IsManagementPlane);
                }
                if (sdkLanguages.GroupBy(sdk => GetSdkFieldId(sdk.Language, sdk.IsProvisioning)).Any(group => group.Count() > 1))
                {
                    throw new ArgumentException("Only one package per language and provisioning flag is supported.");
                }
                if (releasePlan?.SDKInfo != null)
                {
                    languageNames.UnionWith(releasePlan.SDKInfo.Select(s => s.Language));
                }

                var languages = string.Join(",", languageNames);
                logger.LogInformation("Selected languages to generate SDK: {Languages}", languages);
                var jsonLinkDocument = new Microsoft.VisualStudio.Services.WebApi.Patch.Json.JsonPatchDocument
                {
                    new JsonPatchOperation
                    {
                        Operation = Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Add,
                        Path = "/fields/Custom.SDKLanguages",
                        Value = languages
                    }
                };

                foreach (var sdk in sdkLanguages)
                {
                    // Add package name in release plan for each language
                    if (!string.IsNullOrEmpty(sdk.Language) && !string.IsNullOrEmpty(sdk.PackageName))
                    {
                        jsonLinkDocument.Add(
                            new JsonPatchOperation
                            {
                                Operation = Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Add,
                                Path = $"/fields/Custom.{GetSdkFieldId(sdk.Language, sdk.IsProvisioning)}PackageName",
                                Value = sdk.PackageName
                            }
                        );

                        // A package name is now detected for this language, so only reset the exclusion
                        // status if it was previously auto-set to MissingEmitterConfig. This avoids leaving a
                        // language marked as missing emitter config when the TypeSpec parser did not detect a
                        // package name in an earlier run, while preserving intentional exclusions
                        // (e.g. Requested/Approved).
                        var normalizedLanguage = MapLanguageIdToName(GetSdkFieldId(sdk.Language));
                        var currentExclusionStatus = releasePlan?.SDKInfo?
                            .SingleOrDefault(s => s.IsProvisioning == sdk.IsProvisioning && string.Equals(s.Language, normalizedLanguage, StringComparison.OrdinalIgnoreCase))?
                            .ReleaseExclusionStatus;
                        if (string.Equals(currentExclusionStatus, MISSING_EMITTER_CONFIG, StringComparison.OrdinalIgnoreCase))
                        {
                            // Reset exclusion status as not applicable
                            jsonLinkDocument.Add(
                                new JsonPatchOperation
                                {
                                    Operation = Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Add,
                                    Path = $"/fields/Custom.ReleaseExclusionStatusFor{GetSdkFieldId(sdk.Language, sdk.IsProvisioning)}",
                                    Value = NOT_APPLICABLE
                                }
                            );
                        }
                    }
                }
                await connection.GetWorkItemClient(ct).UpdateWorkItemAsync(jsonLinkDocument, workItemId, cancellationToken: ct);
                logger.LogInformation("Updated SDK languages to work item {WorkItemId}.", workItemId);
                return true;
            }
            catch (Exception ex)
            {
                throw new Exception($"Failed to update SDK languages to work item [{workItemId}]. Error: {ex.Message}");
            }
        }

        /// <summary>
        /// Update API specification pull request status in the release plan. Release planner uses this status to mark
        /// API readiness as completed when API specification pull request is approved.
        /// </summary>
        /// <param name="workItemId"></param>
        /// <param name="status"></param>
        /// <returns>bool</returns>
        /// <exception cref="ArgumentException"></exception>
        /// <exception cref="Exception"></exception>
        public async Task<bool> UpdateApiSpecStatusAsync(int workItemId, string status, CancellationToken ct)
        {
            // Update API spec work item status in release plan
            try
            {
                var workItem = await connection.GetWorkItemClient(ct).GetWorkItemAsync(workItemId, cancellationToken: ct);
                if (workItem == null)
                {
                    throw new ArgumentException($"release plan work item with id {workItemId} not found.");
                }

                if (string.IsNullOrEmpty(status))
                {
                    throw new ArgumentException("Please provide a status to update the work item.");
                }
                var jsonLinkDocument = new Microsoft.VisualStudio.Services.WebApi.Patch.Json.JsonPatchDocument()
                {
                    new JsonPatchOperation
                    {
                        Operation = Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Add,
                        Path = "/fields/Custom.APISpecApprovalStatus",
                        Value = status
                    }
                };
                await connection.GetWorkItemClient(ct).UpdateWorkItemAsync(jsonLinkDocument, workItemId, cancellationToken: ct);
                return true;
            }
            catch (Exception ex)
            {
                throw new Exception($"Failed to update API spec status to work item [{workItemId}]. Error: {ex.Message}");
            }
        }

        /// <summary>
        /// Get API spec work item for a given release plan work item.
        /// </summary>
        private async Task<WorkItem> GetApiSpecWorkItemAsync(int releasePlanWorkItemId, CancellationToken ct)
        {
            var releasePlanWorkItem = await connection.GetWorkItemClient(ct).GetWorkItemAsync(releasePlanWorkItemId, expand: WorkItemExpand.All, cancellationToken: ct);
            if (releasePlanWorkItem?.Id == null)
            {
                throw new InvalidOperationException($"Work item {releasePlanWorkItemId} not found.");
            }
            return await GetApiSpecWorkItemAsync(releasePlanWorkItem, ct);
        }

        private async Task<WorkItem> GetApiSpecWorkItemAsync(WorkItem releasePlanWorkItem, CancellationToken ct)
        {
            var releasePlanWorkItemId = releasePlanWorkItem.Id!.Value;
            if (releasePlanWorkItem.Relations == null || !releasePlanWorkItem.Relations.Any(r => r.Rel.Equals("System.LinkTypes.Hierarchy-Forward")))
            {
                throw new InvalidOperationException("Release plan work item does not have any child work item");
            }

            //Find API spec work item
            foreach (var relation in releasePlanWorkItem.Relations.Where(r => r.Rel.Equals("System.LinkTypes.Hierarchy-Forward")))
            {
                // Get parent work item and make sure it is release plan work item
                var childWorkItemId = int.Parse(relation.Url.Split('/').Last());
                var childWorkItem = await connection.GetWorkItemClient(ct).GetWorkItemAsync(childWorkItemId, cancellationToken: ct);
                if (childWorkItem == null || !childWorkItem.Fields.TryGetValue("System.WorkItemType", out Object? workItemType))
                {
                    continue;
                }
                if (workItemType.Equals("API Spec"))
                {
                    return childWorkItem;
                }
            }
            throw new InvalidOperationException($"API spec work item not found for release plan work item {releasePlanWorkItemId}.");
        }

        /// <summary>
        /// Update the active spec pull request link in API spec work item.
        /// </summary>
        /// <param name="releasePlanWorkItemId"></param>
        /// <param name="specPullRequest"></param>
        /// <returns>bool</returns>
        /// <exception cref="ArgumentException"></exception>
        /// <exception cref="Exception"></exception>
        public async Task<bool> UpdateSpecPullRequestAsync(int releasePlanWorkItemId, string specPullRequest, CancellationToken ct)
        {
            // Update Active spec PR and add link to spec pr list
            try
            {
                if (releasePlanWorkItemId == 0 || string.IsNullOrEmpty(specPullRequest))
                {
                    throw new ArgumentException("Please provide the work item ID and a spec pull request URL to update the work item.");
                }

                // Find API spec work item
                var apiSpecWorkItem = await GetApiSpecWorkItemAsync(releasePlanWorkItemId, ct);
                int apiSpecWorkItemId = apiSpecWorkItem.Id ?? 0;
                if (apiSpecWorkItemId == 0)
                {
                    throw new Exception($"API spec work item not found for release plan work item {releasePlanWorkItemId}.");
                }

                // Get current REST API review links and append new spec pull request link
                var currentLinks = apiSpecWorkItem.Fields.TryGetValue("Custom.RESTAPIReviews", out Object? value) ? value?.ToString() ?? string.Empty : string.Empty;
                StringBuilder sb = new StringBuilder(currentLinks);
                if (sb.Length > 0)
                {
                    sb.Append("<br>");
                }
                sb.Append($"<a href=\"{specPullRequest}\">{specPullRequest}</a>");

                // Create DevOps patch document
                var jsonLinkDocument = new Microsoft.VisualStudio.Services.WebApi.Patch.Json.JsonPatchDocument()
                {
                    new JsonPatchOperation
                    {
                        Operation = Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Add,
                        Path = "/fields/Custom.ActiveSpecPullRequestUrl",
                        Value = specPullRequest
                    },
                    new JsonPatchOperation
                    {
                        Operation = Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Add,
                        Path = "/fields/Custom.RESTAPIReviews",
                        Value = sb.ToString()
                    }
                };
                await connection.GetWorkItemClient(ct).UpdateWorkItemAsync(jsonLinkDocument, apiSpecWorkItemId, cancellationToken: ct);

                // Linking a spec does not request or start SDK generation, so do not mark it Pending or In progress.
                // Preserve recorded in-progress runs; the generation tool checks their live status before retrying.
                var releasePlanWorkItem = await connection.GetWorkItemClient(ct).GetWorkItemAsync(releasePlanWorkItemId, cancellationToken: ct);
                var releasePlanUpdateDocument = new Microsoft.VisualStudio.Services.WebApi.Patch.Json.JsonPatchDocument();
                var sdkFieldIds = SUPPORTED_SDK_LANGUAGES.Concat(
                    SUPPORTED_PROVISIONING_SDK_LANGUAGES
                        .Select(language => GetSdkFieldId(language, isProvisioning: true))
                        .Where(language => releasePlanWorkItem.Fields.TryGetValue($"Custom.{language}PackageName", out var packageName)
                            && !string.IsNullOrWhiteSpace(packageName?.ToString())));
                foreach (var lang in sdkFieldIds)
                {
                    releasePlanWorkItem.Fields.TryGetValue($"Custom.GenerationStatusFor{lang}", out var generationStatus);
                    releasePlanWorkItem.Fields.TryGetValue($"Custom.SDKGenerationPipelineFor{lang}", out var pipelineUrl);
                    if (string.Equals(generationStatus?.ToString(), "In progress", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(pipelineUrl?.ToString()))
                    {
                        continue;
                    }

                    releasePlanUpdateDocument.Add(
                        new JsonPatchOperation
                        {
                            Operation = Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Add,
                            Path = $"/fields/Custom.GenerationStatusFor{lang}",
                            Value = "Not applicable"
                        }
                    );
                }
                if (releasePlanUpdateDocument.Count > 0)
                {
                    await connection.GetWorkItemClient(ct).UpdateWorkItemAsync(releasePlanUpdateDocument, releasePlanWorkItemId, cancellationToken: ct);
                }

                return true;
            }
            catch (Exception ex)
            {
                throw new Exception($"Failed to update spec pull request to release plan [{releasePlanWorkItemId}]. Error: {ex.Message}");
            }
        }

        public async Task<bool> UpdateApiSpecVersionAsync(int releasePlanWorkItemId, string apiVersion, CancellationToken ct)
        {
            try
            {
                if (releasePlanWorkItemId == 0 || string.IsNullOrEmpty(apiVersion))
                {
                    throw new ArgumentException("Please provide the work item ID and an API version to update.");
                }

                var apiSpecWorkItem = await GetApiSpecWorkItemAsync(releasePlanWorkItemId, ct);
                int apiSpecWorkItemId = apiSpecWorkItem.Id ?? 0;
                if (apiSpecWorkItemId == 0)
                {
                    throw new Exception($"API spec work item not found for release plan work item {releasePlanWorkItemId}.");
                }

                var jsonDocument = new Microsoft.VisualStudio.Services.WebApi.Patch.Json.JsonPatchDocument()
                {
                    new JsonPatchOperation
                    {
                        Operation = Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Add,
                        Path = "/fields/Custom.APISpecversion",
                        Value = apiVersion
                    }
                };

                await connection.GetWorkItemClient(ct).UpdateWorkItemAsync(jsonDocument, apiSpecWorkItemId, cancellationToken: ct);
                logger.LogInformation("Updated API spec version to {apiVersion} for release plan work item {releasePlanWorkItemId}", apiVersion, releasePlanWorkItemId);
                return true;
            }
            catch (Exception ex)
            {
                throw new Exception($"Failed to update API spec version for release plan [{releasePlanWorkItemId}]. Error: {ex.Message}");
            }
        }

        /// <summary>
        /// Link namespace approval issue to release plan work item.
        /// </summary>
        /// <param name="releasePlanWorkItemId"></param>
        /// <param name="url"></param>
        /// <returns></returns>
        /// <exception cref="ArgumentException"></exception>
        /// <exception cref="Exception"></exception>
        public async Task<bool> LinkNamespaceApprovalIssueAsync(int releasePlanWorkItemId, string url, CancellationToken ct)
        {
            // Link namespace approval issue to release plan work item
            try
            {
                if (string.IsNullOrEmpty(url))
                {
                    throw new ArgumentException("Please provide the URL of the namespace approval issue to link.");
                }
                var jsonLinkDocument = new Microsoft.VisualStudio.Services.WebApi.Patch.Json.JsonPatchDocument()
                {
                    new JsonPatchOperation
                    {
                        Operation = Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Add,
                        Path = "/fields/Custom.NamespaceApprovalIssue",
                        Value = url
                    }
                };
                await connection.GetWorkItemClient(ct).UpdateWorkItemAsync(jsonLinkDocument, releasePlanWorkItemId, cancellationToken: ct);
                return true;
            }
            catch (Exception ex)
            {
                throw new Exception($"Failed to link namespace approval issue. Error: {ex.Message}");
            }
        }

        /// <summary>
        /// Get package work item for a given package name and language.
        /// If package version is given, then it will find the package work item for that version.
        /// If package version is empty, then it will find the latest package work item for that package name and language.
        /// </summary>
        public async Task<PackageWorkitemResponse> GetPackageWorkItemAsync(string packageName, string language, string packageVersion = "", CancellationToken ct = default)
        {
            language = MapLanguageIdToName(language);
            if (packageName.Contains(' ') || packageName.Contains('\'') || packageName.Contains('"') || language.Contains(' ') || language.Contains('\'') || language.Contains('"') || packageVersion.Contains(' ') || packageVersion.Contains('\'') || packageVersion.Contains('"'))
            {
                throw new ArgumentException("Invalid data in one of the parameters.");
            }

            var query = $"SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = '{Constants.AZURE_SDK_DEVOPS_RELEASE_PROJECT}' AND [Custom.Package] = '{packageName}' AND [Custom.Language] = '{language}' AND [System.WorkItemType] = 'Package' AND [System.State] NOT IN ('Closed','Duplicate','Abandoned') AND [System.Tags] NOT CONTAINS '{RELEASE_PLANNER_APP_TEST}'";
            if (!string.IsNullOrEmpty(packageVersion))
            {
                query += $" AND [Custom.PackageVersion] = '{packageVersion}'";
            }
            query += "  ORDER BY [System.Id] DESC"; // Order by package work item to find the most recently created
            logger.LogInformation("Fetching package work item with package name {packageName}, package version {packageVersion} and language {language}.", packageName, packageVersion, language);

            var packageWorkItems = await FetchWorkItemsAsync(query, ct);
            if (packageWorkItems.Count == 0)
            {
                return null;
            }
            return MapPackageWorkItemToModel(packageWorkItems[0]); // Return the first package work item
        }

        public async Task<List<int>> FindPackageWorkItemIdsAsync(string packageName, string language, string packageVersionMajorMinor, CancellationToken ct = default)
        {
            language = MapLanguageIdToName(language);
            if (packageName.Contains(' ') || packageName.Contains('\'') || packageName.Contains('"') || language.Contains(' ') || language.Contains('\'') || language.Contains('"') || packageVersionMajorMinor.Contains(' ') || packageVersionMajorMinor.Contains('\'') || packageVersionMajorMinor.Contains('"'))
            {
                throw new ArgumentException("Invalid data in one of the parameters.");
            }

            var languageLower = language.ToLower();
            var languageCondition = languageLower == language ? $"[Custom.Language] = '{language}'" : $"[Custom.Language] IN ('{language}', '{languageLower}')";
            var query = $"SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = '{Constants.AZURE_SDK_DEVOPS_RELEASE_PROJECT}' AND [System.WorkItemType] = 'Package' AND [Custom.Package] = '{packageName}' AND [Custom.PackageVersionMajorMinor] = '{packageVersionMajorMinor}' AND {languageCondition} AND [System.State] NOT IN ('Closed','Duplicate','Abandoned') AND [System.Tags] NOT CONTAINS '{RELEASE_PLANNER_APP_TEST}'";
            logger.LogDebug("Executing package work item ID lookup query: {query}", query);

            return await FetchWorkItemIdsAsync(query, ct);
        }

        // /// <summary>
        // /// List package work items for a language that at least partially matches the given package name.
        // /// </summary>
        public async Task<List<PackageWorkitemResponse>> ListPartialPackageWorkItemAsync(string packageName, string language, CancellationToken ct)
        {
            language = MapLanguageIdToName(language);
            if (packageName.Contains(' ') || packageName.Contains('\'') || packageName.Contains('"') || language.Contains(' ') || language.Contains('\'') || language.Contains('"'))
            {
                throw new ArgumentException("Invalid data in one of the parameters.");
            }

            var languageLower = language.ToLower();
            var languageCondition = languageLower == language ? $"[Custom.Language] = '{language}'" : $"[Custom.Language] IN ('{language}', '{languageLower}')";
            var query = $"SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = '{Constants.AZURE_SDK_DEVOPS_RELEASE_PROJECT}' AND [Custom.Package] CONTAINS '{packageName}' AND {languageCondition} AND [System.WorkItemType] = 'Package' AND [System.State] NOT IN ('Closed','Duplicate','Abandoned') AND [System.Tags] NOT CONTAINS '{RELEASE_PLANNER_APP_TEST}'";
            query += "  ORDER BY [System.Id] DESC"; // Order by package work item to find the most recently created

            logger.LogInformation("Fetching package work item with package name {packageName} and language {language}.", packageName, language);
            var packageWorkItems = await FetchWorkItemsAsync(query, ct);
            return packageWorkItems.Select(workItem => MapPackageWorkItemToModel(workItem)).ToList();
        }

        public static PackageWorkitemResponse MapPackageWorkItemToModel(WorkItem workItem)
        {
            if (workItem == null)
            {
                throw new ArgumentNullException(nameof(workItem), "Work item cannot be null.");
            }
            PackageWorkitemResponse packageModel = new()
            {
                Id = workItem.Id,
                Rev = workItem.Rev,
                Url = workItem.Url,
                Fields = workItem.Fields?.ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
                Relations = workItem.Relations,
                PackageName = GetWorkItemValue(workItem, "Custom.Package"),
                Version = GetWorkItemValue(workItem, "Custom.PackageVersion"),
                WorkItemId = workItem.Id ?? 0,
                WorkItemUrl = workItem.Url,
                State = GetWorkItemValue(workItem, "System.State"),
                DisplayName = GetWorkItemValue(workItem, "Custom.PackageDisplayName"),
                PackageRepoPath = GetWorkItemValue(workItem, "Custom.PackageRepoPath"),
                changeLogStatus = GetWorkItemValue(workItem, "Custom.ChangeLogStatus"),
                ChangeLogValidationDetails = GetWorkItemValue(workItem, "Custom.ChangeLogValidationDetails"),
                APIViewStatus = GetWorkItemValue(workItem, "Custom.APIReviewStatus"),
                ApiViewValidationDetails = GetWorkItemValue(workItem, "Custom.APIReviewStatusDetails"),
                PendingApiReviews = GetWorkItemValue(workItem, "Custom.PendingAPIReviews"),
                PackageNameStatus = GetWorkItemValue(workItem, "Custom.PackageNameApprovalStatus"),
                PackageNameApprovalDetails = GetWorkItemValue(workItem, "Custom.PackageNameApprovalDetails"),
                TypeSpecProject = GetWorkItemValue(workItem, "Custom.SpecProjectPath"),
                PipelineDefinitionUrl = GetWorkItemValue(workItem, "Custom.PipelineDefinition"),
                LatestPipelineRun = GetWorkItemValue(workItem, "Custom.LatestPipelineRun")
            };
            packageModel.SetLanguage(GetWorkItemValue(workItem, "Custom.Language"));
            packageModel.SetPackageType(GetWorkItemValue(workItem, "Custom.PackageType"));
            var plannedPackages = GetWorkItemValue(workItem, "Custom.PlannedPackages");
            packageModel.PlannedReleases = ParseHtmlPackageData(plannedPackages);
            var releasedPackages = GetWorkItemValue(workItem, "Custom.ShippedPackages");
            packageModel.ReleasedVersions = ParseHtmlPackageData(releasedPackages);
            return packageModel;
        }
        private static string GetWorkItemValue(WorkItem workItem, string fieldName)
        {
            if (workItem.Fields.TryGetValue(fieldName, out object? value))
            {
                return value?.ToString() ?? string.Empty;
            }
            return string.Empty;
        }

        private static List<SDKReleaseInfo> ParseHtmlPackageData(string packageData)
        {
            List<SDKReleaseInfo> sdkReleaseInfo = [];
            var matches = SdkReleaseDetailsRegex().Matches(packageData);
            foreach (Match m in matches)
            {
                sdkReleaseInfo.Add(new SDKReleaseInfo
                {
                    ReleaseType = m.Groups[1].Value.Trim(),
                    Version = m.Groups[2].Value.Trim(),
                    ReleaseDate = m.Groups[3].Value.Trim()
                });
            }
            return sdkReleaseInfo;
        }

        public async Task<Dictionary<string, List<string>>> GetPipelineLlmArtifacts(string project, int buildId, CancellationToken ct)
        {
            var result = new Dictionary<string, List<string>>();

            var artifactsUrl = $"{Constants.AZURE_SDK_DEVOPS_BASE_URL}/{project}/_apis/build/builds/{buildId}/artifacts?api-version=7.1-preview.5";

            // Read the artifact list anonymously; a private/internal build's anonymous read fails (its sign-in
            // redirect surfaces as a non-success status because redirects are disabled), so it is retried with a
            // bearer token that is then reused for the content downloads below.
            using var anonymousResponse = await _noRedirectClient.GetAsync(artifactsUrl, ct);

            string artifactsJson;
            string? bearerToken = null;
            // Check the auth-challenge statuses before IsSuccessStatusCode: a needs-auth 203 is itself a 2xx,
            // so a success-first check would read the sign-in page as content instead of retrying with a token.
            if (IsAuthException(anonymousResponse.StatusCode))
            {
                bearerToken = connection.GetToken(ct).Token;
                var request = new HttpRequestMessage(HttpMethod.Get, artifactsUrl);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
                using var authenticatedResponse = await _noRedirectClient.SendAsync(request, ct);
                if (IsAuthException(authenticatedResponse.StatusCode))
                {
                    var body = await authenticatedResponse.Content.ReadAsStringAsync(ct);
                    throw new HttpRequestException(
                        $"Authenticated request to {artifactsUrl} still returned an authentication status {(int)authenticatedResponse.StatusCode} ({authenticatedResponse.StatusCode}) after a bearer token was supplied; the token may be expired, lack the required scope, or target the wrong tenant: {body}");
                }
                authenticatedResponse.EnsureSuccessStatusCode();
                artifactsJson = await authenticatedResponse.Content.ReadAsStringAsync(ct);
            }
            else if (anonymousResponse.IsSuccessStatusCode)
            {
                artifactsJson = await anonymousResponse.Content.ReadAsStringAsync(ct);
            }
            else
            {
                var body = await anonymousResponse.Content.ReadAsStringAsync(ct);
                throw new HttpRequestException(
                    $"Anonymous request to {artifactsUrl} failed with status {(int)anonymousResponse.StatusCode} ({anonymousResponse.StatusCode}): {body}");
            }

            // Given an artifact name like "LLM Artifacts - Ubuntu2404_NET80_PackageRef_Debug - 1"
            // where '1' == the job attempt number, only keep artifacts from the most recent attempt.
            using var doc = JsonDocument.Parse(artifactsJson);
            var llmArtifacts = doc.RootElement.GetProperty("value").EnumerateArray()
                .Select(a => (
                    Name: a.GetProperty("name").GetString() ?? string.Empty,
                    DownloadUrl: a.TryGetProperty("resource", out var resource) && resource.TryGetProperty("downloadUrl", out var url)
                        ? url.GetString()
                        : null))
                .Where(a => a.Name.StartsWith("LLM Artifacts", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(a.DownloadUrl))
                .ToList();
            if (llmArtifacts.Count == 0)
            {
                return result;
            }
            var mostRecentJobAttempt = llmArtifacts.Max(a => ParseLlmArtifactJobAttempt(a.Name));
            if (mostRecentJobAttempt == 0)
            {
                // No artifact has a parseable job-attempt suffix; skip rather than treating attempt 0 as newest.
                return result;
            }
            var mostRecentJobAttempts = llmArtifacts.Where(a => ParseLlmArtifactJobAttempt(a.Name) == mostRecentJobAttempt).ToList();

            var tempDir = await PrepareArtifactTempDirAsync(buildId, ct);
            var seenFiles = new HashSet<string>();
            foreach (var artifact in mostRecentJobAttempts)
            {
                logger.LogDebug("Downloading artifact '{artifactName}' to '{tempDir}'", artifact.Name, tempDir);

                var request = new HttpRequestMessage(HttpMethod.Get, artifact.DownloadUrl!);
                if (!string.IsNullOrEmpty(bearerToken))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
                }

                var zipPath = Path.Combine(tempDir, "artifact.zip");
                using (var response = await _downloadClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct))
                {
                    response.EnsureSuccessStatusCode();
                    using var stream = await response.Content.ReadAsStreamAsync(ct);
                    using var fileStream = File.Create(zipPath);
                    await stream.CopyToAsync(fileStream, ct);
                }

                await ExtractArtifactZipAsync(zipPath, tempDir, artifact.Name, seenFiles, result, ct);
            }

            return result;
        }

        private static async Task<string> PrepareArtifactTempDirAsync(int buildId, CancellationToken ct)
        {
            var tempDir = Path.Combine(Path.GetTempPath(), buildId.ToString());
            if (Directory.Exists(tempDir))
            {
                await Task.Factory.StartNew(() => Directory.Delete(tempDir, true), ct);
            }
            Directory.CreateDirectory(tempDir);
            return tempDir;
        }

        private static async Task ExtractArtifactZipAsync(string zipPath, string tempDir, string artifactName, HashSet<string> seenFiles, Dictionary<string, List<string>> result, CancellationToken ct)
        {
            await Task.Factory.StartNew(() =>
            {
                System.IO.Compression.ZipFile.ExtractToDirectory(zipPath, tempDir, overwriteFiles: true);
                File.Delete(zipPath);
            }, ct);

            var files = Directory.GetFiles(tempDir, "*", SearchOption.AllDirectories).ToList();
            var newFiles = files.Where(f => !seenFiles.Contains(f)).ToList();
            seenFiles.UnionWith(newFiles);

            // Given an artifact name like "LLM Artifacts - Ubuntu2404_NET80_PackageRef_Debug - 1"
            // create a key/platform name like "Ubuntu2404_NET80_PackageRef_Debug"
            var parts = artifactName.Split(" - ", StringSplitOptions.RemoveEmptyEntries);
            var testPlatform = string.Join(" - ", parts[1..^1]);
            result[testPlatform] = newFiles;
        }

        private static int ParseLlmArtifactJobAttempt(string artifactName)
        {
            // Artifact names look like "LLM Artifacts - <platform> - <jobAttempt>"; split on the same " - "
            // delimiter used to extract the platform name so the trailing job-attempt number is isolated.
            var jobAttempt = artifactName.Split(" - ", StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
            return int.TryParse(jobAttempt, out var attempt) ? attempt : 0;
        }

        public async Task<WorkItem> UpdateWorkItemAsync(int workItemId, Dictionary<string, string> fields, CancellationToken ct)
        {
            return await UpdateWorkItemAsync(workItemId, fields, new Dictionary<string, string>(), ct);
        }

        public async Task<WorkItem> UpdateWorkItemAsync(int workItemId, Dictionary<string, string> fields, int expectedRevision, CancellationToken ct)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(expectedRevision);
            return await UpdateWorkItemCoreAsync(workItemId, fields, new Dictionary<string, string>(), expectedRevision, ct);
        }

        public async Task<WorkItem> UpdateWorkItemAsync(int workItemId, Dictionary<string, string> fields, Dictionary<string, string> multilineFieldFormats, CancellationToken ct)
        {
            return await UpdateWorkItemCoreAsync(workItemId, fields, multilineFieldFormats, expectedRevision: null, ct);
        }

        private async Task<WorkItem> UpdateWorkItemCoreAsync(int workItemId, Dictionary<string, string> fields,
            Dictionary<string, string> multilineFieldFormats, int? expectedRevision, CancellationToken ct)
        {
            var jsonLinkDocument = new Microsoft.VisualStudio.Services.WebApi.Patch.Json.JsonPatchDocument();
            if (expectedRevision.HasValue)
            {
                // ADO evaluates this test atomically with the field updates. Never refresh/retry an
                // automatic abandonment here: a new revision requires re-evaluating the release policy.
                jsonLinkDocument.Add(new JsonPatchOperation
                {
                    Operation = Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Test,
                    Path = "/rev",
                    Value = expectedRevision.Value
                });
            }
            foreach (var item in fields)
            {
                logger.LogDebug("Updating field {field} to {value}", item.Key, item.Value);
                jsonLinkDocument.Add(
                    new JsonPatchOperation
                    {
                        Operation = Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Add,
                        Path = $"/fields/{item.Key}",
                        Value = item.Value
                    }
                );
            }

            if (multilineFieldFormats.Count > 0)
            {
                foreach (var item in multilineFieldFormats)
                {
                    logger.LogDebug("Updating multiline field format {field} to {format}", item.Key, item.Value);
                    jsonLinkDocument.Add(
                        new JsonPatchOperation
                        {
                            Operation = Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Add,
                            Path = $"/multilineFieldsFormat/{item.Key}",
                            Value = item.Value
                        }
                    );
                }
            }

            var workItem = await connection.GetWorkItemClient(ct).UpdateWorkItemAsync(jsonLinkDocument, workItemId, cancellationToken: ct);
            logger.LogDebug("Updated work item {workItemId}", workItem.Id);
            return workItem;
        }

        private async Task<WorkItem> FindOrCreateServiceParent(string serviceName, bool ignoreReleasePlannerTests = true, string? tag = null, CancellationToken ct = default)
        {
            var serviceParent = await FindServiceWorkItem(serviceName, ignoreReleasePlannerTests, tag, ct: ct);
            if (serviceParent != null)
            {
                logger.LogDebug("Found existing service work item [{workItemId}]", serviceParent.Id);
                return serviceParent;
            }

            var serviceWorkItem = new EpicWorkItem
            {
                ServiceName = serviceName,
                EpicType = "Service"
            };

            if (!string.IsNullOrEmpty(tag))
            {
                serviceWorkItem.Tag = tag;
            }

            var workItem = await CreateWorkItemAsync(serviceWorkItem, "Epic", serviceName, ct: ct);

            logger.LogInformation("[{workItemId}] - Created service work item for {serviceName}", workItem.Id, serviceName);
            return workItem;
        }

        private async Task<WorkItem?> FindEpicWorkItem(string serviceName, string? packageDisplayName = null, bool ignoreReleasePlannerTests = true, string? tag = null, CancellationToken ct = default)
        {
            var serviceCondition = new StringBuilder();

            if (!string.IsNullOrEmpty(serviceName))
            {
                serviceCondition.Append($"[Custom.ServiceName] = '{serviceName}'");

                if (!string.IsNullOrEmpty(packageDisplayName))
                {
                    serviceCondition.Append($" AND [Custom.PackageDisplayName] = '{packageDisplayName}'");
                }
                else
                {
                    serviceCondition.Append(" AND [Custom.PackageDisplayName] = ''");
                }
            }
            else
            {
                serviceCondition.Append("[Custom.ServiceName] <> ''");
            }

            if (!string.IsNullOrEmpty(tag))
            {
                serviceCondition.Append($" AND [System.Tags] CONTAINS '{tag}'");
            }

            if (ignoreReleasePlannerTests)
            {
                serviceCondition.Append($" AND [System.Tags] NOT CONTAINS '{RELEASE_PLANNER_APP_TEST}'");
            }

            var query = $"SELECT [System.Id], [Custom.ServiceName], [Custom.PackageDisplayName], [System.Parent], [System.Tags] FROM WorkItems WHERE [System.State] <> 'Duplicate' AND [System.WorkItemType] = 'Epic' AND {serviceCondition}";

            logger.LogDebug("Finding parent work item with query: {query}", query);

            var workItems = await FetchWorkItemsAsync(query, ct);

            if (workItems.Count > 0)
            {
                if (workItems.Count > 1)
                {
                    logger.LogWarning("Found multiple parent work items matching criteria. Using first match with ID: {workItemId}", workItems[0].Id);
                }
                return workItems[0];
            }

            return null;
        }

        private async Task<WorkItem?> FindProductWorkItem(string serviceName, string packageDisplayName, bool ignoreReleasePlannerTests = true, string? tag = null, CancellationToken ct = default)
            => await FindEpicWorkItem(serviceName, packageDisplayName, ignoreReleasePlannerTests, tag, ct);

        private async Task<WorkItem?> FindServiceWorkItem(string serviceName, bool ignoreReleasePlannerTests = true, string? tag = null, CancellationToken ct = default)
            => await FindEpicWorkItem(serviceName, null, ignoreReleasePlannerTests, tag, ct);

        private async Task UpdateWorkItemParentAsync(WorkItemBase child, WorkItemBase parent, CancellationToken ct)
        {
            if (child.ParentId == parent.WorkItemId)
            {
                return; // already the parent
            }

            // Remove existing parent link
            // Child must have existing parent link
            if (child.ParentId != 0)
            {
                await RemoveWorkItemRelationAsync(child.WorkItemId, "Parent", child.ParentId, ct);
            }

            await CreateWorkItemRelationAsync(child.WorkItemId, "Parent", parent.WorkItemId, ct: ct);
        }

        /// <summary>
        /// Gets all Label work items from the Release project.
        /// </summary>
        /// <returns>List of GitHubLableWorkItem objects</returns>
        public async Task<List<GitHubLableWorkItem>> GetGitHubLableWorkItemsAsync(CancellationToken ct)
        {
            var query = $"SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = '{Constants.AZURE_SDK_DEVOPS_RELEASE_PROJECT}' AND [System.WorkItemType] = 'Label' AND [System.State] NOT IN ('Closed','Duplicate','Abandoned')";
            var workItems = await FetchWorkItemsPagedAsync(query, ct: ct);

            return workItems.Select(wi => new GitHubLableWorkItem
            {
                Label = wi.Fields.TryGetValue("Custom.Label", out object? labelValue) ? labelValue?.ToString() ?? string.Empty : string.Empty,
                WorkItemId = wi.Id ?? 0,
                WorkItemUrl = GetWorkItemHtmlUrl(wi.Id ?? 0)
            }).ToList();
        }

        /// <summary>
        /// Creates a new Label work item in the Release project.
        /// </summary>
        /// <param name="label">The label name to create</param>
        /// <returns>The created GitHubLableWorkItem</returns>
        public async Task<GitHubLableWorkItem> CreateGitHubLableWorkItemAsync(string label, CancellationToken ct)
        {
            var patchDocument = new Microsoft.VisualStudio.Services.WebApi.Patch.Json.JsonPatchDocument
            {
                new JsonPatchOperation
                {
                    Operation = Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Add,
                    Path = "/fields/System.Title",
                    Value = $"Label: {label}"
                },
                new JsonPatchOperation
                {
                    Operation = Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Add,
                    Path = "/fields/Custom.Label",
                    Value = label
                },
                new JsonPatchOperation
                {
                    Operation = Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Add,
                    Path = "/fields/System.History",
                    Value = "This work item was automatically created from the service labels CSV file (common-labels.csv) by the azsdk CLI tool."
                }
            };

            logger.LogInformation("Creating Label work item for '{label}'", label);
            var workItem = await connection.GetWorkItemClient(ct).CreateWorkItemAsync(patchDocument, Constants.AZURE_SDK_DEVOPS_RELEASE_PROJECT, "Label", cancellationToken: ct);

            if (workItem == null || workItem.Id == null)
            {
                throw new Exception($"Failed to create Label work item for '{label}'");
            }

            logger.LogInformation("Created Label work item {workItemId} for '{label}'", workItem.Id, label);

            return new GitHubLableWorkItem
            {
                Label = label,
                WorkItemId = workItem.Id ?? 0,
                WorkItemUrl = GetWorkItemHtmlUrl(workItem.Id ?? 0)
            };
        }

        private static string GetWorkItemHtmlUrl(int workItemId)
        {
            return $"{Constants.AZURE_SDK_DEVOPS_BASE_URL}/{Constants.AZURE_SDK_DEVOPS_RELEASE_PROJECT}/_workitems/edit/{workItemId}";
        }

        /// <summary>
        /// Fetches the raw release plan WorkItem for a given TypeSpec project path.
        /// Returns null if no matching work item is found.
        /// </summary>
        private async Task<WorkItem?> FetchReleasePlanWorkItemByTypeSpecPathAsync(string typeSpecProjectPath, bool includeFinishedPlans = false, ApiReleaseType apiReleaseType = ApiReleaseType.Unknown, bool? isTestReleasePlan = null, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(typeSpecProjectPath))
            {
                throw new ArgumentException("TypeSpec project path cannot be null or empty.", nameof(typeSpecProjectPath));
            }

            logger.LogInformation("Searching for active release plan with TypeSpec project path: {typeSpecProjectPath}", typeSpecProjectPath);

            var escapedPath = typeSpecProjectPath?.Replace("'", "''");
            var query = $"SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = '{Constants.AZURE_SDK_DEVOPS_RELEASE_PROJECT}'";
            query += $" AND [Custom.ApiSpecProjectPath] = '{escapedPath}'";
            query += " AND [System.WorkItemType] = 'Release Plan'";
            query += includeFinishedPlans
                ? " AND [System.State] NOT IN ('Closed','Duplicate','Abandoned')"
                : " AND [System.State] NOT IN ('Closed','Duplicate','Abandoned','Finished')";
            query += $" AND [System.Tags] {((isTestReleasePlan ?? IsAgentTesting) ? "CONTAINS" : "NOT CONTAINS")} '{RELEASE_PLANNER_APP_TEST}'";
            if (apiReleaseType != ApiReleaseType.Unknown)
            {
                query += $" AND [Custom.ReleasePlanType] = '{apiReleaseType.ToAdoFieldValue()}'";
            }
            query += "  ORDER BY [System.Id] DESC";

            var releasePlanWorkItems = await FetchWorkItemsAsync(query, ct);
            if (releasePlanWorkItems.Count == 0)
            {
                logger.LogInformation("No active release plan found for TypeSpec project path: {typeSpecProjectPath}", typeSpecProjectPath);
                return null;
            }

            if (releasePlanWorkItems.Count > 1)
            {
                logger.LogWarning(
                    "Multiple active release plan work items ({count}) found for TypeSpec project path: {typeSpecProjectPath}. Using the first one.",
                    releasePlanWorkItems.Count,
                    typeSpecProjectPath);
            }

            return releasePlanWorkItems[0];
        }

        public async Task<ReleasePlanWorkItem?> GetReleasePlanByTypeSpecProjectPathAsync(string typeSpecProjectPath, bool includeFinishedPlans = false, ApiReleaseType apiReleaseType = ApiReleaseType.Unknown, bool? isTestReleasePlan = null, CancellationToken ct = default)
        {
            try
            {
                var workItem = await FetchReleasePlanWorkItemByTypeSpecPathAsync(typeSpecProjectPath, includeFinishedPlans, apiReleaseType, isTestReleasePlan, ct);
                if (workItem == null)
                {
                    return null;
                }

                return await MapWorkItemToReleasePlanAsync(workItem, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to get release plan for TypeSpec project path: {typeSpecProjectPath}", typeSpecProjectPath);
                throw new Exception($"Failed to get release plan for TypeSpec project path '{typeSpecProjectPath}'. Error: {ex.Message}", ex);
            }
        }

        public async Task<List<ReleasePlanWorkItem>> GetActiveReleasePlansByTypeSpecProjectPathAsync(string typeSpecProjectPath, ApiReleaseType apiReleaseType = ApiReleaseType.Unknown, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(typeSpecProjectPath))
            {
                throw new ArgumentException("TypeSpec project path cannot be null or empty.", nameof(typeSpecProjectPath));
            }

            try
            {
                logger.LogInformation("Searching for active release plans with TypeSpec project path: {typeSpecProjectPath}", typeSpecProjectPath);

                var escapedPath = typeSpecProjectPath.Replace("'", "''");
                var query = $"SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = '{Constants.AZURE_SDK_DEVOPS_RELEASE_PROJECT}'";
                query += $" AND [Custom.ApiSpecProjectPath] = '{escapedPath}'";
                query += " AND [System.WorkItemType] = 'Release Plan'";
                query += " AND [System.State] NOT IN ('Closed','Duplicate','Abandoned','Finished')";
                query += $" AND [System.Tags] {(IsAgentTesting ? "CONTAINS" : "NOT CONTAINS")} '{RELEASE_PLANNER_APP_TEST}'";
                if (apiReleaseType != ApiReleaseType.Unknown)
                {
                    query += $" AND [Custom.ReleasePlanType] = '{apiReleaseType.ToAdoFieldValue()}'";
                }
                query += "  ORDER BY [System.Id] DESC";

                var releasePlanWorkItems = await FetchWorkItemsAsync(query, ct);
                if (releasePlanWorkItems.Count == 0)
                {
                    logger.LogInformation("No active release plan found for TypeSpec project path: {typeSpecProjectPath}", typeSpecProjectPath);
                    return [];
                }

                var releasePlans = await Task.WhenAll(releasePlanWorkItems.Select(workItem => MapWorkItemToReleasePlanAsync(workItem, ct)));
                return releasePlans.ToList();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to get active release plans for TypeSpec project path: {typeSpecProjectPath}", typeSpecProjectPath);
                throw new Exception($"Failed to get active release plans for TypeSpec project path '{typeSpecProjectPath}'. Error: {ex.Message}", ex);
            }
        }

        public async Task<string> GetProductTypeFromPreviousReleasePlansAsync(string productTreeId, int excludedWorkItemId, bool isTestReleasePlan, CancellationToken ct)
        {
            if (!Guid.TryParse(productTreeId, out _))
            {
                throw new ArgumentException("Product tree ID must be a valid GUID.", nameof(productTreeId));
            }

            var query = $"SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = '{Constants.AZURE_SDK_DEVOPS_RELEASE_PROJECT}'";
            query += " AND [System.WorkItemType] = 'Release Plan'";
            query += $" AND [Custom.ProductServiceTreeID] = '{productTreeId}'";
            query += $" AND [System.Id] <> {excludedWorkItemId}";
            query += $" AND [System.Tags] {(isTestReleasePlan ? "CONTAINS" : "NOT CONTAINS")} '{RELEASE_PLANNER_APP_TEST}'";
            query += " AND [System.State] IN ('New','Not Started','In Progress','Finished')";
            query += " AND [Custom.ProductType] IN ('Offering','Feature','Sku')";
            query += " ORDER BY [System.Id] DESC";

            var workItems = await FetchWorkItemsAsync(query, ct);
            return workItems
                .OrderByDescending(item => item.Id)
                .Select(item => item.Fields.TryGetValue("Custom.ProductType", out var value)
                    ? ProductTypeExtensions.FromAdoFieldValue(value?.ToString()) : ProductType.Unknown)
                .FirstOrDefault(type => type != ProductType.Unknown)
                .ToAdoFieldValue();
        }

        public async Task<ProductInfo?> GetProductInfoByTypeSpecProjectPathAsync(string typeSpecProjectPath, CancellationToken ct)
        {
            try
            {
                logger.LogInformation("Searching for release plan with TypeSpec project path: {typeSpecProjectPath}", typeSpecProjectPath);

                var releasePlanWorkItem = await FetchReleasePlanWorkItemByTypeSpecPathAsync(typeSpecProjectPath, includeFinishedPlans: true, ct: ct);
                if (releasePlanWorkItem == null)
                {
                    logger.LogInformation("No release plan found for TypeSpec project path: {typeSpecProjectPath}", typeSpecProjectPath);
                    return null;
                }

                var serviceId = releasePlanWorkItem.Fields.TryGetValue("Custom.ServiceTreeID", out Object? value) ? value?.ToString() ?? string.Empty : string.Empty;
                var productId = releasePlanWorkItem.Fields.TryGetValue("Custom.ProductServiceTreeID", out value) ? value?.ToString() ?? string.Empty : string.Empty;
                if (string.IsNullOrEmpty(productId))
                {
                    logger.LogInformation("Product ID is unknown for TypeSpec project path: {typeSpecProjectPath}", typeSpecProjectPath);
                    return null;
                }
                // Extract product information from parent work item (Epic)
                var productInfo = new ProductInfo
                {
                    ServiceId = serviceId,
                    ProductServiceTreeId = productId,
                    ProductName = releasePlanWorkItem.Fields.TryGetValue("Custom.ProductName", out value) ? value?.ToString() ?? string.Empty : string.Empty,
                    ProductType = releasePlanWorkItem.Fields.TryGetValue("Custom.ProductType", out value) ? value?.ToString() ?? string.Empty : string.Empty,
                    ProductLifecycle = releasePlanWorkItem.Fields.TryGetValue("Custom.ProductLifecycle", out value) ? value?.ToString() ?? string.Empty : string.Empty
                };

                logger.LogInformation("Successfully retrieved product info");
                return productInfo;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to get product info for TypeSpec project path: {typeSpecProjectPath}", typeSpecProjectPath);
                throw new Exception($"Failed to get product info for TypeSpec project path '{typeSpecProjectPath}'. Error: {ex.Message}", ex);
            }
        }

        public async Task<ProductInfo?> GetProductInfoFromTriageWorkItemAsync(string productServiceTreeId, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(productServiceTreeId))
            {
                return null;
            }

            try
            {
                logger.LogInformation("Searching for triage work item with product service tree ID: {productServiceTreeId}", productServiceTreeId);
                var triageWorkItems = await QueryWorkItemsByTypeAndFieldAsync("Triage", "Custom.ProductServiceTreeID", productServiceTreeId, ct: ct);
                if (triageWorkItems == null || triageWorkItems.Count == 0)
                {
                    logger.LogInformation("No triage work item found for product service tree ID: {productServiceTreeId}", productServiceTreeId);
                    return null;
                }

                if (triageWorkItems.Count > 1)
                {
                    logger.LogWarning("Multiple triage work items ({count}) found for product service tree ID: {productServiceTreeId}. Using the first one.", triageWorkItems.Count, productServiceTreeId);
                }

                var triageWorkItem = triageWorkItems[0];
                var productInfo = new ProductInfo
                {
                    WorkItemId = triageWorkItem.Id ?? 0,
                    ProductServiceTreeId = productServiceTreeId,
                    ProductName = triageWorkItem.Fields.TryGetValue("Custom.ProductName", out Object? value) ? value?.ToString() ?? string.Empty : string.Empty,
                    ProductType = triageWorkItem.Fields.TryGetValue("Custom.ProductType", out value) ? value?.ToString() ?? string.Empty : string.Empty,
                    ProductLifecycle = triageWorkItem.Fields.TryGetValue("Custom.ProductLifecycle", out value) ? value?.ToString() ?? string.Empty : string.Empty,
                    Title = triageWorkItem.Fields.TryGetValue("System.Title", out value) ? value?.ToString() ?? string.Empty : string.Empty
                };

                logger.LogInformation("Found triage work item {workItemId} for product service tree ID: {productServiceTreeId}", productInfo.WorkItemId, productServiceTreeId);
                return productInfo;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to get triage work item for product service tree ID: {productServiceTreeId}", productServiceTreeId);
                throw new Exception($"Failed to get triage work item for product service tree ID '{productServiceTreeId}'. Error: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// Get an existing release plan by TypeSpec project path, exact API version, and API release type match.
        /// Includes finished release plans by default.
        /// The API version is retrieved from the child API Spec work item.
        /// </summary>
        /// <param name="typeSpecProjectPath">The TypeSpec project path to search for</param>
        /// <param name="apiVersion">The exact API version to match</param>
        /// <param name="apiReleaseType">The API release type to match</param>
        /// <param name="ct">Cancellation token</param>
        /// <param name="includeFinishedPlans">Whether finished plans are eligible matches</param>
        /// <param name="isTestReleasePlan">Whether to search test plans; defaults to agent test mode</param>
        /// <returns>A matching release plan if found, or null for invalid inputs or when no match exists</returns>
        public async Task<ReleasePlanWorkItem?> GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(string typeSpecProjectPath, string apiVersion, ApiReleaseType apiReleaseType, bool includeFinishedPlans = true, bool? isTestReleasePlan = null, CancellationToken ct = default)
        {
            try
            {
                if (string.IsNullOrEmpty(typeSpecProjectPath) || string.IsNullOrEmpty(apiVersion) || apiReleaseType == ApiReleaseType.Unknown)
                {
                    logger.LogWarning("TypeSpec project path or API version is empty, or API release type is unknown. Skipping search for existing release plan.");
                    return null;
                }

                logger.LogInformation("Searching for existing release plan with TypeSpec project path: {typeSpecProjectPath}, API version: {apiVersion}, and API release type: {apiReleaseType}", typeSpecProjectPath, apiVersion, apiReleaseType);

                var escapedPath = typeSpecProjectPath?.Replace("'", "''");
                var query = $"SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = '{Constants.AZURE_SDK_DEVOPS_RELEASE_PROJECT}'";
                query += $" AND [Custom.ApiSpecProjectPath] = '{escapedPath}'";
                query += " AND [System.WorkItemType] = 'Release Plan'";
                query += includeFinishedPlans
                    ? $" AND [Custom.ReleasePlanType] = '{apiReleaseType.ToAdoFieldValue()}'"
                    : $" AND {GetReleasePlanTypeFilter(apiReleaseType)}";
                query += includeFinishedPlans
                    ? " AND [System.State] NOT IN ('Closed','Duplicate','Abandoned')"
                    : " AND [System.State] NOT IN ('Closed','Duplicate','Abandoned','Finished')";
                query += $" AND [System.Tags] {((isTestReleasePlan ?? IsAgentTesting) ? "CONTAINS" : "NOT CONTAINS")} '{RELEASE_PLANNER_APP_TEST}'";
                query += " ORDER BY [System.Id] DESC";

                var releasePlanWorkItems = await FetchWorkItemsAsync(query, ct);
                if (releasePlanWorkItems.Count == 0)
                {
                    logger.LogInformation("No release plan found for TypeSpec project path: {typeSpecProjectPath}", typeSpecProjectPath);
                    return null;
                }

                logger.LogInformation("Found {count} release plan(s) for TypeSpec project path: {typeSpecProjectPath}. Searching for API version match: {apiVersion}",
                    releasePlanWorkItems.Count, typeSpecProjectPath, apiVersion);

                // Loop through all release plans to find one with matching API version
                foreach (var workItem in releasePlanWorkItems)
                {
                    // Map the work item to ReleasePlanWorkItem to populate SpecAPIVersion from child API Spec work item
                    var releasePlan = await MapWorkItemToReleasePlanAsync(workItem, ct, failOnSpecError: !includeFinishedPlans);

                    // Verify mapped values as well as the WIQL filters before returning a match.
                    if (!string.IsNullOrEmpty(releasePlan.SpecAPIVersion)
                        && releasePlan.SpecAPIVersion.Equals(apiVersion, StringComparison.OrdinalIgnoreCase)
                        && releasePlan.ApiReleaseType == apiReleaseType)
                    {
                        logger.LogInformation("Found existing release plan {ReleasePlanId} (work item {WorkItemId}) for TypeSpec project path: {typeSpecProjectPath}, API version: {apiVersion}, and API release type: {apiReleaseType}",
                            releasePlan.ReleasePlanId, releasePlan.WorkItemId, typeSpecProjectPath, apiVersion, apiReleaseType);
                        return releasePlan;
                    }
                }

                logger.LogInformation("No release plan found for TypeSpec project path: {typeSpecProjectPath} with matching API version: {apiVersion} and API release type: {apiReleaseType}", typeSpecProjectPath, apiVersion, apiReleaseType);
                return null;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to get release plan for TypeSpec project path: {typeSpecProjectPath} with API version: {apiVersion}", typeSpecProjectPath, apiVersion);
                throw new Exception($"Failed to get release plan for TypeSpec project path '{typeSpecProjectPath}' with API version '{apiVersion}'. Error: {ex.Message}", ex);
            }
        }

        public async Task<List<WorkItem>> QueryWorkItemsByTypeAndFieldAsync(string workItemType, string fieldName, string fieldValue, WorkItemExpand expand = WorkItemExpand.Relations, CancellationToken ct = default)
        {
            var escapedValue = fieldValue.Replace("'", "''");
            var query = $"SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = '{Constants.AZURE_SDK_DEVOPS_RELEASE_PROJECT}' AND [System.WorkItemType] = '{workItemType}' AND [{fieldName}] = '{escapedValue}'";
            query += $" AND [System.Tags] {(IsAgentTesting ? "CONTAINS" : "NOT CONTAINS")} '{RELEASE_PLANNER_APP_TEST}'";
            return await FetchWorkItemsPagedAsync(query, expand: expand, ct: ct);
        }

        public async Task<List<WorkItem>> GetWorkItemsByIdsAsync(IEnumerable<int> ids, int batchSize = 200, WorkItemExpand expand = WorkItemExpand.All, CancellationToken ct = default)
        {
            var idList = ids.ToList();
            if (idList.Count == 0)
            {
                return [];
            }

            var workItemClient = connection.GetWorkItemClient(ct);
            var workItems = new List<WorkItem>();
            for (int i = 0; i < idList.Count; i += batchSize)
            {
                var batchIds = idList.Skip(i).Take(batchSize).ToList();
                var batch = await workItemClient.GetWorkItemsAsync(batchIds, expand: expand, cancellationToken: ct);
                workItems.AddRange(batch);
            }
            return workItems;
        }

        public async Task DeleteWorkItemAsync(int workItemId, CancellationToken ct)
        {
            var workItemClient = connection.GetWorkItemClient(ct);
            await workItemClient.DeleteWorkItemAsync(workItemId, destroy: false, cancellationToken: ct);
        }

        private ProductOnboardingWorkItem ToProductOnboardingWorkItem(WorkItem wi)
        {
            if (wi.Id == null)
            {
                logger.LogError("Work item ID is null.");
                throw new ($"Work item ID is null");
            }

            var result = new ProductOnboardingWorkItem
            {
                WorkItemId = wi.Id ?? 0,
                IsTestProductOnboarding
                    = (wi.Fields.TryGetValue(ProductOnboardingWorkItem.TestFieldName, out var id)
                        ? id?.ToString() ?? string.Empty : string.Empty).Contains(ProductOnboardingWorkItem.TestFieldTestValue),
            };

            foreach (var property in result.GetType().GetProperties(BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite))
            {
                var fieldName = property.GetCustomAttribute<FieldNameAttribute>()?.Name;
                if (!fieldName.IsNullOrEmpty())
                {
                    var stringValue = wi.Fields.TryGetValue(fieldName, out var pv) ? pv?.ToString() ?? string.Empty : string.Empty;
                    if (property.PropertyType == typeof(string))
                    {
                        property.SetValue(result, stringValue);
                    }
                }
            }

            return result;
        }

        public async Task<ProductOnboardingWorkItem?> GetProductOnboardingAsync(Guid productId, Guid serviceId, CancellationToken ct, bool isTest)
        {
            var productIdPropertyName
                = typeof(ProductOnboardingWorkItem).GetProperty(nameof(ProductOnboardingWorkItem.ProductId))?
                .GetCustomAttribute<FieldNameAttribute>()?.Name;

            var serviceIdPropertyName
                = typeof(ProductOnboardingWorkItem).GetProperty(nameof(ProductOnboardingWorkItem.ServiceId))?
                .GetCustomAttribute<FieldNameAttribute>()?.Name;

            var serviceCondition = new StringBuilder();
            serviceCondition.Append($"[{productIdPropertyName}] = '{productId.ToString()}' AND [{serviceIdPropertyName}] = '{serviceId.ToString()}'");
            serviceCondition.Append(
                $" AND [{ProductOnboardingWorkItem.TestFieldName}] {(isTest ? "" : "NOT ")}CONTAINS '{ProductOnboardingWorkItem.TestFieldTestValue}'");

            var query
                = $"SELECT [System.Id] "
                + $"FROM WorkItems "
                + $"WHERE "
                + /**/ $"[System.State] <> 'Duplicate' "
                + /**/ $"AND [{ProductOnboardingWorkItem.WorkItemTypeFieldName}] = '{ProductOnboardingWorkItem.WorkItemTypeValue}' "
                + /**/ $"AND {serviceCondition}";

            logger.LogDebug("Finding work items with query: '{query}'", query);

            var workItems = await FetchWorkItemsAsync(query, ct);

            if (workItems.Count > 0)
            {
                if (workItems.Count > 1)
                {
                    logger.LogError("Found multiple work items matching criteria.");
                    throw new ($"Found multiple work items matching criteria. Query: '{query}'");
                }
                return ToProductOnboardingWorkItem(workItems[0]);
            }

            return null;
        }

        private string GetProductOnboardingWorkItemTitle(ProductOnboardingStatus status) => $"Onboarding {status.ServiceName} - {status.ProductName}";

        private IEnumerable<PropertyInfo> SetTestValue(ProductOnboardingWorkItem wi)
        {
            var result = new List<PropertyInfo>();
            foreach (var property in wi.GetType().GetProperties().Where(p => p.CanWrite))
            {
                string? fieldName = property.GetCustomAttribute<FieldNameAttribute>()?.Name;
                if (fieldName == ProductOnboardingWorkItem.TestFieldName)
                {
                    string testValue = ProductOnboardingWorkItem.TestFieldTestValue;
                    if (property.PropertyType == typeof(string))
                    {
                        property.SetValue(wi, testValue);
                        result.Add(property);
                    }
                }
            }

            return result;
        }

        public async Task<ProductOnboardingWorkItem> CreateProductOnboardingAsync(ProductOnboardingStatus status, CancellationToken ct, bool isTest)
        {
            var wi = new ProductOnboardingWorkItem { };
            wi.SetFromProductOnboardingStatus(status);
            wi.DataPlaneAttestationStatus = "Pending";
            wi.ManagementPlaneAttestationStatus = "Pending";
            if (isTest)
            {
                SetTestValue(wi);
            }

            return ToProductOnboardingWorkItem(
                await CreateWorkItemAsync(wi, ProductOnboardingWorkItem.WorkItemTypeValue, GetProductOnboardingWorkItemTitle(status), ct: ct));
        }

        public async Task<ProductOnboardingWorkItem> UpdateProductOnboardingAsync(ProductOnboardingWorkItem existingWorkItem, ProductOnboardingStatus status, CancellationToken ct, bool isTest)
        {
            var wi = new ProductOnboardingWorkItem
            {
                WorkItemId = existingWorkItem.WorkItemId,
                Title = GetProductOnboardingWorkItemTitle(status),
            };
            wi.SetFromProductOnboardingStatus(status);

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

            IList<PropertyInfo> properties = new List<PropertyInfo>();
            foreach (
                var property
                in wi.GetType().GetProperties(BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanRead)
                    .Concat([wi.GetType().GetProperty(nameof(wi.Title))])
            )
            {
                if (property != null)
                {
                    properties.Add(property);
                }
            }

            if (isTest)
            {
                properties.AddRange(SetTestValue(wi));
            }

            var fields = new Dictionary<string, string>();
            foreach (var property in properties)
            {
                var fieldName = property.GetCustomAttribute<FieldNameAttribute>()?.Name;
                if (!fieldName.IsNullOrEmpty())
                {
                    var value = property.GetValue(wi);
                    if (property.PropertyType == typeof(string))
                    {
                        fields[fieldName] = value != null ? (string)value : string.Empty;
                    }
                }
            }

            return ToProductOnboardingWorkItem(await UpdateWorkItemAsync(wi.WorkItemId, fields, ct));
        }

        /// <summary>
        /// Best-effort resolution of the GitHub repository and commit a build ran against. Returns null when the
        /// pipeline's source is not a GitHub repository (for example an Azure Repos run, whose repository id is a
        /// GUID rather than "owner/repo") or when the build reports no source version, so callers can skip GitHub
        /// lookups instead of failing.
        /// </summary>
        public async Task<GitHubCommitRef?> ResolveBuildCommitRefAsync(int buildId, string? project, CancellationToken ct)
        {
            var build = await GetBuildDetailsAsync(buildId, project, ct);

            // GitHub-backed pipelines report the repository as type "GitHub" with an id of "owner/repo".
            var repository = build.Repository;
            if (repository == null || !string.Equals(repository.Type, "GitHub", StringComparison.OrdinalIgnoreCase))
            {
                logger.LogDebug("Build {buildId} does not have a GitHub repository (type '{repositoryType}')", buildId, repository?.Type ?? "unknown");
                return null;
            }

            var parts = repository.Id?.Split('/');
            if (parts == null || parts.Length != 2 || string.IsNullOrEmpty(parts[0]) || string.IsNullOrEmpty(parts[1]))
            {
                logger.LogDebug("Build {buildId} has a GitHub repository id '{repositoryId}' that is not in 'owner/repo' form", buildId, repository.Id ?? "unknown");
                return null;
            }

            var headSha = ResolveHeadSha(build);
            if (string.IsNullOrEmpty(headSha))
            {
                logger.LogDebug("Build {buildId} reports no source version, so it cannot be correlated to a commit", buildId);
                return null;
            }

            return new GitHubCommitRef(parts[0], parts[1], headSha, ResolvePullRequestNumber(build));
        }

        /// <summary>
        /// Resolves the commit SHA that a build actually ran against. For a PR validation run the source branch is
        /// a `refs/pull/&lt;n&gt;/merge` ref and <see cref="Build.SourceVersion"/> is the ephemeral merge commit, which
        /// does not exist in the GitHub repository; in that case the PR head SHA reported by the trigger info is
        /// used instead. Both values are recorded on the build, so an old build resolves to the commit it tested
        /// rather than to the current head of the branch or pull request. Returns null when the build reports no
        /// source version.
        /// </summary>
        private static string? ResolveHeadSha(Build build)
        {
            var sourceVersion = build.SourceVersion;
            if (string.IsNullOrEmpty(sourceVersion))
            {
                return null;
            }

            var isMerge = build.SourceBranch?.EndsWith("/merge", StringComparison.OrdinalIgnoreCase) == true;
            if (!isMerge)
            {
                return sourceVersion;
            }

            return build.TriggerInfo != null
                && build.TriggerInfo.TryGetValue("pr.sourceSha", out var prSourceSha)
                && !string.IsNullOrEmpty(prSourceSha)
                    ? prSourceSha
                    : sourceVersion;
        }

        /// <summary>
        /// Resolves the pull request a build validated, from its `refs/pull/&lt;n&gt;/merge` source branch. Returns
        /// null for builds triggered by a branch push rather than a pull request.
        /// </summary>
        private static int? ResolvePullRequestNumber(Build build)
        {
            var match = PullRequestBranchRegex().Match(build.SourceBranch ?? "");
            return match.Success && int.TryParse(match.Groups[1].Value, out var prNumber) ? prNumber : null;
        }

        [GeneratedRegex(@"^refs/pull/(\d+)/", RegexOptions.IgnoreCase)]
        private static partial Regex PullRequestBranchRegex();
    }
}
