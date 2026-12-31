// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using System.CommandLine;
using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure.Sdk.Tools.Cli.Commands;
using Azure.Sdk.Tools.Cli.Helpers;
using Azure.Sdk.Tools.Cli.Models;
using Azure.Sdk.Tools.Cli.Models.AzureDevOps;
using Azure.Sdk.Tools.Cli.Models.Responses.ReleasePlan;
using Azure.Sdk.Tools.Cli.Models.Responses.ReleasePlanList;
using Azure.Sdk.Tools.Cli.Services;
using Azure.Sdk.Tools.Cli.Services.Notification;
using Azure.Sdk.Tools.Cli.Services.Notification.Templates;
using Azure.Sdk.Tools.Cli.Tools.Core;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.WebApi;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Octokit;

namespace Azure.Sdk.Tools.Cli.Tools.ReleasePlan
{
    [Description("Release Plan Tool type that contains tools to connect to Azure DevOps to get release plan work item")]
    [McpServerToolType]
    public partial class ReleasePlanTool(  // partial class required due to source generated regex
        IDevOpsService devOpsService,
        IGitHelper gitHelper,
        ITypeSpecHelper typeSpecHelper,
        ILogger<ReleasePlanTool> logger,
        IUserHelper userHelper,
        IGitHubService githubService,
        IEnvironmentHelper environmentHelper,
        IInputSanitizer inputSanitizer,
        HttpClient httpClient,
        INpxHelper npxHelper,
        IRawOutputHelper outputHelper,
        INotificationService notificationService,
        TimeProvider? timeProvider = null
    ) : MCPMultiCommandTool
    {
        private const int ScheduleRiskWarningWindowDays = 7;
        private const int DefaultInactivityDays = 30;
        private const string TargetReleaseMonthDescription = "SDK release target month in 'Month YYYY' format (full English month name and four-digit year). Must be the current month or later (UTC). Leave blank or use 'auto' when there is no fixed target month; the plan is stored with 'auto'.";
        private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

        public override CommandGroup[] CommandHierarchy { get; set; } = [SharedCommandGroups.ReleasePlan];

        // Commands
        private const string getReleasePlanDetailsCommandName = "get";
        private const string createReleasePlanCommandName = "create";
        private const string updateReleasePlanCommandName = "update";
        private const string linkNamespaceApprovalIssueCommandName = "link-namespace-approval";
        private const string checkApiReadinessCommandName = "check-api-readiness";
        private const string linkSdkPrCommandName = "link-sdk-pr";
        private const string listOverdueReleasePlansCommandName = "list-overdue";
        private const string abandonOverdueReleasePlansCommandName = "abandon-overdue";
        private const string updateApiSpecPullRequestCommandName = "update-spec-pr";
        private const string getServiceDetailsCommandName = "get-service-details";
        private const string abandonReleasePlanCommandName = "abandon";
        private const string getKpiAttestationStatusCommandName = "get-kpi-attestation";
        private const string updateReleasePlanTargetCommandName = "update-release-target";

        // MCP Tool Names
        private const string GetReleasePlanToolName = "azsdk_get_release_plan";
        private const string CreateReleasePlanToolName = "azsdk_create_release_plan";
        private const string UpdateReleasePlanToolName = "azsdk_update_release_plan";
        private const string UpdateSdkDetailsToolName = "azsdk_update_sdk_details_in_release_plan";
        private const string LinkNamespaceApprovalToolName = "azsdk_link_namespace_approval_issue";
        private const string UpdateLanguageExclusionToolName = "azsdk_update_language_exclusion_justification";
        private const string CheckApiSpecReadyToolName = "azsdk_check_api_spec_ready_for_sdk";
        private const string LinkSdkPullRequestToolName = "azsdk_link_sdk_pull_request_to_release_plan";
        private const string AutoReleaseLabel = "auto-release";
        private const string LinkSdkPullRequestDescription = "Link SDK PR to a release plan. Add auto-release only for management-only, non-test, non-Private Preview, active plans when the public Azure SDK PR is open, non-draft, and targets main. Existing labels are preserved; if labeling fails after linking, retry by linking again.";
        private const string UpdateApiSpecPullRequestToolName = "azsdk_update_api_spec_pull_request_in_release_plan";
        private const string GetServiceDetailsToolName = "azsdk_get_service_details_by_typespec_path";
        private const string AbandonReleasePlanToolName = "azsdk_abandon_release_plan";
        private const string GetKPIAttestationStatusToolName = "azsdk_get_kpi_attestation_status";
        private const string UpdateReleasePlanTargetToolName = "azsdk_update_release_plan_target";

        // Options
        private readonly Option<int> releasePlanNumberOpt = new("--release-plan-id", "--release-plan")
        {
            Description = "Release Plan ID",
            Required = false,
        };

        private readonly Option<int> workItemIdOpt = new("--work-item-id", "--workitem-id", "-w")
        {
            Description = "Work Item ID",
            Required = false,
        };

        private readonly Option<string> typeSpecProjectPathOpt = new("--typespec-path")
        {
            Description = "Path to TypeSpec project",
            Required = true,
        };

        private readonly Option<string> typeSpecProjectOpt = new("--typespec-project")
        {
            Description = "TypeSpec project path to find product information",
            Required = true,
        };

        private readonly Option<string> targetReleaseOpt = new("--release-month")
        {
            Description = TargetReleaseMonthDescription,
            Required = false,
        };

        private readonly Option<string> serviceTreeIdOpt = new("--service-tree")
        {
            Description = "Service tree ID",
            Required = false,
            DefaultValueFactory = _ => string.Empty,
        };

        private readonly Option<string> productTreeIdOpt = new("--product")
        {
            Description = "Product service tree ID",
            Required = false,
            DefaultValueFactory = _ => string.Empty,
        };

        private readonly Option<string> pullRequestOpt = new("--pull-request", "-p")
        {
            Description = "Api spec pull request URL",
            Required = true,
        };

        private readonly Option<string> apiReleaseTypeOpt = new("--api-release-type")
        {
            Description = "API release type. Allowed values: Private Preview, Public Preview, GA",
            Required = true,
        };

        private readonly Option<bool> isTestReleasePlanOpt = new("--test-release")
        {
            Description = "Create release plan in test environment",
            Required = false,
            DefaultValueFactory = _ => false,
        };

        private readonly Option<string> namespaceApprovalIssueOpt = new("--namespace-approval-issue")
        {
            Description = "Namespace approval issue URL",
            Required = true,
        };

        private readonly Option<string> languageOpt = new("--language")
        {
            Description = "SDK language, Options[.NET, Java, JavaScript, Go, Python]",
            Required = true,
        };

        private readonly Option<bool> isProvisioningOpt = new("--is-provisioning")
        {
            Description = "Link the optional .NET or JavaScript provisioning SDK PR in a management-plane release plan."
        };

        private readonly Option<int> pullRequestNumberOpt = new("--pr")
        {
            Description = "Pull request number",
            Required = false,
        };

        private readonly Option<bool> notifyOwnersOpt = new("--notify-owners")
        {
            Description = "Send email notification to owners of overdue release plans",
            Required = false,
        };

        private readonly Option<bool> dryRunOpt = new("--dry-run")
        {
            Description = "List eligible release plans and reasons without changing plans or sending notifications",
            Required = false,
            DefaultValueFactory = _ => false,
        };

        private readonly Option<int> inactivityDaysOpt = new("--inactivity-days")
        {
            Description = "Minimum days without release-plan edits, SDK PR commits, reviews, or human comments before automatic abandonment. Must be positive.",
            DefaultValueFactory = _ => DefaultInactivityDays,
        };

        private readonly Option<string> azureSDKEmailerUriOpt = new("--emailer-uri")
        {
            Description = "The Uri of the app used to send email notifications",
            Required = false,
        };

        // Options specific to update command (optional variants)
        private readonly Option<int> updateWorkItemIdOpt = new("--work-item-id", "--workitem-id", "-w")
        {
            Description = "Exact Azure DevOps release-plan work item ID",
            Required = true,
        };

        private readonly Option<string> updateTypeSpecProjectPathOpt = new("--typespec-path")
        {
            Description = "Path to TypeSpec project",
            Required = true,
        };

        private readonly Option<string> updateSdkReleaseTypeOpt = new("--sdk-type")
        {
            Description = "SDK release type: beta or stable. If not provided, inferred from API version (preview → beta, otherwise stable).",
            Required = false,
        };

        private readonly Option<string> optionalServiceTreeIdOpt = new("--service-tree")
        {
            Description = "Service tree ID",
            Required = false,
        };

        private readonly Option<string> optionalProductTreeIdOpt = new("--product")
        {
            Description = "Product service tree ID",
            Required = false,
        };

        private readonly Option<ProductType> productTypeOpt = new("--product-type")
        {
            Description = "Product type. Allowed values: Offering, Feature, Sku. Overrides the type resolved from a previous release plan or triage work item.",
            Required = false,
            DefaultValueFactory = _ => ProductType.Unknown,
        };

        private readonly Option<string> optionalPullRequestOpt = new("--pull-request", "-p")
        {
            Description = "Api spec pull request URL",
            Required = false,
        };

        private readonly Option<string> optionalTypeSpecProjectPathOpt = new("--typespec-path")
        {
            Description = "Path to TypeSpec project",
            Required = false,
        };

        private readonly Option<string> optionalApiReleaseTypeOpt = new("--api-release-type")
        {
            Description = "API release type. Allowed values: Private Preview, Public Preview, GA",
            Required = false,
        };

        private readonly Option<string> optionalApiVersionOpt = new("--api-version")
        {
            Description = "API version. Requires --typespec-path and --api-release-type, and selects the release plan whose child API Spec work item has this version and release type.",
            Required = false,
        };

        private readonly Option<string> specCommitShaOpt = new("--spec-commit-sha")
        {
            Description = "Optional spec commit SHA to save on the release plan.",
        };

        private readonly Option<string> kpiProductIdOpt = new("--product")
        {
            Description = "Product service tree ID",
            Required = false,
        };

        private readonly Option<string> releasePlanTypeOpt = new("--release-plan-type")
        {
            Description = "Release plan type: 'Private Preview', 'Public Preview', 'GA'",
            Required = false,
        };

        private readonly Option<string> kpiTypeSpecProjectPathOpt = new("--typespec-path")
        {
            Description = "Path to TypeSpec project",
            Required = false,
        };

        private readonly Option<bool> kpiIsTestReleasePlanOpt = new("--test-release")
        {
            Description = "Use test release plans",
            Required = false,
            DefaultValueFactory = _ => false,
        };

        private const string sdkApexEmail = "azsdkapex@microsoft.com";
        private static readonly string DEFAULT_BRANCH = "main";
        private static readonly string PUBLIC_SPECS_REPO = "azure-rest-api-specs";
        private static readonly string PRIVATE_SPECS_REPO = "azure-rest-api-specs-pr";
        private static readonly string NAMESPACE_APPROVAL_REPO = "azure-sdk";
        private static readonly string REPO_OWNER = "Azure";
        public static readonly string ARM_SIGN_OFF_LABEL = "ARMSignedOff";
        public static readonly string DATA_PLANE_REVIEW_SIGNOFF = "data-plane-review-signoff";
        public static readonly HashSet<string> SUPPORTED_LANGUAGES = new()
        {
            "python",
            ".net",
            "javascript",
            "java",
            "go"
        };

        internal static readonly HashSet<string> languagesforDataplane = new(System.StringComparer.OrdinalIgnoreCase)
        {
            ".NET", "Java", "Python", "JavaScript"
        };

        internal static readonly HashSet<string> languagesforMgmtplane = new(System.StringComparer.OrdinalIgnoreCase)
        {
            ".NET", "Java", "Python", "JavaScript", "Go"
        };

        // Languages that are supported (allowed) for a data plane release plan. Go is optional for
        // data plane: it must not cause an "unsupported language" failure when present, but it is
        // not part of the mandatory language set (languagesforDataplane) used for exclusion tracking.
        internal static readonly HashSet<string> supportedLanguagesforDataplane = new(System.StringComparer.OrdinalIgnoreCase)
        {
            ".NET", "Java", "Python", "JavaScript", "Go"
        };

        [GeneratedRegex("https:\\/\\/github.com\\/Azure\\/azure-sdk\\/issues\\/([0-9]+)")]
        private static partial Regex NameSpaceIssueUrlRegex();

        [GeneratedRegex("https:\\/\\/github.com\\/Azure\\/azure-rest-api-specs(-pr)?\\/pull\\/[0-9]+\\/?", RegexOptions.IgnoreCase)]
        private static partial Regex PullRequestUrlRegex();

        [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}(-preview)?$")]
        private static partial Regex ApiVersionRegex();

        protected override List<Command> GetCommands() =>
        [
            new McpCommand(getReleasePlanDetailsCommandName, "Get release plan details", GetReleasePlanToolName) { releasePlanNumberOpt, workItemIdOpt, optionalPullRequestOpt, optionalTypeSpecProjectPathOpt, optionalApiReleaseTypeOpt, optionalApiVersionOpt },
            new McpCommand(createReleasePlanCommandName, "Create a release plan", CreateReleasePlanToolName)
            {
                typeSpecProjectPathOpt,
                targetReleaseOpt,
                apiReleaseTypeOpt,
                serviceTreeIdOpt,
                productTreeIdOpt,
                optionalPullRequestOpt,
                isTestReleasePlanOpt,
                specCommitShaOpt,
            },
            new McpCommand(linkNamespaceApprovalIssueCommandName, "Link namespace approval issue to release plan", LinkNamespaceApprovalToolName) { workItemIdOpt, namespaceApprovalIssueOpt, },
            new McpCommand(checkApiReadinessCommandName, "Check if API spec is ready to generate SDK", CheckApiSpecReadyToolName) { typeSpecProjectPathOpt, pullRequestNumberOpt, workItemIdOpt, },
            new McpCommand(linkSdkPrCommandName, LinkSdkPullRequestDescription, LinkSdkPullRequestToolName) { languageOpt, pullRequestOpt, workItemIdOpt, releasePlanNumberOpt, isProvisioningOpt,},
            new McpCommand(listOverdueReleasePlansCommandName, "List in-progress release plans that are past their SDK release deadline") { notifyOwnersOpt, azureSDKEmailerUriOpt, },
            new McpCommand(abandonOverdueReleasePlansCommandName, $"Abandon inactive release plans after one full overdue calendar month, or {ReleasePlanWorkItem.AutoTargetMonthAbandonDays} days after creation for plans without a target month") { dryRunOpt, inactivityDaysOpt },
            new McpCommand(updateApiSpecPullRequestCommandName, "Update TypeSpec pull request URL in a release plan", UpdateApiSpecPullRequestToolName) { pullRequestOpt, workItemIdOpt, releasePlanNumberOpt, },
            new McpCommand(getServiceDetailsCommandName, "Get service and product details (service tree ID, service ID, package display name) in service tree for TypeSpec project", GetServiceDetailsToolName) { typeSpecProjectOpt, },
            new McpCommand(abandonReleasePlanCommandName, "Abandon a release plan by Release Plan ID", AbandonReleasePlanToolName) { releasePlanNumberOpt, },
            new McpCommand(getKpiAttestationStatusCommandName, "Get KPI attestation status for a product by product ID and release plan type", GetKPIAttestationStatusToolName) { kpiProductIdOpt, releasePlanTypeOpt, kpiTypeSpecProjectPathOpt, kpiIsTestReleasePlanOpt, },
            new McpCommand(updateReleasePlanCommandName, "Update an existing release plan", UpdateReleasePlanToolName)
            {
                updateTypeSpecProjectPathOpt,
                updateWorkItemIdOpt,
                updateSdkReleaseTypeOpt,
                optionalPullRequestOpt,
                optionalServiceTreeIdOpt,
                optionalProductTreeIdOpt,
                productTypeOpt,
                specCommitShaOpt,
            },
            new McpCommand(updateReleasePlanTargetCommandName, "Update the SDK release target month on an existing release plan", UpdateReleasePlanTargetToolName) { workItemIdOpt, targetReleaseOpt, },
        ];

        public override async Task<CommandResponse> HandleCommand(ParseResult parseResult, CancellationToken ct)
        {
            var commandParser = parseResult;
            var command = commandParser.CommandResult.Command.Name;
            switch (command)
            {
                case getReleasePlanDetailsCommandName:
                    var workItemId = commandParser.GetValue(workItemIdOpt);
                    var releasePlanNumber = commandParser.GetValue(releasePlanNumberOpt);
                    var getPullRequest = commandParser.GetValue(optionalPullRequestOpt);
                    var getTypeSpecPath = commandParser.GetValue(optionalTypeSpecProjectPathOpt);
                    var getApiReleaseType = commandParser.GetValue(optionalApiReleaseTypeOpt);
                    var getApiVersion = commandParser.GetValue(optionalApiVersionOpt);
                    return await GetReleasePlan(releasePlanNumber, workItemId, specPullRequestUrl: getPullRequest, typeSpecProjectPath: getTypeSpecPath, apiReleaseType: getApiReleaseType, apiVersion: getApiVersion, ct: ct);

                case createReleasePlanCommandName:
                    var typeSpecProjectPath = commandParser.GetValue(typeSpecProjectPathOpt);
                    var targetReleaseMonthYear = commandParser.GetValue(targetReleaseOpt);
                    var serviceTreeId = commandParser.GetValue(serviceTreeIdOpt);
                    var productTreeId = commandParser.GetValue(productTreeIdOpt);
                    var specPullRequestUrl = commandParser.GetValue(optionalPullRequestOpt);
                    var apiReleaseType = commandParser.GetValue(apiReleaseTypeOpt);
                    var isTestReleasePlan = commandParser.GetValue(isTestReleasePlanOpt);
                    return await CreateReleasePlan(
                        null,
                        typeSpecProjectPath,
                        targetReleaseMonthYear,
                        apiReleaseType,
                        specPullRequestUrl: specPullRequestUrl,
                        serviceTreeId: serviceTreeId,
                        productTreeId: productTreeId,
                        isTestReleasePlan: isTestReleasePlan,
                        specCommitSha: commandParser.GetValue(specCommitShaOpt),
                        ct: ct
                    );

                case linkNamespaceApprovalIssueCommandName:
                    return await LinkNamespaceApprovalIssue(commandParser.GetValue(workItemIdOpt), commandParser.GetValue(namespaceApprovalIssueOpt), ct);

                case checkApiReadinessCommandName:
                    return await CheckApiReadyForSDKGeneration(commandParser.GetValue(typeSpecProjectPathOpt), pullRequestNumber: commandParser.GetValue(pullRequestNumberOpt), workItemId: commandParser.GetValue(workItemIdOpt), ct: ct);

                case linkSdkPrCommandName:
                    return await LinkSdkPullRequestToReleasePlan(commandParser.GetValue(languageOpt), commandParser.GetValue(pullRequestOpt), workItemId: commandParser.GetValue(workItemIdOpt), releasePlanId: commandParser.GetValue(releasePlanNumberOpt), ct: ct, isProvisioning: commandParser.GetValue(isProvisioningOpt));

                case listOverdueReleasePlansCommandName:
                    return await ListOverdueReleasePlans(commandParser.GetValue(notifyOwnersOpt), commandParser.GetValue(azureSDKEmailerUriOpt), ct);

                case abandonOverdueReleasePlansCommandName:
                    return await AbandonOverdueReleasePlans(commandParser.GetValue(dryRunOpt), commandParser.GetValue(inactivityDaysOpt), ct);

                case updateApiSpecPullRequestCommandName:
                    return await UpdateSpecPullRequestInReleasePlan(specPullRequestUrl: commandParser.GetValue(pullRequestOpt), workItemId: commandParser.GetValue(workItemIdOpt), releasePlanId: commandParser.GetValue(releasePlanNumberOpt), ct: ct);

                case getServiceDetailsCommandName:
                    return await GetProductByTypeSpecPath(commandParser.GetValue(typeSpecProjectOpt), ct);
                case abandonReleasePlanCommandName:
                    return await AbandonReleasePlan(releasePlanId: commandParser.GetValue(releasePlanNumberOpt), ct: ct);

                case getKpiAttestationStatusCommandName:
                    return await GetKPIAttestationStatus(commandParser.GetValue(kpiProductIdOpt), commandParser.GetValue(releasePlanTypeOpt), commandParser.GetValue(kpiTypeSpecProjectPathOpt), commandParser.GetValue(kpiIsTestReleasePlanOpt), ct);

                case updateReleasePlanCommandName:
                    return await UpdateReleasePlan(
                        typeSpecProjectPath: commandParser.GetValue(updateTypeSpecProjectPathOpt),
                        workItemId: commandParser.GetValue(updateWorkItemIdOpt),
                        sdkReleaseType: commandParser.GetValue(updateSdkReleaseTypeOpt),
                        specPullRequestUrl: commandParser.GetValue(optionalPullRequestOpt),
                        serviceTreeId: commandParser.GetValue(optionalServiceTreeIdOpt),
                        productTreeId: commandParser.GetValue(optionalProductTreeIdOpt),
                        productType: commandParser.GetValue(productTypeOpt),
                        specCommitSha: commandParser.GetValue(specCommitShaOpt),
                        ct: ct
                    );

                case updateReleasePlanTargetCommandName:
                    return await UpdateReleasePlanTarget(
                        workItemId: commandParser.GetValue(workItemIdOpt),
                        targetReleaseMonthYear: commandParser.GetValue(targetReleaseOpt),
                        ct: ct
                    );

                default:
                    logger.LogError("Unknown command: {command}", command);
                    return new DefaultCommandResponse { ResponseError = $"Unknown command: '{command}'" };
            }
        }


        [McpServerTool(Name = GetReleasePlanToolName), Description("Get Release Plan: Get release plan work item details for a given release plan number/Id or work item id. If neither is provided, finds the active release plan by TypeSpec project path or spec PR URL. Optionally filter by API release type (allowed values: Private Preview, Public Preview, GA). API version lookup requires both TypeSpec project path and API release type. SDK PR status is omitted; check the linked GitHub PRs or release plan dashboard for current PR status. SDK generation status describes pipeline history, not PR status.")]
        public async Task<ReleasePlanResponse> GetReleasePlan(int releasePlanId = 0, int workItemId = 0, string? specPullRequestUrl = null, string? typeSpecProjectPath = null, string? apiReleaseType = null, string? apiVersion = null, CancellationToken ct = default)
        {
            try
            {
                ReleasePlanWorkItem? releasePlan = null;

                if (!string.IsNullOrWhiteSpace(apiVersion) && string.IsNullOrWhiteSpace(typeSpecProjectPath))
                {
                    return new ReleasePlanResponse { ResponseError = "TypeSpec project path is required when API version is provided." };
                }

                if (!string.IsNullOrWhiteSpace(apiVersion) && string.IsNullOrWhiteSpace(apiReleaseType))
                {
                    return new ReleasePlanResponse { ResponseError = "API release type is required when API version is provided. Allowed values: Private Preview, Public Preview, GA" };
                }

                // Parse API release type if provided
                ApiReleaseType parsedApiReleaseType = ApiReleaseType.Unknown;
                if (!string.IsNullOrWhiteSpace(apiReleaseType))
                {
                    if (!ApiReleaseTypeExtensions.TryParseFromUserInput(apiReleaseType, out parsedApiReleaseType))
                    {
                        return new ReleasePlanResponse { ResponseError = $"Invalid API release type '{apiReleaseType}'. Allowed values: Private Preview, Public Preview, GA" };
                    }
                }

                // Resolve absolute TypeSpec project path to repo-relative path before any lookup
                if (!string.IsNullOrWhiteSpace(typeSpecProjectPath) && typeSpecHelper.IsValidTypeSpecProjectPath(typeSpecProjectPath))
                {
                    typeSpecProjectPath = typeSpecHelper.GetTypeSpecProjectRelativePath(typeSpecProjectPath);
                }

                if (workItemId != 0)
                {
                    releasePlan = await devOpsService.GetReleasePlanForWorkItemAsync(workItemId, ct);
                }
                else if (releasePlanId != 0)
                {
                    releasePlan = await devOpsService.GetReleasePlanAsync(releasePlanId, ct);
                }
                else if (!string.IsNullOrWhiteSpace(specPullRequestUrl))
                {
                    ValidatePullRequestUrl(specPullRequestUrl);
                    releasePlan = !string.IsNullOrWhiteSpace(apiVersion)
                        ? await devOpsService.GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(typeSpecProjectPath!, apiVersion, parsedApiReleaseType, ct: ct)
                        : await devOpsService.GetReleasePlanAsync(specPullRequestUrl, parsedApiReleaseType, ct: ct);

                    if (releasePlan == null && string.IsNullOrWhiteSpace(apiVersion) && !string.IsNullOrWhiteSpace(typeSpecProjectPath))
                    {
                        releasePlan = await devOpsService.GetReleasePlanByTypeSpecProjectPathAsync(typeSpecProjectPath, apiReleaseType: parsedApiReleaseType, ct: ct);
                    }
                }
                else if (!string.IsNullOrWhiteSpace(typeSpecProjectPath))
                {
                    releasePlan = !string.IsNullOrWhiteSpace(apiVersion)
                        ? await devOpsService.GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(typeSpecProjectPath, apiVersion, parsedApiReleaseType, ct: ct)
                        : await devOpsService.GetReleasePlanByTypeSpecProjectPathAsync(typeSpecProjectPath, apiReleaseType: parsedApiReleaseType, ct: ct);
                }
                else
                {
                    return new ReleasePlanResponse
                    {
                        ResponseError = "At least one of the following options must be provided: Work item ID, Release plan ID, APi spec pull request or TypeSpec project path."
                    };
                }

                if (releasePlan == null)
                {
                    return new ReleasePlanResponse { ResponseError = "Failed to get release plan details." };
                }

                var response = new ReleasePlanResponse
                {
                    ReleasePlanDetails = releasePlan,
                    Message = "Successfully retrieved release plan."
                };

                // Check API spec readiness if spec PR is linked
                if (!string.IsNullOrEmpty(releasePlan.ActiveSpecPullRequest))
                {
                    if (string.IsNullOrEmpty(releasePlan.APISpecProjectPath))
                    {
                        response.NextSteps = ["Update the release plan to set the TypeSpec project path. TypeSpec project path is required to check API spec readiness."];
                    }
                    else
                    {
                        var prNumber = ParsePullRequestNumberFromUrl(releasePlan.ActiveSpecPullRequest);
                        if (prNumber > 0)
                        {
                            var specReadiness = await CheckApiReadyForSDKGeneration(releasePlan.APISpecProjectPath, prNumber, releasePlan.WorkItemId, ct);
                            if (specReadiness.Status == "Success")
                            {
                                releasePlan.IsSpecApproved = true;
                                // API spec is approved/merged, so the next step is to generate the SDK.
                                // Surface the pipeline-based generation tool explicitly so the agent does
                                // not pick an unrelated tool (e.g. azsdk_get_sdk_pull_request_link).                                // Append so we don't clobber any NextSteps set by earlier logic.
                                (response.NextSteps ??= []).Add("API spec is approved. Run SDK generation for all languages using the azsdk_run_generate_sdk tool.");
                            }
                        }
                    }
                }

                if (releasePlan.SDKInfo.Any(sdk => !string.IsNullOrWhiteSpace(sdk.SdkPullRequestUrl)))
                {
                    (response.NextSteps ??= []).Add("SDK PR status is not included in release plan details. Check the linked GitHub PRs or release plan dashboard for current PR status. SDK generation status describes pipeline history, not current PR status.");
                }

                await AddReleasePlanScheduleRiskGuidanceAsync(response, ct);
                return response;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to get release plan details");
                return new ReleasePlanResponse { ResponseError = $"Failed to get release plan details: {ex.Message}" };
            }
        }

        private async Task AddReleasePlanScheduleRiskGuidanceAsync(ReleasePlanResponse response, CancellationToken ct)
        {
            var typeSpecProjectPath = response.ReleasePlanDetails?.APISpecProjectPath;
            if (string.IsNullOrWhiteSpace(typeSpecProjectPath))
            {
                return;
            }

            try
            {
                var activeReleasePlans = await devOpsService.GetActiveReleasePlansByTypeSpecProjectPathAsync(typeSpecProjectPath, ct: ct);
                var now = _timeProvider.GetUtcNow();
                var today = _timeProvider.GetLocalNow().Date;
                var warningCutoff = today.AddDays(ScheduleRiskWarningWindowDays);
                var hasPastDuePlan = false;
                var hasDueSoonPlan = false;
                var hasAutoPlanAtRisk = false;

                foreach (var releasePlan in activeReleasePlans)
                {
                    if (ReleasePlanWorkItem.IsAutoSDKReleaseMonth(releasePlan.SDKReleaseMonth))
                    {
                        var autoWarning = await GetAutoTargetMonthAbandonmentWarningAsync(releasePlan, now, ct);
                        if (autoWarning != null)
                        {
                            hasAutoPlanAtRisk = true;
                            (response.Warnings ??= []).Add(autoWarning);
                        }
                        continue;
                    }

                    if (!DateTime.TryParseExact(releasePlan.SDKReleaseMonth, "MMMM yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var targetReleaseMonth))
                    {
                        continue;
                    }

                    var pastDueDate = new DateTime(targetReleaseMonth.Year, targetReleaseMonth.Month, 1).AddMonths(1);
                    if (pastDueDate > warningCutoff)
                    {
                        continue;
                    }

                    var releasePlanId = releasePlan.ReleasePlanId > 0 ? releasePlan.ReleasePlanId : releasePlan.WorkItemId;
                    response.Warnings ??= [];
                    if (pastDueDate <= today)
                    {
                        hasPastDuePlan = true;
                        response.Warnings.Add($"Release plan {releasePlanId} ({releasePlan.ReleasePlanLink}) is past due. Its target release month was {releasePlan.SDKReleaseMonth}.");
                    }
                    else
                    {
                        hasDueSoonPlan = true;
                        var formattedPastDueDate = pastDueDate.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture);
                        response.Warnings.Add($"Release plan {releasePlanId} ({releasePlan.ReleasePlanLink}) will become past due on {formattedPastDueDate}. Its target release month is {releasePlan.SDKReleaseMonth}.");
                    }
                }

                if (hasPastDuePlan)
                {
                    (response.NextSteps ??= []).Add("For each past-due release plan, either postpone it using azsdk agent and azsdk_update_release_plan_target tool with a future target month, or abandon it after confirming it is no longer needed.");
                }
                if (hasDueSoonPlan)
                {
                    (response.NextSteps ??= []).Add("Review release plans nearing their deadline and update their target month before they become past due if the release will not complete this month.");
                }
                if (hasAutoPlanAtRisk)
                {
                    (response.NextSteps ??= []).Add("For each release plan without a target month that is at risk of abandonment, set a target release month using azsdk agent and azsdk_update_release_plan_target tool, finish the SDK release, or abandon it after confirming it is no longer needed.");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to check schedule risks for TypeSpec project {TypeSpecProjectPath}", typeSpecProjectPath);
                (response.Warnings ??= []).Add("Unable to check other release plans for schedule risks. Review the release plan dashboard for this TypeSpec project.");
            }
        }

        private async Task<ReleasePlanResponse> AddCreateReleasePlanScheduleRiskGuidanceAsync(ReleasePlanResponse response, string specPullRequestUrl, CancellationToken ct)
        {
            if (!string.IsNullOrWhiteSpace(specPullRequestUrl))
            {
                await AddReleasePlanScheduleRiskGuidanceAsync(response, ct);
            }
            return response;
        }

        /// <summary>
        /// Returns true when any SDK is recorded as released or any linked SDK pull request has merged.
        /// Throws when a linked pull request cannot be verified.
        /// </summary>
        private async Task<bool> HasSdkReleaseOrMergedPullRequestAsync(ReleasePlanWorkItem plan, CancellationToken ct)
        {
            if (plan.SDKInfo?.Any(sdk => string.Equals(sdk?.ReleaseStatus, "Released", StringComparison.OrdinalIgnoreCase)) == true)
            {
                return true;
            }
            if (plan.SDKInfo == null)
            {
                return false;
            }
            foreach (var (repoName, number) in GetSdkPullRequests(plan))
            {
                ct.ThrowIfCancellationRequested();
                var pr = await githubService.GetPullRequestAsync("Azure", repoName, number, ct).WaitAsync(ct)
                    ?? throw new InvalidOperationException($"Could not verify the SDK pull request https://github.com/Azure/{repoName}/pull/{number}.");
                if (pr.Merged)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Returns the abandonment warning for an 'auto' plan old enough to be warned, or null when no warning applies.
        /// </summary>
        private async Task<string?> GetAutoTargetMonthAbandonmentWarningAsync(ReleasePlanWorkItem releasePlan, DateTimeOffset now, CancellationToken ct)
        {
            if (!releasePlan.IsAutoTargetMonthPastDays(now, ReleasePlanWorkItem.AutoTargetMonthWarningDays))
            {
                return null;
            }

            var releaseWork = "It has no SDK release and no merged SDK pull request.";
            try
            {
                if (await HasSdkReleaseOrMergedPullRequestAsync(releasePlan, ct))
                {
                    return null;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not check SDK release work for release plan {WorkItemId}", releasePlan.WorkItemId);
                releaseWork = "Could not confirm whether it has an SDK release or a merged SDK pull request.";
            }

            var releasePlanId = releasePlan.ReleasePlanId > 0 ? releasePlan.ReleasePlanId : releasePlan.WorkItemId;
            var abandonDate = releasePlan.GetAutoTargetMonthAbandonDate();
            var daysLeft = (int)Math.Ceiling((abandonDate - now.UtcDateTime).TotalDays);
            var createdOn = releasePlan.CreatedDate.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture);
            var abandonment = daysLeft > 0
                ? $"It will be abandoned in {daysLeft} more days, on or after {abandonDate.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture)}, if there is still no SDK release, no merged SDK pull request and no recent activity."
                : "It can now be abandoned if there is still no SDK release, no merged SDK pull request and no recent activity.";
            return $"Release plan {releasePlanId} ({releasePlan.ReleasePlanLink}) has no target release month and was created on {createdOn}. {releaseWork} {abandonment}";
        }

        /// <summary>
        /// Abandons a release plan by updating its status to 'Abandoned'.
        /// </summary>
        /// <param name="releasePlanId">The positive user-facing Release Plan ID, not the work item ID.</param>
        /// <returns>A response indicating success or failure of the operation.</returns>
        [McpServerTool(Name = AbandonReleasePlanToolName), Description("Abandon a release plan by Release Plan ID (not work item ID). Blocks finished plans, recorded SDK releases, merged SDK PRs, and unverifiable or concurrently changed plans. For partially completed releases, request a language-exclusion exception for unreleased languages and contact SDK Release Support channel on Teams. After saving Abandoned, closes linked open unmerged SDK PRs regardless of author, then adds an abandonment notice. Already abandoned plans retry cleanup without ADO state updates. Closed and merged PRs remain unchanged, even when a notice is missing. Cleanup failures return success with warnings and manual follow-up guidance.")]
        public async Task<ReleaseWorkflowResponse> AbandonReleasePlan(int releasePlanId = 0, CancellationToken ct = default)
        {
            var saveStarted = false;
            var abandonmentKnown = false;
            try
            {
                ct.ThrowIfCancellationRequested();
                if (releasePlanId <= 0)
                {
                    return new ReleaseWorkflowResponse { ResponseError = "A positive Release Plan ID is required to abandon a release plan." };
                }

                var releasePlan = await devOpsService.GetReleasePlanAsync(releasePlanId, ct, includeAbandoned: true);
                ct.ThrowIfCancellationRequested();

                if (releasePlan == null)
                {
                    return new ReleaseWorkflowResponse { ResponseError = "Failed to find release plan." };
                }

                if (string.Equals(releasePlan.Status, "Abandoned", StringComparison.OrdinalIgnoreCase))
                {
                    abandonmentKnown = true;
                    var response = new ReleaseWorkflowResponse
                    {
                        Status = "Success",
                        Details = [$"Release plan {releasePlanId} is already abandoned; no state changes made."]
                    };
                    await CloseAbandonedPullRequestsAsync(releasePlan, response, ct);
                    return response;
                }

                var targetId = releasePlan.WorkItemId;
                var revision = releasePlan.Revision;
                if (!await IsEligibleToAbandonAsync(releasePlan, ct))
                {
                    throw new InvalidOperationException(ManualAbandonmentReleaseProtection);
                }

                // Update the work item status to "Abandoned"
                var fieldsToUpdate = new Dictionary<string, string>
                {
                    { "System.State", "Abandoned" }
                };

                ct.ThrowIfCancellationRequested();
                saveStarted = true;
                var updatedWorkItem = await devOpsService.UpdateWorkItemAsync(targetId, fieldsToUpdate, revision, ct);
                abandonmentKnown = updatedWorkItem != null;
                ct.ThrowIfCancellationRequested();

                if (updatedWorkItem == null)
                {
                    logger.LogError("Failed to verify saved abandonment for release plan {WorkItemId}", releasePlan.WorkItemId);
                    return new ReleaseWorkflowResponse
                    {
                        ResponseError = $"Failed to abandon release plan {releasePlanId}: the state update failed."
                    };
                }
                logger.LogInformation("Successfully abandoned release plan {WorkItemId}", releasePlan.WorkItemId);

                var success = new ReleaseWorkflowResponse
                {
                    Status = "Success",
                    Details = [$"Release plan {releasePlanId} has been successfully abandoned."]
                };
                await CloseAbandonedPullRequestsAsync(releasePlan, success, ct);
                return success;
            }
            catch (Exception ex) when (ct.IsCancellationRequested)
            {
                if (saveStarted || abandonmentKnown)
                {
                    var warning = abandonmentKnown
                        ? $"Release plan {releasePlanId} remains Abandoned. Cancellation stops waiting, not an accepted server write. Review all linked SDK PR states and add the abandonment notice manually where missing; a PR may already be closed."
                        : $"Abandonment of release plan {releasePlanId} was canceled during saving. The state update may already have committed; inspect the plan and linked SDK PRs before any retry.";
                    outputHelper.OutputConsoleWarning(warning);
                    throw new OperationCanceledException(warning, ex, ct);
                }
                if (ex is OperationCanceledException)
                {
                    throw;
                }
                throw new OperationCanceledException("Release plan abandonment was canceled.", ex, ct);
            }
            catch (Exception ex)
            {
                ct.ThrowIfCancellationRequested();
                logger.LogError(ex, "Failed to abandon release plan");
                return new ReleaseWorkflowResponse { ResponseError = $"Failed to abandon release plan: {ex.Message}" };
            }
        }

        private const string ManualAbandonmentReleaseProtection = "Cannot abandon a release plan after any SDK pull request has merged or any SDK is recorded as Released. Request a language-exclusion exception for the unreleased languages and contact SDK Release Support channel on Teams.";

        /// <summary>
        /// Checks one release-plan snapshot and live SDK PR states. Unverifiable data throws;
        /// callers must use the snapshot revision for their guarded write without retrying.
        /// </summary>
        public async Task<bool> IsEligibleToAbandonAsync(ReleasePlanWorkItem plan, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(plan);
            if (string.Equals(plan.Status, "Finished", StringComparison.OrdinalIgnoreCase)
                || string.Equals(plan.Status, "Abandoned", StringComparison.OrdinalIgnoreCase)
                || plan.SDKInfo?.Any(sdk => string.Equals(sdk?.ReleaseStatus, "Released", StringComparison.OrdinalIgnoreCase)) == true)
            {
                return false;
            }
            if (plan.WorkItemId <= 0 || plan.Revision <= 0 || plan.SDKInfo == null || plan.SDKInfo.Any(sdk => sdk == null))
            {
                throw new InvalidOperationException("Cannot verify the release plan revision or SDK details. No changes made.");
            }
            if (!new[] { "New", "Not Started", "In Progress" }.Contains(plan.Status, StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Cannot abandon a release plan with an unknown or inactive state. No changes made.");
            }
            // Live GitHub checks and the guarded ADO write are not cross-service atomic.
            foreach (var (repoName, number) in GetSdkPullRequests(plan))
            {
                ct.ThrowIfCancellationRequested();
                var pr = await githubService.GetPullRequestAsync("Azure", repoName, number, ct).WaitAsync(ct);
                ct.ThrowIfCancellationRequested();
                if (pr == null || pr.State.Value is not (ItemState.Open or ItemState.Closed))
                {
                    throw new InvalidOperationException($"Could not verify the current SDK pull request state for https://github.com/Azure/{repoName}/pull/{number}. No changes made.");
                }
                if (pr.Merged)
                {
                    return false;
                }
            }
            return true;
        }

        private static HashSet<(string RepoName, int Number)> GetSdkPullRequests(ReleasePlanWorkItem plan)
        {
            var pullRequests = new HashSet<(string RepoName, int Number)>();
            foreach (var sdk in plan.SDKInfo.Where(sdk => !string.IsNullOrWhiteSpace(sdk.SdkPullRequestUrl)))
            {
                var language = SdkLanguageHelpers.GetSdkLanguage(sdk.Language?.Trim() ?? "");
                var repo = SdkLanguageHelpers.GetRepoName(language)
                    ?? throw new InvalidOperationException("Cannot verify the language of a linked SDK pull request.");
                var match = Regex.Match(sdk.SdkPullRequestUrl,
                    $@"\Ahttps://github\.com/Azure/{Regex.Escape(repo)}/pull/(?<number>[0-9]+)/?\z",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
                if (!match.Success || !int.TryParse(match.Groups["number"].Value, NumberStyles.None,
                    CultureInfo.InvariantCulture, out var number) || number <= 0)
                {
                    throw new InvalidOperationException("Cannot verify a linked SDK pull request URL. Expected a public Azure SDK repository matching its language and a positive pull request number. No changes made.");
                }
                pullRequests.Add((repo, number));
            }
            return pullRequests;
        }

        private string ResolveProductType(string productTreeId, ProductType productType, string previousProductType, ProductInfo? triageProductInfo)
        {
            var resolvedType = productType;
            var source = "explicit productType parameter";
            if (resolvedType == ProductType.Unknown)
            {
                resolvedType = ProductTypeExtensions.FromAdoFieldValue(previousProductType);
                source = "saved or previous release plan";
            }
            if (resolvedType == ProductType.Unknown)
            {
                resolvedType = ProductTypeExtensions.FromAdoFieldValue(triageProductInfo?.ProductType);
                source = "triage work item";
            }
            if (resolvedType != ProductType.Unknown)
            {
                logger.LogInformation("Resolved product type {ProductType} for product ID {ProductTreeId} from {Source}.", resolvedType, productTreeId, source);
            }
            return resolvedType.ToAdoFieldValue();
        }

        private ReleasePlanResponse MissingProductTypeResponse(string productTreeId)
        {
            logger.LogWarning("Product type could not be determined for product ID {ProductTreeId}. Requesting product type from user.", productTreeId);
            return new ReleasePlanResponse
            {
                ResponseError = $"Product type could not be determined for product ID '{productTreeId}'. Please provide the product type before saving the release plan.",
                NextSteps = ["Ask the user to provide the product type. Allowed values are: Offering, Feature, Sku. Then re-run the update release plan command/tool with productType (CLI: --product-type)."]
            };
        }

        /// <summary>
        /// Updates an existing release plan with new details using its exact Azure DevOps work item ID.
        /// Runs the @azure-tools/typespec-metadata emitter to resolve package names and updates SDK details.
        /// </summary>
        [McpServerTool(Name = UpdateReleasePlanToolName), Description("Update an existing release plan. Updates spec PR URL, TypeSpec project path, SDK release type, and optionally service/product IDs. " +
            "Product type precedence is explicit productType, saved/previous release plan for the same product, then matching triage work item. This also applies when the product ID is already saved on the plan. " +
            "Product type lookups run only when productType is Unknown. When a product ID is provided, product name and product lifecycle are refreshed from a matching triage work item even if productType is explicit. Otherwise triage is queried only if the type is unresolved. " +
            "If the product type cannot be determined, ask the user for productType (allowed values: Offering, Feature, Sku) and retry; no changes are saved without it. " +
            "Runs TypeSpec metadata emitter to resolve package names and updates SDK details. Requires the exact Azure DevOps work item ID; never selects a plan by spec PR URL or TypeSpec project path. " +
            "Optionally saves a supplied spec commit SHA; omission preserves the saved SHA.")]
        public async Task<ReleasePlanResponse> UpdateReleasePlan(string typeSpecProjectPath, string specPullRequestUrl = "", string sdkReleaseType = "", [Description("Required exact Azure DevOps release-plan work item ID.")] int workItemId = 0, string serviceTreeId = "", string productTreeId = "", ProductType productType = ProductType.Unknown, CancellationToken ct = default, string specCommitSha = "")
        {
            try
            {
                if (workItemId <= 0)
                {
                    return new ReleasePlanResponse { ResponseError = "A positive work item ID is required to update a release plan." };
                }
                sdkReleaseType = sdkReleaseType?.ToLower() ?? "";

                var sdkReleaseTypeMappings = new Dictionary<string, string>
                {
                    { "ga", "stable" },
                    { "preview", "beta" }
                };
                if (sdkReleaseTypeMappings.TryGetValue(sdkReleaseType, out var mappedType))
                {
                    sdkReleaseType = mappedType;
                }

                var supportedReleaseTypes = new[] { "beta", "stable" };
                if (!supportedReleaseTypes.Contains(sdkReleaseType))
                {
                    return new ReleasePlanResponse { ResponseError = $"Invalid SDK release type. Supported release types are: {string.Join(", ", supportedReleaseTypes)}" };
                }

                if (!string.IsNullOrEmpty(specPullRequestUrl))
                {
                    ValidatePullRequestUrl(specPullRequestUrl);
                }

                if (string.IsNullOrEmpty(typeSpecProjectPath))
                {
                    return new ReleasePlanResponse { ResponseError = "TypeSpec project path is required." };
                }

                if (!string.IsNullOrEmpty(serviceTreeId) && !Guid.TryParse(serviceTreeId, out _))
                {
                    return new ReleasePlanResponse { ResponseError = $"Service tree ID '{serviceTreeId}' is not a valid GUID." };
                }

                if (!string.IsNullOrEmpty(productTreeId) && !Guid.TryParse(productTreeId, out _))
                {
                    return new ReleasePlanResponse { ResponseError = $"Product tree ID '{productTreeId}' is not a valid GUID." };
                }

                // Never fall back to another plan when the supplied work item cannot be found.
                var releasePlan = await devOpsService.GetReleasePlanForWorkItemAsync(workItemId, ct);
                if (releasePlan == null || releasePlan.WorkItemId != workItemId)
                {
                    return new ReleasePlanResponse { ResponseError = $"No release plan found for work item ID {workItemId}. No other plan was selected." };
                }

                // Resolve TypeSpec project relative path
                string specProject;
                bool isMgmt;
                if (typeSpecHelper.IsUrl(typeSpecProjectPath))
                {
                    specProject = typeSpecHelper.GetTypeSpecProjectRelativePathFromUrl(typeSpecProjectPath);
                    isMgmt = typeSpecHelper.IsTypeSpecUrlForMgmtPlane(typeSpecProjectPath);
                }
                else
                {
                    specProject = typeSpecHelper.GetTypeSpecProjectRelativePath(typeSpecProjectPath);
                    isMgmt = typeSpecHelper.IsTypeSpecProjectForMgmtPlane(typeSpecProjectPath);
                }

                if(string.IsNullOrEmpty(specProject))
                {
                    logger.LogWarning("Failed to identify a TypeSpec project path from {typeSpecProjectPath}", typeSpecProjectPath);
                    return new ReleasePlanResponse
                    {
                        ResponseError = $"Could not resolve a TypeSpec project from '{typeSpecProjectPath}'. " +
                            "Provide the absolute path to the TypeSpec project directory, a URL to the TypeSpec project in the azure-rest-api-specs or azure-rest-api-specs-pr repository, " +
                            "or run this command from within a local clone of one of those repositories.",
                        NextSteps = ["Provide the absolute path or a valid azure-rest-api-specs / azure-rest-api-specs-pr URL to the TypeSpec project, or run this command from within a local clone of one of those repositories."]
                    };
                }
                               
                logger.LogInformation("Found release plan work item {WorkItemId} to update", releasePlan.WorkItemId);

                // Validate spec PR against release type if both are available
                if (!string.IsNullOrEmpty(specPullRequestUrl) && releasePlan.ApiReleaseType != ApiReleaseType.Unknown)
                {
                    ValidateSpecPullRequestForReleaseType(specPullRequestUrl, releasePlan.ApiReleaseType);
                }

                // Update release plan fields
                var fieldsToUpdate = new Dictionary<string, string>
                {
                    { "Custom.SDKtypetobereleased", sdkReleaseType },
                    { "Custom.ApiSpecProjectPath", specProject },
                };

                if (!string.IsNullOrEmpty(specCommitSha))
                {
                    fieldsToUpdate[ReleasePlanWorkItem.SpecCommitSHAField] = specCommitSha;
                }

                if (!string.IsNullOrEmpty(serviceTreeId))
                {
                    fieldsToUpdate["Custom.ServiceTreeID"] = serviceTreeId;
                }

                if (!string.IsNullOrEmpty(productTreeId))
                {
                    fieldsToUpdate["Custom.ProductServiceTreeID"] = productTreeId;
                }

                var effectiveProductTreeId = string.IsNullOrEmpty(productTreeId) ? releasePlan.ProductTreeId : productTreeId;
                if (!string.IsNullOrEmpty(effectiveProductTreeId))
                {
                    var previousProductType = string.Equals(effectiveProductTreeId, releasePlan.ProductTreeId, StringComparison.OrdinalIgnoreCase)
                        ? releasePlan.ProductType : string.Empty;
                    // Get product type from previous release plans.
                    if (productType == ProductType.Unknown && ProductTypeExtensions.FromAdoFieldValue(previousProductType) == ProductType.Unknown)
                    {
                        previousProductType = await devOpsService.GetProductTypeFromPreviousReleasePlansAsync(
                            effectiveProductTreeId, releasePlan.WorkItemId, releasePlan.IsTestReleasePlan, ct);
                    }

                    ProductInfo? triageProductInfo = null;
                    if (!string.IsNullOrEmpty(productTreeId) ||
                        (productType == ProductType.Unknown && ProductTypeExtensions.FromAdoFieldValue(previousProductType) == ProductType.Unknown))
                    {
                        triageProductInfo = await devOpsService.GetProductInfoFromTriageWorkItemAsync(effectiveProductTreeId, ct);
                    }
                    var resolvedProductType = ResolveProductType(effectiveProductTreeId, productType, previousProductType, triageProductInfo);
                    if (string.IsNullOrEmpty(resolvedProductType))
                    {
                        return MissingProductTypeResponse(effectiveProductTreeId);
                    }

                    if (!string.IsNullOrEmpty(productTreeId) && triageProductInfo != null)
                    {
                        if (!string.IsNullOrEmpty(triageProductInfo.ProductName))
                        {
                            fieldsToUpdate["Custom.ProductName"] = triageProductInfo.ProductName;
                        }
                        if (!string.IsNullOrEmpty(triageProductInfo.ProductLifecycle))
                        {
                            fieldsToUpdate["Custom.ProductLifecycle"] = triageProductInfo.ProductLifecycle;
                        }
                    }

                    fieldsToUpdate["Custom.ProductType"] = resolvedProductType;
                }

                await devOpsService.UpdateWorkItemAsync(releasePlan.WorkItemId, fieldsToUpdate, releasePlan.Revision, ct);
                logger.LogInformation("Updated release plan fields for work item {WorkItemId}", releasePlan.WorkItemId);

                // Update spec PR on the API spec child work item only if provided and different from current
                if (!string.IsNullOrEmpty(specPullRequestUrl) &&
                    (string.IsNullOrEmpty(releasePlan.ActiveSpecPullRequest) || !releasePlan.ActiveSpecPullRequest.Equals(specPullRequestUrl, StringComparison.OrdinalIgnoreCase)))
                {
                    await devOpsService.UpdateSpecPullRequestAsync(releasePlan.WorkItemId, specPullRequestUrl, ct);
                    logger.LogInformation("Updated spec PR URL in release plan {WorkItemId}", releasePlan.WorkItemId);
                }

                // Run TypeSpec metadata emitter to get package names
                List<PackageInfo>? resolvedPackages = null;
                if (!typeSpecHelper.IsUrl(typeSpecProjectPath) && TypeSpecProject.IsValidTypeSpecProjectPath(typeSpecProjectPath))
                {
                    var tspProject = await typeSpecHelper.ParseTypeSpecProjectAsync(typeSpecProjectPath, npxHelper, logger, ct);
                    resolvedPackages = tspProject?.Packages;
                }
                else if (typeSpecHelper.IsUrl(typeSpecProjectPath))
                {
                    logger.LogWarning("Cannot run TypeSpec metadata emitter for URL-based TypeSpec project paths. Skipping emitter.");
                }

                if (resolvedPackages != null && resolvedPackages.Count > 0)
                {
                    logger.LogInformation("Resolved {count} package names from TypeSpec metadata emitter", resolvedPackages.Count);
                    var sdkInfos = resolvedPackages.Select(p => new SDKInfo
                    {
                        Language = p.Language.ToWorkItemString(),
                        IsProvisioning = p.IsProvisioning,
                        PackageName = p.PackageName ?? string.Empty
                    }).ToList();

                    var supportedLanguages = releasePlan.IsManagementPlane ? languagesforMgmtplane : supportedLanguagesforDataplane;
                    sdkInfos = [.. sdkInfos.Where(sdk => supportedLanguages.Contains(sdk.Language))];
                    var updated = await devOpsService.UpdateReleasePlanSDKDetailsAsync(releasePlan.WorkItemId, sdkInfos, ct);
                    if (!updated)
                    {
                        logger.LogWarning("Failed to update SDK package details in release plan {WorkItemId}", releasePlan.WorkItemId);
                    }
                }
                else
                {
                    logger.LogWarning("No package names resolved from TypeSpec metadata emitter for {typeSpecProjectPath}", typeSpecProjectPath);
                }

                releasePlan = await devOpsService.GetReleasePlanForWorkItemAsync(releasePlan.WorkItemId, ct);

                if (releasePlan == null)
                {
                    return new ReleasePlanResponse { ResponseError = "Failed to retrieve updated release plan after update." };
                }

                // Check API spec readiness if release plan has a spec PR
                var activeSpecPr = !string.IsNullOrEmpty(releasePlan.ActiveSpecPullRequest) ? releasePlan.ActiveSpecPullRequest : specPullRequestUrl;
                if (!string.IsNullOrEmpty(activeSpecPr))
                {
                    var prNumber = ParsePullRequestNumberFromUrl(activeSpecPr);
                    if (prNumber > 0)
                    {
                        var specReadiness = await CheckApiReadyForSDKGeneration(specProject, prNumber, releasePlan.WorkItemId, ct);
                        if (specReadiness.Status == "Success")
                        {
                            releasePlan.IsSpecApproved = true;
                        }

                        // For private preview release plans, mark as finished if spec PR is merged
                        releasePlan = await MarkPrivatePreviewReleasePlanFinishedIfSpecMergedAsync(releasePlan, specPullRequestUrl, ct);
                    }
                }

                return new ReleasePlanResponse
                {
                    Message = $"Successfully updated release plan {releasePlan.WorkItemId}.",
                    ReleasePlanDetails = releasePlan,
                    TypeSpecProject = specProject,
                    PackageType = isMgmt ? SdkType.Management : SdkType.Dataplane
                };
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to update release plan");
                return new ReleasePlanResponse { ResponseError = $"Failed to update release plan: {ex.Message}" };
            }
        }

        private void ValidatePullRequestUrl(string specPullRequestUrl)
        {
            if (string.IsNullOrEmpty(specPullRequestUrl))
            {
                throw new Exception("API spec pull request URL is required for this release plan operation.");
            }

            var match = PullRequestUrlRegex().Match(specPullRequestUrl);

            if (!match.Success)
            {
                throw new Exception($"Invalid spec pull request URL '{specPullRequestUrl}'. It should be a valid GitHub pull request to azure-rest-api-specs or azure-rest-api-specs-pr repo.");
            }
        }

        private static void ValidateSpecPullRequestForReleaseType(string specPullRequestUrl, ApiReleaseType apiReleaseType)
        {
            var error = apiReleaseType.ValidateSpecPullRequest(specPullRequestUrl);
            if (error != null)
            {
                throw new Exception(error);
            }
        }

        /// <summary>
        /// Extracts the pull request number from a spec pull request URL.
        /// </summary>
        private static int ParsePullRequestNumberFromUrl(string pullRequestUrl)
        {
            if (string.IsNullOrEmpty(pullRequestUrl))
            {
                return 0;
            }

            var match = Regex.Match(pullRequestUrl, @"/pull/(\d+)");
            return match.Success ? int.Parse(match.Groups[1].Value) : 0;
        }

        /// <summary>
        /// For private preview release plans, checks whether the associated spec pull request has been merged
        /// and, if so, marks the release plan work item as Finished. This only applies to private preview
        /// release plans with an available spec PR.
        /// </summary>
        private async Task<ReleasePlanWorkItem> MarkPrivatePreviewReleasePlanFinishedIfSpecMergedAsync(ReleasePlanWorkItem releasePlan, string specPullRequestUrl, CancellationToken ct)
        {
            if (releasePlan.ApiReleaseType != ApiReleaseType.PrivatePreview)
            {
                return releasePlan;
            }

            var activeSpecPr = !string.IsNullOrEmpty(releasePlan.ActiveSpecPullRequest) ? releasePlan.ActiveSpecPullRequest : specPullRequestUrl;
            if (string.IsNullOrEmpty(activeSpecPr))
            {
                return releasePlan;
            }

            var prNumber = ParsePullRequestNumberFromUrl(activeSpecPr);
            if (prNumber <= 0)
            {
                return releasePlan;
            }

            var isPrivateSpec = activeSpecPr.Contains(PRIVATE_SPECS_REPO, StringComparison.OrdinalIgnoreCase);
            var specRepoName = isPrivateSpec ? PRIVATE_SPECS_REPO : PUBLIC_SPECS_REPO;
            var specPr = await githubService.GetPullRequestAsync(REPO_OWNER, specRepoName, prNumber, ct);
            if (specPr?.Merged == true)
            {
                await devOpsService.UpdateWorkItemAsync(releasePlan.WorkItemId, new Dictionary<string, string>
                    {
                        { "System.State", "Finished" }
                    }, ct);
                logger.LogInformation("Private preview release plan {WorkItemId} marked as Finished because spec PR is merged", releasePlan.WorkItemId);
                releasePlan.Status = "Finished";
            }

            return releasePlan;
        }

        /// <summary>
        /// Resolves the email address of the spec pull request author by mapping the PR author's
        /// GitHub username to their user profile. Returns an empty string when the author or email
        /// cannot be determined.
        /// </summary>
        private async Task<string> ResolveSpecPullRequestAuthorEmailAsync(string specPullRequestUrl, CancellationToken ct)
        {
            var prNumber = ParsePullRequestNumberFromUrl(specPullRequestUrl);
            if (prNumber <= 0)
            {
                return string.Empty;
            }

            var isPrivateSpec = specPullRequestUrl.Contains(PRIVATE_SPECS_REPO, StringComparison.OrdinalIgnoreCase);
            var specRepoName = isPrivateSpec ? PRIVATE_SPECS_REPO : PUBLIC_SPECS_REPO;
            var specPr = await githubService.GetPullRequestAsync(REPO_OWNER, specRepoName, prNumber, ct);
            var authorLogin = specPr?.User?.Login;
            if (string.IsNullOrEmpty(authorLogin))
            {
                logger.LogWarning("Could not determine spec PR author for '{specPullRequestUrl}'.", specPullRequestUrl);
                return string.Empty;
            }

            logger.LogInformation("Resolving email for spec PR author '{authorLogin}'.", authorLogin);
            var userProfile = await userHelper.GetUserProfile(authorLogin, ct);
            return userProfile?.Aad?.EmailAddress ?? string.Empty;
        }

        private string? ValidateTargetReleaseMonth(string? targetReleaseMonthYear, out string normalizedTargetReleaseMonth)
        {
            normalizedTargetReleaseMonth = targetReleaseMonthYear ?? string.Empty;
            if (string.IsNullOrWhiteSpace(targetReleaseMonthYear) || ReleasePlanWorkItem.IsAutoSDKReleaseMonth(targetReleaseMonthYear))
            {
                normalizedTargetReleaseMonth = ReleasePlanWorkItem.AutoSDKReleaseMonth;
                return null;
            }

            if (!DateTime.TryParseExact(targetReleaseMonthYear, "MMMM yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var targetMonth))
            {
                return $"Invalid SDK release target month '{targetReleaseMonthYear}'. Use 'Month YYYY' with a full English month name and a four-digit year.";
            }

            var now = _timeProvider.GetUtcNow();
            var currentMonth = new DateTime(now.Year, now.Month, 1);
            if (targetMonth < currentMonth)
            {
                return $"SDK release target month '{targetReleaseMonthYear}' is in the past. Choose {currentMonth.ToString("MMMM yyyy", CultureInfo.InvariantCulture)} or later (UTC).";
            }

            return null;
        }

        private async Task ValidateCreateReleasePlanInputAsync(string typeSpecProjectPath, string serviceTreeId, string productTreeId, string specPullRequestUrl, ApiReleaseType apiReleaseType, CancellationToken ct)
        {
            if (!string.IsNullOrEmpty(specPullRequestUrl))
            {
                ValidatePullRequestUrl(specPullRequestUrl);
            }

            if (string.IsNullOrEmpty(typeSpecProjectPath))
            {
                throw new Exception("TypeSpec project path is empty. Cannot create a release plan without a TypeSpec project root path");
            }

            // Skip filesystem validation for URLs since GetSpecRepoRootPath expects local paths
            // For Private Preview, allow private spec repos
            if (!typeSpecHelper.IsUrl(typeSpecProjectPath) && apiReleaseType != ApiReleaseType.PrivatePreview)
            {
                var repoRoot = typeSpecHelper.GetSpecRepoRootPath(typeSpecProjectPath);

                // When this command is run from a language SDK repository (or any other directory) with a
                // relative path, the path does not resolve within the azure-rest-api-specs(-pr) repository.
                // In that case, guide the user instead of incorrectly reporting a private-repo error.
                bool isSpecRepo = false;
                if (!string.IsNullOrEmpty(repoRoot))
                {
                    try
                    {
                        isSpecRepo = await typeSpecHelper.IsRepoPathForSpecRepoAsync(repoRoot, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogDebug(ex, "Failed to determine whether '{RepoRoot}' is an azure-rest-api-specs(-pr) repository; falling back to user guidance.", repoRoot);
                        isSpecRepo = false;
                    }
                }

                if (!isSpecRepo)
                {
                    throw new Exception(
                        $"Could not locate the Azure REST API specs repository (azure-rest-api-specs or azure-rest-api-specs-pr) from the TypeSpec project path '{typeSpecProjectPath}'. " +
                        "If you are running this from a language SDK repository or another directory, provide the absolute path to the TypeSpec project, " +
                        "or run this command from within a local clone of the Azure/azure-rest-api-specs repository.");
                }

                // Ensure a release plan is created only if the API specs pull request is in a public repository.
                if (!await typeSpecHelper.IsRepoPathForPublicSpecRepoAsync(repoRoot, ct))
                {
                    throw new Exception("""
                        SDK generation and release require the API specs pull request to be in the public azure-rest-api-specs repository.
                        Please create a pull request in the public Azure/azure-rest-api-specs repository to move your specs changes to public.
                        A release plan cannot be created for SDK generation using a pull request in a private repository.
                        Use Private Preview API release type if you are working with a private spec repository.
                        """);
                }
            }

            if (!string.IsNullOrWhiteSpace(serviceTreeId) && !Guid.TryParse(serviceTreeId, out _))
            {
                throw new Exception($"Service tree ID '{serviceTreeId}' is not a valid GUID.");
            }

            if (!string.IsNullOrWhiteSpace(productTreeId) && !Guid.TryParse(productTreeId, out _))
            {
                throw new Exception($"Product tree ID '{productTreeId}' is not a valid GUID.");
            }
        }

        [McpServerTool(Name = CreateReleasePlanToolName), Description("Create a release plan for a TypeSpec project and API release type. Reuses unfinished matching plans; finished plans do not block creation. API release types support Private Preview, Public Preview, and GA. Service ID and product ID are optional and will be resolved from existing release plans when available. Optionally saves a supplied spec commit SHA.")]
        public async Task<ReleasePlanResponse> CreateReleasePlan(IProgress<ProgressNotificationValue>? progress, string typeSpecProjectPath, [Description(TargetReleaseMonthDescription)] string targetReleaseMonthYear, string apiReleaseType, string specPullRequestUrl = "", string serviceTreeId = "", string productTreeId = "", bool isTestReleasePlan = false, CancellationToken ct = default, string specCommitSha = "")
        {
            try
            {         
                // Validate and map API release type
                if (!ApiReleaseTypeExtensions.TryParseFromUserInput(apiReleaseType, out var parsedApiReleaseType))
                {
                    return new ReleasePlanResponse { ResponseError = $"Invalid API release type '{apiReleaseType}'. Supported values are: Private Preview, Public Preview, GA" };
                }

                var targetMonthError = ValidateTargetReleaseMonth(targetReleaseMonthYear, out targetReleaseMonthYear);
                if (targetMonthError != null)
                {
                    return new ReleasePlanResponse { ResponseError = targetMonthError };
                }

                // SDK release type is always derived from the API release type to prevent
                // a stable SDK release from a preview API version.
                var sdkReleaseType = parsedApiReleaseType.GetDefaultSdkReleaseType();

                await ValidateCreateReleasePlanInputAsync(typeSpecProjectPath, serviceTreeId, productTreeId, specPullRequestUrl, parsedApiReleaseType, ct);

                // Validate spec PR against release type
                ValidateSpecPullRequestForReleaseType(specPullRequestUrl, parsedApiReleaseType);

                // Handle both URLs and local paths for TypeSpec projects
                bool isValidTypeSpec;
                bool isMgmt;
                string specProject;
                if (typeSpecHelper.IsUrl(typeSpecProjectPath))
                {
                    // URL path
                    isValidTypeSpec = typeSpecHelper.IsValidTypeSpecProjectUrl(typeSpecProjectPath);
                    isMgmt = typeSpecHelper.IsTypeSpecUrlForMgmtPlane(typeSpecProjectPath);
                    specProject = typeSpecHelper.GetTypeSpecProjectRelativePathFromUrl(typeSpecProjectPath);
                }
                else
                {
                    // Local file path
                    isValidTypeSpec = typeSpecHelper.IsValidTypeSpecProjectPath(typeSpecProjectPath);
                    isMgmt = typeSpecHelper.IsTypeSpecProjectForMgmtPlane(typeSpecProjectPath);
                    specProject = typeSpecHelper.GetTypeSpecProjectRelativePath(typeSpecProjectPath);
                }

                // Check environment variable to determine if this should be a test release plan
                var isAgentTesting = environmentHelper.GetBooleanVariable("AZSDKTOOLS_AGENT_TESTING", false);
                if (isAgentTesting)
                {
                    isTestReleasePlan = true;
                    logger.LogInformation("AZSDKTOOLS_AGENT_TESTING environment variable is set to true, creating test release plan");
                }

                // Run TypeSpec metadata emitter to get API version (local paths only)
                TypeSpecProject? typeSpecMetadata = null;
                if (!typeSpecHelper.IsUrl(typeSpecProjectPath))
                {
                    typeSpecMetadata = await typeSpecHelper.ParseTypeSpecProjectAsync(typeSpecProjectPath, npxHelper, logger, ct);
                }
                else
                {
                    logger.LogWarning("Cannot run TypeSpec metadata emitter for URL-based TypeSpec project paths. Skipping API version extraction.");
                }

                // Fail create release plan for public preview and GA if TypeSpec metadata is not available. Private preview spec may not have emitter config.
                // A failed emitter run returns a project with no packages instead of null, so check for packages too.
                if ((typeSpecMetadata == null || typeSpecMetadata.Packages.Count == 0) && parsedApiReleaseType != ApiReleaseType.PrivatePreview && !typeSpecHelper.IsUrl(typeSpecProjectPath))
                {
                    var error = $"Failed to get SDK packages from TypeSpec metadata for project path '{typeSpecProjectPath}'. No release plan was created. Run `pnpm ci` from the specs repository root to install the configured dependencies, including '@azure-tools/typespec-metadata'. Ensure the TypeSpec project is valid and contains a tspconfig.yaml, then compile using tsp compile.";
                    return new ReleasePlanResponse
                    {
                        ResponseError = error,
                        NextSteps = ["Run `pnpm ci` from the specs repository root, then ensure the TypeSpec project is valid, contains a tspconfig.yaml, and compiles using tsp compile."],
                        TypeSpecProject = typeSpecProjectPath,
                    };
                }

                // Extract API version from the parsed metadata
                var apiVersion = ExtractApiVersionFromMetadata(typeSpecMetadata?.Packages);
                // Check if a release plan already exists with the same TypeSpec project path and API version
                if (!string.IsNullOrEmpty(apiVersion))
                {
                    logger.LogInformation("Checking for existing release plan with TypeSpec project '{SpecProject}' and API version '{ApiVersion}'.", specProject, apiVersion);
                    var existingReleasePlanWithSameVersion = await devOpsService.GetReleasePlanByTypeSpecProjectPathAndApiVersionAsync(specProject, apiVersion, parsedApiReleaseType, includeFinishedPlans: false, isTestReleasePlan: isTestReleasePlan, ct: ct);
                    if (existingReleasePlanWithSameVersion != null)
                    {
                        logger.LogInformation("Found existing release plan {ReleasePlanId} (work item {WorkItemId}) with the same TypeSpec project path and API version. Returning existing plan instead of creating a new one.",
                            existingReleasePlanWithSameVersion.ReleasePlanId, existingReleasePlanWithSameVersion.WorkItemId);
                        
                        return await AddCreateReleasePlanScheduleRiskGuidanceAsync(
                            new ReleasePlanResponse
                            {
                                ReleasePlanDetails = existingReleasePlanWithSameVersion,
                                Message = $"An existing release plan (ID: {existingReleasePlanWithSameVersion.ReleasePlanId}) was found for TypeSpec project '{specProject}' with API version '{apiVersion}'. No new release plan was created.",
                                TypeSpecProject = specProject,
                                NextSteps = ["Review the existing release plan and use it for your SDK release."]
                            },
                            specPullRequestUrl,
                            ct);
                    }
                }

                // Get service and product id from previous release plan
                string productName = Path.GetFileName(specProject);
                string previousProductType = string.Empty;
                string productLifecycle = string.Empty;
                if (string.IsNullOrEmpty(serviceTreeId) || string.IsNullOrEmpty(productTreeId))
                {
                    logger.LogInformation("Service and product id are not available. Checking for a previous release plan with same TypeSpec project {specProject}", specProject);
                    // Get product and service tree Id from existing release plan.
                    var productDetails = await devOpsService.GetProductInfoByTypeSpecProjectPathAsync(specProject, ct);
                    if (productDetails != null)
                    {
                        logger.LogInformation("Found product details for TypeSpec project {specProject} from previous release plans.", specProject);
                        serviceTreeId = string.IsNullOrEmpty(serviceTreeId) ? productDetails?.ServiceId ?? string.Empty : serviceTreeId;
                        productTreeId = string.IsNullOrEmpty(productTreeId) ? productDetails?.ProductServiceTreeId ?? string.Empty : productTreeId;

                        // Copy product name, product type and product lifecycle from the previous release plan
                        if (!string.IsNullOrEmpty(productDetails?.ProductName))
                        {
                            productName = productDetails.ProductName;
                        }
                        if (string.Equals(productTreeId, productDetails?.ProductServiceTreeId, StringComparison.OrdinalIgnoreCase))
                        {
                            previousProductType = productDetails?.ProductType ?? string.Empty;
                        }
                        productLifecycle = productDetails?.ProductLifecycle ?? string.Empty;
                    }

                    if (string.IsNullOrEmpty(serviceTreeId) || string.IsNullOrEmpty(productTreeId))
                    {
                        logger.LogInformation("Service and/or product ID could not be resolved from previous release plans for TypeSpec project {specProject}. Creating release plan without unresolved IDs.", specProject);
                    }
                }

                if (string.IsNullOrEmpty(apiVersion) && isValidTypeSpec && !string.IsNullOrEmpty(specProject))
                {
                    // This fallback is required for TypeSpec projects such as Compute that support multiple API versions. The metadata emitter does not provide an API version for these projects.
                    logger.LogInformation("API version is not available for the project. Checking for an existing in-progress release plan for TypeSpec project: {specProject} with API release type: {apiReleaseType}", specProject, parsedApiReleaseType.ToDisplayLabel());
                    var existingReleasePlan = await devOpsService.GetReleasePlanByTypeSpecProjectPathAsync(specProject, apiReleaseType: parsedApiReleaseType, ct: ct, isTestReleasePlan: isTestReleasePlan);
                    if (existingReleasePlan != null)
                    {
                        return await AddCreateReleasePlanScheduleRiskGuidanceAsync(
                            new ReleasePlanResponse
                            {
                                Message = $"An active release plan already exists for the TypeSpec project: {specProject}. "
                                +  $"Release plan link: {existingReleasePlan.ReleasePlanLink}",
                                ReleasePlanDetails = existingReleasePlan,
                                NextSteps = ["Use the existing release plan returned in this response."]
                            },
                            specPullRequestUrl,
                            ct);
                    }
                }

                // Check for existing release plan for the given pull request URL (only if spec PR is provided).
                if (!string.IsNullOrEmpty(specPullRequestUrl))
                {
                    logger.LogInformation("Checking for existing release plan for pull request URL: {specPullRequestUrl}", specPullRequestUrl);
                    var existingReleasePlan = await devOpsService.GetReleasePlanAsync(specPullRequestUrl, parsedApiReleaseType, includeFinishedPlans: false, isTestReleasePlan: isTestReleasePlan, ct: ct);
                    if (existingReleasePlan != null && existingReleasePlan.WorkItemId > 0)
                    {
                        return await AddCreateReleasePlanScheduleRiskGuidanceAsync(
                            new ReleasePlanResponse
                            {
                                Message = $"A {parsedApiReleaseType.ToDisplayLabel()} release plan already exists for the pull request: {specPullRequestUrl}. Release plan link: {existingReleasePlan.ReleasePlanLink}",
                                ReleasePlanDetails = existingReleasePlan
                            },
                            specPullRequestUrl,
                            ct);
                    }
                }

                var resolvedProductType = string.Empty;
                if (!string.IsNullOrEmpty(productTreeId))
                {
                    ProductInfo? triageProductInfo = null;
                    if (ProductTypeExtensions.FromAdoFieldValue(previousProductType) == ProductType.Unknown)
                    {
                        previousProductType = await devOpsService.GetProductTypeFromPreviousReleasePlansAsync(
                            productTreeId, 0, isTestReleasePlan, ct);
                    }
                    if (ProductTypeExtensions.FromAdoFieldValue(previousProductType) == ProductType.Unknown)
                    {
                        triageProductInfo = await devOpsService.GetProductInfoFromTriageWorkItemAsync(productTreeId, ct);
                    }
                    resolvedProductType = ResolveProductType(productTreeId, ProductType.Unknown, previousProductType, triageProductInfo);
                    if (string.IsNullOrEmpty(resolvedProductType))
                    {
                        logger.LogWarning("Product type could not be determined for product ID {ProductTreeId}. Creating release plan without product type.", productTreeId);
                    }
                }

                List<string> warnings = [];
                List<string> nextSteps = [];
                if (!string.IsNullOrEmpty(productTreeId) && string.IsNullOrEmpty(resolvedProductType))
                {
                    warnings.Add($"Product type could not be determined for product ID '{productTreeId}'. The release plan was created without a product type.");
                    nextSteps.Add("Provide the product type when updating the release plan (CLI: --product-type; allowed values: Offering, Feature, Sku).");
                }
                var specType = isValidTypeSpec ? "TypeSpec" : "OpenAPI";
                logger.LogInformation("Attempting to retrieve current user email.");

                var userEmail = "";
                try
                {
                    userEmail = await userHelper.GetUserEmail(ct);
                    logger.LogInformation("User email for release plan submission: {userEmail}", userEmail);
                }
                catch (Exception ex)
                {
                    var warning = "Failed to retrieve user email. Proceeding without user email for release plan submission.";
                    warnings.Add(warning);
                    logger.LogWarning(ex, "Failed to retrieve user email. Proceeding without user email for release plan submission.");
                }

                // Only run the GitHub user ID to email mapping when the current user's email could not be resolved.
                if (string.IsNullOrEmpty(userEmail) && !string.IsNullOrEmpty(specPullRequestUrl))
                {
                    try
                    {
                        logger.LogInformation("User email not available. Attempting to resolve spec PR author email for release plan submission.");
                        userEmail = await ResolveSpecPullRequestAuthorEmailAsync(specPullRequestUrl, ct);
                        logger.LogInformation("Resolved spec PR author email for release plan submission: {userEmail}", userEmail);
                    }
                    catch (Exception ex)
                    {
                        var warning = "Failed to resolve spec PR author email. Proceeding without user email for release plan submission.";
                        warnings.Add(warning);
                        logger.LogWarning(ex, "Failed to resolve spec PR author email. Proceeding without user email for release plan submission.");
                    }
                }                

                var productDisplayName = productName;
                var releasePlan = new ReleasePlanWorkItem
                {
                    SDKReleaseMonth = targetReleaseMonthYear,
                    ServiceTreeId = serviceTreeId,
                    ProductTreeId = productTreeId,
                    SpecType = specType,
                    IsManagementPlane = isMgmt,
                    IsDataPlane = !isMgmt,
                    SpecPullRequests = string.IsNullOrEmpty(specPullRequestUrl) ? [] : [specPullRequestUrl],
                    IsTestReleasePlan = isTestReleasePlan,
                    SDKReleaseType = sdkReleaseType,
                    IsCreatedByAgent = true,
                    ReleasePlanSubmittedByEmail = userEmail,
                    APISpecProjectPath = specProject,
                    ProductName = productDisplayName,
                    ProductType = resolvedProductType,
                    ProductLifecycle = productLifecycle,
                    ApiReleaseType = parsedApiReleaseType,
                    SpecAPIVersion = apiVersion,
                    SpecCommitSHA = specCommitSha ?? string.Empty
                };

                var reporter = new ProgressReporter(progress, logger, totalSteps: 2, outputHelper);
                reporter.NextStep("Creating a release plan");
                var workItem = await devOpsService.CreateReleasePlanWorkItemAsync(releasePlan, ct);
                if (workItem == null)
                {
                    reporter.NextStep("Failed to create a release plan");
                    return new ReleasePlanResponse
                    {
                        ResponseError = "Failed to create release plan work item.",
                        TypeSpecProject = specProject,
                        PackageType = isMgmt? SdkType.Management : SdkType.Dataplane
                    };
                }
                else
                {
                    if (workItem.Id is int workItemId)
                    {
                        releasePlan.WorkItemId = workItemId;
                    }

                    if (workItem.Fields.TryGetValue("Custom.ReleasePlanID", out var value) && value is int releasePlanId)
                    {
                        releasePlan.ReleasePlanId = releasePlanId;
                    }
                    else
                    {
                        releasePlan.ReleasePlanId = releasePlan.WorkItemId;
                    }
                    
                    // Attempt to update SDK details                   
                    string sdkDetailsMessage = string.Empty;
                    var supportedLanguages = releasePlan.IsManagementPlane ? languagesforMgmtplane : supportedLanguagesforDataplane;

                    // Update SDK details in release plan for non private preview release plans.
                    if (parsedApiReleaseType != ApiReleaseType.PrivatePreview && typeSpecMetadata?.Packages != null)
                    {
                        // Convert resolved packages to SDKInfo list.
                        List<SDKInfo> sdkInfos = [.. typeSpecMetadata.Packages
                            .Where(p => !string.IsNullOrEmpty(p.PackageName))
                            .Select(p => new SDKInfo
                            {
                                Language = p.Language.ToWorkItemString(),
                                IsProvisioning = p.IsProvisioning,
                                PackageName = p.PackageName!
                            })];

                        sdkInfos = [.. sdkInfos.Where(sdk => supportedLanguages.Contains(sdk.Language))];
                        var updated = await devOpsService.UpdateReleasePlanSDKDetailsAsync(releasePlan.WorkItemId, sdkInfos, ct);
                        if (!updated)
                        {
                            logger.LogWarning("Failed to update SDK details in release plan");
                            warnings.Add("Failed to update SDK details in the release plan");
                            nextSteps.Add("Update SDK details in the release plan.");
                        }
                    }

                    var message = "Created release plan.";
                    reporter.NextStep(message);

                    // Refresh the release plan to get the latest details. This is best-effort and must
                    // never fail release plan creation, so any error here is logged and swallowed. If the
                    // refresh fails, the subsequent steps intentionally continue using the pre-refresh
                    // release plan details (already populated above) rather than skipping them.
                    try
                    {
                        releasePlan = await devOpsService.GetReleasePlanForWorkItemAsync(releasePlan.WorkItemId, ct);
                    }
                    catch (Exception refreshEx)
                    {
                        logger.LogWarning(refreshEx, "Failed to refresh release plan {WorkItemId} after creation.", releasePlan.WorkItemId);
                    }

                    // For private preview release plans, mark as finished if the spec PR is already merged.
                    // Unlike notification delivery, a failure here leaves the plan open indefinitely, so surface
                    // a warning and next step instead of silently swallowing the error.
                    if (releasePlan != null)
                    {
                        try
                        {
                            releasePlan = await MarkPrivatePreviewReleasePlanFinishedIfSpecMergedAsync(releasePlan, specPullRequestUrl, ct);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception markFinishedEx)
                        {
                            logger.LogWarning(markFinishedEx, "Failed to check spec PR merge status and mark private preview release plan {WorkItemId} as Finished.", releasePlan.WorkItemId);
                            warnings.Add("Failed to check whether the spec pull request is merged, so the private preview release plan could not be automatically marked as Finished.");
                            nextSteps.Add("Verify the spec pull request status and manually mark the release plan as Finished if it has already merged.");
                        }
                    }

                    // Notify the submitter without failing release plan creation.
                    try
                    {
                        // Recipient routing (To/CC) is owned by the email template.
                        var releasePlanEmail = new NewReleasePlanEmail(releasePlan);
                        var notificationResult = await notificationService.SendEmailNotificationAsync(releasePlanEmail, ct);
                        if (notificationResult.IsFailure)
                        {
                            logger.LogWarning("Failed to send release plan notification: {error}", notificationResult.ErrorMessage);
                            warnings.Add($"Failed to send release plan notification: {notificationResult.ErrorMessage}");
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception notifyEx)
                    {
                        logger.LogWarning(notifyEx, "Failed to send release plan notification.");
                        warnings.Add($"Failed to send release plan notification: {notifyEx.Message}");
                    }

                    var response = new ReleasePlanResponse
                    {
                        Message = message,
                        ReleasePlanDetails = releasePlan,
                        Warnings = warnings.Count > 0 ? warnings : null,
                        NextSteps = nextSteps.Count > 0 ? nextSteps : null,
                        TypeSpecProject = specProject,
                        PackageType = isMgmt ? SdkType.Management : SdkType.Dataplane
                    };
                    return await AddCreateReleasePlanScheduleRiskGuidanceAsync(response, specPullRequestUrl, ct);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to create release plan work item");
                // The DevOps service wraps the real ADO failure as an inner exception; surface it so callers can tell
                // a permission/rule-violation error apart from the generic wrapper message.
                var baseEx = ex.GetBaseException();
                var detail = baseEx.Message != ex.Message ? $"{ex.Message}: {baseEx.Message}" : ex.Message;
                var response = new ReleasePlanResponse { ResponseError = $"Failed to create release plan work item: {detail}" };
                if (baseEx is VssUnauthorizedException or VssServiceResponseException { HttpStatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden })
                {
                    response.NextSteps = ["Make sure you're authenticated with the Azure CLI (`az login --tenant microsoft.onmicrosoft.com`) and have work item creation permissions in the azure-sdk DevOps 'Release' project (https://aka.ms/azsdk/access)."];
                }
                return response;
            }
        }

        [McpServerTool(Name = UpdateSdkDetailsToolName), Description("Update the SDK details in the release plan work item. This tool is called to update SDK language and package name in the release plan work item." +
            " Provide path to typespec project.")]
        public async Task<DefaultCommandResponse> UpdateSDKDetailsInReleasePlan(int releasePlanWorkItemId, string typeSpecProjectPath, CancellationToken ct)
        {
            try
            {
                if (releasePlanWorkItemId <= 0)
                {
                    return new DefaultCommandResponse { ResponseError = "Invalid release plan ID." };
                }
                
                if (!typeSpecHelper.IsValidTypeSpecProjectPath(typeSpecProjectPath))
                {
                    return new DefaultCommandResponse { ResponseError = $"TypeSpec project path '{typeSpecProjectPath}' is invalid. Provide a TypeSpec project path that contains tspconfig.yaml" };
                }
                logger.LogInformation("Updating SDK details in release plan work item ID: {ReleasePlanWorkItemId}", releasePlanWorkItemId);

                // Parse TypeSpec project to resolve package names
                var typeSpecProject = await typeSpecHelper.ParseTypeSpecProjectAsync(typeSpecProjectPath, npxHelper, logger, ct);
                var resolvedPackages = typeSpecProject?.Packages;
                if (resolvedPackages == null)
                {
                    return new DefaultCommandResponse { ResponseError = $"Failed to parse TypeSpec project at {typeSpecProjectPath}." };
                }

                // Skip updating SDK details to avoid marking packages as missing emitter config when no SDK details are available.
                if (resolvedPackages.Count == 0)
                {
                    logger.LogDebug("No package details were identified in the TypeSpec project path {typeSpecProjectPath}", typeSpecProjectPath);
                    return new DefaultCommandResponse { Message = $"No package details were identified in the TypeSpec project path {typeSpecProjectPath}" };
                }

                // Get release plan. The resolver accepts either a Release Plan ID or a work item ID.
                var releasePlan = await devOpsService.ResolveReleasePlanByIdAsync(releasePlanWorkItemId, ct);
                if (releasePlan == null)
                {
                    return new DefaultCommandResponse { ResponseError = $"No release plan found with work item ID {releasePlanWorkItemId}" };
                }

                // The input may have been a Release Plan ID; use the resolved work item ID for writes.
                releasePlanWorkItemId = releasePlan.WorkItemId;

                var requiredLanguages = releasePlan.IsManagementPlane ? languagesforMgmtplane : languagesforDataplane;
                var supportedLanguages = releasePlan.IsManagementPlane ? languagesforMgmtplane : supportedLanguagesforDataplane;

                var resolvedKnownLanguagePackages = resolvedPackages
                    .Where(p => p.Language != SdkLanguage.Unknown)
                    .ToList();

                // Convert resolved packages to SDKInfo list. Empty package names are treated as missing
                // emitter configuration and handled below instead of failing early.
                List<SDKInfo> SdkInfos = resolvedKnownLanguagePackages
                    .Where(p => !string.IsNullOrEmpty(p.PackageName))
                    .Select(p => new SDKInfo
                    {
                        Language = p.Language.ToWorkItemString(),
                        IsProvisioning = p.IsProvisioning,
                        PackageName = p.PackageName!
                    })
                    .ToList();

                // A TypeSpec project may emit packages for languages the release plan does not track
                // (e.g. Rust, C++). Optional languages such as Go for data plane are part of the
                // supported set and must be updated. Skip any other detected language instead of
                // failing, so the tool still updates the supported languages it found.
                var skippedLanguages = resolvedKnownLanguagePackages
                    .Select(pkg => pkg.Language.ToWorkItemString())
                    .Where(lang => !supportedLanguages.Contains(lang))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                SdkInfos = SdkInfos
                    .Where(sdk => supportedLanguages.Contains(sdk.Language))
                    .ToList();

                StringBuilder sb = new();
                if (SdkInfos.Count > 0)
                {
                    // Update SDK package name and languages in work item
                    var updated = await devOpsService.UpdateReleasePlanSDKDetailsAsync(releasePlanWorkItemId, SdkInfos, ct);
                    if (!updated)
                    {
                        return new DefaultCommandResponse { ResponseError = "Failed to update release plan with SDK details." };
                    }
                    else
                    {
                        sb.Append("Updated SDK details in release plan.").AppendLine();
                        foreach (var sdk in SdkInfos)
                        {
                            sb.AppendLine($"Language: {sdk.Language}{(sdk.IsProvisioning ? " Provisioning" : "")}, Package name: {sdk.PackageName}");
                        }
                    }
                }
                if (skippedLanguages.Any())
                {
                    sb.AppendLine($"Note: The following detected languages are not tracked in the release plan and were skipped: {string.Join(", ", skippedLanguages)}");
                }

                // Check if any required language is missing emitter configuration in the TypeSpec project.
                // Preserve an existing Requested/Approved exclusion status so intentional exclusions are not
                // overwritten by the inferred MissingEmitterConfig state.
                var languagesMissingEmitterConfig = requiredLanguages
                    .Except(SdkInfos.Where(sdk => !sdk.IsProvisioning).Select(sdk => sdk.Language), StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var existingSdkInfos = releasePlan.SDKInfo ?? [];
                var languagesToMarkMissingEmitterConfig = languagesMissingEmitterConfig
                    .Where(lang => !existingSdkInfos.Any(info =>
                        string.Equals(info.Language, lang, StringComparison.OrdinalIgnoreCase)
                        && !info.IsProvisioning
                        && (string.Equals(info.ReleaseExclusionStatus, "Requested", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(info.ReleaseExclusionStatus, "Approved", StringComparison.OrdinalIgnoreCase))))
                    .ToList();
                if (languagesToMarkMissingEmitterConfig.Any())
                {
                    logger.LogDebug("Languages missing emitter configuration in TypeSpec project. Work Item: {releasePlanWorkItemId}, languages: {languagesMissingEmitterConfig}", releasePlanWorkItemId, string.Join(", ", languagesToMarkMissingEmitterConfig));
                    sb.AppendLine($"Important: The following languages have missing emitter configuration in the TypeSpec project: [{string.Join(", ", languagesToMarkMissingEmitterConfig)}]. SDK must be released for all required languages: [{string.Join(", ", requiredLanguages)}].");
                    sb.AppendLine("Add the emitter configuration for each missing language in tspconfig.yaml, or request exclusion justification if the language is intentionally excluded.");

                    // Mark languages with missing emitter configuration in the release plan work item.
                    Dictionary<string, string> fieldsToUpdate = [];
                    foreach (var lang in languagesToMarkMissingEmitterConfig)
                    {
                        fieldsToUpdate[$"Custom.ReleaseExclusionStatusFor{DevOpsService.MapLanguageToId(lang)}"] = "MissingEmitterConfig";
                    }
                    await devOpsService.UpdateWorkItemAsync(releasePlanWorkItemId, fieldsToUpdate, ct);
                    logger.LogDebug("Marked languages with missing emitter configuration in release plan work item {releasePlanWorkItemId}.", releasePlanWorkItemId);
                }

                return new DefaultCommandResponse
                {
                    Message = sb.ToString(),
                    NextSteps = languagesToMarkMissingEmitterConfig.Any() ? ["Configure the TypeSpec emitter for missing languages in tspconfig.yaml, or provide a justification for language exclusion."] : []
                };
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to update release plan with SDK details");
                return new DefaultCommandResponse { ResponseError = $"Failed to update release plan with SDK details: {ex.Message}" };
            }
        }

        [McpServerTool(Name = LinkNamespaceApprovalToolName), Description("Link package namespace approval issue to release plan(required only for management plan). This requires GitHub issue URL for the namespace approval request and release plan work item id.")]
        public async Task<DefaultCommandResponse> LinkNamespaceApprovalIssue(int releasePlanWorkItemId, string namespaceApprovalIssue, CancellationToken ct = default)
        {
            try
            {
                if (releasePlanWorkItemId <= 0 || string.IsNullOrEmpty(namespaceApprovalIssue))
                {
                    return "Release plan ID and namespace approval issue are required to verify namespace approval status";
                }

                // Get release plan and verify if it is a management plane release plan before linking namespace approval issue.
                // The resolver accepts either a Release Plan ID or a work item ID.
                var releasePlan = await devOpsService.ResolveReleasePlanByIdAsync(releasePlanWorkItemId, ct);
                if (releasePlan == null)
                {
                    return $"Release plan with ID {releasePlanWorkItemId} not found.";
                }

                // The input may have been a Release Plan ID; use the resolved work item ID for writes.
                releasePlanWorkItemId = releasePlan.WorkItemId;

                if (!releasePlan.IsManagementPlane)
                {
                    return "Namespace approval is only required for management plane release plans. This release plan is not for management plane.";
                }

                var match = NameSpaceIssueUrlRegex().Match(namespaceApprovalIssue);
                // Check if the namespace approval issue is a valid GitHub issue number
                if (!match.Success)
                {
                    return $"Invalid namespace approval issue '{namespaceApprovalIssue}'. It should be a valid GitHub issue in Azure/azure-sdk repo.";
                }
                // Get issue number from the match
                var issueNumber = int.Parse(match.Groups[1].Value);
                var issue = await githubService.GetIssueAsync(REPO_OWNER, NAMESPACE_APPROVAL_REPO, issueNumber, ct);
                if (issue == null)
                {
                    return $"Failed to verify approval status. Namespace approval issue #{namespaceApprovalIssue} not found in {REPO_OWNER}/{NAMESPACE_APPROVAL_REPO}.";
                }

                // Verify if issue has label 'mgmt-namespace-review'
                if (!issue.Labels.Any(label => label.Name.Equals("mgmt-namespace-review", StringComparison.OrdinalIgnoreCase)))
                {
                    return $"Namespace approval issue #{namespaceApprovalIssue} does not have the required 'mgmt-namespace-review' label.";
                }

                // Verify if issue is closed
                StringBuilder response = new();
                if (issue.State == ItemState.Open)
                {
                    response.Append($"Namespace approval is still pending. Please check {issue.HtmlUrl} for more details.");
                }
                else
                {
                    response.Append($"Package namespace has been approved.");
                }

                var failed = false;
                var updated = await devOpsService.LinkNamespaceApprovalIssueAsync(releasePlanWorkItemId, issue.HtmlUrl, ct);
                if (!updated)
                {
                    failed = true;
                    response.Append("Failed to link namespace approval issue to release plan.");
                }
                else
                {
                    response.Append("Successfully linked the namespace approval issue to release plan");
                }

                if (failed)
                {
                    return new DefaultCommandResponse { ResponseError = response.ToString() };
                }

                return response.ToString();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to verify package namespace approval");
                return new DefaultCommandResponse
                {
                    ResponseError = $"Failed to verify package namespace approval: {ex.Message}"
                };
            }
        }

        [McpServerTool(Name = UpdateLanguageExclusionToolName), Description("Update language exclusion justification in release plan work item. This tool is called to update justification for excluded languages in the release plan. " +
            "Optionally pass a language name to explicitly request exclusion for a specific language.")]
        public async Task<DefaultCommandResponse> UpdateLanguageExclusionJustification(int releasePlanWorkItem, string justification, string language = "", CancellationToken ct = default)
        {
            try
            {
                if (releasePlanWorkItem <= 0)
                {
                    return "Invalid release plan work item ID.";
                }
                if (string.IsNullOrEmpty(justification))
                {
                    return "No justification provided to update the release plan.";
                }

                // Get release plan. The resolver accepts either a Release Plan ID or a work item ID.
                var releasePlan = await devOpsService.ResolveReleasePlanByIdAsync(releasePlanWorkItem, ct);
                if (releasePlan == null)
                {
                    return new DefaultCommandResponse { ResponseError = $"No release plan found with work item ID {releasePlanWorkItem}" };
                }

                // The input may have been a Release Plan ID; use the resolved work item ID for writes.
                releasePlanWorkItem = releasePlan.WorkItemId;

                // Update language exclusion justification in work item
                Dictionary<string, string> fieldsToUpdate = new()
                {
                    { "Custom.ReleaseExclusionRequestNote", justification }
                };

                if (!string.IsNullOrEmpty(language))
                {
                    fieldsToUpdate[$"Custom.ReleaseExclusionStatusFor{DevOpsService.MapLanguageToId(language)}"] = "Requested";
                }

                var updatedWorkItem = await devOpsService.UpdateWorkItemAsync(releasePlanWorkItem, fieldsToUpdate, ct);
                if (updatedWorkItem == null)
                {
                    return new DefaultCommandResponse { ResponseError = $"Failed to update the language exclusion justification in release plan work item {releasePlanWorkItem}." };
                }
                else
                {
                    return new DefaultCommandResponse
                    {
                        Message = "Updated language exclusion justification in release plan.",
                        NextSteps = []
                    };
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to update release plan with language exclusion justification in release plan work item {ReleasePlanWorkItem}", releasePlanWorkItem);
                return new DefaultCommandResponse { ResponseError = $"Failed to update release plan with language exclusion justification: {ex.Message}" };
            }
        }

        [McpServerTool(Name = CheckApiSpecReadyToolName), Description("Checks whether a TypeSpec API spec is ready to generate SDK. Provide a pull request number and path to TypeSpec project json as params.")]
        public async Task<ReleaseWorkflowResponse> CheckApiReadyForSDKGeneration(string typeSpecProjectRoot, int pullRequestNumber, int workItemId = 0, CancellationToken ct = default)
        {
            try
            {
                var response = await IsSpecReadyToGenerateSDKAsync(typeSpecProjectRoot, pullRequestNumber, ct);
                if (workItemId != 0 && response.Status == "Success")
                {
                    // The resolver accepts either a Release Plan ID or a work item ID.
                    var releasePlan = await devOpsService.ResolveReleasePlanByIdAsync(workItemId, ct);
                    if (releasePlan != null)
                    {
                        await devOpsService.UpdateApiSpecStatusAsync(releasePlan.WorkItemId, "Approved", ct);
                    }
                    else
                    {
                        logger.LogWarning("Could not find a release plan for ID {workItemId}; skipping API spec status update.", workItemId);
                        response.Details.Add($"Could not find a release plan for ID {workItemId}; the API spec status was not updated in the release plan.");
                        response.NextSteps = ["Verify the release plan ID or work item ID and re-run to update the API spec status."];
                    }
                }
                return response;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to check if API spec is ready for SDK generation");
                return new ReleaseWorkflowResponse
                {
                    ResponseError = $"Failed to check if API spec is ready for SDK generation: {ex.Message}",
                };
            }
        }

        private async Task<ReleaseWorkflowResponse> IsSpecReadyToGenerateSDKAsync(string typeSpecProjectRoot, int pullRequestNumber, CancellationToken ct)
        {
            var response = new ReleaseWorkflowResponse()
            {
                Status = "Failed"
            };

            try
            {
                if (string.IsNullOrEmpty(typeSpecProjectRoot) && pullRequestNumber == 0)
                {
                    response.Details.Add("Invalid value for both TypeSpec project root and pull request number. Provide at least the TypeSpec project root path for modified project or provide a pull request number.");
                    return response;
                }

                // Get current branch name
                var repoRootPath = typeSpecHelper.GetSpecRepoRootPath(typeSpecProjectRoot);
                var branchName = await gitHelper.GetBranchNameAsync(repoRootPath, ct: ct);

                // Check if current repo is private or public repo
                if (!await typeSpecHelper.IsRepoPathForPublicSpecRepoAsync(repoRootPath, ct))
                {
                    response.Details.AddRange([
                        $"Current repo root path '{repoRootPath}' is not a GitHub clone of 'Azure/azure-rest-api-specs' repo. SDK can be generated only if your TypeSpec changes are in public Azure/azure-rest-api-specs repo. ",
                        "Create a pull request in public repo Azure/azure-rest-api-specs for your TypeSpec changes to get your TypeSpec ready."
                        ]);
                    return response;
                }

                if (!typeSpecHelper.IsValidTypeSpecProjectPath(typeSpecProjectRoot))
                {
                    response.Details.Add($"TypeSpec project path '{typeSpecProjectRoot}' is invalid. Provide a TypeSpec project path that contains tspconfig.yaml");
                    return response;
                }
                response.TypeSpecProject = typeSpecHelper.GetTypeSpecProjectRelativePath(typeSpecProjectRoot);

                // if current branch name is main then ask user to provide pull request number if they have or switch to the branch they have created for TypeSpec changes.
                if (branchName.Equals(DEFAULT_BRANCH))
                {
                    response.Details.Add($"The current branch is '{DEFAULT_BRANCH}', which is not recommended for development. Please switch to a branch containing your TypeSpec project changes or create a new branch if none exists.");
                    return response;
                }

                // Get pull request details
                Octokit.PullRequest? pullRequest = pullRequestNumber != 0 ? await githubService.GetPullRequestAsync(REPO_OWNER, PUBLIC_SPECS_REPO, pullRequestNumber, ct) :
                    await githubService.GetPullRequestForBranchAsync(REPO_OWNER, PUBLIC_SPECS_REPO, branchName, ct);
                if (pullRequest == null)
                {
                    response.Details.Add($"Pull request is not found in {REPO_OWNER}/{PUBLIC_SPECS_REPO} for your TypeSpec changes.");
                    if (pullRequestNumber == 0)
                    {
                        response.Details.Add("Do you have a pull request created for your TypeSpec changes? If not, make TypeSpec changes for your API specification and create a pull request.");
                    }
                    else
                    {
                        response.Details.Add($"Pull request {pullRequestNumber} is not valid. Please provide a valid pull request number to check the status.");
                    }
                    return response;
                }

                // Pull request is not targeted to main branch
                if (!string.IsNullOrEmpty(pullRequest.Base?.Ref) && !pullRequest.Base.Ref.Equals(DEFAULT_BRANCH))
                {
                    response.Details.Add($"Pull request {pullRequest.Number} merges changes to '{pullRequest.Base?.Ref}' branch. SDK can be generated only from a pull request with {DEFAULT_BRANCH} branch as target. Create a pull request for your changes with '{DEFAULT_BRANCH}' branch as target.");
                    return response;
                }

                // PR closed without merging changes
                if (pullRequest.State == Octokit.ItemState.Closed && !pullRequest.Merged)
                {
                    response.Details.Add($"Pull request {pullRequest.Number} is in closed status without merging changes to main branch. SDK can not be generated from closed PR. Create a pull request for your changes with '{DEFAULT_BRANCH}' branch as target.");
                    return response;
                }

                var isMgmtPlane = typeSpecHelper.IsTypeSpecProjectForMgmtPlane(typeSpecProjectRoot);
                response.PackageType = isMgmtPlane ? SdkType.Management : SdkType.Dataplane;
                // Check if ARM or data-plane review sign-off is present if PR is not in merged status
                // Check ARM approval label is present on the management pull request
                if (!pullRequest.Merged && isMgmtPlane && (pullRequest.Labels == null || !pullRequest.Labels.Any(l => l.Name.Equals(ARM_SIGN_OFF_LABEL))))
                {
                    response.Details.Add($"Pull request {pullRequest.Number} does not have ARM approval. Your API spec changes are not ready to generate SDK. Please check pull request details to get more information on next step for your pull request");
                    return response;
                }

                // Check if data-plane review sign-off label is present on the data plane pull request
                if (!pullRequest.Merged && !isMgmtPlane && (pullRequest.Labels == null || !pullRequest.Labels.Any(l => l.Name.Equals(DATA_PLANE_REVIEW_SIGNOFF))))
                {
                    response.Details.Add($"Pull request {pullRequest.Number} does not have data-plane review sign-off. Your API spec changes are not ready to generate SDK. Please check pull request details to get more information on next step for your pull request");
                    return response;
                }

                var approvalLabel = isMgmtPlane ? ARM_SIGN_OFF_LABEL : DATA_PLANE_REVIEW_SIGNOFF;
                response.Details.Add($"Pull request {pullRequest.Number} has {approvalLabel} or it is in merged status. Your API spec changes are ready to generate SDK. Please make sure you have a release plan created for the pull request.");
                response.Status = "Success";
                return response;
            }
            catch (Exception ex)
            {
                response.Status = "Failed";
                response.Details.Add($"Failed to check if TypeSpec is ready for SDK generation. Error: {ex.Message}");
                return response;
            }
        }

        public static bool IsValidLanguage(string language)
        {
            return SUPPORTED_LANGUAGES.Contains(language.ToLower());
        }
        private static string GetRepoName(string language)
        {
            return language.ToLower() switch
            {
                ".net" => "azure-sdk-for-net",
                "javascript" => "azure-sdk-for-js",
                _ => $"azure-sdk-for-{language.ToLower()}"
            };
        }

        [McpServerTool(Name = LinkSdkPullRequestToolName), Description(LinkSdkPullRequestDescription)]
        public async Task<ReleaseWorkflowResponse> LinkSdkPullRequestToReleasePlan(string language, string pullRequestUrl, int workItemId = 0, int releasePlanId = 0, CancellationToken ct = default,
            [Description("Link the optional provisioning SDK PR. Supported only for management-plane .NET and JavaScript packages.")] bool isProvisioning = false)
        {
            try
            {
                var response = new ReleaseWorkflowResponse();
                language = inputSanitizer.SanitizeLanguage(language);
                response.SetLanguage(language);

                // Verify language and get repo name
                if (!IsValidLanguage(language))
                {
                    response.ResponseError = $"Unsupported language to link pull request. Supported languages: {string.Join(", ", SUPPORTED_LANGUAGES)}";
                    return response;
                }
                // work item Id or release plan Id is required to link SDK pull request to release plan
                if (workItemId == 0 && releasePlanId == 0)
                {
                    response.ResponseError = "Either work item ID or release plan ID is required to link SDK pull request to release plan.";
                    return response;
                }
                // Verify SDK pull request URL
                if (string.IsNullOrEmpty(pullRequestUrl))
                {
                    response.ResponseError = "SDK pull request URL is required to link it to release plan.";
                    return response;
                }

                // Parse just the pull request link from input
                var repoName = GetRepoName(language);
                var parsedLink = DevOpsService.ParseSDKPullRequestUrl(pullRequestUrl);
                if (!parsedLink.FullUrl.Contains(repoName))
                {
                    response.ResponseError = $"Invalid pull request link. Provide a pull request link in SDK repo {repoName}";
                    return response;
                }

                // Add PR to release plan
                var releasePlan = workItemId == 0 ? await devOpsService.GetReleasePlanAsync(releasePlanId, ct) : await devOpsService.GetReleasePlanForWorkItemAsync(workItemId, ct);
                if (releasePlan == null || releasePlan.WorkItemId == 0)
                {
                    response.ResponseError = $"Release plan with ID {releasePlanId} or work item ID {workItemId} is not found.";
                    return response;
                }

                if (string.Equals(releasePlan.Status, "Finished", StringComparison.OrdinalIgnoreCase))
                {
                    response.ResponseError = "SDK pull requests cannot be linked to a Finished release plan.";
                    return response;
                }

                DevOpsService.ValidateProvisioningSdk(language, isProvisioning, releasePlan.IsManagementPlane);
                if (isProvisioning && releasePlan.SDKInfo.Count(sdk => sdk.IsProvisioning && string.Equals(sdk.Language, language, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(sdk.PackageName)) != 1)
                {
                    response.ResponseError = "The release plan must contain exactly one configured provisioning package for the selected language.";
                    return response;
                }

                var sdkInfoInRelease = isProvisioning
                    ? devOpsService.AddSdkInfoInReleasePlanAsync(releasePlan.WorkItemId, language, "", parsedLink.FullUrl, "Completed", true, ct)
                    : devOpsService.AddSdkInfoInReleasePlanAsync(releasePlan.WorkItemId, language, "", parsedLink.FullUrl, "Completed", ct: ct);
                var releaseInfoInSdk = UpdateSdkPullRequestDescription(parsedLink, releasePlan, ct);

                await Task.WhenAll(sdkInfoInRelease, releaseInfoInSdk);
                if (!await sdkInfoInRelease)
                {
                    response.ResponseError = "Failed to save the SDK pull request in the release plan. The auto-release label was not added.";
                    response.Status = "Failed";
                    return response;
                }
                if (releasePlan.IsManagementPlane)
                {
                    response.PackageType = SdkType.Management;
                }
                else if (releasePlan.IsDataPlane)
                {
                    response.PackageType = SdkType.Dataplane;
                }
                response.Details.Add($"Successfully linked pull request to release plan {releasePlan.ReleasePlanId}, work item id {releasePlan.WorkItemId}, and updated PR description.");

                try
                {
                    response.Details.Add(await EnsureAutoReleaseLabelAsync(parsedLink, repoName, releasePlan, ct));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Failed to ensure {Label} on {PullRequestUrl}", AutoReleaseLabel, parsedLink.FullUrl);
                    response.ResponseError = $"Pull request was linked to release plan, but failed to add {AutoReleaseLabel} label. Retry linking to apply the label. Error: {ex.Message}";
                    response.Status = "Failed";
                }
                return response;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to link SDK pull request to release plan work item");
                return new() { ResponseError = $"Failed to link SDK pull request to release plan work item, Error: {ex.Message}" };
            }
        }

        private async Task<string> EnsureAutoReleaseLabelAsync(ParsedSdkPullRequest parsedUrl, string expectedRepoName, ReleasePlanWorkItem releasePlan, CancellationToken ct)
        {
            var skipReason = GetAutoReleasePlanSkipReason(releasePlan);
            if (skipReason != null)
            {
                return $"Skipped {AutoReleaseLabel} labeling: {skipReason}";
            }

            var pr = await githubService.GetPullRequestAsync(parsedUrl.RepoOwner, parsedUrl.RepoName, parsedUrl.PrNumber, ct)
                ?? throw new InvalidOperationException($"Failed to fetch pull request {parsedUrl.FullUrl}");
            skipReason = GetAutoReleaseSkipReason(parsedUrl, expectedRepoName, pr);
            if (skipReason != null)
            {
                return $"Skipped {AutoReleaseLabel} labeling: {skipReason}";
            }
            if (pr.Labels?.Any(label => string.Equals(label.Name, AutoReleaseLabel, StringComparison.OrdinalIgnoreCase)) == true)
            {
                return $"Pull request already has the {AutoReleaseLabel} label.";
            }

            await githubService.AddPullRequestLabelAsync(parsedUrl.RepoOwner, parsedUrl.RepoName, parsedUrl.PrNumber, AutoReleaseLabel, ct);
            return $"Added {AutoReleaseLabel} label to pull request.";
        }

        private static string? GetAutoReleasePlanSkipReason(ReleasePlanWorkItem releasePlan)
        {
            if (!releasePlan.IsManagementPlane || releasePlan.IsDataPlane)
            {
                return "only management-only release plans are eligible.";
            }
            if (releasePlan.IsTestReleasePlan || releasePlan.ApiReleaseType == ApiReleaseType.PrivatePreview)
            {
                return "test and Private Preview release plans do not opt SDK PRs into release automation.";
            }
            if (string.Equals(releasePlan.Status, "Abandoned", StringComparison.OrdinalIgnoreCase)
                || string.Equals(releasePlan.Status, "Finished", StringComparison.OrdinalIgnoreCase))
            {
                return "the release plan is no longer active.";
            }
            return null;
        }

        private static string? GetAutoReleaseSkipReason(ParsedSdkPullRequest parsedUrl, string expectedRepoName, PullRequest pr)
        {
            if (!string.Equals(parsedUrl.RepoOwner, REPO_OWNER, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(parsedUrl.RepoName, expectedRepoName, StringComparison.OrdinalIgnoreCase)
                || pr.Base?.Repository == null || pr.Base.Repository.Private)
            {
                return "only PRs in the public Azure SDK repository are eligible.";
            }
            if (pr.State != ItemState.Open || pr.Merged || pr.Draft)
            {
                return "the SDK PR must be open, unmerged, and not a draft.";
            }
            if (!string.Equals(pr.Base.Ref, "main", StringComparison.Ordinal))
            {
                return "the SDK PR must target main.";
            }
            return null;
        }

        private async Task UpdateSdkPullRequestDescription(ParsedSdkPullRequest parsedUrl, ReleasePlanWorkItem releasePlan, CancellationToken ct)
        {
            var repoOwner = parsedUrl.RepoOwner;
            var repoName = parsedUrl.RepoName;
            var prNumber = parsedUrl.PrNumber;

            var pr = await githubService.GetPullRequestAsync(repoOwner, repoName, prNumber, ct);
            if (pr == null)
            {
                throw new InvalidOperationException($"Failed to fetch pull request {repoOwner}/{repoName}#{prNumber}");
            }

            // Check if the PR body already contains the release plan link (main indicator)
            var header = "## Release Plan Details";
            if (!string.IsNullOrEmpty(pr.Body) && pr.Body.Contains(header, StringComparison.OrdinalIgnoreCase))
            {
                // If already contains release plan info, just return without doing anything
                return;
            }

            var linksBuilder = new StringBuilder(header);
            linksBuilder.AppendLine();
            linksBuilder.AppendLine($"- Release Plan: {releasePlan.ReleasePlanLink}");
            linksBuilder.AppendLine($"- Work Item Link: {releasePlan.WorkItemHtmlUrl}");
            linksBuilder.AppendLine($"- Spec Pull Request: {releasePlan.ActiveSpecPullRequest}");
            linksBuilder.Append($"- Spec API version: {releasePlan.SpecAPIVersion}");

            var links = linksBuilder.ToString();
            var appendedBody = string.IsNullOrEmpty(pr.Body)
                ? links
                : $"{pr.Body}\n{links}";
            try
            {
                await githubService.UpdatePullRequestAsync(repoOwner, repoName, prNumber, pr.Title, appendedBody, pr.State.Value, ct);
            }
            catch (Exception ex)
            {
                // This should not be a hard error when context is not updated in PR description
                logger.LogError(ex, "Failed to update pull request description for {repoOwner}/{repoName}#{prNumber}", repoOwner, repoName, prNumber);
                return;
            }
        }

        public async Task<ReleasePlanListResponse> ListOverdueReleasePlans(bool notifyOwners = false, string emailerUri = "", CancellationToken ct = default)
        {
            try
            {
                if (notifyOwners && string.IsNullOrWhiteSpace(emailerUri))
                {
                    return new ReleasePlanListResponse { ResponseError = "Emailer URI is required when notify owners is enabled." };
                }
                var releasePlans = await devOpsService.ListOverdueReleasePlansAsync(ct);
                var now = _timeProvider.GetUtcNow();
                var planWarnings = new Dictionary<int, string>();
                var listedPlans = new List<ReleasePlanWorkItem>();
                foreach (var releasePlan in releasePlans)
                {
                    if (!ReleasePlanWorkItem.IsAutoSDKReleaseMonth(releasePlan.SDKReleaseMonth))
                    {
                        listedPlans.Add(releasePlan);
                        continue;
                    }
                    // 'auto' plans are listed only once they are old enough to warn and have no SDK release or merged SDK PR.
                    var autoWarning = await GetAutoTargetMonthAbandonmentWarningAsync(releasePlan, now, ct);
                    if (autoWarning != null)
                    {
                        listedPlans.Add(releasePlan);
                        planWarnings[releasePlan.WorkItemId] = autoWarning;
                    }
                }
                releasePlans = listedPlans;
                var response = new ReleasePlanListResponse
                {
                    Message = "List of overdue Release plans:",
                    ReleasePlanDetailsList = releasePlans,
                    PlanWarnings = planWarnings.Count > 0 ? planWarnings : null
                };
                if (notifyOwners)
                {
                    var errors = await NotifyOwnersOfOverdueReleasePlans(releasePlans, emailerUri, ct);
                    if (errors.Count > 0)
                    {
                        response.ResponseErrors = errors;
                    }
                }
                return response;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                ct.ThrowIfCancellationRequested();
                logger.LogError(ex, "Error retrieving overdue release plans");
                return new ReleasePlanListResponse { ResponseError = $"An error occurred while retrieving overdue release plans: {ex.Message}" };
            }
        }

        public async Task<ReleasePlanListResponse> AbandonOverdueReleasePlans(bool dryRun = false, int inactivityDays = DefaultInactivityDays, CancellationToken ct = default)
        {
            var response = new ReleasePlanListResponse
            {
                DryRun = dryRun,
                EligibilityReasons = new Dictionary<int, string>(),
                NextSteps = dryRun
                    ? ["This is a point-in-time preview. A later run re-evaluates eligibility and may skip plans that changed."]
                    : null
            };
            try
            {
                ct.ThrowIfCancellationRequested();
                if (inactivityDays <= 0)
                {
                    response.ResponseError = "Inactivity days must be a positive number.";
                    return response;
                }
                var now = _timeProvider.GetUtcNow();
                var today = now.Date;
                var recentActivityCutoff = now.AddDays(-inactivityDays);
                var overdueReleasePlans = await devOpsService.ListOverdueReleasePlansAsync(ct);
                ct.ThrowIfCancellationRequested();
                var resultPlans = new List<ReleasePlanWorkItem>();
                var responseErrors = new List<string>();
                var skippedPlans = dryRun ? new Dictionary<int, string>() : null;
                var skippedByReason = new Dictionary<string, int>();
                var skippedCount = 0;

                void RecordSkippedPlan(ReleasePlanWorkItem plan, string category, string? reason = null)
                {
                    skippedCount++;
                    var planId = plan.ReleasePlanId > 0 ? plan.ReleasePlanId : plan.WorkItemId;
                    logger.LogInformation("Cleanup skipped Release Plan ID {ReleasePlanId}, work item {WorkItemId}: {Reason}",
                        planId, plan.WorkItemId, reason ?? category.Replace('_', ' '));
                    if (reason != null)
                    {
                        response.EligibilityReasons[plan.WorkItemId] = reason;
                    }
                    if (skippedPlans == null)
                    {
                        return;
                    }
                    skippedPlans.Add(planId, plan.ReleasePlanLink);
                    skippedByReason[category] = skippedByReason.GetValueOrDefault(category) + 1;
                }

                foreach (var releasePlan in overdueReleasePlans)
                {
                    ct.ThrowIfCancellationRequested();
                    var planId = releasePlan.ReleasePlanId > 0 ? releasePlan.ReleasePlanId : releasePlan.WorkItemId;
                    try
                    {
                        string dueReason;
                        if (ReleasePlanWorkItem.IsAutoSDKReleaseMonth(releasePlan.SDKReleaseMonth))
                        {
                            if (releasePlan.CreatedDate == default)
                            {
                                throw new InvalidOperationException("Could not verify the release plan's creation date.");
                            }
                            if (!releasePlan.IsAutoTargetMonthPastDays(now, ReleasePlanWorkItem.AutoTargetMonthAbandonDays))
                            {
                                RecordSkippedPlan(releasePlan, "auto_target_month_not_due");
                                continue;
                            }
                            dueReason = $"The release plan has no target month and was created on {releasePlan.CreatedDate.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture)}, at least {ReleasePlanWorkItem.AutoTargetMonthAbandonDays} days ago.";
                        }
                        // September targets are warned in October and become eligible in November.
                        else if (!DateTime.TryParseExact(releasePlan.SDKReleaseMonth, ["MMMM yyyy", "MMM yyyy"],
                                CultureInfo.InvariantCulture, DateTimeStyles.None, out var targetMonth))
                        {
                            RecordSkippedPlan(releasePlan, "invalid_target_month");
                            continue;
                        }
                        else
                        {
                            var monthsPastTarget = (today.Year - targetMonth.Year) * 12 + today.Month - targetMonth.Month;
                            if (monthsPastTarget <= 1)
                            {
                                RecordSkippedPlan(releasePlan, monthsPastTarget == 1 ? "grace_period" : "not_overdue");
                                continue;
                            }
                            dueReason = $"Target month {releasePlan.SDKReleaseMonth} is past the one-full-month grace period.";
                        }

                        if (releasePlan.ChangedDate >= recentActivityCutoff.UtcDateTime)
                        {
                            var activityReason = $"Release plan work item {releasePlan.WorkItemId} was updated at {releasePlan.ChangedDate:O}, within the last {inactivityDays} days.";
                            RecordSkippedPlan(releasePlan, "recent_plan_activity", activityReason);
                            continue;
                        }

                        var assessment = await EvaluateReleasePlanWorkAsync(releasePlan, ct);
                        if (!assessment.IsInactive)
                        {
                            RecordSkippedPlan(releasePlan, assessment.Category);
                            continue;
                        }

                        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(releasePlan.Revision);
                        if (releasePlan.ChangedDate == default)
                        {
                            throw new InvalidOperationException("Could not verify the release plan's last update time.");
                        }

                        var recentPullRequestActivity = await GetRecentSdkPullRequestActivityAsync(releasePlan, recentActivityCutoff, inactivityDays, ct);
                        if (recentPullRequestActivity != null)
                        {
                            RecordSkippedPlan(releasePlan, "recent_sdk_pr_activity", recentPullRequestActivity);
                            continue;
                        }

                        ct.ThrowIfCancellationRequested();
                        var reason = $"{dueReason} {assessment.Reason}";
                        if (dryRun)
                        {
                            resultPlans.Add(releasePlan);
                            response.EligibilityReasons[releasePlan.WorkItemId] = reason;
                            logger.LogInformation("Preview eligible Release Plan ID {ReleasePlanId}, work item {WorkItemId}: {Reason}",
                                planId, releasePlan.WorkItemId, reason);
                            continue;
                        }

                        var updatedWorkItem = await devOpsService.UpdateWorkItemAsync(
                            releasePlan.WorkItemId,
                            new Dictionary<string, string> { { "System.State", "Abandoned" } },
                            releasePlan.Revision,
                            ct);

                        if (updatedWorkItem == null)
                        {
                            var error = $"Failed to abandon overdue release plan {releasePlan.WorkItemId}: work item update returned null.";
                            logger.LogError("{Error}", error);
                            responseErrors.Add(error);
                            continue;
                        }

                        releasePlan.Status = "Abandoned";
                        resultPlans.Add(releasePlan);
                        response.EligibilityReasons[releasePlan.WorkItemId] = reason;
                        logger.LogInformation("Cleanup abandoned Release Plan ID {ReleasePlanId}, work item {WorkItemId}: {Reason}",
                            planId, releasePlan.WorkItemId, reason);
                        var delivery = await notificationService.SendEmailNotificationAsync(
                            new PastDueReleasePlanEmail(releasePlan, assessment.Reason, _timeProvider.GetUtcNow()), ct);
                        ct.ThrowIfCancellationRequested();
                        logger.Log(delivery?.Status == NotificationStatus.Sent ? LogLevel.Information : LogLevel.Warning,
                            "Abandonment email {Status} for Release Plan ID {ReleasePlanId}, work item {WorkItemId}. {Details}",
                            delivery?.Status.ToString() ?? "Unknown", planId, releasePlan.WorkItemId,
                            delivery?.ErrorMessage ?? "Sent means accepted by the email service; inbox delivery is not verified.");
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        ct.ThrowIfCancellationRequested();
                        var action = dryRun ? "evaluate" : "abandon";
                        logger.LogError(ex, "Failed to {Action} Release Plan ID {ReleasePlanId}, work item {WorkItemId}",
                            action, planId, releasePlan.WorkItemId);
                        responseErrors.Add($"Failed to {action} overdue release plan {releasePlan.WorkItemId}: {ex.Message}");
                    }
                }

                logger.LogInformation("{Action} summary: scanned {Scanned}; {Outcome} {Completed}; skipped {Skipped}; errors {Errors}",
                    dryRun ? "Preview" : "Cleanup", overdueReleasePlans.Count, dryRun ? "eligible" : "abandoned",
                    resultPlans.Count, skippedCount, responseErrors.Count);
                response.Message = dryRun
                    ? $"Dry run: {resultPlans.Count} release plan(s) eligible for abandonment after one full overdue calendar month. No plans were changed or notifications sent."
                    : $"Abandoned {resultPlans.Count} inactive release plan(s) after one full overdue calendar month.";
                response.ReleasePlanDetailsList = resultPlans;
                if (skippedPlans != null)
                {
                    response.SkippedPlans = skippedPlans;
                    response.PreviewSummary = new ReleasePlanPreviewSummary
                    {
                        Scanned = overdueReleasePlans.Count,
                        Eligible = resultPlans.Count,
                        Skipped = skippedPlans.Count,
                        EvaluationErrors = responseErrors.Count,
                        SkippedByReason = skippedByReason
                    };
                }
                if (responseErrors.Count > 0)
                {
                    response.ResponseErrors = responseErrors;
                    response.Message += dryRun
                        ? " Some plans could not be evaluated; the eligible list is incomplete."
                        : " Some plans could not be fully processed; see the errors below. The list contains only plans successfully marked as abandoned.";
                }
                return response;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                ct.ThrowIfCancellationRequested();
                var action = dryRun ? "evaluating" : "abandoning";
                logger.LogError(ex, "Error {Action} overdue release plans", action);
                response.ResponseError = $"An error occurred while {action} overdue release plans: {ex.Message}";
                if (dryRun)
                {
                    response.Message = "Dry run failed. No plans were changed or notifications sent.";
                }
                return response;
            }
        }

        /// <summary>
        /// Evaluates the release-work rules shared by cleanup and overdue reminders.
        /// Returns the same decision with an explanation for either inactivity or protection.
        /// The cleanup caller checks the calendar-month grace period first.
        /// </summary>
        private async Task<(bool IsInactive, string Category, string Reason)> EvaluateReleasePlanWorkAsync(ReleasePlanWorkItem releasePlan, CancellationToken ct)
        {
            if (releasePlan.ApiReleaseType == ApiReleaseType.PrivatePreview)
            {
                if (string.IsNullOrWhiteSpace(releasePlan.ActiveSpecPullRequest))
                {
                    return (true, string.Empty, "No specification pull request is linked to this Release Plan.");
                }
                var (specPr, _) = await GetValidatedPullRequestDetailsAsync(releasePlan.ActiveSpecPullRequest, isSpec: true, ct);
                return specPr.Merged
                    ? (false, "spec_pr_merged", "The specification pull request linked to this Private Preview Release Plan has been merged.")
                    : (true, string.Empty, "The specification pull request linked to this Private Preview Release Plan has not been merged.");
            }

            if (releasePlan.ApiReleaseType is not (ApiReleaseType.PublicPreview or ApiReleaseType.GA))
            {
                // A non-private type can still be Unknown and must not authorize abandonment.
                return (false, "unknown_release_type", "The API release type is not recognized.");
            }
            if (releasePlan.SDKInfo.Any(sdk => string.Equals(sdk.ReleaseStatus, "Released", StringComparison.OrdinalIgnoreCase)))
            {
                return (false, "sdk_released", "At least one SDK is recorded as released.");
            }

            var sdkPullRequests = releasePlan.SDKInfo.Where(sdk => !string.IsNullOrWhiteSpace(sdk.SdkPullRequestUrl)).ToList();
            var hasOpenPullRequest = false;
            // Stored PR statuses can be stale. Only current GitHub state and approval authorize cleanup.
            foreach (var url in sdkPullRequests.Select(sdk => sdk.SdkPullRequestUrl).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var (pr, approved) = await GetValidatedPullRequestDetailsAsync(url, isSpec: false, ct);
                if (pr.Merged)
                {
                    return (false, "sdk_pr_merged", "A linked SDK pull request has been merged.");
                }
                if (approved)
                {
                    return (false, "sdk_pr_approved", "A linked SDK pull request is approved but has not yet been merged.");
                }
                if (pr.State.Value is not (ItemState.Open or ItemState.Closed))
                {
                    throw new InvalidOperationException($"Could not verify the current SDK pull request state for {url}.");
                }
                hasOpenPullRequest |= pr.State.Value == ItemState.Open;
            }
            return (true, string.Empty, sdkPullRequests.Count == 0
                ? "No SDKs are recorded as released, and no SDK pull requests are linked to this Release Plan."
                : hasOpenPullRequest
                    ? "No SDKs are recorded as released, no linked SDK pull request has been merged, and all open SDK pull requests are awaiting approval."
                    : "No SDKs are recorded as released, and all linked SDK pull requests are closed without being merged.");
        }

        private async Task<string?> GetRecentSdkPullRequestActivityAsync(ReleasePlanWorkItem releasePlan, DateTimeOffset cutoff, int inactivityDays, CancellationToken ct)
        {
            foreach (var url in releasePlan.SDKInfo.Select(sdk => sdk.SdkPullRequestUrl)
                .Where(url => !string.IsNullOrWhiteSpace(url)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var (owner, repository, number) = ParseMaintenancePullRequestUrl(url, isSpec: false);
                try
                {
                    var activity = await githubService.GetPullRequestLatestActivityAsync(owner, repository, number, ct).WaitAsync(ct);
                    if (activity.Timestamp == DateTimeOffset.MinValue || string.IsNullOrWhiteSpace(activity.Source))
                    {
                        throw new InvalidOperationException($"Could not verify pull request activity for {url}.");
                    }
                    if (activity.Timestamp >= cutoff)
                    {
                        return $"Linked SDK pull request {url} has a {activity.Source} at {activity.Timestamp:O}, within the last {inactivityDays} days.";
                    }
                }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                {
                    throw new InvalidOperationException($"Pull request activity lookup did not complete for {url}: {ex.Message}", ex);
                }
            }
            return null;
        }

        private static (string Owner, string Repository, int Number) ParseMaintenancePullRequestUrl(string url, bool isSpec)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || uri.Scheme != Uri.UriSchemeHttps
                || !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Invalid release plan pull request URL: {url}");
            }
            var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 4
                || !string.Equals(parts[0], REPO_OWNER, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(parts[2], "pull", StringComparison.OrdinalIgnoreCase)
                || !int.TryParse(parts[3], out var prNumber) || prNumber <= 0
                || (isSpec
                    ? !string.Equals(parts[1], PUBLIC_SPECS_REPO, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(parts[1], PRIVATE_SPECS_REPO, StringComparison.OrdinalIgnoreCase)
                    : !parts[1].StartsWith("azure-sdk-for-", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"Invalid release plan pull request URL: {url}");
            }
            return (parts[0], parts[1], prNumber);
        }

        /// <summary>
        /// Validates a linked PR URL, then reads its state and (for open SDK PRs) current approval.
        /// </summary>
        private async Task<(PullRequest PullRequest, bool Approved)> GetValidatedPullRequestDetailsAsync(string url, bool isSpec, CancellationToken ct)
        {
            var (owner, repository, number) = ParseMaintenancePullRequestUrl(url, isSpec);
            try
            {
                var pr = await githubService.GetPullRequestAsync(owner, repository, number, ct).WaitAsync(ct)
                    ?? throw new InvalidOperationException($"Could not determine pull request status for {url}");
                var approved = !isSpec && !pr.Merged && pr.State.Value == ItemState.Open
                    && await githubService.IsPullRequestApprovedAsync(owner, repository, number, ct).WaitAsync(ct);
                return (pr, approved);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                // A request timeout is an unreadable PR, not cancellation of the entire maintenance scan.
                throw new InvalidOperationException($"Pull request lookup did not complete for {url}: {ex.Message}", ex);
            }
        }

        private async Task<List<string>> NotifyOwnersOfOverdueReleasePlans(List<ReleasePlanWorkItem> releasePlans, string emailerUri, CancellationToken ct)
        {
            var errors = new List<string>();
            var acceptedCount = 0;
            var skippedCount = 0;
            var failedCount = 0;
            var timestampFailureCount = 0;

            foreach (var releasePlan in releasePlans)
            {
                ct.ThrowIfCancellationRequested();
                var releaseOwnerEmail = releasePlan.ReleasePlanSubmittedByEmail;
                var planId = releasePlan.ReleasePlanId > 0 ? releasePlan.ReleasePlanId : releasePlan.WorkItemId;

                // Validate email address
                if (string.IsNullOrWhiteSpace(releaseOwnerEmail) || !Regex.IsMatch(releaseOwnerEmail, @"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.IgnoreCase))
                {
                    skippedCount++;
                    logger.LogWarning("Reminder skipped for Release Plan ID {ReleasePlanId}, work item {WorkItemId}: owner email is missing or invalid.",
                        planId, releasePlan.WorkItemId);
                    continue;
                }

                try
                {
                    bool? hasInactiveWork = null;
                    string? workReason = null;
                    try
                    {
                        if (releasePlan.ApiReleaseType != ApiReleaseType.Unknown)
                        {
                            var assessment = await EvaluateReleasePlanWorkAsync(releasePlan, ct);
                            hasInactiveWork = assessment.IsInactive;
                            workReason = assessment.Reason;
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        ct.ThrowIfCancellationRequested();
                        // Assessment failure does not turn a successfully sent generic reminder into an error.
                        logger.LogWarning(ex, "Assessment unavailable for Release Plan ID {ReleasePlanId}, work item {WorkItemId}; attempting a generic reminder",
                            planId, releasePlan.WorkItemId);
                    }

                    ct.ThrowIfCancellationRequested();
                    if (releasePlan.ApiReleaseType == ApiReleaseType.PrivatePreview && hasInactiveWork == false)
                    {
                        // Private Preview completes at spec merge; do not request SDK publication.
                        skippedCount++;
                        logger.LogInformation("Reminder skipped for Release Plan ID {ReleasePlanId}, work item {WorkItemId}: {Reason}",
                            planId, releasePlan.WorkItemId, workReason);
                        continue;
                    }
                    var email = new OverdueReleasePlanEmail(releasePlan, hasInactiveWork, workReason, _timeProvider.GetUtcNow());
                    await SendEmailNotification(emailerUri, releaseOwnerEmail, sdkApexEmail, email.Subject, email.Body, ct);
                    acceptedCount++;
                    logger.LogInformation("Reminder accepted for Release Plan ID {ReleasePlanId}, work item {WorkItemId}",
                        planId, releasePlan.WorkItemId);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    ct.ThrowIfCancellationRequested();
                    logger.LogError(ex, "Reminder failed for Release Plan ID {ReleasePlanId}, work item {WorkItemId}",
                        planId, releasePlan.WorkItemId);
                    failedCount++;
                    errors.Add($"Failed to notify owner of overdue release plan {releasePlan.WorkItemId}: {ex.Message}");
                    continue;
                }

                var sentAtUtc = _timeProvider.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
                try
                {
                    // Reject an update based on a stale work-item read.
                    var updatedWorkItem = await devOpsService.UpdateWorkItemAsync(releasePlan.WorkItemId, new Dictionary<string, string>
                    {
                        [ReleasePlanWorkItem.OverdueLastNotifiedDateField] = sentAtUtc
                    }, releasePlan.Revision, ct);
                    if (updatedWorkItem is null)
                    {
                        throw new InvalidOperationException("Azure DevOps did not confirm the update.");
                    }
                }
                catch (Exception ex)
                {
                    logger.LogError(ex,
                        "Overdue reminder accepted for release-plan work item {WorkItemId} at {SentAtUtc}, but its send time could not be recorded",
                        releasePlan.WorkItemId, sentAtUtc);
                    ct.ThrowIfCancellationRequested();
                    timestampFailureCount++;
                    errors.Add($"Overdue reminder accepted for release-plan work item {releasePlan.WorkItemId} at {sentAtUtc}, but its send time could not be recorded: {ex.Message}");
                }
            }
            logger.LogInformation("Reminder summary: selected {Selected}; accepted {Accepted}; skipped {Skipped}; failed {Failed}; timestamp save failures {TimestampFailures}",
                releasePlans.Count, acceptedCount, skippedCount, failedCount, timestampFailureCount);
            return errors;
        }

        private async Task SendEmailNotification(string emailerUri, string to, string cc, string subject, string body, CancellationToken ct)
        {
            var emailPayload = new
            {
                EmailTo = to,
                CC = cc,
                Subject = subject,
                Body = body
            };

            var jsonContent = JsonSerializer.Serialize(emailPayload);

            using (var httpContent = new StringContent(jsonContent, Encoding.UTF8, "application/json"))
            {
                logger.LogInformation("Sending Email - To: {To}, CC: {CC}, Subject: {Subject}", to, cc, subject);

                var response = await httpClient.PostAsync(emailerUri, httpContent, ct);
                response.EnsureSuccessStatusCode();

                logger.LogInformation("Successfully sent email - To: {To}, CC: {CC}, Subject: {Subject}", to, cc, subject);
            }
        }

        [McpServerTool(Name = UpdateApiSpecPullRequestToolName), Description("Update TypeSpec pull request URL in a release plan using work item id or release plan id.")]
        public async Task<ReleaseWorkflowResponse> UpdateSpecPullRequestInReleasePlan(string specPullRequestUrl, int workItemId = 0, int releasePlanId = 0, CancellationToken ct = default)
        {
            try
            {
                if (workItemId == 0 && releasePlanId == 0)
                {
                    return new ReleaseWorkflowResponse { ResponseError = "Either work item ID or release plan ID must be provided." };
                }
                ValidatePullRequestUrl(specPullRequestUrl);

                // Get the release plan to check its type
                ReleasePlanWorkItem? releasePlan = null;
                if (releasePlanId > 0)
                {
                    releasePlan = await devOpsService.GetReleasePlanAsync(releasePlanId, ct);
                    if (releasePlan == null)
                    {
                        return new ReleaseWorkflowResponse
                        {
                            ResponseError = $"Release plan with ID {releasePlanId} not found."
                        };
                    }
                    workItemId = releasePlan.WorkItemId;
                }
                else
                {
                    releasePlan = await devOpsService.GetReleasePlanForWorkItemAsync(workItemId, ct);
                }

                // Validate spec PR against release type
                if (releasePlan != null && releasePlan.ApiReleaseType != ApiReleaseType.Unknown)
                {
                    ValidateSpecPullRequestForReleaseType(specPullRequestUrl, releasePlan.ApiReleaseType);
                }

                // Update the spec pull request in the release plan
                var updated = await devOpsService.UpdateSpecPullRequestAsync(workItemId, specPullRequestUrl, ct);

                if (!updated)
                {
                    return new ReleaseWorkflowResponse
                    {
                        ResponseError = "Failed to update TypeSpec pull request URL in release plan."
                    };
                }

                if (releasePlan?.ApiReleaseType == ApiReleaseType.PrivatePreview)
                {
                    // The retrieved plan still has the previous PR link; check the URL just saved.
                    releasePlan.ActiveSpecPullRequest = specPullRequestUrl;
                    releasePlan = await MarkPrivatePreviewReleasePlanFinishedIfSpecMergedAsync(releasePlan, specPullRequestUrl, ct);
                    var finished = releasePlan.Status == "Finished";
                    return new ReleaseWorkflowResponse
                    {
                        Status = "Success",
                        Details =
                        [
                            $"Successfully updated spec pull request URL to {specPullRequestUrl} in release plan.",
                            finished ? "Private Preview release plan is Finished because the linked specification pull request is merged."
                                : "Private Preview release plan is awaiting the linked specification pull request merge."
                        ],
                        NextSteps = finished ? [] : ["Merge the linked specification pull request to complete the Private Preview release plan."]
                    };
                }

                return new ReleaseWorkflowResponse
                {
                    Status = "Success",
                    Details =
                    [
                        $"Successfully updated spec pull request URL to {specPullRequestUrl} in release plan."
                    ],
                    NextSteps =
                    [
                        "SDK generation should be triggered to regenerate SDK using the new spec pull request.",
                        "Generate SDK for each language listed in the release plan."
                    ]
                };
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to update TypeSpec pull request URL in release plan.");
                return new ReleaseWorkflowResponse
                {
                    ResponseError = $"Failed to update TypeSpec pull request URL in release plan: {ex.Message}",
                };
            }
        }

        [McpServerTool(Name = UpdateReleasePlanTargetToolName), Description("Update the SDK release target month on an existing release plan.")]
        public async Task<ReleasePlanResponse> UpdateReleasePlanTarget(int workItemId, [Description(TargetReleaseMonthDescription)] string targetReleaseMonthYear, CancellationToken ct = default)
        {
            try
            {
                if (workItemId <= 0)
                {
                    return new ReleasePlanResponse { ResponseError = "A valid work item ID must be provided." };
                }

                var targetMonthError = ValidateTargetReleaseMonth(targetReleaseMonthYear, out targetReleaseMonthYear);
                if (targetMonthError != null)
                {
                    return new ReleasePlanResponse { ResponseError = targetMonthError };
                }

                // The resolver accepts either a Release Plan ID or a work item ID.
                var releasePlan = await devOpsService.ResolveReleasePlanByIdAsync(workItemId, ct);
                if (releasePlan == null)
                {
                    return new ReleasePlanResponse { ResponseError = $"No release plan found for work item {workItemId}." };
                }

                var fieldsToUpdate = new Dictionary<string, string>
                {
                    { "Custom.SDKReleasemonth", targetReleaseMonthYear },
                };

                await devOpsService.UpdateWorkItemAsync(releasePlan.WorkItemId, fieldsToUpdate, ct);
                logger.LogInformation("Updated SDK release target month to {targetReleaseMonthYear} for work item {WorkItemId}", targetReleaseMonthYear, releasePlan.WorkItemId);

                releasePlan = await devOpsService.GetReleasePlanForWorkItemAsync(releasePlan.WorkItemId, ct);
                return new ReleasePlanResponse
                {
                    ReleasePlanDetails = releasePlan,
                    Message = $"Successfully updated SDK release target month to {targetReleaseMonthYear} for release plan {releasePlan?.WorkItemId}."
                };
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to update SDK release target month for work item {WorkItemId}", workItemId);
                return new ReleasePlanResponse { ResponseError = $"Failed to update SDK release target month: {ex.Message}" };
            }
        }

        [McpServerTool(Name = GetServiceDetailsToolName), Description("Get service and service tree product details for a product using TypeSpec project path: Get service tree product details (service tree ID, service ID, package display name, product service tree link).")]
        public async Task<ProductInfoResponse> GetProductByTypeSpecPath(string typeSpecProjectPath, CancellationToken ct = default)
        {
            try
            {
                logger.LogInformation("Finding product information for TypeSpec project path: {typeSpecProjectPath}", typeSpecProjectPath);

                // Validate input
                if (string.IsNullOrWhiteSpace(typeSpecProjectPath))
                {
                    return new ProductInfoResponse
                    {
                        ResponseError = "TypeSpec project path cannot be empty.",
                        TypeSpecProject = typeSpecProjectPath
                    };
                }

                var isValidTypeSpec = typeSpecHelper.IsValidTypeSpecProjectPath(typeSpecProjectPath);
                if (!isValidTypeSpec)
                {
                    return new ProductInfoResponse
                    {
                        ResponseError = $"Invalid TypeSpec project path. tspconfig.yaml is not found in the path {typeSpecProjectPath}.",
                        TypeSpecProject = typeSpecProjectPath
                    };
                }
                var specRelativePath = typeSpecHelper.GetTypeSpecProjectRelativePath(typeSpecProjectPath);
                // Get product info from DevOps service
                var productInfo = await devOpsService.GetProductInfoByTypeSpecProjectPathAsync(specRelativePath, ct);

                if (productInfo == null)
                {
                    return new ProductInfoResponse
                    {
                        Message = $"No release plan found for TypeSpec project path: {specRelativePath}",
                        TypeSpecProject = specRelativePath
                    };
                }

                return new ProductInfoResponse
                {
                    ProductInfo = productInfo,
                    Message = "Successfully retrieved product information.",
                    TypeSpecProject = specRelativePath
                };
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to find product information for TypeSpec project path: {typeSpecProjectPath}", typeSpecProjectPath);
                return new ProductInfoResponse
                {
                    ResponseError = $"Failed to find product information: {ex.Message}",
                    TypeSpecProject = typeSpecProjectPath
                };
            }
        }

        [McpServerTool(Name = GetKPIAttestationStatusToolName), Description("Get KPI attestation status for release plans with given product tree ID and release plan type. If product ID and release plan type are not provided, a TypeSpec project path can be used to resolve them.")]
        public async Task<ReleasePlanListResponse> GetKPIAttestationStatus(string productId = "", string releasePlanType = "", string typeSpecProjectPath = "", bool isTestReleasePlan = false, CancellationToken ct = default)
        {
            var releasePlans = new List<ReleasePlanWorkItem>();
            try
            {
                ApiReleaseType apiReleaseType = ApiReleaseType.Unknown;
                // Check environment variable to determine if this should be a test release plan
                var isAgentTesting = environmentHelper.GetBooleanVariable("AZSDKTOOLS_AGENT_TESTING", false);
                if (isAgentTesting)
                {
                    isTestReleasePlan = true;
                    logger.LogInformation("AZSDKTOOLS_AGENT_TESTING environment variable is set to true, creating test release plan");
                }

                // If productId or releasePlanType not provided, try to resolve from TypeSpec project path
                if (string.IsNullOrWhiteSpace(productId) || string.IsNullOrWhiteSpace(releasePlanType))
                {
                    if (string.IsNullOrWhiteSpace(typeSpecProjectPath))
                    {
                        return new ReleasePlanListResponse
                        {
                            ResponseError = "Either provide both product ID and release plan type, or provide a TypeSpec project path to resolve them."
                        };
                    }

                    logger.LogInformation("Resolving product ID and release plan type from TypeSpec project path: {typeSpecProjectPath}", typeSpecProjectPath);

                    var releasePlan = await devOpsService.GetReleasePlanByTypeSpecProjectPathAsync(typeSpecProjectPath, includeFinishedPlans: true, ct: ct, isTestReleasePlan: isTestReleasePlan);
                    if (releasePlan == null)
                    {
                        return new ReleasePlanListResponse
                        {
                            ResponseError = $"No release plan found for TypeSpec project path '{typeSpecProjectPath}'. Cannot resolve product ID and release plan type."
                        };
                    }

                    productId = releasePlan.ProductTreeId;
                    apiReleaseType = ApiReleaseTypeExtensions.FromAdoFieldValue(releasePlan.ReleasePlanType);
                    if (string.IsNullOrWhiteSpace(productId) || apiReleaseType == ApiReleaseType.Unknown)
                    {
                        return new ReleasePlanListResponse
                        {
                            ResponseError = $"Release plan {releasePlan.ReleasePlanId} for TypeSpec project path '{typeSpecProjectPath}' has no product ID or release plan type. Cannot resolve KPI attestation status."
                        };
                    }
                }
                else
                {
                    if (!ApiReleaseTypeExtensions.TryParseFromUserInput(releasePlanType, out apiReleaseType))
                    {
                        return new ReleasePlanListResponse
                        {
                            ResponseError = $"Invalid release plan type value '{releasePlanType}'. Supported values are: Private Preview, Public Preview, GA."
                        };
                    }
                }

                logger.LogInformation("Getting KPI attestation status for product {productId} with release plan type {releasePlanType}", productId, apiReleaseType);
                releasePlans = await devOpsService.GetReleasePlansByProductAndLifecycleAsync(productId, apiReleaseType.ToAdoFieldValue(), isTestReleasePlan, ct);

                if (releasePlans.Count == 0)
                {
                    return new ReleasePlanListResponse
                    {
                        Message = $"No release plans found for product '{productId}' with release plan type '{apiReleaseType.ToDisplayLabel()}'. " +
                                  "A release plan must be created and completed before KPI attestation can be fulfilled."
                    };
                }

                var finishedPlans = releasePlans.Where(rp => rp.Status.Equals("Finished", StringComparison.OrdinalIgnoreCase)).ToList();
                var pendingPlans = releasePlans.Where(rp => !rp.Status.Equals("Finished", StringComparison.OrdinalIgnoreCase)).ToList();
                var attestedPlans = finishedPlans.Where(rp => rp.AttestationStatus.Equals("Completed", StringComparison.OrdinalIgnoreCase)).ToList();

                if (attestedPlans.Count > 0)
                {
                    return new ReleasePlanListResponse
                    {
                        ReleasePlanDetailsList = releasePlans,
                        Message = $"KPI attestation is completed for product '{productId}' ({apiReleaseType.ToDisplayLabel()}). " +
                                  $"Found {attestedPlans.Count} finished release plan(s) with attestation completed."
                    };
                }

                if (finishedPlans.Count > 0)
                {
                    return new ReleasePlanListResponse
                    {
                        ReleasePlanDetailsList = releasePlans,
                        Message = $"Found {finishedPlans.Count} finished release plan(s) for product '{productId}' ({apiReleaseType.ToDisplayLabel()}), " +
                                  "but none have attestation status marked as completed."
                    };
                }

                // No finished plans, only pending
                return new ReleasePlanListResponse
                {
                    ReleasePlanDetailsList = pendingPlans,
                    Message = $"KPI attestation is not yet completed for product '{productId}' ({apiReleaseType.ToDisplayLabel()}). " +
                              $"Found {pendingPlans.Count} release plan(s) in pending status. " +
                              "KPI attestation will be completed once one of these release plans is finished: " +
                              string.Join(", ", pendingPlans.Select(rp => $"'{rp.Title}' (ID: {rp.ReleasePlanId}, Status: {rp.Status})"))
                };
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to get KPI attestation status for product {productId}", productId);
                return new ReleasePlanListResponse
                {
                    ResponseError = $"Failed to get KPI attestation status: {ex.Message}"
                };
            }
        }

        /// <summary>
        /// Extracts the API version from TypeSpec metadata by examining all languages.
        /// 
        /// Rules:
        /// - If any language has "all" or "multiple-versions" as the apiVersion, returns empty string.
        /// - If all languages have the same apiVersion (and it's not empty), returns that version.
        /// - If apiVersions differ across languages, returns the first non-empty version found.
        /// - If apiVersion is undefined or empty for all languages, returns empty string.
        /// </summary>
        /// <param name="packages">List of PackageInfo objects containing parsed metadata</param>
        /// <returns>The extracted API version, or empty string if unable to determine a single version</returns>
        private string ExtractApiVersionFromMetadata(List<PackageInfo>? packages)
        {
            if (packages == null || packages.Count == 0)
            {
                return string.Empty;
            }

            var apiVersions = packages
                .Where(p => !p.IsProvisioning)
                .Select(p => p.ApiVersion)
                .Where(v => !string.IsNullOrEmpty(v))
                .Distinct()
                .ToList();

            // Check if any language has "all" or "multiple-versions"
            if (apiVersions.Any(v => !string.IsNullOrEmpty(v) && (v.Equals("all", StringComparison.OrdinalIgnoreCase) || 
                                      v.Equals("multiple-versions", StringComparison.OrdinalIgnoreCase))))
            {
                logger.LogWarning("Found 'all' or 'multiple-versions' in API versions from TypeSpec metadata. Cannot determine a single API version.");
                return string.Empty;
            }

            // If no versions found, return empty
            if (apiVersions.Count == 0)
            {
                logger.LogInformation("No API versions found in TypeSpec metadata.");
                return string.Empty;
            }

            // If all languages have the same API version, return it
            if (apiVersions.Count == 1)
            {
                var version = apiVersions[0];
                logger.LogInformation("Extracted API version from TypeSpec metadata: {apiVersion}", version);
                return version;
            }

            // If versions differ, log warning and return the first one
            logger.LogWarning("Multiple different API versions found in TypeSpec metadata: {versions}. Using the first one: {firstVersion}", 
                string.Join(", ", apiVersions), apiVersions[0]);
            return apiVersions[0];
        }
    }
}
