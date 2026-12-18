# Release History

## 0.6.62 (Unreleased)

### Bugs Fixed

- `azsdk upgrade` no longer uses the shared `azsdk-upgrade` temp folder. It atomically creates a unique, owner-only temporary directory, validates it before downloading, extracts without preserving archive ownership, and verifies the extracted executable is a regular, non-linked, owner-controlled file inside that directory before launching it. ([#18000](https://github.com/Azure/azure-sdk-tools/issues/18000))
- Disabled configuration reload-on-change so `azsdk mcp` no longer recursively watches its working directory for `appsettings*.json` changes. In large repositories, such as those with pnpm `node_modules` junctions, the watcher could consume gigabytes of memory and millions of handles. ([#17325](https://github.com/Azure/azure-sdk-tools/issues/17325))

## 0.6.61 (2026-12-09)

### Bugs Fixed

- Rereleasing due to release error

## 0.6.60 (2026-12-08)

### Features Added

- When `update-release-status` marks a Public Preview or GA release plan Finished and `AZSDKTOOLS_NOTIFICATION_SERVICE_URL` is set, the CLI emails the release plan owner a summary of the plan and its released SDKs, including package registry links. Management-plane plans include a feedback survey link.

### Bugs Fixed

- `release-plan create` and `azsdk_create_release_plan` no longer treat finished release plans as duplicates. A new plan can be created for an API version whose existing plans are all finished. An unfinished plan for the same TypeSpec project, API version, and release type is still returned instead of creating a new one. Finished plans remain available through release-plan lookup.
- KPI attestation lookup by TypeSpec project path now checks all plans for the resolved product and release type, including finished plans, and returns an error when the resolved plan has no product ID or release plan type.

- Migrated to `Microsoft.Copilot.SDK` 2.0.1. When using an external GitHub Copilot CLI, use a version that supports Copilot SDK protocol v4, such as 1.0.114.

## 0.6.59 (2026-12-02)

### Features Added

- `release-plan link-sdk-pr` and `azsdk_link_sdk_pull_request_to_release_plan` now add `auto-release` to eligible open, non-draft public Azure SDK PRs targeting `main` for management-only release plans, including manually generated PRs. Data-plane, test, Private Preview, and inactive plans are excluded. Existing labels are preserved, repeated linking is safe, and labeling failures report that linking succeeded but labeling needs a retry. CI and review requirements still apply before merge.
- After the emailer accepts an overdue release-plan reminder, the CLI records the UTC send time in the release plan's `Custom.OverdueLastNotifiedDate` field. If the email is accepted but the date cannot be saved, the error is reported separately and the email is not resent. Each recorded reminder counts as plan activity for abandonment cleanup.

### Bugs Fixed

- `release-plan create` now fails before creating work items when the TypeSpec metadata emitter returns no SDK packages for a Public Preview or GA plan, for example when `@azure-tools/typespec-metadata` is not installed. The error and next steps suggest running `pnpm ci` from the specs repository root before compiling again. Previously it created a plan with an empty API version and then failed while saving SDK details, leaving the plan behind.
- Service API readiness checks ignore shared service-level build and CI files during package discovery. Unresolved package metadata remains Inconclusive without being reported as mixed API planes.
- Explicit release-plan recording now returns an error when the validation environment is not configured.
- Release-plan readiness checks no longer reuse cached `Error` observations, so transient ARM errors are checked again on the next run.
- Service API readiness records PR-scoped evidence when the plan's API version or spec commit differs, and reports skipped recording without changing the readiness result.
- Overdue release-plan logs now show plan IDs, cleanup and email outcomes, skip reasons, and summary counts. Successfully sent generic reminders no longer fail the command because of an assessment warning; cleanup and actual reminder-send failures remain errors.
- `api-review create`, `package get-approval-status`, and `package mark-released` now accept the same language aliases and normalize them for API Review Hub and APIView. Both `js` and `javascript` are sent to API Review Hub as `javascript`, to APIView as `JavaScript`, and default to `azure-sdk-for-js` when creating a review.
- Customize the `azsdk_typespec_retrieve_knowledge` response content specifically for telemetry to ensure it stays within the Application Insights custom-property size limit.

## 0.6.58 (2026-11-10)

### Features Added

- SDK breaking-change classification now reports `suppressionStatus` as `none`, `partiallySuppressed`, or `suppressed` by matching each entry's original breaking changes against the language and package entries in the TypeSpec project's `sdk-suppressions.yaml`.
- Automatic overdue release-plan cleanup now skips recently updated plans and SDK PRs with recent commits, submitted reviews, or human comments. The inactivity window defaults to 30 days and can be set with `--inactivity-days`. Routine bot comments and CI checks do not reset it. Missing or unreadable activity prevents abandonment and reports an error. Overdue reminders describe abandonment as conditional on those activity checks.

## 0.6.57 (2026-11-06)

### Features Added

- Updated `azsdk_customized_code_update` to modify only the content required by the request and preserve unrelated existing `client.tsp` content.

## 0.6.56 (2026-10-28)

### Features Added

- Added CLI `pkg validate-service-api-readiness` and read-only MCP tool
  `azsdk_validate_service_api_readiness` for SDK PRs or local packages. Check every
  required provider/API-version pair against ARM metadata; any provider resource
  advertising the exact version can pass, independently of spec resource types.
  Reuse the same PackageInfo objects through metadata discovery, cache evaluation,
  and ARM fallback. Explicit provider metadata skips Swagger inspection; scalar
  metadata resolves all pinned providers without hiding unresolved requirements.
  Keep v1 outcomes Passed, Not detected, Inconclusive, and Error with source and
  matched-type/region evidence. Optional release-plan reuse preserves original
  timestamps; only CLI `--record-release-plan` permits revision-checked writes to
  the status/time and HTML details fields. This is not deployment or release approval.
- `eng package-info` supports `--package-path` to inspect one local SDK package and return its information directly, or export it with `--out-dir`. Existing bulk export remains supported.
	Optional `--include-resource-types` enriches that same `PackageInfo` from pinned project specifications using GitHub access only, without an ARM readiness check. Default inspection and bulk export retain local metadata-only behavior.
- Package discovery now populates `PackageInfo.ApiVersions` from generated metadata for Java, JavaScript, Python, Go, and .NET. Output entries preserve `Namespace` and `Version` from the `apiVersions` map, falling back to an unnamed `apiVersion` when the map is absent or empty. Namespace/version pairs are deduplicated and sorted, with version strings trimmed. Missing metadata leaves the array empty; malformed or unreadable metadata logs a warning without failing package discovery.
- After manual abandonment is saved, linked open unmerged SDK PRs are closed regardless of author, then receive a plan-specific notice. Already abandoned plans can finish cleanup of open PRs without rewriting ADO state. Cleanup failures return success with warnings and manual follow-up guidance. A failed notice may leave the PR closed; rerunning does not repair missing notices on closed PRs. Closed and merged PRs are never changed.

### Breaking Changes

- `release-plan abandon` now accepts only `--release-plan-id`; `azsdk_abandon_release_plan` accepts only `releasePlanId`. The work item ID input is no longer supported for manual abandonment.

### Bugs Fixed

- Manual release-plan abandonment now protects finished and partially completed releases using recorded SDK releases and live linked SDK PR merge states, rejects unverifiable or concurrently changed plans, and guards the state update with the existing work-item revision check. Already abandoned plans keep their ADO state; teams must request language-exclusion exceptions for unreleased languages and contact SDK Release Support channel on Teams instead of abandoning a partially completed release.
- Simplified release-plan lookup and linked SDK PR validation for manual abandonment: only the expected public Azure SDK repository is accepted, and partial-release guidance identifies the SDK Release Support channel on Teams.
- Corrected development-guide links and Coding Agent settings instructions to use valid absolute, locale-neutral URLs instead of relative or placeholder links.

### Other Changes

- Added release-plan lifecycle evals covering API review, SDK generation, pending SDK releases, and completed releases with consistent mock fixtures. Plan-status guidance keeps next-step questions read-only, and evals use the current serialized plan fields.

## 0.6.55 (2026-10-22)

### Features Added

- Added optional `--release-plan-id` / `releasePlanId` to SDK package release. A supplied positive ID is forwarded as the `ReleasePlanId` release-pipeline parameter; omitted/zero IDs preserve the existing queue payload.
- `package get-approval-status` and `azsdk_package_get_approval_status` now report API approval and package name approval separately alongside the overall release decision and diagnostics.

### Breaking Changes

- Approval status JSON/MCP responses now expose `result.reviewHub.isApiApproved`, `isPackageNameApproved`, and `apiApprovals` (renamed from `approvals`).

### Bugs Fixed

- Package-only release status updates reject multiple active release plans without changing any plan. Supply a release-plan ID or triggering SDK PR to select the intended plan; SDK release type and merged PR status no longer choose an arbitrary match.
- Private Preview release plans now complete when an already-merged specification PR is linked after creation, using the existing merged-spec completion check. Private Preview linking guidance no longer requests SDK generation.
- Release approval checks now include API Review Hub package name approval; optional API review or inherited API approval does not waive it. An approved API Review Hub result skips APIView; otherwise, complete APIView approval is also sufficient, including after an invalid API Review Hub response. Individual approvals are never combined across providers.

### Other Changes

- Renamed the API Review Hub release gate model's C# property to `IsReleaseApproved`; JSON/MCP responses retain `isApproved`.

## 0.6.54 (2026-10-15)

### Features Added

- `api-review create` supports API Review Hub pipeline ref overrides through `AZSDK_API_REVIEW_PIPELINE_REF`, `AZSDK_API_REVIEW_TOOLS_REF`, and `AZSDK_API_REVIEW_LANGUAGE_TOOLS_REF`. These overrides are intentionally unavailable to the MCP tool.

### Breaking Changes

- `api-review create` and `azsdk_apireviewhub_request_review_pr` no longer support Swift.
- `--package-type` and the corresponding MCP parameter now normalize `client`, `spring`, and `functions` to API Review Hub's `data` package type.

### Other Changes

- Refactored the API Review Hub pipeline to build shared tooling once and dispatch isolated base and target artifact-generation jobs.

## 0.6.53 (2026-10-12)

### Features Added

- `release-plan update-release-status` resolves the release plan from a supplied `--release-plan-id` first, then from a supplied `--sdk-pull-request` linked to exactly one in-progress plan, and validates the language/package entry inside that plan. Only when neither input is supplied does the original package-name lookup run as a transitional fallback and log `LEGACY_RELEASE_PLAN_LOOKUP`, so existing release pipelines keep working. No API version is required.
- Added support for Attestation Status field updates in Product Onboarding.

### Bugs Fixed

- Release status updates by plan ID or SDK PR reject duplicate IDs, ambiguous SDK PR links, and conflicting recorded releases, and guard writes against concurrent parent work-item changes. A supplied plan ID or SDK PR never falls back to the package lookup, including invalid or unlinked SDK PRs.
- Matching release retries recheck completion for in-progress plans after a partial failure without rewriting recorded SDK release fields; finished plans remain no-ops.
- Fixed serialization for ADO `Sku` product type in Product Onboarding.
- Fixed `azsdk_package_detect_breaking_change` to avoid an unexpected exception when `hasBreakingChange` is false and `changes` is null or empty.

## 0.6.52 (2026-10-05)

### Features Added

- Support optional spec commit SHA on release-plan creation and updates.

### Breaking Changes

- Release-plan metadata updates now require the exact Azure DevOps work item ID. PR/path-only lookup and Release Plan ID fallback are no longer used by this update command.
- `api-review create` and `azsdk_apireviewhub_request_review_pr` now accept an optional package type (`mgmt`, `client`, `spring`, or `functions`). API Review Hub requires it for new packages and validates it against stored metadata for existing packages.

### Bugs Fixed

- SDK generation uses the release plan's saved spec commit when present; existing branch/PR behavior is preserved for plans without a saved commit.

## 0.6.51 (2026-10-01)

### Features Added

- Added monthly cleanup and state-specific reminders for overdue release plans, with a one-calendar-month grace period, protection for approved or merged SDK PRs and released SDKs, and reason-specific owner emails with calculated dates.
- Added `release-plan abandon-overdue --dry-run` to preview eligible plans, skipped-plan links, and summary counts without updates or emails.

## 0.6.50 (2026-09-30)

### Features Added

- `azsdk_package_get_approval_status` now accepts common SDK language aliases.

### Bugs Fixed

- `azsdk_release_sdk` now queries the package approval service for current API review status instead of relying on the Azure DevOps package work item field.
- Completing a management-plane release plan now queues pipeline 8254 for the nearest newer In Progress Public Preview or GA release plan for the same TypeSpec project, passing `ReleasePlanId`. The pending plan is related to the completed plan, and its submitter and SDK support aliases are notified after the run is queued.
- If follow-up SDK generation cannot be queued for an identified pending plan, its notification directs the submitter to use the azsdk agent to generate SDKs and consult the release plan dashboard. Automation responses include queued plan/run details, metadata warnings, and failure guidance.
- Added .NET SDK breaking-change detection through the shared configured-script workflow, with structured ApiCompat evidence and explicit mitigation routing.
- Preserve detected SDK changes when classification or catalog loading fails, and reject invalid detector reports instead of silently falling back.

## 0.6.49 (2026-09-21)

- Added `--max-attempts` / `maxAttempts` to customized-update for bounded custom-code repairs in one retained conversation, with `attemptsUsed` in the existing response.

- Added optional `--additional-arguments` support to `package build` (and `azsdk_package_build_code`) for passing additional arguments to the build command.

### Breaking Changes

- Release plan JSON/MCP responses no longer include `SDKInfo.PullRequestStatus`, which was sourced from potentially stale Azure DevOps data. SDK PR URLs and the dashboard link remain available for checking current PR status; generation and release statuses are unchanged.

### Bugs Fixed

- Customized-code repairs validate classifier no-op results and retain final build/regeneration diagnostics when attempts are exhausted.
- Release plan creation and target-month updates now reject malformed or past target months, while allowing the current UTC month and future months.
- Linking a spec PR now sets idle SDK generation to `Not applicable` instead of `In progress`, while preserving recorded in-progress runs. `Pending` still blocks duplicate requests; stale `In progress` states can be retried when the pipeline is finished, missing, invalid, or inaccessible.

## 0.6.47 (2026-09-16)

### Breaking Changes

- Release-plan lookup by TypeSpec project path and API version now also requires and matches the API release type.

### Bugs Fixed

- Release plan updates now use package names emitted from TypeSpec metadata without applying legacy package-prefix validation.

## 0.6.46 (2026-09-15)

### Features Added

- `azsdk release-plan get` and `azsdk_get_release_plan` now accept an optional `--api-version`/`apiVersion` selector with a required TypeSpec project path, matching the version stored on the release plan's child API Spec work item.
- Implemented the three-edit-scope workflow in the `azsdk_customized_code_update` tool.
- Release plan get and create responses now warn about active plans for the same TypeSpec project that are past due or within seven days of becoming past due.
- Create release plan now checks for an existing plan with the same API version and falls back to matching by TypeSpec project and release-plan type only when the API version is unknown.
- Create and update release plan tools now automatically mark a private preview release plan as `Finished` when its spec pull request has been merged.

### Bugs Fixed

- Skip SDK generation when the requested language is already marked `Released` in the release plan.
- Fixed SDK release readiness for Patch releases and language-specific prerelease versions, preserving stable APIView checks for Python post-releases and versions with build metadata.
- Ignored release-table headers and separators so packages without planned release dates remain blocked.
- Agent responses now provide Azure SDK Partners access guidance when Azure DevOps returns `TF215106: Access denied`.

## 0.6.45 (2026-09-08)

### Bugs Fixed

- C# customized-code updates now regenerate the SDK after patching customizations and before the final build.

## 0.6.44 (2026-09-08)

### Breaking Changes

- Product onboarding: removed the `--needs-sdk` option, renamed `N/A` to `I don't know` for `--data-plane` and `--management-plane` options.

## 0.6.43 (2026-09-03)

### Breaking Changes

- Moved `product-onboarding sync` CLI command to become `release-plan onboard-product`.

## 0.6.42 (2026-09-01)

### Bugs Fixed

- `azsdk_run_generate_sdk` now blocks stable SDK generation for preview API versions.

### Other Changes

- Skip SDK generation if an SDK generation pipeline is already in progress for the release plan.
- Do not run SDK generation if another release plan is in progress for the same package.

## 0.6.41 (2026-08-31)

### Features Added

- Updated the `eng evaluate` CLI command to remove the Copilot SDK judge and add `--until` (an ISO-8601 timestamp) to control the evaluation window end time.

## 0.6.40 (2026-08-31)

### Bugs Fixed

- `azsdk_run_generate_sdk` now blocks SDK generation for a spec pull request until that pull request is merged, so SDK pull requests are no longer created — and surfaced to reviewers — while the release plan is still in the API Spec Review stage.
- Ignore API version associated with unknown language emitter configuration in metadata output.
- Ignore unsupported languages when updating the languages in release plan.

## 0.6.39 (2026-08-31)

### Features Added

- Create release plan tool parses TypeSpec project using metadata emitter to get API version and update it in release plan.

### Breaking Changes

- Removed the option to force create a release plan to avoid duplicate release plan.

## 0.6.38 (2026-08-26)

### Features Added

- `package mark-released` output now includes the API Review Hub approval record ID and applied inheritance rule.
- `package get-approval-status` output now includes IDs for API Review Hub approval records.

## 0.6.37 (2026-08-21)

### Features Added

- Added `product-onboarding sync` CLI command to create or update product onboarding work items.

### Bugs Fixed

- `package mark-released` now skips API Review Hub when `--api-hash` is omitted and succeeds when either API Review Hub or APIView succeeds, failing only when neither backend succeeds.

## 0.6.36 (2026-08-19)

### Features Added

- Added `eng evaluate` CLI command to evaluate whether Copilot's fixes for failing pipelines took the pipeline from failure to success and survived into the merged pull request. Accepts a repository owner and name. Optional parameters: `--since-days`, `--model`.

## 0.6.35 (2026-08-14)

### Features Added

- Added the CLI-only `package mark-released` command to mark released packages independently in API Review Hub and APIView.

### Breaking Changes

- Moved `api-review get-approval-status` to `package get-approval-status` and renamed its MCP tool from `azsdk_apireview_get_approval_status` to `azsdk_package_get_approval_status`.
- Removed the unused `apiview create-ci-revision` and `apiview create-pull-request-revision` commands.

## 0.6.34 (2026-08-07)

### Features Added

- Added optional `--repo-owner` support to `api-review get-approval-status` (and `azsdk_apireview_get_approval_status`) so approval checks can target a specific repository owner when needed.

### Bugs Fixed

- `api-review create` now surfaces an already-existing API Review Hub review PR as a success rather than an error.
- `api-review create` no longer requires `--base-tag`; when omitted, API Review Hub will construct an "all-green" review.

## 0.6.33 (2026-07-29)

### Features Added

- Create release plan tool parses TypeSpec project using metadata emitter to get API version and update it in the release plan.

### Breaking Changes
- Added `AZSDK_COPILOT_GITHUB_TOKEN` support for authenticating Copilot-backed commands in non-interactive environments.

### Bugs Fixed

- Removed the unavailable `claude-sonnet-4.5` default from Copilot-backed commands.

- Removed the option to force-create a release plan to avoid duplicate release plans.

## 0.6.32 (2026-07-28)

### Features Added

- Added `api-review create` CLI command and `azsdk_apireviewhub_request_review_pr` MCP tool to request creation of an API Review Hub review pull request for a package API change. Accepts language, package name, base tag, target owner, target repo, and target branch parameters.
- Added `api-review get-approval-status` CLI command and `azsdk_apireview_get_approval_status` MCP tool to check API review release approval status using APIView and API Review Hub services. Accepts language, package name, package version, and optional API hash parameters.

### Breaking Changes

- Removed `package get-work-item` CLI command - the intended use case is no longer relevant.
- Removed `package update-work-item` CLI command - the intended use case is no longer relevant.

## 0.6.31 (2026-07-27)

### Features Added

- `azp analyze` and `azsdk_analyze_pipeline` now also report the failed GitHub Actions runs for the commit under analysis (`github_workflow_analyses`, with the error lines extracted from each failed step's logs) and every check GitHub reports as red on the pull request (`failing_pull_request_checks`), so a pull request that is only failing outside Azure Pipelines is no longer reported as having nothing to analyze.
- `azp analyze` and `azsdk_analyze_pipeline` flag a build that is still running, so partial results are not mistaken for a clean run.
- `azsdk_get_pipeline_status` accepts the pipeline project, matching the `--project` option the command already exposed.
- Added `detect-breaking-change` CLI command and `azsdk_package_detect_breaking_change` MCP tool to detect SDK breaking changes for a package. Accepts the sdk package via `--package-path`. Optional parameters: `--tsp-config-path`, `--changes-only`.
- `codeowners add-label-owner` rejects a package-directory path (e.g. `sdk/<service>/<package>`) in favor of the package name; use `--force` to override, and wildcard (`*`) paths are always allowed.

### Bugs Fixed

- Public Azure Pipelines runs and public GitHub repositories are now read anonymously, so analyzing a public build or pull request no longer prompts for an Azure or GitHub CLI sign-in it does not need.
- Pipeline analysis failures now return next steps that match the failure (a malformed identifier, a run or pull request that does not exist, or an access error) instead of always advising an Azure CLI sign-in.
- `codeowners generate --section` now scopes Label Owner entries to the requested section, so entries from other sections no longer leak into the generated block.
- Updated `GitHub.Copilot.SDK` to 1.0.8 so Copilot-backed commands accept ISO-8601 `ping` timestamps returned by current Copilot CLI versions.

## 0.6.30 (2026-07-23)

### Features Added

- Added a notification service that sends an email notification when a release plan is created. Notifications are sent only when the notification service URL environment variable is configured.

### Bugs Fixed

- Fixed release plan SDK details update to avoid marking a language as missing emitter config when the TypeSpec parser did not detect any package name.

## 0.6.28 (2026-07-16)

### Features Added

- Added a new helper method to get user profile from a GitHub user name

### Bugs Fixed

- Hide logs for gh auth

## 0.6.27 (2026-07-13)

### Features Added

- Update release status CLI command to take release pipeline URL as a parameter to update it in the release plan. Also updated this tool to accept SDK release type and SDK pull request to lookup the release plan using pull request/release type.

## 0.6.26 (2026-07-09)

### Breaking Changes

- `azsdk config codeowners check-package` now returns structured issue results with target-aware metadata (`resolved_target`, `resolved_target_type`, `issues[]`), issue-specific `/owners ...` fix prompts, and a CODEOWNERS-specific support link. 

### Other Changes

`eng/common/scripts/Test-CodeownersForArtifacts.ps1` now prints each `check-package` result and summarizes failed packages with the matching issue text and prompt template.

## 0.6.25 (2026-07-07)

### Features Added

- `azsdk_update_sdk_details_in_release_plan` now marks languages with missing emitter configuration in the TypeSpec project as `MissingEmitterConfig` instead of `Requested` in the release plan work item, so the release plan dashboard shows a distinct "Missing emitter configuration" label instead of the misleading "Exclusion Requested" label.

### Bugs Fixed

- Reading the status, checks, and labels of a public pull request (for example, the spec pull request during SDK generation) no longer requires GitHub authentication. These read-only operations are now attempted anonymously first, and only fall back to an authenticated request (prompting the user to run `gh auth login`) when GitHub indicates authentication is required, such as for a private repository.

- The create release plan tool no longer accepts an `--sdk-type` parameter. The SDK release type is now always derived from the API release type (GA maps to a stable SDK release, preview maps to a beta SDK release), preventing a stable SDK release from a preview API version.

- The create and update release plan tools now give clear guidance when run from a language SDK repository (or any directory that is not the `azure-rest-api-specs`/`azure-rest-api-specs-pr` repo). Instead of incorrectly reporting that the spec is in a private repository, they now ask the user to provide the absolute path to the TypeSpec project or to run the command from within the `Azure/azure-rest-api-specs` repository.
- Authentication failures against Azure DevOps now return a clearer error message that instructs the user to sign in with the Azure CLI using the default Microsoft tenant (`az login --tenant microsoft.onmicrosoft.com`), which resolves failures caused by being signed in with a different tenant.

- Requests such as "run SDK generation for all languages for release <id>" are now routed to the correct SDK generation pipeline tool (`azsdk_run_generate_sdk`) instead of the release/publish tool.
- The `azsdk_run_generate_sdk` and `azsdk_release_sdk` tool descriptions were clarified to disambiguate generating an SDK from releasing an already-generated package, and a dedicated `azsdk-common-generate-sdk-pipeline` skill was added to route release-plan / all-language / pipeline generation prompts to `azsdk_run_generate_sdk` (called once per language).

## 0.6.24 (2026-06-30)

### Features Added

- Update package details in release plan using package name in tspconfig.yaml when a new release plan is created.

### Bugs Fixed

- `azsdk_update_sdk_details_in_release_plan` no longer fails for data-plane release plans when the TypeSpec project emits an optional Go package. Go is now accepted as an optional data-plane language and its package name is written to the release plan (Go remains not required, so it is not flagged as an excluded language when absent). Languages the release plan does not track (e.g. Rust, C++) are now skipped instead of causing the update to fail, and are reported in the result message.

- Update SDK details to use explicit output directory param when running TypeSpec emitter.

## 0.6.23 (2026-06-24)

### Features Added

- Release plans now resolve and persist Product Name, Product Type, and Product Lifecycle (copied from a previous release plan on create, or from a matching Triage work item on update via a new `--product-type` / `productType` parameter).

## 0.6.22 (2026-06-22)

### Features Added

- Added an `editScope` parameter (`--edit-scope`) to the `customized-update` command / `azsdk_customized_code_update` MCP tool. It is a flags enum (`CustomCode`, `SpecInputs`, `All`; default `All`). `CustomCode` restricts the tool to custom (non-generated) code: it never edits spec inputs (client.tsp/tspconfig.yaml) or moves the pinned spec commit, and feedback requiring a spec change is reported as out of scope via the `SpecChangeRequired` error code instead of being applied. `SpecInputs` restricts the tool to spec-input edits: it never patches custom code, and feedback requiring a custom-code change is reported as out of scope via the new `CustomCodeChangeRequired` error code instead of being applied. The edit scope is also passed to the feedback classifier so that items addressable either way (e.g. renames doable in spec OR custom code) are biased toward the in-scope axis instead of being reported as out of scope. Regenerating `Generated/` from the unchanged pinned commit is always allowed.
- Made `tspProjectPath` (`--tsp-project-path`) optional on the `customized-update` command / `azsdk_customized_code_update` MCP tool. It is now required only when the edit scope includes spec inputs (`SpecInputs`/`All`). For custom-code-only repair (`editScope CustomCode`) it may be omitted: regeneration then runs `tsp-client update` without `--local-spec-repo`, so the `tsp-client` CLI regenerates from the repo and commit pinned in the package's `tsp-location.yaml` instead of a local checkout. This enables headless custom-code build repair in a language repo where the spec is not checked out.

### Breaking Changes

- Replaced the `package find-work-item` CLI command with `package get-work-item`, which returns the full Azure DevOps package work item, and added `package update-work-item` for patching package work item fields.

## 0.6.21 (2026-06-18)

### Features Added

- Added UX and functionality improvements to `azp` sub-commands for pipeline analysis
- Added --copilot mode to pipeline analysis to call the user's copilot CLI installation for processing
- Enable pipeline analysis commands to take a GitHub PR link in addition to pipeline link or ID

### Breaking Changes

- Removed upstream RAG-based/hosted model pipeline analysis mode via `azsdk azp analyze --agent`

### Other Changes

- Added service ID and product ID as optional when creating a release plan
- Replaced product life cycle property with release plan type when fetching attestation status

## 0.6.20 (2026-06-16)

### Features Added

- Set ADO work item ID as release plan ID for new release plans.

### Bugs Fixed

- Fixed MCP server infinite respawn loop when upgrade or install fails due to rate limiting or network errors.

### Other Changes

- Improved GEPA skill quality scores for all shared skills.
- Updated prepare-release-plan skill with canonical convergence and Release Plan ID documentation.

## 0.6.19 (2026-06-12)

### Features Added

- Release plan is automatically marked as "Finished" when all required language SDKs are either Released or have an Approved exclusion. Management plane checks all 5 languages; data plane checks .NET, Java, Python, and JavaScript only.

### Bugs Fixed

- Release plan tools now accept either the user-facing Release Plan ID or the Azure DevOps work item ID. Tools resolve the supplied number by trying it as a Release Plan ID first, then falling back to a work item ID lookup.
- `GetReleasePlanForWorkItemAsync` now verifies the work item's `System.WorkItemType` is `Release Plan` before mapping, preventing a non-release-plan work item from being mapped to an empty release plan.

## 0.6.18 (2026-06-08)

### Other Changes

- Updated the release plan response to include the link to release plan dashboard.
- Added release plan type check in SDK generation and inform the agent that SDK generation is not required for private preview. 

## 0.6.17 (2026-06-02)

### Bugs Fixed

- Fixed issues in the MCP tool to lookup service details using TypeSpec project path.

## 0.6.16 (2026-06-01)

### Bugs Fixed

- Fixed DevOps work item creation for empty DateTime fields (#15795)

## 0.6.15 (2026-05-29)

### Bugs Fixed

- Fixed the Update SDK Details MCP tool to read package names from the TypeSpec metadata emitter output (typespec-metadata.yaml).

## 0.6.14 (2026-05-27)

### Features Added

- Added pre-build step for the .NET plugin during SDK generation
- Added `apiReleaseType` required parameter to `CreateReleasePlan` (options: Private Preview, Public Preview, GA) to set `Custom.ReleasePlanType` in ADO work items.
- Spec PR validation against release type: Private Preview requires `azure-rest-api-specs-pr`; Public Preview/GA requires `azure-rest-api-specs`.
- SDK release type now defaults automatically (beta for preview, stable for GA) when not provided.
- Duplicate release plan check now considers API release type, allowing separate plans for different release stages.
- Release plan title format updated to include release type (e.g., "Private Preview release plan for Contoso.Management").

### Breaking Changes

- Removed `userEmail` parameter from `CreateReleasePlan`; email is resolved automatically.
- `sdkReleaseType` parameter in `CreateReleasePlan` is now optional (was required).

## 0.6.13 (2026-05-18)

### Features Added

- Added optional `--release-plan-id` parameter to `update-release-status` CLI command. When provided, it is used as an additional filter on top of the package name search to select the correct release plan. Returns a message if the specified release plan ID is not found among matching plans.
- Get release plan returns the link to new release planner dashboard https://aka.ms/azsdk/releaseplan-dashboard

### Bugs Fixed

- `azsdk_release_sdk` now passes a `release_<safeName>=true` template parameter when triggering Java release pipelines so per-package selection works (azure-sdk-for-java#48465). Previously, manually queued Java releases failed fast because no package was selected. (#14832)
- Removed the check requiring Java package names to include group name in `groupName:packageName` format when updating release status.

### Other Changes

- Set `TriggerSource` when running SDK generation so PRs open as ready for review.

## 0.6.12 (2026-05-04)

### Other Changes

- Resolve npm exec binaries directly from node_modules for NpmOptions when `.npmrc` is in user context

## 0.6.11 (2026-05-01)

### Features Added

- Added `AZSDK_COPILOT_CLI_PATH` environment variable to provide a custom path to the Copilot CLI executable (`copilot`/`copilot.exe`) for the GitHub Copilot SDK when the bundled binary is unavailable in standalone builds.

### Bugs Fixed

- Fixed misleading "No feedback items to process" error when Copilot CLI is missing. Now surfaces the actual error with installation instructions and env var workaround.
- Introduced `CopilotCliUnavailableException` to distinguish Copilot CLI issues from other failures across all copilot-dependent tools.

### Other Changes

- Bumped `GitHub.Copilot.SDK` from 0.1.32 to 0.2.2.
- Audit reads data from the cache to reduce GitHub API use

## 0.6.10 (2026-04-27)

### Features Added

- Added Rust language support for `setup`, `generate`, `build`, and `pack` tools.
- Added `azsdk_get_kpi_attestation_status` MCP tool to check KPI attestation status for a release plan given product ID and lifecycle.
- Added CODEOWNERS Audit command (CLI only) that brings data model to a valid state.
- Added optional package version argument for `azsdk release-plan update-release-status` CLI.

### Other Changes

- Surface APIView link in `azsdk_release_sdk` when APIView approval is missing

### Bugs Fixed

- Release plan ID and work item ID in `azsdk_get_release_plan` were being confused by agent. Reordered arguments and updated description to enforce release plan ID as main argument to provide. 

## 0.6.9 (2026-04-16)

### Features Added

- Added MCP tool for updating the CODEOWNERS cache

### Other Changes

- Made spec PR optional parameter for both `azsdk_create_release_plan` and `azsdk_get_release_plan`

## 0.6.8 (2026-04-15)

### Features Added

- Added CODEOWNERS validation for paths, useful for release and PR checks

## 0.6.7 (2026-04-13)

### Features Added

- Added support to collect telemetry for sanitized user prompts
- Added `azsdk_apiview_get_review_url` MCP tool and `azsdk apiview get-review-url` CLI command to retrieve the APIView review URL for a package by name and language
- Added recorded and live test support for Python, JavaScript, Java and .NET
- Enhanced `azsdk_customized_code_update` with a two-phase AI-assisted customization workflow: Phase A applies TypeSpec decorators (`client.tsp`) to fix ~80% of issues, Phase B applies targeted code-level patches to customization files when the build still fails after regeneration
- `azsdk_customized_code_update` now accepts APIView review URLs as input in addition to plain-text customization requests and build error output, enabling direct resolution of API review feedback
- `azsdk_customized_code_update` customization flow is now enabled for .NET, Java, JavaScript, and Python
- Added support for updating `ci.yml` in SDK projects
- Implemented version update for Java, Python, and .NET language services

### Other Changes

- Updated `azsdk_typespec_delegate_apiview_feedback` to split the feedback summary table into addressed/not-addressed sections for easier review

## 0.6.6 (2026-04-01)

### Features Added

- Added support for CODEOWNERS "Section" in Label Owners (defaults to "Client Libraries")

### Bugs Fixed

- Fixed sample translation to preserve source directory structure when writing translated files

### Other Changes

- CODEOWNERS generator supports file paths and doesn't assume all paths are directories

## 0.6.5 (2026-03-27)

### Features Added

- Implemented version update for Go language service
- Added team support for CODEOWNERS add/remove tools

## 0.6.4 (2026-03-25)

### Features Added

- Added a new CLI command to ingest telemetry events from Copilot hooks

## 0.6.3 (2026-03-12)

### Bugs Fixed

- Fixed a bug that caused the update release status CLI command to fail when a release plan was not found for a package.

## 0.6.2 (2026-03-11)

### Features Added

- Added MCP progress reporting to long running tools including SDK generation, build, and pack tools

### Bugs Fixed

- Fixed a bug in get release plan CLI when release plan is fetched using api spec pull request.

## 0.6.1 (2026-03-05)

### Features Added

- Added `azsdk_package_pack` tool to create package artifacts
- Improved `azsdk_typespec_delegate_apiview_feedback` tool description to better recognize intent expressed as "address", "fix", or "resolve" APIView feedback
- Added a CLI command `azsdk release-plan update` and MCP tool `azsdk_update_release_plan` to update release plan.
- Updated CLI command `azsdk release-plan get` to get release plan using API spec pull request or spec project path.

### Bugs Fixed

- Filter out downvoted `azure-sdk` bot comments from APIView feedback to reduce noise in delegated issues

## 0.6.0 (2026-02-27)

### Features Added

- Added auto-install to `azsdk verify setup` MCP and CLI tool, enabling auto-installing of supported missing requirements
- Changed the CLI interface for verifying setup to `azsdk verify setup check` for non-install mode, and `azsdk verify setup install`
- Added `azsdk eng package-info` command for CI pipeline package manifest generation
- Switch Go language service to use C# native package info generation
- Customized code update tool now uses copilot sdk

## 0.5.19 (2026-02-25)

### Bugs Fixed

- Override path extension variable to support running commands on Windows without extension.

## 0.5.18 (2026-02-24)

### Bugs Fixed

- Fix process running issues on Windows when MCP server is used in copilot CLI

## 0.5.17 (2026-02-18)

### Features Added

- Added `azsdk upgrade` command and `#azsdk_upgrade` mcp tool to perform a self-upgrade to the latest (or specified) version
- The CLI and MCP server will proactively check for new updates and notify the user on a 1 and 3 day TTL, respectively
- Add TypeSpec project path in package release status telemetry when release plan exists
- Add WorkloadIdentityCredential in identity chain when running on GitHub action


## 0.5.16 (2026-02-09)

### Features Added

- Added support for version number and release date update in the CHANGELOG.md for data plane package.
- Add an MCP tool to abandon release plans.
- Make agentic search configurable and disable agentic search for TypeSpec authoring.
- Add release-plan find-product command to retrieve product details from a TypeSpec project path.
- Add a CLI command to address APIView feedback via coding agent (creates issues from APIView feedback).

## 0.5.15 (2026-01-30)

### Features Added

- Added new MCP tools azsdk_package_generate_samples and azsdk_package_translate_samples for end-to-end sample workflows.

### Bugs Fixed

- Disabled response file handling for command line to avoid considering JavaScript package name with '@' as response file name.

## 0.5.14 (2026-01-27)

### Features Added

- Added a new CLI command to update the package release status in release plan.

## 0.5.13 (2026-01-23)

### Features Added

- Improved error message when GitHub authentication fails to include GitHub CLI installation and authentication instructions
- Added TypeSpecProject to the telemetry data for the `azsdk_package_generate_code` tool
- Added email notification support for overdue release plan owners.
- Added support for GitHub URLs in TypeSpecHelper methods to accept URLs like `https://github.com/Azure/azure-rest-api-specs/blob/main/specification/...` in addition to local paths
- MCP server now forwards log and subprocess output to MCP logging notifications instead of stdout
- Added `APISpecProjectPath` property to Release Plan Work Item to track the TypeSpec project path in release plans
- Added CLI mode telemetry, app insights endpoint determined by debug vs. release builds

### Breaking Changes

- Removed ability to set custom telemetry endpoint via environment variable

### Bugs Fixed

- Fixed case insensitivity with ward ScanPaths in package validation readme tool

## 0.5.11 (2026-01-05)

### Features Added

- Updated `azsdk_verify_setup` to check that `core.longpaths` in git config is set to true on Windows
- Removed `azsdk pkg release-readiness` and replace it with `azsdk pkg release --check-ready`
- Add MCP Tool `azsdk_update_api_spec_pull_request_in_release_plan` & CLI command to update the TypeSpec pull request link in release plan

### Bugs Fixed

- Fixed test failures being reported as a success to the agent.
- Test result output is now made available to the agent.
- Fixed an APIView approval failure bug in `azsdk_release_sdk` tool for management plane packages.
- Fixed issue in `azsdk_link_sdk_pull_request_to_release_plan` and `azsdk_get_sdk_pull_request_link` tools where language was set as unknown in response.
- Fixed issue in `azsdk_get_release_plan_for_spec_pr` where tool call status was set as successful in telemetry but actually failed.

## 0.5.10 (2025-12-08)

### Features Added

- Add CLI command to identify in progress release plans with past due date
- Allow non-exact matches for package name in `azsdk_release_sdk` tool
- Moved `azsdk_check_api_spec_ready_for_sdk` and `azsdk_link_sdk_pull_request_to_release_plan` under release plan command hierarchy.
- Added APIView tools to expose APIView functionality to MCP agents (`get-comments`) and CLI (`get-content`)

### Bugs Fixed

- .NET validation GeneratedCode check had scriptPath passed in twice
- Fixed invalid language error in `azsdk_link_sdk_pull_request_to_release_plan` tool
- Fixed issues in package and release plan responses so package_type, language and TypeSpec project path are set in the telemetry.

## 0.5.9 (2025-11-24)

### Features Added

- Added a new command to list all MCP tools and its CLI command.

## 0.5.8 (2025-11-13)

### Features Added

- Validate package names before adding to release plan
- Allow forced creation when a release plan already exists
- Add support for sample translation from one language to another
- Updated CLI commands hierarchy to move all package related commands under `package` command group, all TypeSpec based commands under `tsp` command and similarly all release plan related commands under `release-plan`.
- Added ChangelogContentUpdateTool, MetadataUpdateTool, and VersionUpdateTool

### Bugs Fixed

- Sample generator: Fix integer overflow when calculating file sizes
- Sample generator: Fix stopping loading when an empty file is encountered
- Sample generator: Fix not giving enough priority to files in the input package folder

### Other Changes

- Added a PythonOptions that allows the user to use an env var to declare a python venv

## 0.5.7 (2025-11-05)

### Features Added

- Updated responses for release plan, TypeSpec, generate and build SDK tools to include language, TypeSpec path and package name.
- Added verify setup tool

### Bugs Fixed

- Validation workflow fixes
- Fix issue in telemetry service when setting string properties

## 0.5.6 (2025-11-03)

### Features Added

- Sample generator: Add support for user-defined additional context
- Sample generator: Add support for input prompts with local links
- Updated responses to include language and package name in telemetry.

## 0.5.5 (2025-10-28)

### Features Added

- Add support for generating samples for Azure client libraries across all languages
- Add tool status in response
- Disable telemetry in debug mode.

### Bugs Fixed

- Fixed issue when linking .NET PR to release plan

## 0.5.4 (2025-10-21)

### Features

- None

### Bugs Fixed

- Fix in create release plan tool to use Active spec PR URL field in the query to resolve the failure in DevOps side.

## 0.5.3 (2025-10-17)

### Features

- Updated System.CommandLine dependency to 2.5 beta
### Bugs Fixed

- Added a language specific way to get package name for validation checks, to account for different language naming (JS uses package.json name)

## 0.5.2 (2025-10-13)

### Features

- Added new tool to update language exclusion justification and also to mark as language as excluded from release.

### Breaking Changes

- None

### Bugs Fixed

- None

## 0.5.1 (2025-10-07)

### Features

- None

### Breaking Changes

- None

### Bugs Fixed

- Create release plan tool failure
- Use existing release plan instead of failing when a release plan exists for spec PR.

## 0.5.0 (2025-09-25)

### Features

- Swap `azsdkcli` to manually versioned package, dropping auto-dev-versioning.
- Adding changelog + changelog enforcement

### Breaking Changes

- None

### Bugs Fixed

- None

## 0.4.x and Earlier

See previous releases in git history.
