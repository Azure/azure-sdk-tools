# `Azure SDK CLI`

This is the SDK developer experience CLI and MCP server. It is intended to:
  - Provide hooks into language automation tasks for LLMs and command-line users
  - Encapsulate manual work in the `azure sdk` release process.
  - Improve developer efficiency

## Table of Contents

- [`Azure SDK CLI`](#azure-sdk-cli)
  - [Table of Contents](#table-of-contents)
  - [Prerequisites](#prerequisites)
  - [Quick Start](#quick-start)
  - [Usage Modes](#usage-modes)
    - [1. MCP Server Mode](#1-mcp-server-mode)
    - [2. Standalone CLI Mode](#2-standalone-cli-mode)
  - [Telemetry Configuration](#telemetry-configuration)
  - [Configure Azure Knowledge base service](#configure-azure-knowledge-base-service)

## Prerequisites

- .NET 8.0 (`winget install Microsoft.DotNet.SDK.8`)
- Visual Studio Code (`winget install Microsoft.VisualStudioCode`)
  - [Copilot Extension](https://marketplace.visualstudio.com/items?itemName=GitHub.copilot)
  - [C# Dev Kit Extension](https://marketplace.visualstudio.com/items?itemName=ms-dotnettools.csdevkit) (optional)

## Quick Start

1. **Open VS Code** in the `azure-sdk-tools` directory

2. **Start the MCP server via command palette** (optional - Copilot will auto-start if needed):
   - Enter ctrl-shift-p (or cmd-shift-p for mac)
   - Type `MCP: List Servers`
   - Select `azure-sdk-mcp` and press enter
   - Select `Start Server` and press enter

3. **Test the connection** by prompting Copilot (`Ctrl + Shift + I`) with any of our recommended prompts from the [documentation](https://aka.ms/azsdk/agent#agentic-workflow-scenarios)

## Usage Modes

### 1. MCP Server Mode

The `<repo root>/.mcp.json` config file (read by both Copilot CLI and VS Code) can be updated to change which version of the MCP server is used (local or release).

**Using dotnet tool**

This config should already be checked into azure-sdk-tools main. Using dotnet tool mode means the mcp server will run with any changes
made to the local branch.

```jsonc
{
  "mcpServers": {
    "azure-sdk-mcp": {
      "type": "stdio",
      "command": "dotnet",
      "args": [
        "run",
        "--project",
        "./tools/azsdk-cli/Azure.Sdk.Tools.Cli",
        "--configuration",
        "Debug",
        "--",
        "mcp"
      ]
    }
  }
}
```

**Using standalone executable from github releases**

Run the below command to update the `.mcp.json` file with a reference to the upstream release. Do not check this change in.

```
<tools repo root>/eng/common/mcp/azure-sdk-mcp.ps1 -UpdateMcpConfig
```

### 2. Standalone CLI Mode

Run directly as a command-line tool:

```bash
dotnet run --project Azure.Sdk.Tools.Cli -- --help
dotnet run --project Azure.Sdk.Tools.Cli -- example hello-world foobar
dotnet run --project Azure.Sdk.Tools.Cli -- release-plan get --work-item-id YOUR_WORK_ITEM_ID
```

In either case, the _same_ code will be invoked to get both results.

This server is intended to run in **local mcp mode only** and will utilize your environment cached settings to communicate where authentication is necessary.

## Manual release-plan ID

`azsdk package release` accepts optional `--release-plan-id`; `azsdk_release_sdk` accepts `releasePlanId`. The requester supplies the release-plan ID directly. Positive values are forwarded unchanged as the pipeline's `ReleasePlanId` template parameter. Omitted/zero values add no plan parameter; negative values are rejected before any service call. Existing readiness checks, approval flow, and Java package selection remain unchanged. `--check-ready` never queues a pipeline.

This input does not look up a plan by package name, request an API version, update ADO status, or create another tracking system. Automatic release correlation uses the triggering SDK PR and existing ADO release-plan links in the separate status-update work.

**Rollout:** merge and release this optional CLI input first, then wire `ReleasePlanId` through the receiving pipeline entry point and release templates on the branch being released. A queued run does not verify that the pipeline consumes the ID or updates the plan. Start with one template package as tracked in [#17130](https://github.com/Azure/azure-sdk-tools/issues/17130), validate its handoff, and expand to the remaining CI YAML files, including management-specific files. Confirm PR trigger controls before broad YAML changes. This CLI-only PR does not modify or preflight those templates.

## Release-plan status updates

`azsdk release-plan update-release-status` uses existing Azure DevOps release-plan metadata, with no API-version input or mapping:

- **Manual:** supply `--release-plan-id` from the requester. This is the release-plan ID, not an interchangeable ADO work item ID.
- **Automatic:** supply `--sdk-pull-request` with the full SDK PR URL that triggered the release build. The command finds exactly one in-progress plan linked through `Custom.SDKPullRequestFor{language}` and updates that resolved work item without another ID lookup.
- **Both:** `--language` and `--package-name` identify exactly one SDK entry inside the plan resolved by the ID or SDK PR. Language aliases are normalized; package names match exactly. In these two paths they never select a substitute plan.

No manual ID and no SDK PR means the original package-name lookup is used (**transitional**) and logs `LEGACY_RELEASE_PLAN_LOOKUP`. A supplied ID or SDK PR never falls back: invalid, missing, or ambiguous correlation produces an error with no writes, even if another package-name candidate exists. Conflicting language/package/PR information also produces an error with no writes. Manual lookup reuses the existing release-plan ID method; new plans use their work item ID as the release-plan ID, while historical display IDs remain supported. Once every release pipeline forwards an ID or SDK PR, the fallback is removed and only those two inputs are accepted.

Package version and release pipeline URL remain optional result metadata. SDK release type is used only by the legacy package lookup, not to revalidate explicit correlation. Already released SDK fields are not overwritten: non-conflicting retries on an in-progress plan repeat the fresh, guarded completion check to recover from a partial failure; retries by ID on a finished plan remain no-ops. A conflicting known version is rejected. Parent revision checks guard status writes and the fresh completion check. Revision conflicts are reported, not silently retried within the same invocation.

The shared completion-script and template changes are a separate rollout. They will forward the requester-supplied `ReleasePlanId` or triggering `SdkPullRequest` to this command, without inheriting plan IDs from package metadata.

For automatic releases, the existing resolver already passes the selected SDK PR to progress updates. Forwarding that PR through release-stage completion is part of the separate shared-pipeline and language-template rollout. This CLI change does not change release eligibility.

## Provisioning SDKs in management-plane release plans

Release plans can track an optional provisioning package alongside the normal .NET and JavaScript packages. Metadata parsing identifies provisioning packages by `@azure-typespec/http-client-csharp-provisioning` and `@azure-tools/typespec-ts-provisioning`; API-version discovery uses normal SDK metadata and does not require provisioning emitters. SDK entries expose `IsProvisioning`, while their `Language` remains `.NET` or `JavaScript`.

Use `--is-provisioning` with `spec-workflow generate-sdk`, `spec-workflow get-sdk-pr`, `release-plan link-sdk-pr`, and `release-plan update-release-status` to select the provisioning package. The generation and PR MCP tools accept the corresponding optional `isProvisioning` argument. Omitting it selects the normal SDK. Provisioning is supported only for .NET and JavaScript management-plane release plans; generation uses dedicated pipeline definitions 8473 and 8472 respectively.

Build-based PR retrieval verifies that the pipeline definition matches the selected language and SDK kind. SDK generation and PR linking reject Finished plans; reading existing PR links remains supported.

Provisioning package names, generation links/status, SDK PRs, and release status/version/pipeline links use the ADO language suffix `Provisioning`, such as `Custom.DotnetProvisioningPackageName` and `Custom.ReleaseStatusForDotnetProvisioning`. Provisioning metadata does not satisfy a missing normal-language emitter requirement. A provisioning package with a nonblank package name blocks release-plan completion while generation is `Pending` or `In progress`, even before its SDK PR is linked. Once linked, it requires `Released`; a package name alone does not block completion.

This is CLI-only support. Publishing pipelines and shared release callbacks are unchanged and must explicitly forward the provisioning selector in a separate rollout; `azsdk package release` does not forward it.

**Rollout:** publish the backward-compatible CLI first, then deploy the shared completion adapters through the `eng/common` sync process. Wire the manual `ReleasePlanId` and automatic SDK PR through language-specific release templates, starting with one template package as tracked in [#17130](https://github.com/Azure/azure-sdk-tools/issues/17130). Until callers supply correlation, this command retains the original package-name lookup. Remove the fallback in a follow-up only after every pipeline forwards an input. API-version extraction in #16868 is not a dependency.

This uses existing ADO metadata, not a new tracking system or immutable generation snapshot. Historical incorrect dashboard data is not repaired automatically.

When this command marks a Public Preview or GA plan Finished, it emails the release plan submitter
through the existing notification service, enabled only when `AZSDKTOOLS_NOTIFICATION_SERVICE_URL`
is set. The shared `mark-release-completion.yml` step passes `$(AzureSDKEmailerSasURL)` as that
environment variable. Private Preview and unrecognized plan types do not receive completion emails.
The email uses the completion template from #17658 and includes recorded release details and released
SDK versions, with the feedback survey only for management-plane plans. All details come from the
release plan work item, with no package or onboarding lookups. When the plan has no product ID or
product type, the email includes a KPI attestation notice asking the owner to update the product details.
Package links point to the language's public registry (NuGet, PyPI, npm, Maven Central when the package
name includes the group ID, pkg.go.dev with the `/vN` module suffix for major versions 2 and later,
crates.io). Details that cannot be found are shown as "Not recorded". The completion time is UTC.
The next release plan is queued before the email is sent. Notification failures, including cancellation,
are reported as warnings without undoing the Finished state; retries on an already finished plan do not
send another email.

## Retained customization repair attempts

`azsdk tsp client customized-update` / `azsdk_customized_code_update` accepts `--max-attempts` / `maxAttempts` (1..10, default 1). Multiple attempts currently require `CustomCode`; `All` and `SpecInputs` retain their single-pass behavior.

```text
azsdk tsp client customized-update --package-path <package-root> --edit-scope CustomCode --customization-request "Repair the custom-code build failures" --max-attempts 3 --output json
```

One command invocation keeps the same Copilot session and feeds actual validation failures back into its existing conversation. Earlier tool calls, edits, and feedback remain available. Repeated outer CLI invocations preserve files but start new conversations. A repair attempt is a patch proposal evaluated by host code, not an individual tool call or an Exit reminder; the existing per-language agent-turn allowance is retained.

After each proposal, the command awaits the existing .NET/Java preparation and regeneration, then builds. JavaScript/Python retain their existing build/check behavior. Preparation fallback policy, pinned `tsp-location.yaml` inputs, and optional local spec handling are unchanged. A green build does not skip a requested semantic customization, and a classifier no-op must still pass an SDK build in custom-code scope. The session stops on success, no additional patches, cancellation, or the attempt limit.

The existing response adds only `attemptsUsed` (default 0). Initial builds do not count; evaluated no-progress proposals do. Failures retain the final actual diagnostics in `buildResult` and `response_error`, the stopping reason/error code, known `appliedPatches`, and existing `specChangeRequired` / `next_steps` guidance for useful PR comments. `success` is not set by the agent's claim.

This feature adds no source receipt, artifact/checkpoint format, strict preparation policy, dependency bootstrap, or publication protocol. Existing repository generation prerequisites still apply. It retains existing tool/path restrictions and does not claim whole-repository change attestation or cross-process conversation resume.

## Telemetry Configuration
Telemetry collection is on by default.

To opt out, set the environment variable `AZSDKTOOLS_COLLECT_TELEMETRY` to false in your environment.

If you need to direct telemetry to an alternate Application Insights instance (for local testing or private collection), set one of the following environment variables in your environment or in your hosting configuration:

- `AZSDKTOOLS_APPLICATIONINSIGHTS_CONNECTION_STRING`: the full Application Insights connection string.

## Configure Azure Knowledge base service

The `TypeSpecAuthoringTool` uses the Azure Knowledge Base service and is configured with a default service by default.

If you want to use a different Azure Knowledge Base service instead of the default one, set the `AZURE_SDK_KB_ENDPOINT` environment variable to specify the endpoint.

If the service is deployed in Azure with built-in Microsoft authentication enabled, you must also set the `AZURE_SDK_KB_CLIENT_ID` and `AZURE_SDK_KB_SCOPE`environment variables. These variables should reference the application (client) ID of the service and the authentication scope. You can find both the endpoint and the client ID in the Azure SDK QA backend service configuration blob.
