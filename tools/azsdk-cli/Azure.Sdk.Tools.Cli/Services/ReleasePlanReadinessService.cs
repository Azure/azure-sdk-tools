using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Azure.Sdk.Tools.Cli.Helpers;
using Azure.Sdk.Tools.Cli.Models;
using Azure.Sdk.Tools.Cli.Models.AzureDevOps;
using Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models;

namespace Azure.Sdk.Tools.Cli.Services;

public sealed class ReleasePlanReadinessService(IDevOpsService devOps, IServiceApiReadinessService readiness,
    TimeProvider? timeProvider = null)
{
    private static readonly TimeSpan NonPassedLifetime = TimeSpan.FromHours(24);
    private static readonly TimeSpan AdoTimestampPrecision = TimeSpan.FromMilliseconds(3);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    private sealed record Observation(
        [property: JsonPropertyName("resourceProvider")] string ResourceProvider,
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("matchedResourceTypes")] ServiceApiReadinessMatch[] MatchedResourceTypes,
        [property: JsonPropertyName("validationEnvironment")] string ValidationEnvironment,
        [property: JsonPropertyName("checkedAt")] DateTimeOffset CheckedAt);

    private sealed record Evidence(Observation[] Results, JsonArray PullRequests, JsonObject? LegacyPlanEvidence);

    public async Task<ServiceApiReadinessResponse> CheckAsync(string owner, string repository, int pullRequest,
        bool recordResult, CancellationToken ct)
    {
        var environment = Environment.GetEnvironmentVariable("AZSDK_SERVICE_READINESS_ENVIRONMENT");
        if (string.IsNullOrWhiteSpace(environment))
        {
            if (recordResult)
            {
                const string error = "Release-plan recording requires AZSDK_SERVICE_READINESS_ENVIRONMENT to be configured.";
                return new ServiceApiReadinessResponse
                {
                    ReadinessStatus = ServiceApiReadinessResponse.Error,
                    Detail = error,
                    ResponseError = error
                };
            }
            return await readiness.CheckAsync(owner, repository, pullRequest, ct);
        }
        var callerToken = ct;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(PackageApiMetadataService.EvidenceTimeout);
        ct = budget.Token;
        var url = $"https://github.com/{owner}/{repository}/pull/{pullRequest}";
        var language = SdkLanguageHelpers.GetLanguageForRepo(repository).ToString();
        ReleasePlanWorkItem? plan = null;
        ApiSpecWorkItem? specification = null;
        (ReleasePlanWorkItem Plan, ApiSpecWorkItem Specification, List<WorkItemUpdate> PlanUpdates, List<WorkItemUpdate> SpecificationUpdates)? snapshot = null;
        ServiceApiReadinessResponse? metadata = null;
        try
        {
            if (owner.Equals("Azure", StringComparison.OrdinalIgnoreCase))
            {
                snapshot = await devOps.GetReleasePlanReadinessAsync(url, language, ct);
                if (snapshot.HasValue)
                {
                    plan = snapshot.Value.Plan;
                    specification = snapshot.Value.Specification;
                }
            }
            if (plan is not null && specification is not null)
            {
                metadata = await readiness.GetPackageMetadataAsync(owner, repository, pullRequest, ct);
                if (GetRecordingMismatch(plan, specification, metadata, url, language) is null &&
                    MatchesPlanScope(plan, specification, metadata) && metadata.Plane == SdkPackageMetadataHelper.ManagementPlane &&
                    metadata.ReadinessStatus != ServiceApiReadinessResponse.Error)
                {
                    var observations = ReadEvidence(plan).Results;
                    if (observations.Length > 0)
                    {
                        var changedAt = ReadScopeChangedAt(plan, specification, snapshot!.Value.PlanUpdates, snapshot.Value.SpecificationUpdates);
                        if (changedAt.HasValue && TryReuse(metadata, observations, environment, changedAt.Value, plan))
                        {
                            return metadata;
                        }
                    }
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !ct.IsCancellationRequested)
        {
            var direct = metadata is null
                ? await readiness.CheckAsync(owner, repository, pullRequest, ct)
                : await readiness.ValidateAsync(metadata, ct);
            direct.Detail += " Release-plan state was unavailable; ARM was checked directly.";
            if (recordResult)
            {
                direct.Detail += " The result was not recorded.";
            }
            return direct;
        }
        var result = metadata is null
            ? await readiness.CheckAsync(owner, repository, pullRequest, ct)
            : await readiness.ValidateAsync(metadata, ct);
        if (recordResult)
        {
            if (plan is null || specification is null)
            {
                result.Detail += " The result was not recorded: a unique release plan and API spec could not be found.";
            }
            else if (result.Plane != SdkPackageMetadataHelper.ManagementPlane)
            {
                result.Detail += " The result was not recorded: management-plane readiness evidence is unavailable.";
            }
            else if (GetRecordingMismatch(plan, specification, result, url, language) is { } reason)
            {
                result.Detail += $" The result was not recorded: {reason}.";
            }
            else
            {
                try
                {
                    var warning = await RecordAsync(plan, specification, result, environment, url, language, ct);
                    callerToken.ThrowIfCancellationRequested();
                    if (warning is not null)
                    {
                        result.Detail += $" {warning}";
                    }
                }
                catch (Exception exception) when (exception is not OutOfMemoryException && !callerToken.IsCancellationRequested)
                {
                    result.Detail += " The optional release-plan update failed; the check result is unchanged.";
                }
            }
        }
        return result;
    }

    private static string ToAdoStatus(string status) => status switch
    {
        ServiceApiReadinessResponse.Passed => "Ready",
        ServiceApiReadinessResponse.NotDetected => "Note Ready",
        _ => "Unknown"
    };

    private static bool MatchesPlanScope(ReleasePlanWorkItem plan, ApiSpecWorkItem specification, ServiceApiReadinessResponse result) =>
        !string.IsNullOrWhiteSpace(specification.SpecAPIVersion) &&
        result.Projects.All(project => project.ApiVersion.Version == specification.SpecAPIVersion.Trim()) &&
        result.Packages.All(package => package.TypeSpecLocation is { } location && location.Commit == plan.SpecCommitSHA.Trim());

    private static string? GetRecordingMismatch(ReleasePlanWorkItem plan, ApiSpecWorkItem specification, ServiceApiReadinessResponse result, string url, string language)
    {
        var planLanguage = language.Equals("DotNet", StringComparison.OrdinalIgnoreCase) ? ".NET" : language;
        if (plan.WorkItemId <= 0 || specification.WorkItemId <= 0 || plan.Status == "Abandoned" ||
            plan.ApiSpecWorkItemId != specification.WorkItemId ||
            !plan.SDKInfo.Any(sdk => sdk.Language.Equals(planLanguage, StringComparison.OrdinalIgnoreCase) &&
                sdk.SdkPullRequestUrl.TrimEnd('/').Equals(url, StringComparison.OrdinalIgnoreCase)))
        {
            return "the release plan is not associated with this SDK pull request";
        }
        if (result.Projects.Count == 0 || result.Packages.Count == 0 ||
            string.IsNullOrWhiteSpace(result.HeadRepository) || string.IsNullOrWhiteSpace(result.HeadSha) ||
            result.Projects.Any(project => !result.Packages.Contains(project.Package) ||
                string.IsNullOrWhiteSpace(project.Package.DirectoryPath.ToString()) || string.IsNullOrWhiteSpace(project.Namespace) ||
                string.IsNullOrWhiteSpace(project.ApiVersion.Version) || project.Package.TypeSpecLocation is null) ||
            result.Packages.Any(package => package.MetadataIssues.Length != 0 || package.TypeSpecLocation is null ||
                string.IsNullOrWhiteSpace(package.TypeSpecLocation.Commit) ||
                string.IsNullOrWhiteSpace(package.TypeSpecLocation.Repository)))
        {
            return "SDK package metadata is incomplete";
        }
        if (result.Packages.Any(package => package.TypeSpecLocation is { } location &&
            location.Directory != plan.APISpecProjectPath.Replace('\\', '/').TrimEnd('/')))
        {
            return "the SDK spec project does not match the release plan";
        }
        return null;
    }

    private static Evidence ReadEvidence(ReleasePlanWorkItem plan)
    {
        var html = plan.ServiceReadinessDetails;
        if (string.IsNullOrEmpty(html))
        {
            return new([], [], null);
        }
        var text = WebUtility.HtmlDecode(html);
        var document = JsonNode.Parse(text) as JsonObject;
        if (document?["schemaVersion"]?.GetValue<int>() is 1 or 2 or 3)
        {
            return new([], [], document);
        }
        var schemaVersion = document?["schemaVersion"]?.GetValue<int>();
        if (schemaVersion is not (4 or 5) || document?["results"] is not JsonArray results ||
            schemaVersion == 5 && document["pullRequests"] is not JsonArray)
        {
            throw new InvalidOperationException("Unsupported readiness metadata.");
        }
        var observations = results.Deserialize<Observation[]>() ?? [];
        if (observations.Any(item => string.IsNullOrWhiteSpace(item.ResourceProvider) ||
            item.MatchedResourceTypes is null ||
            item.CheckedAt == DateTimeOffset.MinValue ||
            item.MatchedResourceTypes.Any(match => match is null || string.IsNullOrWhiteSpace(match.ResourceType) ||
                match.Regions is null || match.Regions.Any(string.IsNullOrWhiteSpace)) ||
            item.Status == ServiceApiReadinessResponse.Passed && item.MatchedResourceTypes.Length == 0 ||
            string.IsNullOrWhiteSpace(item.ValidationEnvironment) ||
            item.Status is not (ServiceApiReadinessResponse.Passed or ServiceApiReadinessResponse.NotDetected or
                ServiceApiReadinessResponse.Inconclusive or ServiceApiReadinessResponse.Error)))
        {
            throw new InvalidOperationException("Readiness metadata is invalid.");
        }
        var pullRequests = schemaVersion == 5 ? (JsonArray)document["pullRequests"]!.DeepClone() : new JsonArray();
        foreach (var item in pullRequests)
        {
            if (item is not JsonObject pullRequest ||
                string.IsNullOrWhiteSpace(pullRequest["pullRequestUrl"]?.GetValue<string>()) ||
                string.IsNullOrWhiteSpace(pullRequest["validationEnvironment"]?.GetValue<string>()) ||
                !DateTimeOffset.TryParse(pullRequest["checkedAt"]?.GetValue<string>(), CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out _))
            {
                throw new InvalidOperationException("PR-scoped readiness metadata is invalid.");
            }
        }
        if (document["legacyPlanEvidence"] is not null and not JsonObject)
        {
            throw new InvalidOperationException("Legacy readiness metadata is invalid.");
        }
        var legacy = document["legacyPlanEvidence"]?.DeepClone() as JsonObject;
        return new(observations, pullRequests, legacy);
    }

    private static DateTimeOffset? ReadScopeChangedAt(ReleasePlanWorkItem plan, ApiSpecWorkItem specification,
        IReadOnlyList<WorkItemUpdate> planUpdates, IReadOnlyList<WorkItemUpdate> specificationUpdates)
    {
        var planChangedAt = ReadFieldsChangedAt(plan.WorkItemId, plan.Revision, planUpdates,
            [ReleasePlanWorkItem.ApiSpecProjectPathField, ReleasePlanWorkItem.SpecCommitSHAField]);
        var versionChangedAt = ReadFieldsChangedAt(specification.WorkItemId, specification.Revision, specificationUpdates,
            [ApiSpecWorkItem.SpecAPIVersionField]);
        return planChangedAt.HasValue && versionChangedAt.HasValue
            ? planChangedAt.Value > versionChangedAt.Value ? planChangedAt : versionChangedAt
            : null;
    }

    private static DateTimeOffset? ReadFieldsChangedAt(int workItemId, int revision, IReadOnlyList<WorkItemUpdate> updates, string[] fields)
    {
        if (workItemId <= 0 || revision <= 0)
        {
            return null;
        }
        if (updates.Count == 0 || updates.Max(update => update.Rev) < revision)
        {
            return null;
        }
        DateTimeOffset? latestChangedAt = null;
        foreach (var update in updates)
        {
            if (update.Fields is null || !fields.Any(update.Fields.ContainsKey))
            {
                continue;
            }
            var changedAt = update.Fields.TryGetValue("System.ChangedDate", out var changed)
                ? DevOpsService.ReadWorkItemTimestamp(changed.NewValue) : null;
            if (!changedAt.HasValue)
            {
                return null;
            }
            if (!latestChangedAt.HasValue || changedAt.Value > latestChangedAt.Value)
            {
                latestChangedAt = changedAt;
            }
        }
        return latestChangedAt;
    }

    private bool TryReuse(ServiceApiReadinessResponse result, Observation[] observations, string environment,
        DateTimeOffset scopeChangedAt, ReleasePlanWorkItem plan)
    {
        if (result.Projects.Count == 0 || result.Projects.Any(project => project.ReadinessStatus == ServiceApiReadinessResponse.Error))
        {
            return false;
        }
        var now = _clock.GetUtcNow();
        var matches = new List<(ServiceApiReadinessProject Project, Observation Observation)>();
        foreach (var project in result.Projects)
        {
            var observation = observations.Where(item =>
                item.ResourceProvider.Equals(project.Namespace, StringComparison.OrdinalIgnoreCase) &&
                item.ValidationEnvironment == environment &&
                item.CheckedAt >= scopeChangedAt && item.CheckedAt <= now)
                .MaxBy(item => item.CheckedAt);
            if (observation is null || observation.Status == ServiceApiReadinessResponse.Error ||
                (observation.Status != ServiceApiReadinessResponse.Passed &&
                now - observation.CheckedAt >= NonPassedLifetime))
            {
                return false;
            }
            matches.Add((project, observation));
        }
        var summary = GetEvidenceSummary(matches.Select(match => match.Observation));
        var checkedAt = plan.ServiceReadinessCheckedAt;
        var storedStatus = plan.ServiceReadinessStatus;
        var matchesStatus = summary.Status == ServiceApiReadinessResponse.NotDetected
            ? storedStatus.Equals("Not ready", StringComparison.OrdinalIgnoreCase) || storedStatus == "Note Ready"
            : storedStatus == ToAdoStatus(summary.Status);
        if (!matchesStatus ||
            !checkedAt.HasValue || checkedAt > now + AdoTimestampPrecision ||
            (checkedAt.Value - summary.CheckedAt).Duration() > AdoTimestampPrecision)
        {
            return false;
        }
        foreach (var match in matches)
        {
            match.Project.ReadinessStatus = match.Observation.Status;
            match.Project.Matches = [.. match.Observation.MatchedResourceTypes.Select(type => new ServiceApiReadinessMatch
            {
                ResourceType = type.ResourceType,
                Regions = [.. type.Regions]
            })];
            match.Project.Detail = $"Reused release-plan service evidence checked at {match.Observation.CheckedAt:O}.";
        }
        ServiceApiReadinessService.SetOverallResult(result);
        result.CheckedAt = summary.CheckedAt;
        result.Detail = "Reused release-plan evidence for the captured SDK head; this is not release approval or proof of regional deployment.";
        return true;
    }

    private static (string Status, DateTimeOffset CheckedAt) GetEvidenceSummary(IEnumerable<Observation> observations)
    {
        var items = observations.ToArray();
        var status = ServiceApiReadinessService.GetOverallStatus(items.Select(item => item.Status));
        var timedItems = status == ServiceApiReadinessResponse.Passed
            ? items : items.Where(item => item.Status != ServiceApiReadinessResponse.Passed);
        return (status, timedItems.Min(item => item.CheckedAt));
    }

    private async Task<string?> RecordAsync(ReleasePlanWorkItem plan, ApiSpecWorkItem specification, ServiceApiReadinessResponse result, string environment,
        string url, string language, CancellationToken ct)
    {
        var snapshot = await devOps.GetReleasePlanReadinessAsync(url, language, ct);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (!snapshot.HasValue)
            {
                return "The result was not recorded: the release plan is no longer available.";
            }
            var current = snapshot.Value.Plan;
            var currentSpecification = snapshot.Value.Specification;
            if (current.WorkItemId != plan.WorkItemId || currentSpecification.WorkItemId != specification.WorkItemId)
            {
                return "The result was not recorded: the associated release plan or API spec changed.";
            }
            var mismatch = GetRecordingMismatch(current, currentSpecification, result, url, language);
            if (mismatch is not null)
            {
                return $"The result was not recorded: {mismatch}.";
            }
            if (current.Revision <= 0)
            {
                return "The result was not recorded: the release-plan revision is unavailable.";
            }
            var evidence = ReadEvidence(current);
            Dictionary<string, string> fields;
            string? recordingMessage;
            if (!MatchesPlanScope(current, currentSpecification, result))
            {
                if (!UpdatePullRequestEvidence(evidence.PullRequests, result, environment, url))
                {
                    return "The result was not recorded: newer PR-scoped evidence was retained.";
                }
                fields = new()
                {
                    [ReleasePlanWorkItem.ServiceReadinessDetailsField] = SerializeEvidence(evidence)
                };
                recordingMessage = "PR-scoped evidence was recorded; the plan-wide readiness status and checked time are unchanged.";
            }
            else
            {
                var changedAt = ReadScopeChangedAt(current, currentSpecification, snapshot.Value.PlanUpdates, snapshot.Value.SpecificationUpdates);
                if (!changedAt.HasValue)
                {
                    return "The result was not recorded: release-plan scope history is incomplete.";
                }
                if (result.CheckedAt < changedAt.Value)
                {
                    return "The result was not recorded: the release-plan scope changed after the check.";
                }
                var observations = evidence.Results.Where(item => item.CheckedAt >= changedAt.Value).ToList();
                var retainedExistingEvidence = false;
                foreach (var project in result.Projects.DistinctBy(project => project.Namespace, StringComparer.OrdinalIgnoreCase))
                {
                    var addition = new Observation(project.Namespace, project.ReadinessStatus,
                        [.. project.Matches.Select(match => new ServiceApiReadinessMatch
                        {
                            ResourceType = match.ResourceType,
                            Regions = [.. match.Regions]
                        })], environment, result.CheckedAt);
                    var index = observations.FindIndex(item => item.ResourceProvider.Equals(addition.ResourceProvider, StringComparison.OrdinalIgnoreCase) &&
                        item.ValidationEnvironment == environment);
                    var previous = index < 0 ? null : observations[index];
                    if (previous is not null && (previous.CheckedAt > addition.CheckedAt ||
                        addition.Status == ServiceApiReadinessResponse.Error && previous.Status == ServiceApiReadinessResponse.Passed))
                    {
                        retainedExistingEvidence = true;
                        continue;
                    }
                    if (index < 0)
                    {
                        observations.Add(addition);
                    }
                    else
                    {
                        observations[index] = addition;
                    }
                }
                var summary = GetEvidenceSummary(result.Projects.Select(project => observations.Single(item =>
                    item.ResourceProvider.Equals(project.Namespace, StringComparison.OrdinalIgnoreCase) &&
                    item.ValidationEnvironment == environment)));
                fields = new()
                {
                    [ReleasePlanWorkItem.ServiceReadinessStatusField] = ToAdoStatus(summary.Status),
                    [ReleasePlanWorkItem.ServiceReadinessCheckedAtField] = summary.CheckedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                    [ReleasePlanWorkItem.ServiceReadinessDetailsField] = SerializeEvidence(new([.. observations], evidence.PullRequests, null))
                };
                recordingMessage = retainedExistingEvidence
                    ? "The result was not fully recorded: existing newer or passed evidence was retained."
                    : null;
            }
            var expectedRevision = current.Revision;
            try
            {
                await devOps.UpdateWorkItemAsync(current.WorkItemId, fields, expectedRevision, ct);
                return recordingMessage;
            }
            catch (Exception exception) when (attempt == 0 && exception is not OutOfMemoryException && !ct.IsCancellationRequested)
            {
                var latest = await devOps.GetReleasePlanReadinessAsync(url, language, ct);
                if (!latest.HasValue || latest.Value.Plan.WorkItemId != current.WorkItemId || latest.Value.Plan.Revision == expectedRevision)
                {
                    throw;
                }
                snapshot = latest;
            }
        }
        throw new InvalidOperationException("Release-plan recording did not complete.");
    }

    private static bool UpdatePullRequestEvidence(JsonArray pullRequests, ServiceApiReadinessResponse result, string environment, string url)
    {
        var existing = pullRequests
            .Select((node, index) => (Node: node!, Index: index))
            .Where(item => item.Node["pullRequestUrl"]!.GetValue<string>().Equals(url, StringComparison.OrdinalIgnoreCase) &&
                item.Node["validationEnvironment"]!.GetValue<string>() == environment)
            .ToArray();
        if (existing.Length > 1)
        {
            throw new InvalidOperationException("Duplicate PR-scoped readiness evidence.");
        }
        if (existing.Length == 1 && DateTimeOffset.Parse(existing[0].Node["checkedAt"]!.GetValue<string>(), CultureInfo.InvariantCulture) > result.CheckedAt)
        {
            return false;
        }
        var entry = new JsonObject
        {
            ["pullRequestUrl"] = url,
            ["headRepository"] = result.HeadRepository,
            ["headSha"] = result.HeadSha,
            ["validationEnvironment"] = environment,
            ["checkedAt"] = result.CheckedAt,
            ["status"] = result.ReadinessStatus,
            ["projects"] = JsonSerializer.SerializeToNode(result.Projects)
        };
        if (existing.Length == 0)
        {
            pullRequests.Add(entry);
        }
        else
        {
            pullRequests[existing[0].Index] = entry;
        }
        return true;
    }

    private static string SerializeEvidence(Evidence evidence)
    {
        var hasScopedEvidence = evidence.PullRequests.Count > 0 || evidence.LegacyPlanEvidence is not null;
        var document = new JsonObject
        {
            ["schemaVersion"] = hasScopedEvidence ? 5 : 4,
            ["results"] = JsonSerializer.SerializeToNode(evidence.Results)
        };
        if (hasScopedEvidence)
        {
            document["pullRequests"] = evidence.PullRequests;
            if (evidence.LegacyPlanEvidence is not null)
            {
                document["legacyPlanEvidence"] = evidence.LegacyPlanEvidence;
            }
        }
        return WebUtility.HtmlEncode(document.ToJsonString());
    }
}
