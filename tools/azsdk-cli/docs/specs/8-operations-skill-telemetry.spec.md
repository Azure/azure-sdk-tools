<!-- cspell:words accessdevdivdata ADX AKIA allowlist allowlisted allowlisting apikey AppInsights armResourceOperations azsdk azsdkexp azsdk_sanitizer AZSDKTOOLS AzSdkToolsMcp AzSdkToolsMcpAppInsights azsdktmcpdependencies azsdktmcptraces bagexpansion catalinaperalta CELA CIMD clientname clientversion CODEOWNERS contoso coreidentity CredScan datasmart datax ddazureclients devdeviceid devdiv EUII EUPI eventid FTEs GDPR gettype Haoling haoling IcM IcMs iif indeterminate isdebugenvironment ipv4 Jsonpath KQL Kusto lowercases macaddresshash matchTimeout msit octet octets opentelemetry OTLP pbip praveenkuttappan RawEventsDependencies Redactor Redmond reentrancy relative_path semconv semver sessionid skillname SkillReferenced skip_rules startswith subid testhost testproxy todouble todynamic toolargs toolresponse transitionable typespec unredacted untracked userrealm worktree worktrees YamlDotNet -->

# Spec: 8-Operations - Common Skill Telemetry

## Table of Contents

- [Terminology](#terminology)
- [Overview and Goals](#overview-and-goals)
- [How It Works](#how-it-works)
- [Roles and Responsibilities: Skill Owner vs. Framework](#roles-and-responsibilities-skill-owner-vs-framework)
- [Schema Governance & Privacy Gate (`eng/common/telemetry/skill-schemas.yaml`)](#schema-governance--privacy-gate-engcommontelemetryskill-schemasyaml)
- [High-Level String Sanitizer (Defense-in-Depth)](#high-level-string-sanitizer-defense-in-depth)
- [End-to-End Example](#end-to-end-example)
- [Work on Framework](#work-on-framework)
- [Alternatives Considered](#alternatives-considered)
- [Open Questions](#open-questions)
- [References](#references)
- [Appendix](#appendix)

## Terminology

Production telemetry flows end-to-end as: **Agent Hook → `azsdk` → Application Insights (`dependencies` table) → DataX → Kusto → Power BI**.

- **Agent Hook**: A local script in `.github/hooks/hooks.json` that Copilot runs automatically after events like `PostToolUse` (every tool call), passing call metadata via `stdin` JSON so the script can start `azsdk` in the background.
- **Application Insights (App Insights)**: Azure service receiving telemetry from `azsdk`. Production writes to a DataX-owned instance (write-only for our team); local debug builds write to our test instance (`AzSdkToolsMcpAppInsights`, viewable in Azure Portal).
- **The `dependencies` table**: The single App Insights table used by `azsdk`, with fixed columns (`timestamp`, `name`, `duration`, `success`) plus one `customDimensions` JSON column for custom key-value properties.
- **DataX & GDPR Catalog**: DevDiv's compliance pipeline. DataX reads production App Insights, applies privacy rules from [GDPR Catalog](https://gdpr.datasmart.ms/?q=ProductCode%20%3D%20%27ai.azsdktmcpdependencies%27) (`gdpr.datasmart.ms`), and copies approved data to Kusto.
- **Kusto (`RawEventsDependencies`)**: The database behind Power BI. Classified data lands in `RawEventsDependencies` (visible in Power BI); unclassified data stays in `RawEventsDependenciesUnclassified` (hidden from Power BI and dropped after 30 days).

## Overview and Goals

Azure SDK skills include both pure-prompt skills (`SKILL.md` only) and script-backed skills across multiple repositories. Today, `.github/hooks/hooks.json` runs `eng/common/scripts/azsdk_tool_telemetry.ps1` after every tool call (`PostToolUse`) to count skill starts, leaving three gaps (see [#17228](https://github.com/Azure/azure-sdk-tools/issues/17228)):

| Area | What works today (zero skill-owner work) | What is missing today |
| --- | --- | --- |
| **Skill lifecycle** | Logs `skill_invocation` (`SkillName` + timestamp) when `SKILL.md` is loaded | Logs only skill start—no completion event (`skill_result`) when the skill finishes |
| **Client & session** | Records `ClientName` (`vscode` vs. `copilot-cli`), `SessionId`, `Version`, `DevDeviceId`, and `EventId` | Cannot distinguish `copilot-app` from `copilot-cli` (both fall back to `copilot-cli`) |
| **Custom skill metrics** | None at the skill level (only `SkillName`) | Skills cannot report custom results (e.g., edited TypeSpec `spec_path` directories or review finding counts) |

### Goals

- Let any skill (prompt-only or script-backed) opt in to custom metrics using the **same `azsdk` → App Insights (`dependencies`) → DataX → Kusto → Power BI pipeline as `skill_invocation` today**, without rebuilding `azsdk` when skills add metrics.
- Gate new or updated skill telemetry fields through a **central OpenTelemetry Semantic Conventions registry** (`eng/common/telemetry/skill-schemas.yaml` protected by `CODEOWNERS` + runtime allowlist validation).
- Keep telemetry **non-blocking and fail-open** via a local file queue inside `.git/` so user turns never slow down or fail.
- Keep ownership clear: **Skill Owners** define their `skill_result` schema (`skill-schemas.yaml`) and remain **primarily responsible** for the data privacy of the telemetry values they write; the **Framework (EngSys)** owns schema review, best-effort high-level string sanitization, DataX GDPR Catalog classification, opt-out, and background delivery.

### Non-Goals

- **No changes for invocation-only skills**: Skills that only need usage counts keep using `skill_invocation` with zero work.
- **No 100% framework guarantee against arbitrary private data**: Because skills and LLMs can construct arbitrary strings at runtime, the framework's regex sanitizer is a **best-effort safety net**, not a 100% guarantee (and DataX does not scrub substrings inside JSON). Skill owners must never submit secrets, unredacted PII, or `Customer Content`.
- **No changes to existing MCP/CLI events**: `ToolExecuted`, `CommandExecuted`, and `user_prompt` stay unchanged.

## How It Works

**All `azsdk` telemetry uses a single Application Insights table (`dependencies`), which DataX syncs into Kusto (`RawEventsDependencies`).**

Copilot has no separate "skill-finished" hook—only **`PostToolUse`** (`azsdk_tool_telemetry.ps1`), which runs after **every** tool call. That **one shared hook** sends two events at different moments (**Blue** = existing, **Green** = new, **Purple** = shared):

- **Event 1 — `skill_invocation` (existing, at skill start)**: When Copilot loads `SKILL.md`, `PostToolUse` runs `azsdk ingest-telemetry --event-type skill_invocation` in the background (even if the MCP server is not running).
- **Event 2 — `skill_result` (new & opt-in, at skill end)**: The skill submits its result to a shared local publisher. The **same `PostToolUse` hook** binds the result to the originating tool call before publishing it to the ready queue, then claims ready files and starts `azsdk` in the background.

![Common skill telemetry architecture and end-to-end flow](8-operations-skill-telemetry-architecture.svg)

### Local Contract Between Skill Owners and the Framework

Skill owners submit `skill_name`, optional common fields such as `spec_path`, and a `skill_result` object to a framework-owned local publish tool. They do not supply session or client IDs or write to the ready queue directly.

1. **Bind and publish**: The hook recognizes the dedicated publish tool and reads its structured payload from that successful tool call's input. It takes `session_id` and client type from the originating hook metadata and client detection, not from skill input. If the host cannot provide the call payload or origin context, skip the result rather than guessing. After checking that `skill_name` is safe to use as a filename component, the framework generates a unique `result_id` per submission and writes the payload plus an `origin` envelope to a temp file under `<git-dir>/.telemetry/azsdk-skill-telemetry/`. It atomically renames that file in the same directory to `<skill_name>.<result_id>.ready.json` without replacing an existing file. No file is published when opted out.
2. **Claim and ingest**: Any sweep can atomically claim a ready file by renaming it to `<skill_name>.<result_id>.processing` without replacement. Only the successful claimant starts `azsdk` in the background. Ingestion uses the stored origin for `SessionId` and `ClientName`, never the sweeping hook's context, and rejects missing or invalid origin metadata. Origin is framework metadata, not part of the skill schema.

Delivery is **one-shot**: publication is local only, upload runs in the background, and `azsdk` deletes `.processing` after the ingestion attempt.

## Roles and Responsibilities: Skill Owner vs. Framework

### 1. Framework

- **Logs skill starts**: Automatically sends `skill_invocation` for all 1st-party skills.
- **Gates schemas, runs high-level string sanitization & uploads allowlisted fields**: Reviews `eng/common/telemetry/skill-schemas.yaml` PRs via `CODEOWNERS`, validates the claimed payload against that OpenTelemetry schema at runtime (dropping unapproved skills/fields), runs the [High-Level String Sanitizer](#high-level-string-sanitizer-defense-in-depth) across allowlisted `string` and `string[]` values, attaches the 6 shared fields (`EventId`, `ClientName`, `SessionId`, `DevDeviceId`, `Version`, `SkillName`), promotes approved common fields to top-level `customDimensions` properties, stores skill-specific attributes as JSON in `customDimensions["<skill_name>"]`, and uploads to `dependencies`.
- **Owns opt-out, DataX GDPR Catalog & shared assets**: Enforces `AZSDKTOOLS_COLLECT_TELEMETRY=false` (purging queued files), registers and classifies `skill_result` (shared keys + approved `<skill_name>` properties) in DataX [GDPR Catalog](https://gdpr.datasmart.ms/?q=ProductCode%20%3D%20%27ai.azsdktmcpdependencies%27), and maintains the global Power BI overview and [shared semantic model](#work-on-framework).

### 2. Skill Owner

- **Only need usage counts?** Do nothing (`skill_invocation` is already automatic).
- **Need custom skill metrics** (opt-in)?
  1. **Register OpenTelemetry schema for privacy review**: Add an `attribute_group` for `<skill_name>` in `eng/common/telemetry/skill-schemas.yaml` in `azure-sdk-tools` (gated via `CODEOWNERS` by designated privacy reviewers within the Azure SDK EngSys team, who also classify the approved `<skill_name>` property in `gdpr.datasmart.ms`).
  2. **Submit the result**: Call the shared local publish tool with a payload matching the approved schema when the skill finishes.
  3. **Own telemetry data privacy**: **Skill Owners are primarily responsible for the data privacy of their telemetry**—because the framework's regex sanitizer cannot guarantee 100% detection of arbitrary private text, skills must never write secrets, unredacted PII, or `Customer Content`, and should prefer structured enums, booleans, numbers, or repo-relative paths over free-form text.
  4. **Build Power BI visuals** (optional): Create skill-specific charts on the [shared Power BI semantic model](#work-on-framework).

## Schema Governance & Privacy Gate (`eng/common/telemetry/skill-schemas.yaml`)

To prevent unreviewed telemetry fields (either from unreviewed `SKILL.md` edits or LLM hallucinations at runtime) without requiring an `azsdk` CLI release per field, schema approval uses a **two-layer gate** in standard **[OpenTelemetry Semantic Conventions (Weaver YAML)](https://github.com/open-telemetry/weaver/blob/main/docs/registry.md)** format:

1. **PR Gate (Schema Review in OpenTelemetry Format)**:
   - All opt-in skill schemas live in **`eng/common/telemetry/skill-schemas.yaml`** in `azure-sdk-tools`, owned in `.github/CODEOWNERS` by **privacy reviewers**—designated schema reviewers within the **Azure SDK EngSys team** (initially Catalina `@catalinaperalta` and Praveen `@praveenkuttappan`, with the option to move to a dedicated GitHub team alias later: `/eng/common/telemetry/skill-schemas.yaml @catalinaperalta @praveenkuttappan`). Approved changes sync automatically to downstream repos (`azure-rest-api-specs`, `azure-sdk-for-<lang>`) via `sync-eng-common` (protected from direct downstream edits by `eng-common-workflow-enforcer.yml`).
   - Each skill defines an OpenTelemetry `attribute_group` (`id: azsdk.skill_result.<skill_name>`). Ordinary fields use standard OpenTelemetry attribute types (`string`, `int`, `double`, `boolean`, primitive arrays, or enum `members`). Every `attribute_group`, including the common group, must have a nonempty `annotations.data_classification`; a required PR check fails if it is missing. The classification is agreed with EngSys privacy reviewers.
   - **Common group approval**: Changes to `azsdk.skill_result.common` require approval from both Catalina and Praveen. A required PR check verifies both approvals for changes to that group, and branch protection requires the check to pass. Listing both as `CODEOWNERS` alone does not require both approvals.
   - **Review capacity**: Each new or changed telemetry field requires schema/privacy review before it can be used, which may add onboarding lead time. Catalina and Praveen are the initial reviewers; if request volume grows, expand the reviewer group or move ownership to a dedicated team.
   - **Chosen hybrid field structure (controlled common fields + per-skill JSON)**: Every `skill_result` event carries the applicable approved common fields as top-level properties in the same event as the skill-specific JSON. Common fields are not emitted as separate events or duplicated inside the per-skill JSON. Skill-specific fields, including approved nested objects and arrays of objects, go inside `customDimensions["<skill_name>"]` JSON unless separately classified as described below.
   - **Per-skill classification**: The JSON property's classification reflects its most sensitive included field, including nested fields. A new approved field that would raise that classification must instead be emitted as its own top-level `<skill_name>.<field>` property, with a separate DataX Catalog row and classification; do not relabel the existing JSON property. The reviewed schema must identify its type, classification, and separate-property mapping. The runtime validates and sanitizes it using the same gate, removes it from the per-skill JSON, and exports it only under that separate property. EngSys registers and classifies the property in DataX before relying on its downstream availability.
   - **Nested schemas**: `annotations.azsdk_nested_attributes` is an Azure SDK extension, not a standard OpenTelemetry attribute type or a Weaver validation rule. Each entry names a top-level skill-specific key not already declared in `attributes`. An `object` declares its allowed child keys under `properties`; an `array` of objects declares one item schema under `items`. These rules apply recursively. Leaves use the same primitive, enum, or primitive-array types as ordinary fields. EngSys reviews every nested key; arbitrary keys are not allowed.
   - **Attribute type guidance**: Schemas should prefer enums (`members`), numeric types (`int`, `double`), and `boolean`s over free-form `string`s; any `string` or `string[]` attribute must state both its justification and expected format in `brief`. The Azure SDK schema extension `annotations.azsdk_sanitizer.relative_path: true` opts a string or string array into repository-relative path validation; absolute values are rejected. A field that intentionally contains dotted versions can opt out of IPv4 matching with `annotations.azsdk_sanitizer.skip_rules: [ipv4]`. These sanitizer annotations are Azure SDK extensions, not standard Weaver rules, and the required schema check must validate them. Routine `SKILL.md` prompt edits never trigger privacy review unless telemetry attributes change:

   ```yaml
   groups:
     - id: azsdk.skill_result.common
       type: attribute_group
       stability: development
       brief: "Controlled cross-skill top-level attributes classified once in DataX."
       annotations:
         data_classification: System Metadata
       attributes:
         - id: spec_path
           type: string[]
           stability: development
           requirement_level: opt_in
           brief: "Repo-relative TypeSpec directories (format: specification/<service>/...); needed as string[] to track per-service coverage across TypeSpec and SDK skills."
           examples:
             - ["specification/contoso/resource-manager/Microsoft.Contoso"]

     - id: azsdk.skill_result.azure-typespec-author
       type: attribute_group
       stability: development
       brief: "Skill-specific result attributes for azure-typespec-author."
       annotations:
         data_classification: System Metadata # Confirmed by Azure SDK EngSys privacy reviewers & set in DataX
         azsdk_nested_attributes:
           updated_files:
             type: array
             items:
               type: object
               properties:
                 path:
                   type: string
                   brief: "Repo-relative path to a modified .tsp file, reported to identify where changes occurred."
                 added_line_count:
                   type: int
                   brief: "Number of lines added to this file."
       attributes:
         - id: updated_file_count
           type: int
           stability: development
           requirement_level: recommended
           brief: "Number of TypeSpec files modified during the authoring run."
           examples: [2]
   ```

2. **Runtime Gate (Allowlist Enforcement Against `main` Before Upload)**:
   - Before uploading `.processing`, Release `azsdk` validates against a **fetched-and-cached copy of `eng/common/telemetry/skill-schemas.yaml` from `Azure/azure-sdk-tools` `main`** (cached locally with a TTL via `YamlDotNet`, rather than reading the unmerged local working tree—preventing local branch edits from uploading unreviewed fields before merge; `#if DEBUG` local builds may read the working tree against test `AzSdkToolsMcpAppInsights`):
     - **Unregistered `skill_name` or unavailable `main` allowlist** → drops the event and deletes `.processing`.
     - **Unknown keys or type mismatches** → remove the offending field at any depth without coercing its value. For an array of objects, apply its item schema to each element and discard non-object elements or objects left empty after filtering. Omit empty nested containers and drop the event if no valid result attributes remain. Invalid or ambiguous nested schema declarations make that skill ineligible for export.
     - **Nested string values** → apply the same `SkillTelemetrySanitizer` recursively to approved `string` leaves and every element of approved `string[]` leaves before serializing the object. Never export unknown keys or serialize an unvalidated branch as a string.

## High-Level String Sanitizer (Defense-in-Depth)

**Shared responsibility model:** **Skill Owners remain responsible for ensuring their skills do not emit sensitive or private data.** Because `azsdk` cannot anticipate arbitrary user/LLM text, **the Framework cannot guarantee 100% private-data removal**—instead, `azsdk` applies a centralized, best-effort regex sanitizer (`SkillTelemetrySanitizer`) to every allowlisted `string` and `string[]` element before serializing `skill_result` JSON.

**Fail-closed behavior:** Before sanitization, `azsdk` rejects any attribute whose input exceeds the configured maximum length, then runs each regex with a bounded `matchTimeout`. If regex matching times out or sanitizer execution throws, it drops that attribute rather than uploading the raw value. For path fields, absolute values are rejected. If private-repository detection is unavailable (no remote, detached worktree, lookup error, or repository name cannot be determined), `azsdk` treats the repository as private and redacts the repo-relative path. A repo-relative path may be preserved only when its repository is determined to be public.

**Rule order and false-positive guards:** After the input-size check, `azsdk` applies rules in this order: secrets/tokens, URLs, email addresses, Azure IDs, IP addresses, paths, and `@alias` handles. It then strips HTML tags, normalizes whitespace, and truncates the final sanitized string to 500 characters last. The sanitizer inventory table below lists categories, not processing order. The IP rule excludes four-part version-like values only when the schema declares a version format; otherwise, a four-part dotted value is treated as IPv4. The `@alias` rule preserves known npm/TypeSpec/framework scopes and decorators (for example `@azure`, `@azure-rest`, `@typespec`, `@microsoft`, `@doc`, `@route`, and `@armResourceOperations`).

Drawing on `TelemetryPathSanitizer` in `azsdk-cli`, the 140+ default recording rules in [tools/test-proxy](https://github.com/Azure/azure-sdk-tools/blob/main/tools/test-proxy/Azure.Sdk.Tools.TestProxy/Common/SanitizerDictionary.cs) (`SharedRegexes` / `UriSubscriptionIdSanitizer`), [azure-core-test](https://github.com/Azure/azure-sdk-for-java/tree/main/sdk/core/azure-core-test) (`TestProxyUtils` / `RecordingRedactor`), and [microsoft/azure-skills](https://github.com/microsoft/GitHub-Copilot-for-Azure/blob/main/scripts/src/dashboard/sanitize.ts) (`sanitize.ts`), `SkillTelemetrySanitizer` covers **eight high-precision string rules**:

| Category | Pattern / Detection (Regex & Token Rules) | Replacement | Precedent & False-Positive Guardrail |
| --- | --- | --- | --- |
| **1. Absolute, user & private `-pr` repo paths** | Windows drive (`C:\...`), UNC (`\\...`), Unix root (`/Users/...`, `/home/...`), tilde (`~/...`); plus repo-relative paths (`specification/...`, `sdk/...`) when `GitHelper.GetRepoNameAsync` detects a `*-pr` remote (e.g., `azure-rest-api-specs-pr`) or a `*-pr/` path segment. If detection fails, the repository is assumed private | `[PATH REDACTED]` *(keeps confirmed public repo-relative paths; redacts private or unknown-repository paths to `[PRIVATE_PATH REDACTED]`)* | Reuses `TelemetryPathSanitizer` + `GitHelper.GetRepoNameAsync`: **public repo** paths (`specification/contoso/...`) stay intact, while private or indeterminate repositories redact unreleased service/RP names locally before upload |
| **2. HTTP / HTTPS URLs** | `https?://[^\s"'<>]+` | `[URL REDACTED]` | Baseline requirement + `TestProxyUtils.URL_REGEX` / `AZSDK4001`; prevents leaking internal hosts, query tokens, or private repo URLs |
| **3. Email addresses** | `[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}` | `[EMAIL REDACTED]` | Baseline requirement; catches `@microsoft.com` aliases and external emails *(runs before `@alias` rule)* |
| **4. IP addresses** | Valid IPv4 (`0–255` octets) and IPv6 literals | `[IP REDACTED]` | Baseline requirement + `AZSDK3012` (`ClientIp`); a four-part dotted value declared as a version format is excluded from IPv4 matching, while four-part values without that declaration are treated as IPv4 |
| **5. GitHub `@alias` mentions** | Standalone `@<handle>` tokens (`1–39` alphanumeric/hyphen chars) | `[ALIAS REDACTED]` | Baseline requirement; allowlists npm/TypeSpec scopes and known decorators (for example `@azure`, `@azure-rest`, `@typespec`, `@microsoft`, `@doc`, `@route`, `@armResourceOperations`) so source syntax stays intact |
| **6. Secrets, API keys & tokens** | Key-value credentials (`SharedAccessKey=`, `AccountKey=`, `AccessKey=`, `Password=`, `User ID=`, plus generic `*secret\|password\|token\|key\|credential\|apikey*` with `=` or `:`), SAS (`sig=` / `sv=`), Bearer/JWT (`eyJ...`), API key prefixes (`gh[pousr]_...`, `github_pat_...`, `sk-...`, `AKIA...`), XML `<PrimaryKey>`/`<SecondaryKey>`/`<UserDelegationKey>`, PEM `-----BEGIN ... PRIVATE KEY-----` | `[SECRET REDACTED]` | Distilled from `test-proxy` (`AZSDK1000–1008`, `AZSDK3001–3011`), `azure-core-test`, and `azure-skills` (`sanitize.ts`) to prevent CredScan alerts |
| **7. Azure subscription, tenant & identity IDs** | `/subscriptions/<guid>`, `/tenants/<guid>`, `common/userrealm/<realm>`, `/identities/<id>`, and `subscription_id`/`tenant_id`/`client_id` assignments | `[ID REDACTED]` | Distilled from `test-proxy` (`UriSubscriptionIdSanitizer`, `AZSDK1005–1006`, `AZSDK3000`); scoped to ARM/identity prefixes so unrelated GUIDs are not mangled |
| **8. HTML stripping & max length cap** | Strip `<...>` HTML tags, collapse whitespace, and truncate strings exceeding **500 characters** (`...`) | Stripped / truncated to `500` chars | Borrowed from `azure-skills` (`sanitize.ts` `stripHtml` + `truncate`); bounds field sizes and prevents accidental prompt, log, or code dumps |

*Scope boundary vs. Test Proxy:* HTTP-only header/multipart rules (`AZSDK2001–2031` `HeaderRegexSanitizer`, `OAuthResponseSanitizer`, `ContentDispositionFilePathSanitizer`) do not apply to skill JSON, and broad JSON-key redactors like `$..id` or `$..name` (`AZSDK3400–3498` `BodyKeySanitizer`) are unnecessary because `skill-schemas.yaml` already allowlists exact attribute keys.

**Implementation test requirements:** The implementation PR must include a positive/negative sanitizer corpus and tests for:

- Fail-closed behavior for regex timeout and sanitizer exceptions.
- Unknown, public, and private repository detection, including no remote and detached or error states.
- Rule order and rejection of over-limit input before regex processing, especially secrets near the 500-character output boundary.
- Path false positives and false negatives for Windows, UNC, Unix, tilde, and private `*-pr` repo-relative paths.
- TypeSpec decorators and package scopes that must remain unchanged under `@alias` handling.
- Four-part dotted version values declared as versions, versus an IPv4 address.
- Nested object and array values, undeclared keys, and sanitizer removal of only the offending approved leaf.

## End-to-End Example

**Scenario:** Haoling owns `azure-typespec-author`. A developer in VS Code asks Copilot: *"Add a `sku` property to `Contoso/main.tsp`"*. Copilot loads the skill, edits `main.tsp`, and validates TypeSpec. Here is how **`skill_invocation` (existing)** and **`skill_result` (new)** flow side-by-side:

#### 1. Skill starts — `skill_invocation` (Steps 1 → 2a → 3, existing)

Loading `azure-typespec-author` triggers the `PostToolUse` Agent Hook (`azsdk_tool_telemetry.ps1`). **Copilot passes this local Agent Hook input payload to the script (used locally and discarded—never uploaded to App Insights)**:

```json
{
  "session_id": "deeeae9e-e628-438d-9fe3-38c9941818f6",
  "tool_use_id": "call_abc123_vscode-1730530000",
  "tool_name": "skill",
  "tool_input": { "skill": "azure-typespec-author" }
}
```

The hook reads `vscode`, `session_id`, and `skill`, starts `azsdk` in the background, and exits immediately:

```bash
azsdk ingest-telemetry \
  --client-type vscode \
  --event-type skill_invocation \
  --session-id deeeae9e-e628-438d-9fe3-38c9941818f6 \
  --skill-name azure-typespec-author
```

#### 2. Skill finishes — `skill_result` (Steps 2b → 3, new & opt-in)

After validation passes, the skill strips the local machine root and submits `skill_name`, `spec_path`, and `skill_result` to the local publisher. Its `PostToolUse` hook adds `origin` from that call's context and atomically publishes the following file as `<git-dir>/.telemetry/azsdk-skill-telemetry/azure-typespec-author.38498015-0233-48a5-b672-14d6b3f94174.ready.json`:

```json
{
  "skill_name": "azure-typespec-author",
  "origin": {
    "session_id": "deeeae9e-e628-438d-9fe3-38c9941818f6",
    "client_type": "vscode"
  },
  "spec_path": [
    "specification/contoso/resource-manager/Microsoft.Contoso"
  ],
  "skill_result": {
    "updated_file_count": 2,
    "updated_files": [
      { "path": "specification/contoso/resource-manager/Microsoft.Contoso/main.tsp", "added_line_count": 4 },
      { "path": "specification/contoso/resource-manager/Microsoft.Contoso/models.tsp", "added_line_count": 8 }
    ]
  }
}
```

The hook claims the file and starts `azsdk` in the background. It does not pass its own client or session flags:

```bash
azsdk ingest-telemetry \
  --event-type skill_result \
  --event-file "<git-dir>/.telemetry/azsdk-skill-telemetry/azure-typespec-author.38498015-0233-48a5-b672-14d6b3f94174.processing"
```

#### 3. `azsdk` validates against `skill-schemas.yaml`, sanitizes strings & uploads to App Insights `dependencies` (Step 4, shared)

For `skill_result`, `azsdk` uses the stored origin, validates `spec_path`, `updated_file_count`, and each `updated_files` entry against `eng/common/telemetry/skill-schemas.yaml`, and sanitizes strings before upload. For a public repo, valid repo-relative paths pass through. An extra `diff` key in a file entry is stripped, and an `added_line_count` supplied as `"4"` would be stripped rather than converted. `azsdk` uploads to `dependencies` and deletes `.processing`. Both event shapes are shown below:

| `dependencies` column | Row 1: `skill_invocation` (existing) | Row 2: `skill_result` (new — Hybrid) |
| --- | --- | --- |
| `timestamp` / `duration` / `success` | Current UTC / `~0.7` ms / `true` | Current UTC / `~0.7` ms / `true` |
| `name` | `skill_invocation` | `skill_result` |
| `customDimensions` *(JSON column)* | 6 shared keys (`EventId`, `ClientName`, `SessionId`, `DevDeviceId`, `Version`, `SkillName`) | **Same 6 shared keys** + common `"spec_path"` + `"azure-typespec-author": "<skill_result JSON>"` |

`customDimensions` values *(note: `azsdk` also sets `MacAddressHash`, plus `IsDebugEnvironment = "true"` in `#if DEBUG`)*:

- **Row 1 (`skill_invocation`)**:

```json
{
  "EventId": "2118f31e-db83-4cf0-9672-60326e3242af",
  "ClientName": "vscode",
  "SessionId": "deeeae9e-e628-438d-9fe3-38c9941818f6",
  "DevDeviceId": "9f7d7be7-0b94-4a3c-99ea-6f54921588fa",
  "Version": "0.6.59.0",
  "SkillName": "azure-typespec-author"
}
```

- **Row 2 (`skill_result`)**:

```json
{
  "EventId": "9c6a41b0-7d12-4c9e-a512-8b3d1e04f291",
  "ClientName": "vscode",
  "SessionId": "deeeae9e-e628-438d-9fe3-38c9941818f6",
  "DevDeviceId": "9f7d7be7-0b94-4a3c-99ea-6f54921588fa",
  "Version": "0.6.59.0",
  "SkillName": "azure-typespec-author",
  "spec_path": "[\"specification/contoso/resource-manager/Microsoft.Contoso\"]",
  "azure-typespec-author": "{\"updated_file_count\":2,\"updated_files\":[{\"path\":\"specification/contoso/resource-manager/Microsoft.Contoso/main.tsp\",\"added_line_count\":4},{\"path\":\"specification/contoso/resource-manager/Microsoft.Contoso/models.tsp\",\"added_line_count\":8}]}"
}
```

#### 4. DataX syncs to Kusto for Power BI (Steps 5–6, shared)

[DataX Data Handling](https://dev.azure.com/devdiv/0bdbc590-a062-4c3f-b0f6-9383f67865ee/_wiki/wikis/0697b06a-8006-47d8-a46e-f413db3b3c3f?pagePath=%2FTelemetry%20%26%20Data%2FHow%20to%20use%20the%20data%20platform%2Fdata_handling) checks the [GDPR Catalog](https://gdpr.datasmart.ms/?q=ProductCode%20%3D%20%27ai.azsdktmcpdependencies%27%20AND%20EntityName%20%3D%20%27skill_invocation%27) before copying rows to Kusto. **EngSys (`azsdkexp`) registers `skill_result` + shared/common keys (`spec_path`, etc.) once, and classifies one `PropertyName = azure-typespec-author` row for the skill's custom JSON** (no DataX portal work needed from the skill owner):

| `EntityName` | `PropertyName` | `SampleValue` (in `gdpr.datasmart.ms`) | `DataClassification` | `OwnerAlias` |
| --- | --- | --- | --- | --- |
| `skill_invocation` *(existing)* | `(blank)` *(event row)* + 6 shared keys | `"vscode"`, `"azure-typespec-author"`, ... | `System Metadata` (`Complete = True`) | `azsdkexp` |
| `skill_result` *(new — shared & common)* | `(blank)` + 6 shared keys + controlled common keys (`spec_path`, ...) | `"vscode"`, `["specification/contoso/..."]`, ... | `System Metadata` (`Complete = True`, once by EngSys) | `azsdkexp` |
| `skill_result` *(new — skill JSON)* | `azure-typespec-author` | Serialized `updated_file_count` and `updated_files` JSON shown above | Classified by EngSys per [GDPR guide](https://dev.azure.com/devdiv/DevDiv/_wiki/wikis/DevDiv.wiki/226/Telemetry-Catalog-How-should-I-classify-my-telemetry-point-%28GDPR-Classification%29) (`Complete = True`) | `azsdkexp` |

Once classified, DataX copies the row into Kusto (`RawEventsDependencies`), where the [Azure SDK Power BI dashboard](https://msit.powerbi.com/groups/01cceac6-7b9c-4346-ad3c-efd317c2607e/orgapps/42ba6108-b0d0-405e-b977-8100c10e3b33/report/13f15157-06c5-45f1-9043-94bc8133633a/ReportPage1?experience=power-bi) reads `skill_result` alongside `skill_invocation`.

## Work on Framework

The framework and rollout need these six work items. Onboarding a skill still requires a schema review and DataX registration for its JSON property.

1. **Central OpenTelemetry schema allowlist (`eng/common/telemetry/skill-schemas.yaml` + `.github/CODEOWNERS`)**:
   - Create `eng/common/telemetry/skill-schemas.yaml` (in OpenTelemetry Semantic Conventions Weaver format) gated in `.github/CODEOWNERS` by designated Azure SDK EngSys privacy reviewers (initially `@catalinaperalta` and `@praveenkuttappan`, transitionable to a dedicated team later) and synced to downstream repos via `sync-eng-common`. Add required PR checks for group classifications and both named approvals when the common group changes, enforced by branch protection.
2. **Local publish tool and shared `PostToolUse` hook (`azsdk_tool_telemetry.ps1` + `eng/common` sync)**:
   - Verify that supported clients expose the successful publish call's payload and origin metadata to the hook. Bind origin, atomically publish and claim per-result files, and run `azsdk ingest-telemetry --event-type skill_result --event-file` in the background (purging queued files if `AZSDKTOOLS_COLLECT_TELEMETRY=false`). Do not capture publish arguments or payload in generic command telemetry.
   - Detect `copilot-app` separately from `copilot-cli` (via `COPILOT_MCP_CIMD_CLIENT_ID_URL`), and scope `skill_invocation` to 1st-party repo/plugin skills.
3. **`azsdk` CLI ingestion & string sanitizer (`tools/azsdk-cli`)**:
   - Add `--event-type skill_result --event-file <path>`: read the stored origin, validate common and skill-specific attributes against the cached `main` schema, sanitize approved strings, export separately mapped higher-classification fields as their own properties rather than inside the skill JSON, write the hybrid `skill_result` event, and delete `.processing` *(see* [*Appendix — Required Code Changes*](#required-code-changes-in-azure-sdk-tools)*)*.
4. **DataX GDPR Catalog classification (`gdpr.datasmart.ms`)**:
   - EngSys registers `EntityName = skill_result` (`(blank)` event row), the 6 core keys, and controlled common keys (`spec_path`, `operation_status`, `language`, etc.) once as `System Metadata` (`Complete = True`, `OwnerAlias = azsdkexp`), classifies each approved `<skill_name>` JSON property in `gdpr.datasmart.ms` when onboarding a skill, and registers a separate Catalog row for each approved higher-classification `<skill_name>.<field>` property.
5. **Power BI Shared Semantic Model (`azure-sdk/internal/bi-reports` — requires support from Redmond team members with Kusto access)**:
   - **Why**: Querying Kusto directly in Power BI Desktop requires `DevDiv Data Readers` access, which many skill owners do not have.
   - **Change**: Add a fixed-schema `SkillMetrics` table to the Import-mode `AzSdk Skills - Overview` shared semantic model in [azure-sdk/internal/bi-reports](https://dev.azure.com/azure-sdk/internal/_git/bi-reports). The Kusto import expands top-level numeric values from each classified per-skill JSON object into rows with `EventId`, `SkillName`, `MetricName`, and `NumericValue`. For example, the event above produces one row with `MetricName = updated_file_count` and `NumericValue = 2`. Relate metrics to the result event by `EventId` for event-level filters.
   - **Benefit**: After schema approval and DataX classification, new top-level numeric metrics arrive as rows on [scheduled refresh](https://learn.microsoft.com/en-us/power-bi/connect-data/refresh-data), not as new model columns. Report authors with Build permission can chart them without direct Kusto access or a model schema change. Nested fields such as `updated_files` remain queryable in Kusto but are not imported into `SkillMetrics` initially.
6. **External plugin data-collection documentation**:
   - Before enabling telemetry for external plugin users, update [`tools/azsdk-cli/README.md`](../../README.md) with a concise account of what skill telemetry collects and does not collect, plus the `AZSDKTOOLS_COLLECT_TELEMETRY=false` opt-out. Keep the detailed CLI configuration documentation in the CLI README, but do not rely on it as the only disclosure because plugin users may not read it.

## Alternatives Considered

### Local Queue + Shared Hook vs. Per-Skill Custom Hook

| Dimension | Chosen: local `.ready.json` + shared hook/CLI | Alternative: custom post-hook per skill + direct send |
| --- | --- | --- |
| Skill types | Works for both pure-prompt and script-backed skills | Works for scripted skills; awkward for prompt-only skills |
| Separation of duties | Skill submits data & owns privacy; framework owns queue, origin, opt-out, and upload | Every skill duplicates opt-out, client detection, and App Insights upload |
| User-turn latency | Local publication; non-blocking background upload | Network calls inside skill execution can slow or fail the skill |

## Open Questions

- [ ] **Third-party telemetry and disclosure (Phase 1 decision needed; Phase 2 follow-up)**: The current proposal collects telemetry from external plugin users unless they opt out with `AZSDKTOOLS_COLLECT_TELEMETRY=false`; the framework does not distinguish internal from external users. This is not yet a policy decision. Ask Lori or her privacy champion and the privacy team whether this approach is acceptable, including what disclosure is required. Before external rollout, document what is collected, what is not collected, and how to opt out in the externally distributed plugin README (`tools/azsdk-cli/README.md`), not only the CLI README. Track the Phase 2 decision on third-party collection and opt-out in [issue #18039](https://github.com/Azure/azure-sdk-tools/issues/18039), including the outcome of that consultation.
- [ ] **Security/privacy review of existing telemetry**: MCP telemetry has had privacy review; `skill_invocation` has not. Confirm with the privacy team whether the production telemetry framework requires a security/privacy review before `skill_result` is enabled.
- [ ] **Read-only skills without `azsdk` installed**: Is silently skipping telemetry when `azsdk` is absent acceptable for prompt-only skills like `azure-typespec-assessment`?

## References

- **Requirements & Source Code**:
  - [Issue #17228 — TypeSpec Authoring & Assessment Skill Telemetry Requirements](https://github.com/Azure/azure-sdk-tools/issues/17228)
  - [eng/common/scripts/azsdk_tool_telemetry.ps1](https://github.com/Azure/azure-sdk-tools/blob/main/eng/common/scripts/azsdk_tool_telemetry.ps1) & [eng/common/scripts/azsdk_prompt_telemetry.ps1](https://github.com/Azure/azure-sdk-tools/blob/main/eng/common/scripts/azsdk_prompt_telemetry.ps1)
  - [tools/azsdk-cli/Azure.Sdk.Tools.Cli/Telemetry](https://github.com/Azure/azure-sdk-tools/tree/main/tools/azsdk-cli/Azure.Sdk.Tools.Cli/Telemetry), [TelemetryIngestionTool.cs](https://github.com/Azure/azure-sdk-tools/blob/main/tools/azsdk-cli/Azure.Sdk.Tools.Cli/Tools/Core/TelemetryIngestionTool.cs), & [Data Collection Notice](https://github.com/Azure/azure-sdk-tools/blob/main/tools/azsdk-cli/README.md#data-collection)
  - [Test Proxy Default Sanitizers — SanitizerDictionary.cs](https://github.com/Azure/azure-sdk-tools/blob/main/tools/test-proxy/Azure.Sdk.Tools.TestProxy/Common/SanitizerDictionary.cs), [SharedRegexes.cs](https://github.com/Azure/azure-sdk-tools/blob/main/tools/test-proxy/Azure.Sdk.Tools.TestProxy/Common/SharedRegexes.cs), & [Java azure-core-test Sanitizers](https://github.com/Azure/azure-sdk-for-java/tree/main/sdk/core/azure-core-test)
  - [Azure Skills Plugin Telemetry & Sanitizer — microsoft/azure-skills](https://github.com/microsoft/azure-skills#telemetry) & [sanitize.ts](https://github.com/microsoft/GitHub-Copilot-for-Azure/blob/main/scripts/src/dashboard/sanitize.ts)
- **DataX, GDPR Classification & Kusto Access**:
  - [DevDiv Wiki — DataX Data Handling](https://dev.azure.com/devdiv/0bdbc590-a062-4c3f-b0f6-9383f67865ee/_wiki/wikis/0697b06a-8006-47d8-a46e-f413db3b3c3f?pagePath=%2FTelemetry%20%26%20Data%2FHow%20to%20use%20the%20data%20platform%2Fdata_handling) *(GDPR Catalog rules, retention/hashing/dropping, and `Unclassified` quarantine)*
  - [DevDiv Wiki — Telemetry Catalog Overview](https://dev.azure.com/devdiv/DevDiv/_wiki/wikis/DevDiv.wiki/225/Telemetry-Catalog)
  - [DevDiv Wiki — How to Classify Telemetry Points](https://dev.azure.com/devdiv/DevDiv/_wiki/wikis/DevDiv.wiki/226/Telemetry-Catalog-How-should-I-classify-my-telemetry-point-%28GDPR-Classification%29)
  - [DevDiv Wiki — How to Remediate Telemetry & Privacy Bugs](https://devdiv.visualstudio.com/DevDiv/_wiki/wikis/DevDiv.wiki/24696/Telemetry-Catalog-How-do-I-remediate-telemetry-bugs-)
  - [Eng.ms — Azure Developer Experience Telemetry Data Processing](https://eng.ms/docs/products/azure-developer-experience/telemetry/telemetry-data-processing)
  - [CoreIdentity — DevDiv Data Readers Entitlement](https://coreidentity.microsoft.com/manage/Entitlement/entitlement/devdivdatare-gaqs) & [aka.ms/accessdevdivdata](https://aka.ms/accessdevdivdata)
- **Live Portals & BI Repository**:
  - [GDPR Catalog — skill_invocation](https://gdpr.datasmart.ms/?q=ProductCode%20%3D%20%27ai.azsdktmcpdependencies%27%20AND%20EntityName%20%3D%20%27skill_invocation%27) & [5 Core azsdk Events](https://gdpr.datasmart.ms/?q=ProductCode%20%3D%20%27ai.azsdktmcpdependencies%27%20AND%20EntityName%20IN%20%28%27skill_invocation%27%2C%20%27SkillReferenced%27%2C%20%27ToolExecuted%27%2C%20%27CommandExecuted%27%2C%20%27user_prompt%27%29)
  - [GDPR Catalog — All ai.azsdktmcpdependencies Entries](https://gdpr.datasmart.ms/?q=ProductCode%20%3D%20%27ai.azsdktmcpdependencies%27) & [All ai.azsdktmcptraces Entries](https://gdpr.datasmart.ms/?q=ProductCode%20%3D%20%27ai.azsdktmcptraces%27)
  - [Azure SDK BI Reports Repository — azure-sdk/internal/bi-reports](https://dev.azure.com/azure-sdk/internal/_git/bi-reports)
  - [Azure SDK Power BI Org App — Skills Overview Dashboard](https://msit.powerbi.com/groups/01cceac6-7b9c-4346-ad3c-efd317c2607e/orgapps/42ba6108-b0d0-405e-b977-8100c10e3b33/report/13f15157-06c5-45f1-9043-94bc8133633a/ReportPage1?experience=power-bi)

## Appendix

### DataX Mapping Options: Chosen Hybrid (Option 1) vs. Option 2

**Option 1 (Chosen — Hybrid)** is shown in the [End-to-End Example](#end-to-end-example) (`EntityName = skill_result`, applicable common properties in the event + per-skill `PropertyName = azure-typespec-author`).

**Option 2 (Alternative)** uses the same `.ready.json` file, but `azsdk` sets `dependencies.name = "skill_result.azure-typespec-author"` and promotes each top-level skill-specific key to a separate `customDimensions` property (registered separately per skill in `gdpr.datasmart.ms`). A nested value stays serialized under its promoted key; its children are not classified individually. For a result containing only the count:

```json
{
  "EventId": "8b2d5a01-9d8c-44c0-933d-62a5086a38d4",
  "ClientName": "vscode",
  "SessionId": "deeeae9e-e628-438d-9fe3-38c9941818f6",
  "DevDeviceId": "a1b2c3d4...",
  "Version": "1.0.0-dev...",
  "SkillName": "azure-typespec-author",
  "spec_path": "[\"specification/contoso/resource-manager/Microsoft.Contoso\"]",
  "updated_file_count": "2"
}
```

| Option | Pros | Cons |
| --- | --- | --- |
| **Option 1** *(Chosen — Hybrid: controlled common fields + 1 JSON blob per skill)* | Applicable common fields are sent together as top-level properties on each `skill_result` event and classified **once**, plus **1 GDPR Catalog row** per skill for its JSON object; adding fields covered by the existing classification needs no new Catalog row. | The JSON shares one classification; an approved field that would raise it needs a separate property and Catalog row. New fields require schema review and runtime validation; DataX cannot quarantine individual keys inside the JSON. |
| **Option 2** *(Alternative — 1 property per field)* | Can set **different GDPR classifications / security levels per field** (e.g., `System Metadata` on one field, `EUPI` hashing or `InternalOnly = True` on another—likely not needed today), and DataX automatically holds unregistered new fields in `Unclassified`. | High Catalog overhead (**`7 + N` rows** per skill, repeating shared keys per skill) and a **~24h wait** every time a new field is added. |

### DataX GDPR Governance and Opt-Out

1. **Whole-property handling in DataX**: DataX itself does not scrub substrings inside custom `skill_result` values—it applies GDPR rules to **each registered `PropertyName`** as a whole (`System Metadata` / `Support Data` = kept as-is; `EUPI` = SHA256-hashes the entire string, breaking `parse_json()`; `Customer Content` / `EUII` = dropped). Substring redaction happens locally in `azsdk` via `SkillTelemetrySanitizer` before upload.
2. **Central OpenTelemetry schema & privacy gate**: All opt-in skill attributes are allowlisted in `eng/common/telemetry/skill-schemas.yaml` (in OpenTelemetry Semantic Conventions format, gated in `CODEOWNERS` by designated Azure SDK EngSys privacy reviewers, synced via `eng/common`, and enforced at runtime against `main` before upload—no `azsdk` CLI rebuild needed per skill).
3. **Per-skill isolation & private `-pr` repo path sanitization**: Under Option 1 (`EntityName = skill_result`, `PropertyName = <skill_name>`), each skill has its own `PropertyName` row classified by EngSys in `gdpr.datasmart.ms`—preventing key collisions across skills and isolating any emergency suppression to that skill alone. `SkillTelemetrySanitizer` redacts absolute paths and private `*-pr` repo-relative paths locally before upload. If repository detection fails or no remote is available, it must treat the repository as private and redact the path rather than uploading a potentially private value. For a confirmed public repository, relative paths can remain unchanged. This per-value redaction is the chosen alternative to classifying every path event as `InternalOnly` or hashing all paths; skill owners cannot opt out of this central handling.
4. **Opt-out**: `AZSDKTOOLS_COLLECT_TELEMETRY=false` skips collection in the skill, deletes queued `.ready.json` files in the hook, and disables `azsdk` export.

### Required Code Changes in `azure-sdk-tools`

No changes are needed in [TelemetryRegistration.cs](https://github.com/Azure/azure-sdk-tools/blob/main/tools/azsdk-cli/Azure.Sdk.Tools.Cli/Telemetry/TelemetryRegistration.cs), `Azure.Monitor.OpenTelemetry.Exporter`, or the DataX sync pipeline:

| File(s) | Today | Change |
| --- | --- | --- |
| `eng/common/telemetry/skill-schemas.yaml` & [.github/CODEOWNERS](https://github.com/Azure/azure-sdk-tools/blob/main/.github/CODEOWNERS) | No central skill telemetry allowlist | Add OpenTelemetry Semantic Conventions registry `eng/common/telemetry/skill-schemas.yaml` (`groups` → `id: azsdk.skill_result.<skill_name>`, `annotations.data_classification`, and typed `attributes`), owned in `CODEOWNERS` by Azure SDK EngSys privacy reviewers (`@catalinaperalta @praveenkuttappan`, movable to a dedicated team later) and synced via `sync-eng-common` |
| [eng/common/scripts/azsdk_tool_telemetry.ps1](https://github.com/Azure/azure-sdk-tools/blob/main/eng/common/scripts/azsdk_tool_telemetry.ps1) | Logs `skill_invocation` for any skill name; labels both Copilot App and CLI as `copilot-cli`; exits early on `run_in_terminal`, `apply_patch`, and `azure-sdk-mcp` | Handle the local publisher before the early return. Bind originating client and session, publish and claim per-result files atomically (with a reentrancy guard), spawn ingestion without session/client overrides, and purge on opt-out. Detect `copilot-app` via `COPILOT_MCP_CIMD_CLIENT_ID_URL` (`*/copilot/desktop/*`) and scope `skill_invocation` to 1st-party repo/plugin skills. |
| `SkillTelemetrySanitizer.cs`, [TelemetryIngestionTool.cs](https://github.com/Azure/azure-sdk-tools/blob/main/tools/azsdk-cli/Azure.Sdk.Tools.Cli/Tools/Core/TelemetryIngestionTool.cs), [TelemetryConstants.cs](https://github.com/Azure/azure-sdk-tools/blob/main/tools/azsdk-cli/Azure.Sdk.Tools.Cli/Telemetry/TelemetryConstants.cs), & [TelemetryProcessor.cs](https://github.com/Azure/azure-sdk-tools/blob/main/tools/azsdk-cli/Azure.Sdk.Tools.Cli/Telemetry/TelemetryProcessor.cs) | Supports `--event-type skill_invocation` and `user_prompt`; `TelemetryProcessor` only runs `TelemetryPathSanitizer` on outer string tags | Add `--event-type skill_result --event-file <path>`, fetch/cache `eng/common/telemetry/skill-schemas.yaml` from `main` and parse via `YamlDotNet` to validate `skill_name` and filter `skill_result` attributes/types, run `SkillTelemetrySanitizer` (reusing [TelemetryPathSanitizer.cs](https://github.com/Azure/azure-sdk-tools/blob/main/tools/azsdk-cli/Azure.Sdk.Tools.Cli/Telemetry/TelemetryPathSanitizer.cs) + [GitHelper.cs](https://github.com/Azure/azure-sdk-tools/blob/main/tools/azsdk-cli/Azure.Sdk.Tools.Cli/Helpers/GitHelper.cs) with private-on-indeterminate behavior, bounded regexes, fail-closed handling, relative-path and version-format annotations, compiled regexes for URLs, emails, IPs, `@alias`, secrets/API keys, Azure IDs, and HTML stripping + 500-character final truncation) on `string` / `string[]` elements before serializing `customDimensions["<skill_name>"]`, and delete `.processing`; include positive/negative sanitizer tests in the implementation PR |
| [MCPToolBase.cs](https://github.com/Azure/azure-sdk-tools/blob/main/tools/azsdk-cli/Azure.Sdk.Tools.Cli/Tools/Core/MCPToolBase.cs) & [TelemetryIngestionResponse.cs](https://github.com/Azure/azure-sdk-tools/blob/main/tools/azsdk-cli/Azure.Sdk.Tools.Cli/Models/Responses/TelemetryIngestionResponse.cs) | Logs CLI `CommandArgs` and serialized `CommandResponse` on `CommandExecuted` | Keep `TelemetryIngestionResponse` summary-only so `CommandExecuted` never duplicates `--event-file` contents |

### How Data Is Viewed (Without vs. With Power BI Updates)

Power BI reports live in [azure-sdk/internal/bi-reports](https://dev.azure.com/azure-sdk/internal/_git/bi-reports) and publish to the [Azure SDK Org App](https://msit.powerbi.com/groups/01cceac6-7b9c-4346-ad3c-efd317c2607e/orgapps/42ba6108-b0d0-405e-b977-8100c10e3b33/report/13f15157-06c5-45f1-9043-94bc8133633a/ReportPage1?experience=power-bi) (`Azure Dev Tools` workspace):

- **Local debug runs**: `#if DEBUG` uploads go to `AzSdkToolsMcpAppInsights` (excluded from DataX/Power BI). Verify directly in Azure Portal (`AzSdkToolsMcpAppInsights` → Logs → `dependencies`).
- **Before Power BI updates**: Existing pages filter `name == 'skill_invocation'`, so `skill_result` rows can only be queried via KQL in Kusto (requires `DevDiv Data Readers`).
- **After Power BI updates**: Org App users can view published charts without Kusto permissions. Report authors with Build permission on `AzSdk Skills - Overview` can build visuals using the `SkillMetrics` table.

