# Azure SDK CLI and MCP server

This project is the primary integration point for all `azure-sdk` provided [MCP](https://modelcontextprotocol.io/introduction) tools as well as a convenient CLI app for azure sdk developers. It is built and published out of the `azure-sdk-tools` repo but consumed primarily through the `.mcp.json` file within each `Azure-sdk-for-<lang>` language repository. Server installation is carried out by the eng/common scripts present at `eng/common/mcp/azure-sdk-mcp.ps1`.

## Table of Contents

* [Azure SDK CLI and MCP server](#azure-sdk-cli-and-mcp-server)
   * [Table of Contents](#table-of-contents)
   * [Getting Started](#getting-started)
      * [Install standalone](#install-standalone)
      * [Prerequisites](#prerequisites)
      * [Setup](#setup)
      * [Build](#build)
      * [Run](#run)
      * [Package information](#package-information)
      * [Package release approval](#package-release-approval)
      * [Test](#test)
      * [Test with GitHub Coding Agent](#test-with-github-coding-agent)
      * [Release](#release)
   * [Project Structure and Information](#project-structure-and-information)
      * [Directory Structure](#directory-structure)
      * [Architecture Diagram](#architecture-diagram)
      * [Pipelines](#pipelines)
   * [Design Guidelines](#design-guidelines)
   * [Adding a New Tool](#adding-a-new-tool)
   * [Data Collection](#data-collection)
      * [Telemetry Configuration](#telemetry-configuration)
      * [Local skill results (Phase 0 draft)](#local-skill-results-phase-0-draft)

## Getting Started

### Install standalone

**To use the CLI immediately** (not intended for development), run the installation script:

```pwsh
<repo root>/eng/common/mcp/azure-sdk-mcp.ps1
```

To add the CLI tool to your shell path, run this instead:

```pwsh
<repo root>/eng/common/mcp/azure-sdk-mcp.ps1 -UpdatePathInProfile
```

The tool can now be run by typing `azsdk` into the shell.

**To use the MCP server immediately**

See the [mcp quick start docs](https://github.com/Azure/azure-sdk-tools/blob/main/tools/azsdk-cli/Azure.Sdk.Tools.Cli/README.md#quick-start).

### Prerequisites

- [.NET 8.0 SDK or later](https://dotnet.microsoft.com/download)

### Setup

1. Clone the repository:
    ```sh
    git clone https://github.com/Azure/azure-sdk-tools.git
    cd azure-sdk-tools/tools/azsdk-cli
    ```

2. Restore dependencies:
    ```sh
    dotnet restore
    ```

### Build

To build the project:

```sh
dotnet build
```

### Run

To quickly run local changes in CLI mode:

```sh
dotnet run --project Azure.Sdk.Tools.Cli -- --help
```

See the [development docs](https://github.com/Azure/azure-sdk-tools/blob/main/tools/azsdk-cli/Azure.Sdk.Tools.Cli/README.md) for more detailed instructions on how to run this tool as an MCP server or CLI app.

On Windows, run `azsdk.bat <arguments>` from this directory. The launcher first stops this repository's running `azsdk.exe` MCP servers to release build-output DLL locks, including servers started with global `--debug` or `--output` (`-o`) options before `mcp` or `start`. Cleanup diagnostics go to stderr. It then forwards all arguments to `dotnet run --project Azure.Sdk.Tools.Cli --` and returns its exit code. This disconnects those MCP servers; unrelated processes and other repository copies are left running.

Run the launcher regression tests on Windows with `powershell.exe -NoProfile -Command "Invoke-Pester .\tests\azsdk.Tests.ps1"`.

### Package information

Inspect a local SDK package, including the API versions recorded in generated metadata:

```sh
azsdk eng package-info --package-path <package-root> --output json
```

The language is inferred from the SDK repository. Single-package mode calls the language service's `GetPackageInfo` and returns the package in `result`, including `Name`, `Version`, and `ApiVersions`. Plain output also displays the package as JSON. It does not scan other packages or populate bulk CI enrichment fields.

To also identify resource types from the package's pinned specification, use:

```sh
azsdk eng package-info --package-path <package-root> --include-resource-types --output json
```

This returns the same `PackageInfo`, with `ApiVersions` and `ResourceTypes`.
The same package also carries the validated `TypeSpecLocation` (directory,
repository, and commit), `MetadataFiles`, and `MetadataIssues`; its
existing `SdkType` identifies management (`mgmt`), data plane (`client`), or
unknown. Per-package generation and enrichment operations return `PackageInfo`
directly, not a second result model containing a package.
Each resource-type entry has `Namespace`, `ApiVersion`, and `ResourceType`, so
one package can represent several RPs and different versions without mixing
their resource types. For example:

```json
{
  "ApiVersions": [
    {"Namespace": "Microsoft.Compute", "Version": "2025-01-01"},
    {"Namespace": "Microsoft.Network", "Version": "2026-01-01"}
  ],
  "ResourceTypes": [
    {"Namespace": "Microsoft.Compute", "ApiVersion": "2025-01-01", "ResourceType": "virtualMachines"},
    {"Namespace": "Microsoft.Network", "ApiVersion": "2026-01-01", "ResourceType": "virtualNetworks"}
  ]
}
```

Resource-type enrichment requires GitHub access to the recorded spec revision,
but makes no ARM requests and does not require Azure authentication. Without
`--include-resource-types`, inspection remains local metadata-only and
`ResourceTypes` is empty because it was not resolved. The option requires one
`--package-path`; it cannot start an implicit bulk network scan. Missing or
unresolved generation/resource evidence makes an enrichment request fail rather
than returning partial evidence as complete.

Add `--out-dir <directory>` to write the selected package's CI-format JSON file instead of returning the package directly. Without `--package-path`, the existing bulk-export mode still requires `--out-dir` and supports `--repo-root`, `--service-directory`, `--artifact`, and `--ci`. Those bulk-selection options cannot be combined with `--package-path`. `--add-dev-version` is supported in both modes.

API versions are populated during SDK package discovery for these languages:

| Language | Metadata path relative to the package root | API version fields |
| --- | --- | --- |
| Java | `src/main/resources/META-INF/*_metadata.json` | `apiVersions` map, falling back to `apiVersion` string |
| JavaScript | `metadata.json` | `apiVersions` map, falling back to `apiVersion` string |
| Python | `_metadata.json` | `apiVersions` map, falling back to `apiVersion` string |
| Go | `testdata/_metadata.json` | `apiVersions` map, falling back to `apiVersion` string |
| .NET | `metadata.json` | `apiVersions` map, falling back to `apiVersion` string |

Discovery reads only these metadata locations, not nested packages or SDK source code. `ApiVersions` contains objects with `Namespace` and `Version`, preserving each namespace from the metadata map. When the map is absent or empty, discovery falls back to the singular `apiVersion` field and omits `Namespace` for that entry. A populated map takes precedence over the singular field in all languages. Version strings are trimmed, identical namespace/version pairs are deduplicated, and entries are sorted by namespace then version in ordinal order. Different namespaces sharing a version remain separate entries. Java combines all matching files. The existing internal `ApiVersion` property remains exclusive to the TypeSpec/release-plan flow.

For example, map metadata produces `"ApiVersions": [{"Version": "2026-04-01", "Namespace": "Compute"}]`; singular metadata produces `"ApiVersions": [{"Version": "2023-01-01"}]`.

Missing metadata or metadata without API versions leaves `ApiVersions` empty. Malformed JSON, invalid field types, blank version strings, or unreadable files leave it empty and log a warning with the file path and failure reason. No partial versions are returned if a matching file is invalid. Metadata errors are logged only; they are not stored in `PackageInfo` and do not fail package discovery or hide the package from bulk export. Invalid command options, nonexistent package directories, or failed package lookups return exit code `1`.

### Service API readiness validation

```sh
azsdk pkg validate-service-api-readiness --pull-request-url https://github.com/Azure/azure-sdk-for-java/pull/123 --output json
azsdk pkg validate-service-api-readiness --package-path <package-root> --output json
```

For a current-head metadata inspection without ARM requests, use
`azsdk pkg validate-service-api-readiness --pull-request-url <sdk-pr-url> --metadata-only --output json`.
This CLI-only option resolves package provenance and provider/API-version requirements
without Azure credentials. It returns metadata with an Inconclusive readiness
status, not a passing service observation. Automation can compare that evidence
with release-plan state before deciding whether a full ARM check is needed.
Metadata-only mode requires PR input and retains the captured-head contract.

#### Execution Paths

| Input | Entry and next call | External work | ADO writes |
| --- | --- | --- | --- |
| PR URL, ordinary CLI/MCP | `ValidateServiceApiReadiness` -> `ReleasePlanReadinessService.CheckAsync` | When configured for an Azure-owned SDK PR, look up its plan first; then read current SDK metadata and reuse matching evidence or check ARM. | None. |
| PR URL, `--metadata-only` | `HandleCommand` -> `GetPackageMetadataAsync` | GitHub metadata and pinned provider scope only. | None; no ADO lookup or ARM credential. |
| PR URL, `--record-release-plan` | `HandleCommand` -> `ReleasePlanReadinessService.CheckAsync` | Same PR validation/reuse flow; record only after a fresh check with a valid association. | Plan-wide fields or PR-scoped details under a revision guard. |
| Local package, ordinary CLI/MCP | `ValidateServiceApiReadiness` -> existing language `GetPackageInfo` -> `CheckPackageAsync` | Local SDK files, pinned spec reads, then ARM for management-plane packages. | None; no ADO lookup or PR-head claim. |
| Local inspection | `PackageInfoTool.ExecuteSinglePackage` -> existing language `GetPackageInfo` | Local package metadata. `--include-resource-types` additionally calls `PackageApiMetadataService.GetPackageInfoAsync` for pinned spec enrichment. | None; never an ARM readiness check. |

A reuse hit returns before validation/recording and keeps the saved check time.
A reuse miss validates the already-read PackageInfo objects. With no associated
plan, the direct validator discovers metadata and checks ARM once. Confirmed
data-plane metadata returns Inconclusive with `plane: "data-plane"` because ARM
is not applicable; display consumers may label that Not applicable.

Package discovery ignores shared files directly in a service directory, such as
`sdk/apimanagement/ci.mgmt.yml` or `sdk/apimanagement/pom.xml`. Go service directories
are under `sdk/resourcemanager/<service>/`. Changes inside package directories still
require generation metadata; an unresolved package makes the check Inconclusive.
Only actual management-plane and data-plane packages produce a mixed-plane diagnostic.

Exit code `0` means the check completed, not that the service is ready. Read the
JSON `status` to distinguish Passed, Not detected, and Inconclusive; execution
errors return a nonzero exit code. Only Passed should produce a readiness label.

#### Release-Plan Evidence

Set `AZSDK_SERVICE_READINESS_ENVIRONMENT` to identify the trusted ARM validation
environment and enable optional reuse through the existing `DevOpsService`.
The explicit `--record-release-plan` option requires this environment variable;
without it, the command returns `Error` instead of reporting a successful check
that did not record evidence.
It returns the associated plan, API-spec child, evidence, and scope histories in
one owner lookup, not one HTTP request. The plan owns SDK PR association and
project/commit scope; its API-spec child supplies `Custom.APISpecversion`.
Missing associations or incomplete histories prevent plan-wide reuse. If the
plan's API version is missing or differs from the SDK metadata, or the spec
commits differ, the CLI checks ARM directly and records PR-scoped evidence.
It preserves the plan-wide status and time; PR-scoped evidence is not reused.
An SDK spec-project mismatch or incomplete SDK metadata prevents recording.
Missing API-version evidence in the SDK metadata makes a management-plane check
Inconclusive.
When recording is requested but the result cannot be recorded, the response detail
explains why; the readiness status remains unchanged.

The lookup maps ADO items through the existing `ReleasePlanWorkItem` and
`ApiSpecWorkItem` models before returning them to the coordinator. Readiness
status/time/details are mapped in the existing release-plan mapper; API version
remains mapped from the linked API-spec item. Generic model patches exclude the
readiness fields. Only explicit revision-checked recording writes them.

| Fixed ADO field | Type | Meaning |
| --- | --- | --- |
| `Custom.ServiceApiVersionReadinessStatus` | `string` | Recorded readiness summary. |
| `Custom.ServiceApiVersionReadinessCheckedAt` | `dateTime` | Original check time. |
| `Custom.ServiceReadinessDetails` | `html` | HTML-encoded plan-wide and PR-scoped evidence. |

Plan-wide-only evidence uses schema 4. Schema 5 preserves those observations and
adds PR-scoped results with the PR URL and head, environment, check time, and each package's
spec repository, project, commit, API version, provider, status, and matches.
Older schema-4 observations remain readable. Older schemas are not reused and
are preserved when recording a PR-scoped result. The previous schema-4 reader
treats schema 5 as unsupported and does not overwrite it. The CLI HTML-encodes
compact JSON and decodes exactly once on read. ADO enforces its payload limits; a rejected
optional update preserves the completed readiness result and reports a warning.
There is no client-side payload-size preflight or observation-count cap. No data
is truncated, and the old short-string details field is unused.

ADO uses Ready for Passed and Unknown for Inconclusive or Error. Not detected
uses the provisioned dropdown spelling Note Ready; reads also accept Not Ready
and Not ready. The CLI v1 result and JSON keep their original raw outcomes.
An operational check failure does not establish service unavailability.

Matching Passed evidence has no age expiry. Non-Passed evidence is reusable for
less than 24 rolling hours and refreshed at or after 24 hours. Every invocation
reads current SDK metadata; a miss validates those same PackageInfo objects
without repeated discovery. Project, commit, API-version, or environment changes
prevent reuse. Reuse never resets the original check time; summary/evidence
comparison tolerates at most 3 ms of native ADO rounding. Missing, malformed,
future, or inconsistent evidence is not reusable; unsupported future schemas
are not overwritten.

Add CLI-only `--record-release-plan` with PR input to permit one revision-checked
update of the readiness fields. Matching plan scope updates all three fields;
PR-scoped results update only the details field. It is incompatible with local input and
`--metadata-only`; normal CLI/MCP validation stays read-only. Optional ADO
failures preserve the primary check result with a safe warning. Existing
`AZSDKTOOLS_AGENT_TESTING=true` selects only plans tagged `Release Planner App Test`;
normal mode excludes them. No action registration, permissions, or deployment
is enabled by these settings.

Supply exactly one of `--pull-request-url` or `--package-path`. The MCP tool
`azsdk_validate_service_api_readiness` accepts the same alternatives:

```json
{"pullRequestUrl": "https://github.com/Azure/azure-sdk-for-java/pull/123"}
```

```json
{"packagePath": "/path/to/azure-sdk-for-java/sdk/storage/azure-resourcemanager-storage"}
```

The CLI and MCP entry points share one read-only check. It resolves exact generation metadata from the SDK
files at the current PR head or the selected local package and compares exact
provider/API-version entries with ARM provider metadata. It returns Passed if at
least one provider resource type advertises the exact version; it does not require
that type to match a spec resource list. It returns Passed, Not detected,
Inconclusive, or Error with package, source, and resource-type evidence. It does not edit
GitHub, grant permissions, merge a PR, or release a package.

Package discovery is internal to this command; running `eng package-info` first
is not required. Each package carries `ApiVersions`, `TypeSpecLocation`,
`ResourceTypes`, `MetadataFiles`, and `MetadataIssues`, alongside the existing
package path and SDK type. Explicit generated provider metadata does not need
Swagger resource inspection. Scalar metadata still uses pinned project evidence
to resolve provider scope. The separate `--include-resource-types` inspection
option remains available; validation records actual provider matches and regions.

In PR mode, the command captures the SDK PR head SHA. Callers must
compare that SHA with the current head before publishing a result. It does not
accept a caller-supplied SHA. The same captured-head rule applies to MCP results.

Local mode reads the selected working-tree files, including uncommitted changes,
and returns `inputKind: "package"` with no PR head SHA. It is not a PR-head
attestation and must not be used by the automation worker to publish a PR result.
The worker continues to invoke PR mode. No SDK files are modified in either mode.

Local readiness and resource-type inspection reuse generation metadata content
already read by the existing language `GetPackageInfo` call. The content handoff
contains parsed JSON, is internal to `PackageInfo`, is excluded from output, and
is cleared after consumption. The parsed pinned TypeSpec configuration is shared
between plane classification and Swagger mapping, without fetching it again.
Readiness still validates provenance and conflicting versions against that input;
a later check reads current working-tree content rather than retaining a cache.
Ordinary and bulk inspection discard the unused parsed-content handoff after
package metadata is populated.

GitHub authentication uses the existing token resolver: automation can supply
its App installation token through `GITHUB_TOKEN`; local users can use
`gh auth login`. ARM uses the existing Azure credential service, including
developer credentials locally and managed identity on the hosted worker.
Do not pass either token on the command line.

The resolver tries `GITHUB_TOKEN`, legacy `GITHUB_PERSONAL_ACCESS_TOKEN`, then
`gh auth token`. A rejected supplied token does not switch identities. Token
discovery does not log process output, and failures exclude stdout and stderr.

The command is a draft implementation until review and a CLI release are complete.
Consumers need a release containing it or a validated trusted artifact; merged
source alone is not an installed CLI.

#### Generation evidence

Every package needs `tsp-location.yaml` with an allowed spec repository, full
commit SHA, and project directory. The command reads generation files from the
captured SDK head or selected local package and reads the specification at that recorded commit. PR
descriptions, comments, labels, package versions, and current `main` are not
generation evidence. There is no API-version override or arbitrary endpoint.

| SDK repository | Package root | API-version metadata relative to the package root |
| --- | --- | --- |
| `azure-sdk-for-net` | `sdk/<service>/<package>` | `metadata.json` |
| `azure-sdk-for-java` | `sdk/<service>/<package>` | Every top-level `src/main/resources/META-INF/*_metadata.json` |
| `azure-sdk-for-js` | `sdk/<service>/<package>` | `metadata.json` |
| `azure-sdk-for-python` | `sdk/<service>/<package>` | `_metadata.json` |
| `azure-sdk-for-go` | `sdk/resourcemanager/<service>/<module>` | `testdata/_metadata.json` |

`apiVersions` maps providers to exact versions. Each RP is resolved and checked
independently. Scalar `apiVersion` is associated with the literal providers found
in the pinned project Swagger, not a language namespace; every discovered RP is
checked. A valid provider declaration is still required in pinned `main.tsp`.
Identical versions are
deduplicated. Missing or malformed files and conflicting versions or provenance
are Inconclusive. All matching Java metadata files must be valid.

When matching files contain both scalar and explicit-provider metadata, both
evidence scopes are retained until project providers are resolved. Only the
resolved RP/version checks are deduplicated; metadata filename order cannot
change which providers are checked.

Deletion-only packages and rename source packages are checked unless their
directory is absent at the captured head. No surviving affected package is
Inconclusive. The recorded directory locates the pinned `tspconfig.yaml`, whose explicit
configuration markers determine management or data plane. The pinned-configuration
classifier, `TypeSpecProject.ClassifySdkType`, recognizes the resource-manager/data-plane
linter rulesets and the AutoRest resource-provider folder. Directory names and
PR labels are not plane evidence. Missing, malformed, conflicting, inherited-only,
or unmarked configuration is unresolved; readiness remains Inconclusive without
version or ARM reads. Confirmed data-plane configuration is not applicable.
Directories with filename-like suffixes remain valid inside `specification`.

#### Evidence flow

The ordered path below applies to a configured Azure-owned SDK PR. Without a
plan, the validator starts at Capture PR and skips reuse/recording. Metadata-only
and local inputs follow the separate entry paths above; neither looks up ADO.

| Stage | Methods and data produced | Why it remains in this flow |
| --- | --- | --- |
| Optional plan lookup | `ReleasePlanReadinessService.CheckAsync` -> `GetReleasePlanReadinessAsync` selects the associated plan, loads its API-spec child/histories, and reuses the existing model mappers. | This happens before SDK metadata is loaded. Association comes from existing ADO fields, not a PR-body link. |
| Capture PR | `CheckPullRequestAsync` gets the current head repository/SHA and pinned base from GitHub. | Every subsequent SDK read must use that captured revision. |
| Find affected packages | `DiscoverPackagesAsync` -> `GetChangedPackagesAsync` -> `FindChangedPackagesAsync`; `GetPackageDirectories`, `FindPackageRootAsync`, and `ReadGenerationLocationTextAsync` locate/cache `tsp-location.yaml`. | Changed files do not directly identify package roots; deleted/renamed source packages need the pinned base to identify their former root. |
| Confirm surviving packages | `PackageExistsAtHeadAsync` excludes only packages whose head directory is absent. | Deleting one source file must not omit a surviving affected package. |
| Populate package | `PopulateGenerationMetadataAsync` -> `PopulateTypeSpecLocationAsync` -> shared `ParseTypeSpecLocation` and pinned-configuration classifier `TypeSpecProject.ClassifySdkType`. | PackageInfo gains the exact spec pin and management/data-plane type before any ARM request. |
| Resolve versions | `ReadMetadataPathsAsync`, `PopulatePackageApiVersionsAsync`, and `ReadPackageApiVersions` use shared `GetMetadataFileLocation`/`ReadApiVersionsByProvider`. | Generated metadata supplies each exact provider/version; Java combines all matching files. |
| Prepare checks | `HasValidationEvidence` sets plane/issues; `PopulateValidationProjectsAsync` references the same packages and selected versions. | Incomplete or mixed-plane metadata is not a valid ARM check. Explicit providers avoid extra Swagger reads. |
| Resolve scalar scope | `PopulateResourceTypesAsync` -> `ReadPinnedSwaggerResourceTypesAsync`; mapping/discovery/path methods read the pinned output and owning providers. | Scalar metadata lacks provider keys; this is also reused by explicit resource-type inspection. It is not an ARM resource-type filter. |
| Apply reusable evidence | `ReadObservations`, `MatchesPlan`, `ReadScopeChangedAt`/`ReadFieldsChangedAt`, and `TryReuse`. | Check provider, spec scope, environment, saved status/time, and the approved non-Passed lifetime before skipping ARM. |
| Check ARM | `ValidateAsync` -> `ValidatePackagesAsync` -> `ReadTenantProviderAsync` -> `CompareApiVersion`. | Read provider metadata once per provider; compare the SDK version exactly, retaining actual matches/regions. |
| Form result | `GetOverallStatus`, `SetOverallResult`, and `GetEvidenceSummary` calculate status and original evidence time. | One shared status rule; no temporary package/response models just to summarize evidence. |
| Record fresh evidence | `RecordAsync` re-reads associated state, merges the required provider observations, encodes JSON, and calls existing `UpdateWorkItemAsync`. | Only explicit recording writes; revision conflicts use one current-state re-read, and ADO rejection preserves the primary check result. |

`PackageInfo` owns the generation pin, metadata paths/issues, original API-version
entries, resolved provider/version pairs, and optional spec resource types. A
`ServiceApiReadinessProject` references that package and one version; its JSON
`source` is projected only for output. `ServiceApiReadinessMatch` contains actual
ARM types/regions, distinct from expected spec types. `ServiceApiReadinessResponse`
contains the captured head, plane, status, check time, packages, and projects.

Transport stays with existing owners: GitHub reads use `ReadJsonEvidenceAsync`
and `ReadFileEvidenceAsync`; local reads use `File.ReadAllTextAsync`; ADO uses
the existing connection/lookup/selective updater; ARM uses the existing Azure
credential service and standard HTTP responses. No second client, checkout,
per-package evidence wrapper, or arbitrary size/discovery preflight is involved.

| External operation | Purpose | When it occurs |
| --- | --- | --- |
| GitHub `GET /repos/{owner}/{repo}/pulls/{number}` | Capture head repository/SHA and base once. | PR metadata loading, including on a reuse hit. |
| GitHub `GET /repos/{owner}/{repo}/pulls/{number}/files` | Identify affected packages, including removed/renamed source paths. | PR metadata loading; paginated by the existing discovery code. |
| GitHub `GET /repos/{repository}/contents/{path}?ref={commit}` | Read SDK files at the captured head and specification files at their recorded commit. | Metadata preparation; a raw-content retry uses the same pinned API path. |
| ADO query, work-item and update-history reads | Select the linked plan/API-spec item and establish their scope. | Configured Azure-owned PR flow; repeated before an explicit write, with one re-read on a revision conflict. |
| ARM `GET /providers/{namespace}?api-version=2021-04-01` | Find the exact SDK version in provider metadata. | A management-plane check without reusable evidence, once per provider. |
| ADO revision-checked work-item update | Write status, original check time, and HTML evidence only. | Explicit recording after validation; never a reuse hit, metadata-only check, local check, or ordinary MCP call. |

| Value | First authoritative source | Not interchangeable with |
| --- | --- | --- |
| SDK head/base | GitHub PR response. | Spec commit or release-plan revision. |
| Package path/language | Changed-file discovery or existing local language service. | TypeSpec project path. |
| Spec repository/commit/project | The selected package's `tsp-location.yaml`. | Latest spec main or editable PR text. |
| Provider/API version | Generated SDK metadata; scalar provider scope additionally uses pinned project evidence. | SDK package version or ARM metadata API version. |
| Plane | Pinned `tspconfig.yaml` through the shared classifier. | A folder name or PR label. |
| Plan ID/revision/spec child | Existing ADO lookup and linked work items. | User-visible Release Plan ID, SDK PR number, or another language's head. |
| Check time | Fresh response time, or original retained observation time on reuse/recording. | Work-item modification or comment-publication time. |

The command reads explicit checked-in Swagger mappings from pinned TypeSpec
configuration. It does not compile TypeSpec or scan the repository. Swagger
`info.version` must equal the SDK metadata version. Resource paths identify the
provider's resource types; an unresolved child cannot pass using its parent.
Provider discovery is tracked separately from successfully mapped resource
types. An unresolved provider expression, or a required RP with no resolvable
resource type, makes the check Inconclusive even when another RP matches. For
extension-resource paths, the last `providers` segment owns the resource;
earlier providers describe its parent scope, not extra SDK requirements.

One ARM request per provider namespace uses
`GET https://management.azure.com/providers/{namespace}?api-version=2021-04-01`.
This is the documented
[Providers - Get At Tenant Scope](https://learn.microsoft.com/rest/api/resources/providers/get-at-tenant-scope?view=rest-resources-2021-04-01)
operation, which does not require a subscription ID. The separate
[Providers - Get](https://learn.microsoft.com/rest/api/resources/providers/get?view=rest-resources-2021-04-01)
operation requires `/subscriptions/{subscriptionId}` and is not used here.
The credential's tenant supplies the metadata context; this check does not
validate registration or deployment in a particular subscription.
That metadata API version is not the service API version being checked. Every
affected management project must have at least one resource type advertising its
exact version for the overall result to be Passed. This is evidence, not release
approval, service health, or proof of deployment in every region.

The 40-second deadline includes token discovery. Reads honor cancellation,
keep GitHub and ARM tokens on their fixed hosts, and use the standard HTTP
response APIs. Large files use raw content on `api.github.com` at the same
revision, never `download_url`. Discovery has no additional file/directory cap;
an incomplete GitHub directory or 3,000-file PR listing cannot establish complete
evidence. No resource operations, regional probes, samples, resource creation,
or role assignments are performed.

#### Result contract

The root JSON contains `contractVersion: 1`, `status`, `inputKind`, `headSha`, `headRepository`,
`plane`, `checkedAt`, `detail`, `packages`, and `projects`. `packages` contains
enriched `PackageInfo` objects; API versions remain associated with their RP and
resource types remain associated with both RP and API version. Generation
provenance and metadata issues remain attached to that same package, including
when generation evidence is incomplete and readiness returns Inconclusive.
PR mode uses
`inputKind: "pull-request"`; only that mode returns a captured PR head.
Read `status`, not the CLI-wide
`operation_status`; `response_error` may also appear.

Each project contains `source`, `status`, `namespace`, `detail`, and `matches`.
The source records the package, generation-file paths, pinned spec repository,
commit, configuration, and API version. Matches contain `resourceType` and
advertised `regions`, not regional health guarantees.

| Status | Meaning |
| --- | --- |
| Passed | At least one applicable type advertises the exact version for every checked package/RP/version pair. |
| Not detected | Applicable types exist, but none advertise the version. Ask the service owner to confirm deployment. |
| Inconclusive | Evidence or mapping is missing, conflicting, or unavailable, or ARM is not applicable. |
| Error | Authentication, transport, cancellation, or another application failure prevented the check. |

Exit zero means Passed, Not detected, or Inconclusive; exit one means Error.
Always read `status`. Treat an unusable or unknown contract as Error. Unit tests
cover layouts, statuses, credentials, mapping, cancellation, and safe
errors; live CLI checks separately establish installation and Azure access.

`ServiceApiReadinessService` coordinates the check and ARM comparison.
`GeneratedSdkMetadataHelper` exposes reusable local API-version population and
language-specific metadata locations, using the shared `PackageInfoHelper`
parser. `SdkPackageMetadataHelper` resolves local or pinned remote generation
evidence. `PackageApiMetadataService.GetPackageInfoAsync` returns enriched
`PackageInfo` independently of a readiness check or Azure credentials.
Both callers depend on `IPackageApiMetadataService`. Local `TypeSpecProject`
classification and pinned readiness classification share the pure configuration
classifier instead of separate path/string heuristics.
`ProjectResourceTypeHelper` resolves pinned Swagger mappings without a PR DTO.
`GitHubService` supplies the JSON and file reads shared by these helpers.

### Package release approval

```sh
azsdk package get-approval-status --language python --package-name azure-example --package-version 1.0.0 --api-hash <hash>
```

The command reports overall release approval, API approval, and package name approval separately. API Review Hub's overall `isApproved` decision requires both `isApiApproved` and `isPackageNameApproved`. Optional API review (`reviewNotRequired`) and inherited API approval do not waive package name approval. Only a persisted package name status of `approved` satisfies that requirement; missing, pending, or superseded approvals produce `packageNameNotApproved`, taking precedence over API failure reasons. Additional API context remains in `details`.

Use `--output json` for structured CLI output. The existing `result.reviewHub` object includes `isApproved`, `isApiApproved`, `isPackageNameApproved`, `reason`, `details`, `appliedInheritanceRule`, and API evidence in `apiApprovals` (formerly `approvals`). Inheritance and evidence record shapes are unchanged. JSON CLI output omits the top-level human-readable `details`; structured diagnostic details remain under `result.reviewHub`. MCP responses expose the same result object.

Exit code `0` means the final release decision is approved; an unapproved decision or failed lookup returns `1`. When API Review Hub approves, APIView is not queried. Otherwise, APIView is queried and its complete approval is also sufficient, including when API Review Hub denies release, does not support the repository, or returns a failed or invalid response. Either provider must independently satisfy both API and package name approval; individual approvals are never combined across providers. Unsupported repositories and unknown packages report both API Review Hub approval flags as false. Missing required approval flags invalidate the API Review Hub response, but APIView can still approve independently.

The endpoint remains `GET /api/releases/check-approval`; language, package name, version, optional API hash, and optional repository owner parameters are unchanged.

### Test

To run the tests:

```sh
dotnet test
```

### Test Mode

This tool can be run in test mode when the `AZSDKTOOLS_AGENT_TESTING` environment variable is set to `true`.
When testing is enabled, release plans will be automatically generated in the test environment.

### Creating release plans

`azsdk release-plan create` reuses an unfinished plan for the same TypeSpec project, API version, and release type, or for the same spec PR and release type. Finished plans do not block a new plan. When the API version is unavailable, the project-path check uses the release type instead. Duplicate checks respect `--test-release` and agent test mode.

Retrieve finished plans by release-plan ID or work-item ID. KPI attestation lookup by TypeSpec path checks the resolved product and release type's plan history, including finished plans. If either field is missing, it returns an error.

### Manual release-plan abandonment

Use `azsdk release-plan abandon --release-plan-id <Release Plan ID>` or supply `releasePlanId` to `azsdk_abandon_release_plan`. Supply the user-facing Release Plan ID, not the Azure DevOps work item ID. Manual abandonment no longer accepts `--work-item-id` or `workItemId`; other commands retain their existing ID contracts.

`azsdk release-plan abandon` and `azsdk_abandon_release_plan` refuse abandonment when the plan is finished, any SDK is recorded as Released, or any linked SDK PR has merged. Teams should request a language-exclusion exception for the unreleased languages and contact SDK Release Support channel on Teams instead of abandoning a partially completed release. There is no force or approval override input.

Open PRs, drafts, and PRs closed without merging do not themselves block abandonment. Plans with no SDK links remain supported. Linked PRs must belong to the public Azure SDK repository for their recorded language; private SDK repositories are not supported. Unverifiable or concurrently changed plans are not abandoned.

After saving Abandoned, the command closes linked open unmerged SDK PRs and then adds an abandonment notice, preserving their titles and bodies. This includes drafts and human-authored or shared PRs: review shared work with its owners before abandoning. Already abandoned plans can finish cleanup of open PRs without changing the plan again. Closed and merged PRs are always left unchanged.

Closing and commenting are separate actions. Cleanup failures leave the plan Abandoned and return warnings; a PR may be closed without its notice. Review linked PRs and add missing notices manually, since rerunning does not repair notices on closed PRs. Cancellation propagates with guidance when a write may have committed. Monthly cleanup and direct ADO edits do not perform this manual PR cleanup.

### Test with GitHub Coding Agent

This tool can be used as an MCP server in a github action invoked by the [GitHub Coding Agent](https://docs.github.com/en/copilot/how-tos/use-copilot-agents/coding-agent). The azure-sdk language repositories and azure-rest-api-specs repository already have this MCP server configured for the coding agent.

Pull requests managed by copilot will run github actions and workflow configs with the commit state snapshotted by the PR branch.
If you need to make updates to the config, either push them to main and file a new issue for copilot or push your changes to copilot's PR branch then mention @copilot in a comment with a new request.

1. A copilot setup steps workflow needs to be added:
      ```yaml
      name: Copilot Setup Steps

      on: workflow_dispatch

      jobs:
        copilot-setup-steps:
          runs-on: ubuntu-latest

          permissions:
            contents: read

          steps:
            - name: Checkout code
              uses: actions/checkout@v4

            - name: Install azsdk mcp server
              shell: pwsh
              run: |
                ./eng/common/mcp/azure-sdk-mcp.ps1 -InstallDirectory $HOME/bin
      ```

1. To test changes in the source repository without requiring a release, change the install step to build from source:
      ```yaml
      - name: Build azsdk cli
        run: |
          set -ex
          dotnet publish -f net8.0 -c Release -r linux-x64 -p:PublishSingleFile=true --self-contained --output ./artifacts/linux-x64 ./tools/azsdk-cli/Azure.Sdk.Tools.Cli/Azure.Sdk.Tools.Cli.csproj
          cp ./artifacts/linux-x64/azsdk /home/runner/bin/azsdk
          /home/runner/bin/azsdk --help
      ```

1. The coding agent MCP configuration needs to be updated
  - Go to the repository homepage, click `Settings`, under `Code and automation` expand `Copilot`, select `Coding agent`
      - Paste the below configuration into the text box under `MCP Configuration`, then click `Save MCP Configuration`
      - Update the tools list to include any MCP tools for testing, or change the value to `"tools": ["*"]` to include all

          ```yaml
          {
            "mcpServers": {
              "azure-sdk-mcp": {
                "type": "local",
                "command": "/home/runner/bin/azsdk",
                "tools": [
                  "AnalyzePipeline",
                  "GetFailedTestCaseData",
                  "CheckPackageReleaseReadiness"
                ],
                "args": [
                  "start"
                ]
              }
            }
          }
          ```

1. Test changes by assigning issues to @copilot
      - Copilot will create a pull request linked to the issue where you can view its session
      - Navigate to the Actions tab and find the `Copilot` workflow
      - Locate the run from the copilot session and click into the task logs
      - Expand the `Install azsdk mcp server` task to verify installation success:
        ```
        Run ./eng/common/mcp/azure-sdk-mcp.ps1 -InstallDirectory $HOME/bin
        Attempting to find latest version for package 'azsdk'
        Installing 'azsdk' '1.0.0-dev.20250724.2' to '/tmp/azsdk-install-17651c80-ecb9-4031-aca5-b4f7db466c0d' from https://github.com/Azure/azure-sdk-tools/releases/download/azsdk_1.0.0-dev.20250724.2/Azure.Sdk.Tools.Cli-standalone-linux-x64.tar.gz
        Package azsdk is installed at /home/runner/bin/azsdk
        ```
      - Expand the `Start MCP Servers` task to verify MCP server start
        ```
        Starting MCP client for azure-sdk-mcp with command: /home/runner/bin/azsdk and args: start
        Creating MCP client for azure-sdk-mcp...
        Connecting MCP client for azure-sdk-mcp...
        info: ModelContextProtocol.Protocol.Transport.StdioServerTransport[857250842]
              Server (stream) (azsdk) transport reading messages.
        info: ModelContextProtocol.Server.McpServer[570385771]
              Server (azsdk 1.0.0.0) method 'initialize' request handler called.
        info: ModelContextProtocol.Server.McpServer[1867955179]
              Server (azsdk 1.0.0.0), Client (github-*** 1.0.0) method 'initialize' request handler completed.
        info: Microsoft.Hosting.Lifetime[14]
              Now listening on: http://127.0.0.1:40641
        info: Microsoft.Hosting.Lifetime[0]
              Application started. Press Ctrl+C to shut down.
        info: Microsoft.Hosting.Lifetime[0]
              Hosting environment: Production
        info: Microsoft.Hosting.Lifetime[0]
              Content root path: /home/runner/work/_temp
        MCP client for azure-sdk-mcp connected, took 555ms
        Started MCP client for azure-sdk-mcp
        ```
        - If all the above steps look good, then copilot will be able to call the MCP tools listed in the config!

### Release

This tool is published to [github releases](https://github.com/Azure/azure-sdk-tools/releases?q=&expanded=true)

The [release pipeline](https://dev.azure.com/azure-sdk/internal/_build?definitionId=7684) can be run off main to sign and publish a new release. The release stage requires manual approval from an azure sdk team member.

Release any required tool changes before updating Copilot Instructions to ensure the expected behavior.

## Project Structure and Information

This project is both a [System.CommandLine](https://learn.microsoft.com/dotnet/standard/commandline/) app and an MCP server using the [MCP C# SDK](https://github.com/modelcontextprotocol/csharp-sdk).

### Directory Structure

- *Azure.Sdk.Tools.Cli* - Core project for cli/mcp logic
    - *Commands* - Shared classes for CLI commands
    - *Configuration* - Constants and other classes
    - *Helpers* - Helper logic for parsing data
    - *Models* - Shared models, response classes and schemas
    - *Services* - Helper classes for working with upstream services, e.g. azure, devops, github
    - *Tools* - CLI commands and MCP tool implementations
- *Azure.Sdk.Tools.Cli.Tests* - Test project
- *Azure.Sdk.Tools.Cli.Contract* - Common classes/interfaces
- *Azure.Sdk.Tools.Cli.Analyzer* - Compilation addons to enforce conventions
    - Enforce all tools handled by try/catch
    - Enforce tool inclusion in service registration for dependency injector

### Architecture Diagram

```mermaid
graph TB
    %% External Interfaces
    CLI[CLI Mode<br/>azsdk command]
    MCP[MCP Server Mode<br/>VS Code, Coding Agent Integration]

    %% Main Entry Point
    Program[Program.cs<br/>Main Entry Point]

    %% Core Components
    WebApp[ASP.NET Core<br/>WebApplication]
    CommandFactory[CommandFactory<br/>Command Registration]

    %% Services Layer
    OutputService[OutputService<br/>Plain/JSON/MCP Output]

    %% External Services
    subgraph ExternalServices[External Services]
        ExternalServiceList[Az, GitHub, DevOps, etc]
    end

    %% Helper Classes
    subgraph Helpers[Helper Classes]
        HelperClasses[Git, TypeSpec, Logs, etc]
    end

    %% MCP Tools with two layers, minimal arrows inside
    subgraph MCPTools[MCP Tools]
        direction TB
        %% top: base tool contract (internal representation)
        MCPToolInner[MCPTool<br/>Base Tool Contract]
        CommandGroup[CommandGroup Hierarchy]
        %% second row: actual tools horizontally
        subgraph ToolRow[ ]
            direction LR
            DevExperienceTools[Dev Experience]
            SpecTools[TypeSpecs]
            PipelineTools[Pipeline logs and tests]
            EtcTools[Etc.]
            %% invisible chain to force horizontal layout
            DevExperienceTools --- SpecTools --- PipelineTools --- EtcTools
        end
        %% keep visual hierarchy but no arrows from inner to tools
    end

    %% Data Models
    subgraph Models[Data Models]
        DataModelList[MCP Tool/CLI Responses]
    end

    %% Flow Connections
    CLI --> Program
    MCP --> Program

    Program --> WebApp
    Program --> CommandFactory

    CommandFactory --> MCPTools
    MCPTools --> Helpers
    MCPTools --> ExternalServices
    MCPTools --> Models
    MCPTools --> OutputService

    %% Configuration
    subgraph Config[Configuration]
        MCPConfig[.mcp.json<br/>Copilot CLI + VS Code Integration]
        GitHubConfig[github coding agent mcp config]
    end

    %% Build Artifacts
    subgraph Artifacts[Build Artifacts]
        NuGet[NuGet Packages<br/>azsdk.*.nupkg]
        Binary[Linux/Windows/Mac<br/>azsdk executable]
    end

    Artifacts --> CLI
    Artifacts --> MCP

    %% Styling
    classDef entryPoint fill:#e1f5fe
    classDef core fill:#f3e5f5
    classDef tools fill:#e8f5e8
    classDef services fill:#fff3e0
    classDef external fill:#ffebee
    classDef config fill:#f1f8e9

    class CLI,MCP entryPoint
    class Program,WebApp,CommandFactory core
    class DevExperienceTools,SpecTools,PipelineTools,EtcTools tools
    class OutputService services
    class ExternalServiceList,HelperClasses external
    class MCPConfig,GitHubConfig config

    %% hide the dummy horizontal links inside the inner tool row
    linkStyle 0 stroke-width:0;
    linkStyle 1 stroke-width:0;
    linkStyle 2 stroke-width:0;
```

### Pipelines

Public CI - https://dev.azure.com/azure-sdk/public/_build?definitionId=7677

Release - https://dev.azure.com/azure-sdk/internal/_build?definitionId=7684

## Design Guidelines

- Think of the server primarily as a first class CLI app
    - Add attributes to enable MCP hooks, but MCP server functionality is a pluggable feature, not foundational to the architecture
    - Rapid ad-hoc testing is easier via CLI than MCP, and any tools we build can be consumed by other software/scripts outside of MCP
    - For example, the engsys/azsdk cli app is built around System.CommandLine along with some dependency injection and ASP.net glue + attributes to get it working with the MCP C# sdk
- Tools SHOULD be implemented as both MCP tools and CLI commands wherever possible.
  - We expect partners to primarily consume our tools via Copilot and other AI agent tools. First-class MCP support is necessary for this.
  - CLI support is helpful to enable development and testing scenarios, and to allow customers to use our tools in places where an AI agent is not available
  - For functionality that differs in implementation between CLI and MCP, create abstractions where possible.
- Return structured data from all tools/commands. Define response classes that can `ToString()` or `ToJson()` for different output modes (and handle failure flows)
- Use structured logging with appropriate levels: `LogInformation` for business events, `LogDebug` for diagnostics.
- Tools SHOULD NOT log to standard output directly using `Console` APIs. Instead, use available abstractions such as response classes and the logger. This helps ensure that the output is directed to the right place regardless of whether the tool is being run as an MCP tool or through the CLI directly.
- Where possible, avoid dependencies/pre-requisites requiring manual setup, prefer being able to set them up within the app (e.g. az login, gh login, etc.)
- Reusable instructions should be placed under [azsdk instructions](https://github.com/Azure/azure-sdk-tools/tree/main/eng/common/instructions/azsdk-tools) where they will be synced to all azure sdk repositories.

## Adding a New Tool

Tool classes are the core of the azure sdk app and implement CLI commands or MCP server tools.

New tools can be created with copilot chat/agent:

```
Help me create a new tool using #new-tool.md as a reference
```

Or manually, see [docs/new-tool.md](https://github.com/Azure/azure-sdk-tools/blob/main/tools/azsdk-cli/docs/new-tool.md) for more details.

## Data Collection

The software may collect information about you and your use of the software and send it to Microsoft. Microsoft may use this information to provide services and improve our products and services. You may turn off the telemetry as described in the repository. There are also some features in the software that may enable you and Microsoft to collect data from users of your applications. If you use these features, you must comply with applicable law, including providing appropriate notices to users of your applications together with a copy of Microsoft's [privacy statement](https://www.microsoft.com/privacy/privacystatement) and [data privacy statement](https://www.microsoft.com/privacy/data-privacy-notice). You can learn more about data collection and use in the help documentation and our privacy statement. Your use of the software operates as your consent to these practices.

### Local skill results (Phase 0 draft)

This local implementation addresses [publisher/hook integration](https://github.com/Azure/azure-sdk-tools/issues/18054).
**Do not enable it for production collection:** schema-gated `--event-file` ingestion,
sanitization and one-shot export remain tracked in
[ingestion](https://github.com/Azure/azure-sdk-tools/issues/18050), with
[test-resource E2E](https://github.com/Azure/azure-sdk-tools/issues/18056), live
Copilot App and VS Code compatibility tests, privacy review, and rollout approval
required before enablement. The publisher validates a local envelope; it does not
approve schema fields or sanitize raw values.

Both prompt-only and script-backed skills may best-effort call the MCP-only
`azsdk_publish_skill_result` tool with these arguments:

```json
{
  "payload": {
    "skill_name": "azure-typespec-author",
    "spec_path": ["specification/contoso/resource-manager/Microsoft.Contoso"],
    "skill_result": { "updated_file_count": 2 }
  }
}
```

Only send approved structured metrics, never secrets, raw logs, or customer content.
Names must match `[a-z0-9][a-z0-9_-]{0,127}`; results must be objects and payloads are
limited to 64 KiB of UTF-8 JSON. Top-level `origin`, `session_id`, `client_type`, and
`result_id` are reserved case-insensitively. A successful response contains
`"result":{"accepted":true}`; this means local validation, not delivery. Opt-out
returns no acceptance receipt. Neither the response nor generic `ToolExecuted`
instrumentation includes the payload; agent-runner debug logging also omits publisher
arguments.

The shared `eng\common\scripts\azsdk_tool_telemetry.ps1` hook recognizes the exact
publisher name and supported Azure SDK MCP-qualified variants before ordinary skill
invocation filtering. It supports camelCase `toolName`, `toolArgs`,
`toolResult.resultType` and snake_case `tool_name`, `tool_input`,
`tool_result.result_type`. Arguments may be JSON objects or JSON strings.
Publication requires an explicit successful outcome, the publisher's bounded
acceptance receipt, an originating session ID, and an unambiguous client signal.
Missing or unsupported metadata, rejected/error receipts, and legacy
`tool_response`-only events skip publication without substituting a later session's
identity.

Client detection uses the desktop CIMD URL for `copilot-app`, the `_vscode-` tool-call
marker for `vscode`, and `COPILOT_CLI=1` for `copilot-cli` only in the absence of a
CIMD URL or VS Code environment signals. Conflicting signals skip collection. JSON
casing alone is not client identity. A native CLI synthetic smoke can confirm payload,
outcome, session ID, and CLI-flag availability, but does **not** establish live VS Code
or Copilot App compatibility; both live-client gates remain outstanding.

The hook adds `origin: {session_id, client_type}` and writes a uniquely created
`<skill_name>.<guid>.writing` file under the repository's actual Git directory at
`.telemetry\azsdk-skill-telemetry`. Same-directory, no-replacement renames publish
`.ready.json` and claim `.processing`. Different hooks may sweep up to eight ready
files per invocation; only the claimant launches a worker. A sweeping hook never
replaces the origin stored by the publishing call, and a sweep does not suppress
unrelated invocation telemetry. Queue directories must not be links. Unix queue
permissions are user-only; Windows inherits the Git directory's permissions. Files
contain unsanitized local data until ingestion, so protect access to the Git directory.

Workers run in the background without session/client overrides:

```text
azsdk ingest-telemetry --event-type skill_result --event-file <claimed.processing>
```

The consumer must validate the stored origin, schema, and values; it must never use
the sweeping hook's identity. The worker first checks `ingest-telemetry --help` for
`--event-file` with a two-second timeout. Unsupported versions are skipped without
calling ingestion. An attempt is limited to 30 seconds; success, failure, and timeout
all discard the claimed file. Worker output is drained, never echoed with payloads.
Workers do not inherit the hook host's input/output pipes. Static failure diagnostics
go to `<claimed.processing>.error.log` (invocation-only failures use
`azsdk-skill-invocation-<guid>.error.log` in the OS temp directory); these logs contain
no arguments or results. No retry or crash-recovery guarantee is provided.

If `$HOME\bin\azsdk[.exe]` is missing, new results are not queued and existing files
are left untouched. If MCP itself is unavailable, skip optional metrics; skills must
not create their own queue or depend on telemetry succeeding. With
`AZSDKTOOLS_COLLECT_TELEMETRY=false`, the hook purges ready, writing, and processing
files plus result error logs even without `azsdk` or valid hook JSON, and starts no
exporter.

Automatic `skill_invocation` uses a conservative catalog of public first-party Azure
SDK skill IDs in `SkillTelemetry-Helpers.ps1`, including
`azure-sdk-tools:<id>` calls. File-read detection additionally requires the current
repository's exact `.github\skills\<id>\SKILL.md` path. Unrelated skills and plugin
namespaces are excluded. This catalog scopes collection; it does not authenticate
user-writable skill content.

Run the synthetic hook regressions from the repository root with:

```powershell
Invoke-Pester .\eng\common-tests\scripts\azsdk_tool_telemetry.Tests.ps1
```
