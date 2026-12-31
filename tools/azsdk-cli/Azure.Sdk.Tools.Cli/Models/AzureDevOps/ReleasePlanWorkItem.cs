// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using System.Text.Json.Serialization;
using Azure.Sdk.Tools.Cli.Attributes;
using Azure.Sdk.Tools.Cli.Models;
using Microsoft.VisualStudio.Services.WebApi.Patch.Json;

namespace Azure.Sdk.Tools.Cli.Models.AzureDevOps
{
    public class ReleasePlanWorkItem : WorkItemBase
    {
        public const string DashboardBaseUrl = "https://azsdk-releaseplan-dashboard-hveph5aqhhcfhtgu.westus-01.azurewebsites.net/?releaseplan=";
        public const string DashboardBaseUrlTest = "https://releaseplan-dashboard-test.azurewebsites.net/?releaseplan=";

        // Stored in Custom.SDKReleasemonth when the plan has no fixed target month.
        public const string AutoSDKReleaseMonth = "auto";

        public static bool IsAutoSDKReleaseMonth(string? sdkReleaseMonth) =>
            string.Equals(sdkReleaseMonth?.Trim(), AutoSDKReleaseMonth, StringComparison.OrdinalIgnoreCase);

        public static string FormatSDKReleaseMonth(string? sdkReleaseMonth) =>
            IsAutoSDKReleaseMonth(sdkReleaseMonth) ? "auto (no target month set)" : sdkReleaseMonth ?? string.Empty;

        // Days after creation before an 'auto' plan with no SDK release and no merged SDK PR is warned, then abandoned.
        // Pending confirmation of both values.
        public const int AutoTargetMonthWarningDays = 30;
        public const int AutoTargetMonthAbandonDays = 60;

        public bool IsAutoTargetMonthPastDays(DateTimeOffset now, int days) =>
            CreatedDate != default && CreatedDate <= now.UtcDateTime.AddDays(-days);

        public DateTime GetAutoTargetMonthAbandonDate() => CreatedDate.AddDays(AutoTargetMonthAbandonDays);

        // Snapshot revision used to reject automatic updates if the plan changed during the scan.
        public int Revision { get; set; }

        [FieldName("Custom.ServiceTreeID")]
        public string ServiceTreeId { get; set; } = string.Empty;

        [FieldName("Custom.ProductServiceTreeID")]
        public string ProductTreeId { get; set; } = string.Empty;

        [FieldName("Custom.ProductName")]
        public string ProductName { get; set; } = string.Empty;

        public List<string> SpecPullRequests { get; set; } = [];

        [FieldName("Custom.SDKReleaseMonth")]
        public string SDKReleaseMonth { get; set; } = string.Empty;

        [FieldName("Custom.MgmtScope")]
        public bool IsManagementPlane { get; set; } = false;

        [FieldName("Custom.DataScope")]
        public bool IsDataPlane { get; set; } = false;

        // Populated from ADO field "Custom.CreatedUsing" (e.g. "Copilot" or "Automation").
        // Not decorated with FieldName because WorkItemBase writes this field explicitly.
        public string CreatedUsing { get; set; } = string.Empty;

        [FieldName("Custom.APISpecversion")]
        public string SpecAPIVersion { get; set; } = string.Empty;

        public const string SpecCommitSHAField = "Custom.SpecCommitSHA";

        [FieldName(SpecCommitSHAField)]
        public string SpecCommitSHA { get; set; } = string.Empty;

        public const string ServiceReadinessStatusField = "Custom.ServiceApiVersionReadinessStatus";
        public const string ServiceReadinessCheckedAtField = "Custom.ServiceApiVersionReadinessCheckedAt";
        public const string ServiceReadinessDetailsField = "Custom.ServiceReadinessDetails";

        public string ServiceReadinessStatus { get; set; } = string.Empty;

        public DateTimeOffset? ServiceReadinessCheckedAt { get; set; }

        public string ServiceReadinessDetails { get; set; } = string.Empty;

        [FieldName("Custom.APISpecDefinitionType")]
        public string SpecType {  get; set; } = string.Empty;

        [FieldName("Custom.ProductType")]
        public string ProductType { get; set; } = string.Empty;

        [FieldName("Custom.ProductLifecycle")]
        public string ProductLifecycle { get; set; } = string.Empty;

        public string ReleasePlanLink => ReleasePlanId > 0
            ? (IsTestReleasePlan ? $"{DashboardBaseUrlTest}{ReleasePlanId}" : $"{DashboardBaseUrl}{ReleasePlanId}")
            : (WorkItemId > 0 ? (IsTestReleasePlan ? $"{DashboardBaseUrlTest}{WorkItemId}" : $"{DashboardBaseUrl}{WorkItemId}") : string.Empty);

        public bool IsTestReleasePlan { get; set; } = false;

        public int ReleasePlanId { get; set; }

        [FieldName("Custom.SDKtypetobereleased")]
        public string SDKReleaseType { get; set; } = string.Empty;

        public List<SDKInfo> SDKInfo { get; set; } = [];

        [FieldName("Custom.ReleasePlanSubmittedby")]
        public string ReleasePlanSubmittedByEmail { get; set; } = string.Empty;

        [FieldName("Custom.ActiveSpecPullRequestUrl")]
        public string ActiveSpecPullRequest { get; set; } = string.Empty;

        public string SDKLanguages { get; set; } = string.Empty;

        public bool IsSpecApproved { get; set; } = false;

        public int ApiSpecWorkItemId { get; set; } = 0;

        public string LanguageExclusionRequesterNote { get; set; } = string.Empty;

        public string LanguageExclusionApproverNote { get; set; } = string.Empty;

        public const string ApiSpecProjectPathField = "Custom.ApiSpecProjectPath";

        // Read-only here: deliberately not a [FieldName] so work-item creation never writes it.
        public DateTime? OverdueLastNotifiedDate { get; set; }

        public const string OverdueLastNotifiedDateField = "Custom.OverdueLastNotifiedDate";

        [FieldName(ApiSpecProjectPathField)]
        public string APISpecProjectPath { get; set; } = string.Empty;

        [FieldName("Custom.AttestationStatus")]
        public string AttestationStatus { get; set; } = string.Empty;

        [FieldName("Custom.ReleasePlanType")]
        public string ReleasePlanType { get; set; } = string.Empty;

        public ApiReleaseType ApiReleaseType
        {
            get => ApiReleaseTypeExtensions.FromAdoFieldValue(ReleasePlanType);
            set => ReleasePlanType = value.ToAdoFieldValue();
        }

        public override Microsoft.VisualStudio.Services.WebApi.Patch.Json.JsonPatchDocument GetPatchDocument()
        {
            var jsonDocument = base.GetPatchDocument();

            if (IsTestReleasePlan)
            {
                var releasePlanTag = "Release Planner App Test";
                var tagValue = string.IsNullOrEmpty(Tag) ? releasePlanTag : $"{Tag},{releasePlanTag}";

                jsonDocument.RemoveAll(doc => doc.Path == "/fields/System.Tags");

                jsonDocument.Add(new JsonPatchOperation
                {
                    Operation = Microsoft.VisualStudio.Services.WebApi.Patch.Operation.Add,
                    Path = "/fields/System.Tags",
                    Value = tagValue
                });
            }

            return jsonDocument;
        }

        public ApiSpecWorkItem ToApiSpecWorkItem()
        {
            return new ApiSpecWorkItem
            {
                IsCreatedByAgent = IsCreatedByAgent,
                AssignedTo = AssignedTo,
                Tag = Tag,
                Owner = Owner,
                SpecAPIVersion = SpecAPIVersion,
                SpecType = SpecType,
                SpecPullRequests = SpecPullRequests,
                ActiveSpecPullRequest = ActiveSpecPullRequest
            };
        }
    }

    public class SDKInfo
    {
        public string Language { get; set; } = string.Empty;
        public bool IsProvisioning { get; set; }
        public string GenerationPipelineUrl { get; set; } = string.Empty;
        public string SdkPullRequestUrl { get; set; } = string.Empty;
        public string PackageName { get; set; } = string.Empty;
        public string GenerationStatus { get; set; } = string.Empty;
        public string ReleaseStatus { get; set; } = string.Empty;

        [JsonIgnore]
        public string ReleasedVersion { get; set; } = string.Empty;

        // Retain the stored ADO value for internal release-plan selection, but do not expose
        // it as current PR status. GitHub and the release plan dashboard provide that information.
        [JsonIgnore]
        public string PullRequestStatus { get; set; } = string.Empty;

        public string ReleaseExclusionStatus { get; set; } = string.Empty;
    }
}
