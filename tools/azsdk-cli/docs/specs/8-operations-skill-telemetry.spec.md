<!-- cspell:words accessdevdivdata ADX allowlist allowlisted AppInsights azsdk azsdkexp AZSDKTOOLS AzSdkToolsMcp AzSdkToolsMcpAppInsights azsdktmcpdependencies azsdktmcptraces CELA CIMD clientname CODEOWNERS contoso coreidentity CredScan datasmart datax ddazureclients devdeviceid devdiv EUII EUPI eventid FTEs GDPR Haoling haoling IcM IcMs isdebugenvironment KQL Kusto lowercases macaddresshash msit opentelemetry OTLP pbip RawEventsDependencies reentrancy sessionid skillname SkillReferenced startswith testhost todynamic toolargs toolresponse typespec untracked worktree worktrees -->

# Spec: 8-Operations - Common Skill Telemetry

## Table of Contents

- [Terminology](#terminology)
- [Overview and Goals](#overview-and-goals)
- [How It Works](#how-it-works)
- [Roles and Responsibilities: Skill Owner vs. Framework](#roles-and-responsibilities-skill-owner-vs-framework)
- [End-to-End Example](#end-to-end-example)
- [Skill-Owner Onboarding Guide](#skill-owner-onboarding-guide)
- [Alternatives Considered](#alternatives-considered)
- [Open Questions](#open-questions)
- [References](#references)
- [Appendix](#appendix)

## Terminology

Production telemetry flows end-to-end as: **`azsdk` → Application Insights (`dependencies` table) → DataX → Kusto → Power BI**.

- **Application Insights (App Insights)**: Receives raw telemetry from `azsdk`. Production writes to a DataX-owned instance (write-only for our team); local debug builds write to our test instance (`AzSdkToolsMcpAppInsights`, viewable in Azure Portal).
- **The `dependencies` table**: The App Insights table where every `azsdk` event lands (`name`, `duration`, `success`, and `customDimensions`).
- **DataX & GDPR Catalog**: DevDiv's compliance pipeline. DataX pulls events from production App Insights, applies the privacy rules in [GDPR Catalog](https://gdpr.datasmart.ms/?q=ProductCode%20%3D%20%27ai.azsdktmcpdependencies%27) (`gdpr.datasmart.ms`), and syncs approved data to Kusto.
- **Kusto (`RawEventsDependencies`)**: The database queried by Power BI. Classified events land in `RawEventsDependencies` (shown in Power BI); unclassified events stay in `RawEventsDependenciesUnclassified` (hidden from Power BI and dropped after 30 days).

## Overview and Goals

Azure SDK skills include both pure-prompt skills (`SKILL.md` only) and script-backed skills across multiple repositories.

Today, Azure SDK repositories configure `.github/hooks/hooks.json` to run `eng/common/scripts/azsdk_tool_telemetry.ps1` after every Copilot tool call (`PostToolUse`). When Copilot opens a skill, the hook launches `azsdk ingest-telemetry --event-type skill_invocation` in the background. That gives us basic usage counts, but leaves three gaps (such as [#17228](https://github.com/Azure/azure-sdk-tools/issues/17228) for `azure-typespec-author` and `azure-typespec-assessment`):

| Area | What works today (zero skill-owner work) | What is missing today |
| --- | --- | --- |
| **Skill lifecycle** | Logs `skill_invocation` (`SkillName` + timestamp) when `SKILL.md` is loaded | Cannot tell whether the skill finished, succeeded, or failed, or how long it took (`skill_invocation` only records CLI startup `~0.7 ms`) |
| **Client & session** | Records `ClientName` (`vscode` vs. `copilot-cli`), `SessionId`, `Version`, `DevDeviceId`, and `EventId` *(note: `MacAddressHash` is suppressed in DataX after >30 days unclassified)* | Cannot distinguish `copilot-app` from `copilot-cli` (both currently fall back to `copilot-cli`) |
| **Custom skill metrics** | None at the skill level (skills can only log `SkillName`) | Skills cannot report custom results (for example, which TypeSpec `spec_path` directories were edited and how many lines changed, or how many review findings were found) |

### Goals

- Let any Azure SDK skill (prompt-only or script-backed) opt in to custom skill metrics using one fixed outer JSON envelope—with **no per-skill schema files or cross-repo `azsdk` changes**—through the existing `azsdk` → Application Insights → DataX Kusto → Power BI pipeline.
- Keep telemetry **non-blocking and fail-open** through a local untracked file queue so user turns never slow down or fail.
- Keep ownership clean: **Skill Owners** own their custom fields, data privacy, and DataX GDPR classification (`name = "skill_result.<skill>"`), while the **Shared Framework** owns opt-out, local queue delivery, and as-is export of a single `skill_result` JSON string.

### Non-Goals

- **No changes for invocation-only skills**: Skills that only need usage counts keep using `skill_invocation` as-is.
- **No framework sanitization on custom skill fields**: Neither `azsdk` nor DataX scrubs substrings inside `skill_result`. Skill owners must never write prompts, source code, secrets, PII, or local machine paths into `.ready.json`.
- **No replacement of existing MCP/CLI telemetry**: `ToolExecuted`, `CommandExecuted`, and `user_prompt` remain unchanged.

## How It Works

Copilot has **no** separate "skill-finished" hook—only **`PostToolUse`** (`azsdk_tool_telemetry.ps1`), which runs automatically after **every** tool call. That **single hook** sends two events at different tool calls during a skill run (**Blue** = existing today, **Green** = new, **Purple** = shared infrastructure):

- **Event 1 — `skill_invocation` (existing, when `SKILL.md` is loaded)**: When Copilot runs the tool call to load `SKILL.md`, `PostToolUse` fires and runs `azsdk ingest-telemetry --event-type skill_invocation` (even if the MCP server is not running) to count the start.
- **Event 2 — `skill_result.<skill>` (new & opt-in, when `.ready.json` is written)**: Before finishing, an opt-in skill runs a tool (script or file write) to save `<git-dir>/azsdk-skill-telemetry/<skill_name>.ready.json` (**local disk only; zero network calls**). As soon as **that** tool call finishes, the **same `PostToolUse` hook** fires, renames `.ready.json` → `<guid>.processing`, and runs `azsdk ingest-telemetry --event-file`.

![Common skill telemetry architecture and end-to-end flow](8-operations-skill-telemetry-architecture.svg)

Three rules keep local delivery safe and simple:

1. **Clean git worktrees**: Collectors write `<skill_name>.writing` and rename it to `<git-dir>/azsdk-skill-telemetry/<skill_name>.ready.json` (inside `.git/`), so `git status` stays clean and parallel worktrees stay isolated.
2. **Never blocks Copilot**: The hook starts `azsdk` in the background and exits right away without waiting for the upload (or deletes queued files when `AZSDKTOOLS_COLLECT_TELEMETRY=false`), so telemetry never slows down or fails a user turn.
3. **One-shot file lifecycle (`.ready.json` → `<guid>.processing` → deleted)**: The hook renames `.ready.json` → `<guid>.processing` so back-to-back tool calls never pick up the same file twice; `azsdk` generates `EventId` automatically (just like `skill_invocation`) and **deletes** `.processing` as soon as the upload finishes.

## Roles and Responsibilities: Skill Owner vs. Framework

In short: **the framework handles delivery and opt-out; skill owners handle what goes into `skill_result` and its privacy.**

### 1. What the Shared Framework Does (`azsdk` & EngSys)

- **Tracks skill starts automatically**: Logs `skill_invocation` whenever Copilot opens a 1st-party skill—with zero work from skill owners.
- **Picks up and uploads `.ready.json` as-is**: After each tool call, `azsdk_tool_telemetry.ps1` picks up any `*.ready.json` file in `<git-dir>/azsdk-skill-telemetry/`, checks the required outer fields (`skill_name`, `start_time_utc`, `end_time_utc`, `success`), adds shared device/session/`EventId` tags, uploads `skill_result` **as-is** to Application Insights, and deletes the temporary `.processing` file.
- **Does NOT sanitize custom fields**: `azsdk` does not inspect, redact, or modify any values inside `skill_result`.
- **Enforces opt-out & owns shared dashboards**: Skips upload and deletes queued files when `AZSDKTOOLS_COLLECT_TELEMETRY=false`; owns shared events (`skill_invocation`, `ToolExecuted`, `CommandExecuted`, `user_prompt`) and the global Power BI overview page.

### 2. What a Skill Owner Does

- **For most skills (invocation counts only)**: **Do nothing.**
- **For opt-in skills that need custom metrics**:
  1. **Write `.ready.json` and own its data privacy**: Compute your skill's metrics locally and write `<skill_name>.ready.json`. **You are 100% responsible for data privacy** in `skill_result` (never include prompts, source code, secrets, personal info, or local machine paths).
  2. **Register in DataX GDPR Catalog — and keep `.ready.json` aligned with your Catalog entry**: Register `skill_result.<skill_name>` in `gdpr.datasmart.ms` under your `OwnerAlias`, choose its `DataClassification`, and own any privacy or CredScan alerts. **What you write into `.ready.json` (`skill_name` and every field inside `skill_result`) must strictly match the event and `DataClassification` registered in GDPR Catalog**; if future JSON changes introduce a different data classification, update your Catalog entry to match.
  3. **Build custom Power BI visuals (optional)**: Add a skill-specific Power BI view in `bi-reports` if you want charts beyond the global overview.

## End-to-End Example

**Scenario:** Haoling owns the `azure-typespec-author` skill. A developer in VS Code asks Copilot: *"Add a `sku` property to `Contoso/main.tsp`"*. Copilot runs the skill for 15 seconds, edits `main.tsp` (`+12 / -3` lines), validates TypeSpec, and succeeds.

#### 1. Skill starts — Loading `SKILL.md` triggers `PostToolUse` to log `skill_invocation` (Steps 1 → 2a → 3, existing)

When Copilot loads `azure-typespec-author`, that tool call triggers `eng/common/scripts/azsdk_tool_telemetry.ps1` (`PostToolUse`) with this `stdin` JSON:

```json
{
  "sessionId": "deeeae9e-e628-438d-9fe3-38c9941818f6",
  "tool_use_id": "call_abc123_vscode-1730530000",
  "toolName": "skill",
  "toolArgs": { "skill": "azure-typespec-author" }
}
```

The hook starts `azsdk` in the background and exits immediately so Copilot keeps running without waiting:

```bash
azsdk ingest-telemetry \
  --client-type vscode \
  --event-type skill_invocation \
  --session-id deeeae9e-e628-438d-9fe3-38c9941818f6 \
  --skill-name azure-typespec-author
```

*Result so far:* We know `azure-typespec-author` was opened in VS Code, but nothing about its duration or outcome.

#### 2. Skill finishes — Writing `.ready.json` triggers the same `PostToolUse` hook (Steps 2b → 3, new)

After TypeSpec validation passes, the skill's collector computes the diff. Because **Haoling owns data privacy for this skill**, the collector strips the local machine root, writes `azure-typespec-author.writing`, and atomically renames it to `.git/azsdk-skill-telemetry/azure-typespec-author.ready.json` (local disk only—no `event_id` needed, and the skill's job ends here):

```json
{
  "skill_name": "azure-typespec-author",
  "skill_version": "0.1.0",
  "start_time_utc": "2026-11-30T06:59:45Z",
  "end_time_utc": "2026-11-30T07:00:00Z",
  "success": true,
  "skill_result": {
    "spec_path": [
      "specification/contoso/resource-manager/Microsoft.Contoso"
    ],
    "updated_file_count": 1,
    "added_line_count": 12,
    "deleted_line_count": 3
  }
}
```

As soon as that tool call finishes, Copilot automatically fires `PostToolUse` (`azsdk_tool_telemetry.ps1`). The hook immediately renames `azure-typespec-author.ready.json` → `38498015-0233-48a5-b672-14d6b3f94174.processing` (so later hooks will not pick it up twice) and launches `azsdk` in the background:

```bash
azsdk ingest-telemetry \
  --client-type vscode \
  --session-id deeeae9e-e628-438d-9fe3-38c9941818f6 \
  --event-file ".git/azsdk-skill-telemetry/38498015-0233-48a5-b672-14d6b3f94174.processing"
```

#### 3. `azsdk` uploads to Application Insights `dependencies` as-is and deletes `.processing` (Step 4, shared)

`azsdk` checks opt-out, validates the fixed outer envelope (`skill_name`, `start_time_utc`, `end_time_utc`, `success`, size limit, and valid JSON object `skill_result`), generates `EventId` automatically (just like `skill_invocation`), **leaves `skill_result` untouched (no sanitization)**, writes one row to Application Insights `dependencies`, and **deletes** the `.processing` file:

| `dependencies` column / tag | Uploaded value |
| --- | --- |
| `name` | `skill_result.azure-typespec-author` |
| `duration` / `success` | `15000.0` ms (`15 s`) / `true` |
| Common `customDimensions` tags | `EventId = "38498015-..."` *(auto-generated by `azsdk`)*, `ClientName = "vscode"`, `SessionId = "deeeae9e-..."`, `DevDeviceId = "9f7d7be7-..."`, `Version = "0.6.59.0"`, `SkillName = "azure-typespec-author"`, `skill_version = "0.1.0"` |
| `customDimensions.skill_result` | `skill_result` serialized **as-is** into a single JSON string: `{"spec_path":["specification/contoso/resource-manager/Microsoft.Contoso"],"updated_file_count":1,"added_line_count":12,"deleted_line_count":3}` |

#### 4. DataX checks GDPR Catalog, and Power BI queries Kusto (Steps 5–6, shared)

[DataX Data Handling](https://dev.azure.com/devdiv/0bdbc590-a062-4c3f-b0f6-9383f67865ee/_wiki/wikis/0697b06a-8006-47d8-a46e-f413db3b3c3f?pagePath=%2FTelemetry%20%26%20Data%2FHow%20to%20use%20the%20data%20platform%2Fdata_handling) checks the [GDPR Catalog](https://gdpr.datasmart.ms/?q=ProductCode%20%3D%20%27ai.azsdktmcpdependencies%27%20AND%20EntityName%20%3D%20%27skill_invocation%27) before copying rows into Kusto. Haoling registers `skill_result.azure-typespec-author` under `OwnerAlias = haoling` and selects `DataClassification` herself per the [GDPR Classification guide](https://dev.azure.com/devdiv/DevDiv/_wiki/wikis/DevDiv.wiki/226/Telemetry-Catalog-How-should-I-classify-my-telemetry-point-%28GDPR-Classification%29) *(unregistered fields stay in `RawEventsDependenciesUnclassified`, hidden from Power BI)*:

| `EntityName` (`dependencies.name`) | `PropertyName` | `DataClassification` | `OwnerAlias` | Effect in DataX |
| --- | --- | --- | --- | --- |
| `skill_result.azure-typespec-author` | `skill_result` *(+ common tags)* | Chosen by skill owner per [GDPR guide](https://dev.azure.com/devdiv/DevDiv/_wiki/wikis/DevDiv.wiki/226/Telemetry-Catalog-How-should-I-classify-my-telemetry-point-%28GDPR-Classification%29) (`Complete = True`) | `haoling` | Handled per the registered classification and synced to `RawEventsDependencies`; any privacy IcM routes to `haoling` |

Once in Kusto (`ddazureclients` / `AzSdkToolsMcp`, where DataX lowercases `customDimensions` keys), the [Azure SDK Power BI dashboard](https://msit.powerbi.com/groups/01cceac6-7b9c-4346-ad3c-efd317c2607e/orgapps/42ba6108-b0d0-405e-b977-8100c10e3b33/report/13f15157-06c5-45f1-9043-94bc8133633a/ReportPage1?experience=power-bi) unpacks `skill_result` directly with `parse_json()`—with zero `traces` table changes:

```kusto
cluster('ddazureclients').database('AzSdkToolsMcp').RawEventsDependencies
| where name == "skill_result.azure-typespec-author"
    and tostring(customDimensions['clientname']) != "testhost"
    and customDimensions !has "isdebugenvironment"
| extend cd = todynamic(customDimensions)
| extend result = parse_json(tostring(cd.skill_result))
| project timestamp,
          Skill = tostring(cd.skillname),
          Client = tostring(cd.clientname),
          success,
          durationMs = duration,
          SpecPath = result.spec_path,
          UpdatedFiles = toint(result.updated_file_count),
          AddedLines = toint(result.added_line_count),
          DeletedLines = toint(result.deleted_line_count)
```

## Skill-Owner Onboarding Guide

- **Only need invocation counts?** **Do nothing.** `skill_invocation` is already recorded automatically.
- **Need custom skill metrics?** Only **two required steps** (+ one optional Power BI step)—no schema files, event IDs, hooks, or exporter code required:

1. **Write privacy-safe `.ready.json` (and verify in Debug App Insights)**
   - In your collector script or `SKILL.md`, check `AZSDKTOOLS_COLLECT_TELEMETRY != "false"` and atomically write `<git-dir>/azsdk-skill-telemetry/<skill_name>.ready.json` using the fixed `snake_case` outer envelope (`skill_name`, `skill_version`, `start_time_utc`, `end_time_utc`, `success`, and JSON object `skill_result`).
   - **You own data privacy**: every field in `skill_result` must conform to the privacy level you register in DataX GDPR Catalog. Verify locally in `AzSdkToolsMcpAppInsights` → Logs.
2. **Classify in DataX GDPR Catalog (`gdpr.datasmart.ms`) and keep `.ready.json` in sync**
   - After the first production event arrives, open [gdpr.datasmart.ms](https://gdpr.datasmart.ms/?q=ProductCode%20%3D%20%27ai.azsdktmcpdependencies%27), find `skill_result.<skill_name>`, set `OwnerAlias` to your alias/team, **choose `DataClassification` yourself per the** [**GDPR Classification guide**](https://dev.azure.com/devdiv/DevDiv/_wiki/wikis/DevDiv.wiki/226/Telemetry-Catalog-How-should-I-classify-my-telemetry-point-%28GDPR-Classification%29), and set `Complete = True`.
   - Keep `.ready.json` consistent with this registration: adding new subfields with the same classification needs zero Catalog edits, while any field that changes the classification requires updating `gdpr.datasmart.ms`.
3. **(Optional) Add Power BI visuals**
   - Request `DevDiv Data Readers` (Kusto Readers) at [coreidentity.microsoft.com](https://coreidentity.microsoft.com/manage/Entitlement/entitlement/devdivdatare-gaqs) (or [aka.ms/accessdevdivdata](https://aka.ms/accessdevdivdata)), update or add a `.pbip` report in [azure-sdk/internal/bi-reports](https://dev.azure.com/azure-sdk/internal/_git/bi-reports) querying `RawEventsDependencies` (`parse_json(tostring(cd.skill_result))`), and publish to the `Azure Dev Tools` workspace.

## Alternatives Considered

### Local Queue + Shared Hook vs. Per-Skill Custom Hook

| Dimension | Chosen: local `.ready.json` + shared hook/CLI | Alternative: custom post-hook per skill + direct send |
| --- | --- | --- |
| Skill types | Works for both pure-prompt and script-backed skills | Works for scripted skills; awkward for prompt-only skills |
| Separation of duties | Skill owner only writes local JSON & owns privacy; framework handles opt-out, `EventId`, and upload | Every skill duplicates opt-out, client detection, and App Insights upload |
| User-turn latency | Instant local disk write; non-blocking background upload | Network calls inside skill execution can slow or fail the skill |

## Open Questions

- [ ] **3rd-party telemetry**: Should skill telemetry also be collected from external `plugins/azure-sdk-tools` users, or stay limited to Azure SDK repos / internal Microsoft usage?
- [ ] **Custom `skill_result` schema & approval**: Are standard skill PR review + GDPR Catalog registration sufficient, or do opt-in skills need a formal `result.schema.json` approval and runtime validation gate?
- [ ] **Existing `azsdk` CLI privacy review**: Has `azsdk` telemetry completed a formal privacy/CELA review, and do existing GDPR Catalog gaps (such as `macaddresshash` inconsistencies and unclassified `traces` fields) need cleanup?
- [ ] **Updating Power BI without `DevDiv Data Readers` access**: Since refreshing `.pbip` in Power BI Desktop requires Kusto access, how should skill owners without `DevDiv Data Readers` build visuals (EngSys-owned `.pbip` updates vs. a shared Power BI Web dataset)?
- [ ] **Read-only skills without `azsdk` installed**: Is silently skipping telemetry when `azsdk` is absent acceptable for prompt-only skills like `azure-typespec-assessment`?
- [ ] **Private `-pr` spec paths**: Public `specification/...` paths are already allowlisted, but should private `azure-rest-api-specs-pr` paths set `InternalOnly = True` or be hashed before public release?

## References

- **Requirements & Source Code**:
  - [Issue #17228 — TypeSpec Authoring & Assessment Skill Telemetry Requirements](https://github.com/Azure/azure-sdk-tools/issues/17228)
  - [eng/common/scripts/azsdk_tool_telemetry.ps1](https://github.com/Azure/azure-sdk-tools/blob/main/eng/common/scripts/azsdk_tool_telemetry.ps1) & [eng/common/scripts/azsdk_prompt_telemetry.ps1](https://github.com/Azure/azure-sdk-tools/blob/main/eng/common/scripts/azsdk_prompt_telemetry.ps1)
  - [tools/azsdk-cli/Azure.Sdk.Tools.Cli/Telemetry](https://github.com/Azure/azure-sdk-tools/tree/main/tools/azsdk-cli/Azure.Sdk.Tools.Cli/Telemetry), [TelemetryIngestionTool.cs](https://github.com/Azure/azure-sdk-tools/blob/main/tools/azsdk-cli/Azure.Sdk.Tools.Cli/Tools/Core/TelemetryIngestionTool.cs), & [Data Collection Notice](https://github.com/Azure/azure-sdk-tools/blob/main/tools/azsdk-cli/README.md#data-collection)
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

### DataX GDPR Governance and Opt-Out

1. **Whole-field handling in DataX (why clean input matters)**: Neither `azsdk` nor DataX scrubs substrings inside `skill_result`. DataX applies GDPR rules to the **entire field**:
    - `System Metadata` / `Support Data`: kept **as-is** in `RawEventsDependencies` (subject to CredScan audits).
    - `EUPI`: SHA256-hashes the entire string (which would break `parse_json()`).
    - `Customer Content` / `EUII`: drops the entire field.
   Skill owners must therefore keep `skill_result` strictly free of PII, secrets, or user content, and classify it accurately in `gdpr.datasmart.ms`.
2. **Normal skill PR review (no separate schema files)**: Collector scripts and `SKILL.md` changes live inside the skill folder and go through standard repository PR / `CODEOWNERS` review—just like `ToolResponse` on MCP tools, no separate `result.schema.json` or cross-repo `azsdk` sync is needed.
3. **Per-skill isolation (`name = "skill_result.<skill>"`)**: Using a per-skill event name routes any DataX/CredScan IcM directly to `<skill_owner>` and ensures an emergency suppression only disables `skill_result.<that-skill>`, never other skills. Adding new JSON subfields with the same privacy level requires **zero** GDPR Catalog updates.
4. **Opt-out**: Setting `AZSDKTOOLS_COLLECT_TELEMETRY=false` skips collection in the skill, deletes any queued `.ready.json` files in `azsdk_tool_telemetry.ps1`, and disables `azsdk` export.

### Required Code Changes in `azure-sdk-tools`

No changes are needed in [TelemetryRegistration.cs](https://github.com/Azure/azure-sdk-tools/blob/main/tools/azsdk-cli/Azure.Sdk.Tools.Cli/Telemetry/TelemetryRegistration.cs), [TelemetryPathSanitizer.cs](https://github.com/Azure/azure-sdk-tools/blob/main/tools/azsdk-cli/Azure.Sdk.Tools.Cli/Telemetry/TelemetryPathSanitizer.cs), `Azure.Monitor.OpenTelemetry.Exporter`, or the DataX sync pipeline:

| File(s) | Today | Change |
| --- | --- | --- |
| [eng/common/scripts/azsdk_tool_telemetry.ps1](https://github.com/Azure/azure-sdk-tools/blob/main/eng/common/scripts/azsdk_tool_telemetry.ps1) | Logs `skill_invocation` for any skill name; labels both Copilot App and CLI as `copilot-cli`; exits early on `run_in_terminal`, `apply_patch`, and `azure-sdk-mcp` | Sweep `<git-dir>/azsdk-skill-telemetry/*.ready.json` before the early return (with a reentrancy guard), rename to `<guid>.processing`, spawn `azsdk ingest-telemetry --event-file`, detect `copilot-app` via `COPILOT_MCP_CIMD_CLIENT_ID_URL` (`*/copilot/desktop/*`), purge on opt-out, and scope `skill_invocation` to 1st-party repo/plugin skills |
| [TelemetryIngestionTool.cs](https://github.com/Azure/azure-sdk-tools/blob/main/tools/azsdk-cli/Azure.Sdk.Tools.Cli/Tools/Core/TelemetryIngestionTool.cs), [TelemetryConstants.cs](https://github.com/Azure/azure-sdk-tools/blob/main/tools/azsdk-cli/Azure.Sdk.Tools.Cli/Telemetry/TelemetryConstants.cs), & [TelemetryProcessor.cs](https://github.com/Azure/azure-sdk-tools/blob/main/tools/azsdk-cli/Azure.Sdk.Tools.Cli/Telemetry/TelemetryProcessor.cs) | Requires `--event-type` flat flags; `TelemetryProcessor` runs `TelemetryPathSanitizer` on all string tags | Add `--event-file <path>`, validate the fixed `snake_case` outer envelope and repo skill existence, emit `Activity` `name = "skill_result.<skill_name>"` with real duration, `success`, standard auto-generated `EventId`, `SkillName`, `skill_version`, and raw JSON tag `skill_result` (skipping `TelemetryPathSanitizer` on `skill_result`), and delete the `.processing` file after processing |
| [MCPToolBase.cs](https://github.com/Azure/azure-sdk-tools/blob/main/tools/azsdk-cli/Azure.Sdk.Tools.Cli/Tools/Core/MCPToolBase.cs) & [TelemetryIngestionResponse.cs](https://github.com/Azure/azure-sdk-tools/blob/main/tools/azsdk-cli/Azure.Sdk.Tools.Cli/Models/Responses/TelemetryIngestionResponse.cs) | Logs CLI `CommandArgs` and serialized `CommandResponse` on `CommandExecuted` | Keep `TelemetryIngestionResponse` summary-only so `CommandExecuted` never duplicates `--event-file` contents |

### How Data Is Viewed (Without vs. With Power BI Updates)

Power BI reports live as `.pbip` projects in [azure-sdk/internal/bi-reports](https://dev.azure.com/azure-sdk/internal/_git/bi-reports) and publish to the `Azure Dev Tools` workspace / [Azure SDK Org App](https://msit.powerbi.com/groups/01cceac6-7b9c-4346-ad3c-efd317c2607e/orgapps/42ba6108-b0d0-405e-b977-8100c10e3b33/report/13f15157-06c5-45f1-9043-94bc8133633a/ReportPage1?experience=power-bi):

- **Local debug testing (no separate test Power BI)**: `#if DEBUG` builds upload to `AzSdkToolsMcpAppInsights` (not connected to DataX/Power BI, and production `.pbip` queries exclude `isdebugenvironment` and `testhost`). Verify local test runs directly in Azure Portal (`AzSdkToolsMcpAppInsights` → Logs → `dependencies`).
- **Before updating Power BI**: Existing Power BI pages filter `name == 'skill_invocation'`, so new `skill_result.<skill>` rows will **not** appear in Power BI automatically—they can only be queried via KQL in Kusto (`RawEventsDependenciesUnclassified` before GDPR classification, and `RawEventsDependencies` after, which requires `DevDiv Data Readers`).
- **After updating Power BI**: Once published, anyone in the org can view the report in the [Azure SDK Org App](https://msit.powerbi.com/groups/01cceac6-7b9c-4346-ad3c-efd317c2607e/orgapps/42ba6108-b0d0-405e-b977-8100c10e3b33/report/13f15157-06c5-45f1-9043-94bc8133633a/ReportPage1?experience=power-bi) without Kusto permissions. Updating the Overview `.pbip` adds completion rate and P50/P90 duration across `name startswith "skill_result."`; optional per-skill pages unpack `parse_json(tostring(cd.skill_result))` (just like `Raw Error Messages.pbip` unpacks `cd.toolresponse`).

