// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Sdk.Tools.Cli.Models;
using Azure.Sdk.Tools.Cli.Models.AzureDevOps;
using Azure.Sdk.Tools.Cli.Models.Responses.ReleasePlan;

namespace Azure.Sdk.Tools.Mock.Handlers.ReleasePlan;

/// <summary>
/// Mock handler for azsdk_create_release_plan.
/// Switches on typespec project path — returns a Contoso release plan for the expected path, default otherwise.
/// </summary>
public class CreateReleasePlanHandler : IMockToolHandler
{
    public string ToolName => "azsdk_create_release_plan";

    public CommandResponse Handle(Dictionary<string, object?>? arguments)
    {
        var typespecPath = arguments?.GetValueOrDefault("typeSpecProjectPath")?.ToString() ?? "";

        return typespecPath.ToLowerInvariant() switch
        {
            "specification/contosowidgetmanager/contoso.widgetmanager" => ContosoReleasePlanResponse(typespecPath, arguments),
            _ => MockToolFactory.GetDefaultResponse()
        };
    }

    private static ReleasePlanResponse ContosoReleasePlanResponse(string typespecPath, Dictionary<string, object?>? arguments)
    {
        var hasSpecPullRequest = !string.IsNullOrWhiteSpace(arguments?.GetValueOrDefault("specPullRequestUrl")?.ToString());
        return new ReleasePlanResponse
        {
            TypeSpecProject = typespecPath,
            PackageType = SdkType.Dataplane,
            Message = "Release plan created successfully",
            Warnings = hasSpecPullRequest
                ? [$"Release plan 49999 ({ReleasePlanWorkItem.DashboardBaseUrl}49999) is past due. Its target release month was May 2026."]
                : null,
            NextSteps = hasSpecPullRequest
                ? ["Either postpone the past-due plan by updating its target release month, or abandon it and record the reason in the release plan dashboard."]
                : null,
            ReleasePlanDetails = new ReleasePlanWorkItem
            {
                WorkItemId = 35000,
                Title = "Release Plan - Contoso.WidgetManager",
                Status = "Active",
                Owner = "testuser@microsoft.com",
                SDKReleaseMonth = NormalizeTargetMonth(arguments?.GetValueOrDefault("targetReleaseMonthYear")?.ToString()),
                ReleasePlanId = 50001,
                IsDataPlane = true,
                SpecType = "TypeSpec",
                ActiveSpecPullRequest = arguments?.GetValueOrDefault("specPullRequestUrl")?.ToString()
                    ?? "https://github.com/Azure/azure-rest-api-specs/pull/12345",
                APISpecProjectPath = typespecPath,
                SpecCommitSHA = arguments?.GetValueOrDefault("specCommitSha")?.ToString() ?? "",
                SDKReleaseType = "beta",
                SDKInfo =
                [
                    new SDKInfo { Language = ".NET", PackageName = "Azure.Template.Contoso" },
                    new SDKInfo { Language = "Python", PackageName = "azure-contoso-widgetmanager" },
                    new SDKInfo { Language = "JavaScript", PackageName = "@azure/contoso-widgetmanager" },
                    new SDKInfo { Language = "Java", PackageName = "azure-contoso-widgetmanager" },
                ]
            }
        };
    }

    private static string NormalizeTargetMonth(string? targetMonth) =>
        string.IsNullOrWhiteSpace(targetMonth) || ReleasePlanWorkItem.IsAutoSDKReleaseMonth(targetMonth)
            ? ReleasePlanWorkItem.AutoSDKReleaseMonth
            : targetMonth;
}
