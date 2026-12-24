# Chatbot Evolution Agent Design

## 1 Background

When the chatbot's answer is wrong, today there is no systematic way to understand what the correct answer is, identify whether the underlying knowledge base (KB) is missing or stale, or close the gap so future similar queries are answered correctly. All follow-up is done manually by vendors investigating explicit thumbs-down feedback. The much more common implicit failure mode: an expert had to step in and answer — is never captured.

We are introducing a **Chatbot Evolution Agent** — a production-only hosted agent in the Foundry project. It automatically analyzes wrong production answers, classifies the root cause, and proposes a concrete fix. For knowledge-base (KB) issues, the agent loops through candidate generation and validation against isolated dev resources until the original bad case passes, then files an issue. For chatbot self-issues, the agent files an issue with its diagnosis and suggested fix without entering the validation loop. The daily job also revisits agent-created issues after they are closed and reruns the original bad case against the production Chat Agent to verify that the implemented fix reached production. Rather than firing in real time off an endpoint, the flow is driven by a **daily batch scan** (see §2.3): the Evolution Agent first decides whether each QA thread has concluded and whether its bot answer has a real problem; only confirmed failures continue into diagnosis and remediation. Two human signals in the thread inform that judgement and the agent's analysis:

| Signal | Source | Description |
| --- | --- | --- |
| **Explicit** | User feedback card (`reaction == bad`) | User clicked thumbs-down on a bot answer; captured in the thread and surfaced by `fetch_conversation`. |
| **Implicit** | Expert reply in the thread | A human expert (non-author, non-bot) replies in a thread the bot has already answered — a strong implicit "the bot didn't fully solve it." |

## 2 Design

### 2.1 Architecture

![Chatbot Evolution Agent architecture](images/chatbot_evolution_agent_architecture.png)

The architecture has five execution planes and three resource roles. Production configuration owns conversation ingestion, traces, QA records, issue state, and final validation. Dev configuration owns the temporary KB, search index, and dev Chat Agent used to test proposed remediations. The production Evolution Agent receives the dev App Configuration endpoint through `CANDIDATE_APPCONFIG_ENDPOINT` at deployment time.

- **Detection:** the daily feedback job ingests QA threads, and the Evolution Agent identifies concluded conversations with an incorrect or unconfirmed bot answer.
- **Evolution loop:** the Evolution Agent diagnoses the failure. For a KB issue, it writes a candidate to the dev knowledge source, validates the original bad case against the dev Chat Agent, and revises until the case passes or the attempt limit is reached.
- **Issue creation:** after KB validation passes, the same Evolution Agent creates or reuses an issue in the authoritative source's configured GitHub or ADO tracker, with `Azure/azure-sdk-pr` as the fallback. For chatbot self-issues, it creates or reuses the fallback GitHub issue immediately after diagnosis without candidate validation.
- **Restoration:** the feedback orchestrator queues the configured knowledge-sync pipeline at most once per run when an Evolution-agent session mutated the dev KB or a closed KB issue is ready for validation, then waits for authoritative content to be restored or promoted before continuing.
- **Closed-item validation:** for an agent-created GitHub issue or ADO work item whose QA record is `pending_validation`, the pipeline waits for the provider's closed state and the required production rollout, then the Evolution Agent reruns the original bad case against the production Chat Agent, comments the result through the matching provider, and persists the terminal Cosmos state. Presentation labels are updated only for `Azure/azure-sdk-pr`.

```text
ongoing QA record
    │
    ▼
Evolution agent completion/correctness gates
    │
    ├── ongoing → keep qa_status=ongoing
    ├── correct → qa_status=finished
    └── problem → qa_status=failed → diagnosis
    │
    ├── KB issue
    │     └── update_knowledge
    │           └── validate_agent_response(original bad case)
    │                 ├── fail → revise candidate and retry
    │                 └── pass → resolve source tracker → search/reuse or create
    │
    └── chatbot self-issue → search/reuse or create in Azure/azure-sdk-pr

GitHub issue → feedback.status=pending_validation
ADO Issue work item → feedback.status=pending_validation
closed agent-created item → validate original bad case in prod → comment evidence → persist validation result
```

### 2.2 Agent Design

The Chatbot Evolution Agent is built on the `agent_framework` library and deployed only to the production Foundry project. Its default App Configuration endpoint supplies production control-plane resources. `CANDIDATE_APPCONFIG_ENDPOINT` supplies an immutable dev configuration snapshot used to construct separate knowledge, search, storage, and Chat Agent clients. The deployment pipeline rejects attempts to deploy the Evolution Agent to a non-production environment.

| Component | Purpose |
| --- | --- |
| **Instruction** | System prompt that tells the agent how to act as a feedback analyst: what the root-cause categories are, how to back up findings with evidence, and how to propose a safely testable fix. |
| **Tools** | Analysis: `fetch_chat_trace`, `fetch_conversation`, `search_knowledge_base` (reused), `web_search` (Foundry hosted Bing grounding with `config/web-search-domains.yaml` allowlist), `resolve_kb_source`, and `resolve_microsoft_users`. Validation: guarded `update_knowledge` and `validate_agent_response`, explicitly routed to `candidate` or `prod`. Issue lifecycle: GitHub MCP, ADO MCP, and provider-neutral state polling. |

#### 2.2.1 Tools

| Tool | File | Type | Description |
| --- | --- | --- | --- |
| `fetch_chat_trace` | `tools/monitor_tools.py` (new) | `FunctionTool` | Fetches the Chat Agent's App Insights trace by `trace_id` and returns the trace details: ordered tool calls (name, args summary, results summary, duration), retrieved chunks, final answer, prompt. |
| `fetch_conversation` | `tools/conversation_tools.py` (new) | `FunctionTool` | Returns the full thread transcript for the conversation under analysis (Cosmos `conversation-messages`); each bot message includes its `trace_id`. |
| `search_knowledge_base` | `tools/knowledge_tools.py` | `FunctionTool` | Re-runs targeted KB searches to confirm what is/isn't indexed today. Reused unchanged from the Chat Agent. |
| `web_search` | `utils/azure_ai_foundry.py` | Built-in | Foundry-hosted Bing web search (with on-demand page opening) restricted by `config/web-search-domains.yaml` to check upstream public docs for drift. |
| `resolve_kb_source` | `tools/knowledge_tools.py` (extend) | `FunctionTool` | Maps a chunk's `source` folder and optional exact `blob_path` to authoritative GitHub or ADO ownership plus the optional `issueTracker` configured in `knowledge-config.json`. The blob path disambiguates folders backed by different sources; missing-content cases may omit it when all configured paths share ownership. |
| `resolve_microsoft_users` | `tools/identity_tools.py` | `FunctionTool` | Maps Teams/Entra identities (`sender_id` AAD GUID, `<at>upn</at>`/email, or Microsoft alias) to verified GitHub logins via the Microsoft Open Source portal API (requires OSMP `links` permission on the Evolution Agent identity). |
| `issue_write`, `search_issues`, `issue_read`, `add_issue_comment` | `tools/github_mcp_tools.py` | MCP Server | Creates, reuses, reads, and comments on GitHub issues in the configured source repository or the fallback repository. |
| `create_ado_issue` | `tools/ado_mcp_tools.py` | `FunctionTool` | Re-resolves the exact knowledge-source identity and URL, selects its configured ADO project, and creates only the `Issue` work-item type. |
| `wit_query_by_wiql`, `wit_get_work_item`, `wit_list_work_item_comments`, `wit_add_work_item_comment` | `tools/ado_mcp_tools.py` | MCP Server | Searches, reads, and comments on Azure Boards work items. The raw create primitive is not exposed. |
| `update_knowledge` | `tools/knowledge_tools.py` | `FunctionTool` | Writes candidate markdown to an existing tenant-configured folder in dev storage and refreshes the dev AI Search index. The injected clients prevent production KB mutation. |
| `validate_agent_response` | `tools/chatagent_tools.py` | `FunctionTool` | Sends the original bad case to the explicitly selected Chat Agent. `target="candidate"` routes to the dev Chat Agent during remediation analysis or validation-mode re-remediation; `target="prod"` is used only for post-close final validation. |

#### 2.2.2 Issue classification

The agent classifies each case into exactly one root cause and acts accordingly:

| Classification | Description | Category | Issue destination |
| --- | --- | --- | --- |
| `missing_content` | No KB chunk covers the user's intent. | KB issue | Best maintained KB source's configured tracker; fallback when unavailable |
| `outdated_content` | KB guidance contradicts or has drifted from the current source of truth. | KB issue | Authoritative KB source's configured tracker; fallback when unavailable |
| `insufficient_content` | Related KB guidance exists but omits the rule, applicability, decision criteria, or cross-document connection needed for reasonable use. This includes facts that exist elsewhere but are not coherently connected to the owning workflow. | KB issue | Authoritative KB source's configured tracker; fallback when unavailable |
| `retrieval_mismatch` | A complete passage or explicit cross-reference chain exists but was not retrieved (including missed skill loading), or a non-KB config read by the bot is outdated, missing an entry, or mis-scoped. Disconnected facts across documents are not sufficient. | System issue | `Azure/azure-sdk-pr` |
| `reasoning_gap` | Retrieved chunks or tool/config evidence explicitly state the correct rule or target, but the bot reasoned poorly, ignored it, or violated an instruction rule. | System issue | `Azure/azure-sdk-pr` |
| `out_of_scope` | The intent is outside the tenant's scope. | System issue | `Azure/azure-sdk-pr` |

#### 2.2.3 Agent instruction

The Agent receives a small JSON payload identifying the QA thread and requested mode (serialized as a single user message). In analysis mode it first applies the completion and correctness gates, then runs the existing bounded validation loop for confirmed KB failures. For a KB classification it must prepare bounded candidate markdown and validation evidence for the issue. Chatbot self-issues skip the candidate-validation loop and are created directly. In validation mode the Agent reruns the original bad case after the stored issue closes. The Agent cannot perform arbitrary repository writes or write directly to production storage. Draft instruction:

```md
# Feedback Analyst Instructions

You are an Azure SDK QA feedback analyst. First decide whether the past
conversation is complete and whether the bot answer has a real problem.
For a confirmed failure, find the root cause and prepare a precise issue.
For a knowledge gap, validate the KB fix before creating the issue. After
the issue closes, validate the deployed fix against the original case.

## Input

A JSON payload with `mode`, `tenant_id`, `conversation_id`,
`conversation_type`, and `issue_url` (validation only).

## Workflow

1. **Reconstruct the thread.** Call
   `fetch_conversation(conversation_id, conversation_type)` first and use
   the full thread, including user feedback and expert replies.
2. **Apply the analysis gates.** Decide whether the conversation is
   complete, then whether the answer has a problem. Stop before diagnosis
   for `conversation_ongoing` or `no_issue`.
3. **Gather failure evidence.** For a confirmed problem, call
   `fetch_chat_trace(trace_id)` using the failed bot turn from the
   transcript.
4. **Reproduce the retrieval.** Call `search_knowledge_base` with the user's
   intent to confirm what is indexed today. If a chunk looks stale, use
   `web_search` on its public source URL to check for drift.
5. **Classify** the case into exactly one root cause (see taxonomy below).
6. **Select the owning source.** Extract every document or documentation
  issue linked by the expert. Prefer the official document named there,
  then a mapped upstream source that owns the workflow. Resolve the source
  before mutation. Static mirrors and historical Q&A may provide evidence,
  but cannot replace an available official source as the fix target.
7. **Propose a fix.** For `missing_content`, `outdated_content`, and `insufficient_content`, provide candidate markdown plus source/path and tenant metadata. For system issues, describe the suggested bot change.
8. **Validate KB remediation.** For `missing_content`, `outdated_content`, and `insufficient_content`,
   call `update_knowledge` to write the candidate into the matching existing
  dev knowledge folder, then call `validate_agent_response` with
  `target="candidate"` and the original bad
   case. If it fails, revise the candidate and repeat within the attempt limit.
9. **Create the KB issue after validation.** When the original bad case passes, call `resolve_kb_source` for the authoritative source, search the configured tracker for the stable source/classification/scope marker, and create or reuse the item. Use GitHub issues for GitHub targets and the source-bound `create_ado_issue` tool for ADO targets. When no configured source tracker can accept the issue, fall back to `Azure/azure-sdk-pr`. Never create a KB issue before validation passes.
10. **Handle chatbot self-issues.** Record the diagnosis and suggested fix, then search, reuse, or create the fallback GitHub issue without entering the candidate-validation loop.
11. **Validate a closed item.** In validation mode, read `issue_url` and all comment pages with the matching provider to identify the latest maintainer disposition: skip explicit no-action or insufficient-background closures, re-diagnose and register a distinct replacement item when closed for the wrong root cause or needing a new issue, or otherwise refetch the persisted conversation, replay the original bad case through `validate_agent_response` with `target="prod"`, comment the evidence, update `Azure/azure-sdk-pr` presentation labels only when applicable, and return the result.
12. **Return** the fixed-schema result.

## Classification

- `missing_content` — no KB chunk covers the intent (KB issue, cite source).
- `outdated_content` — KB contradicts the source URL (KB issue, cite source).
- `insufficient_content` — related KB content exists but is buried, fragmented, ambiguous, or not reasonably usable without missing context, an explicit workflow, or a cross-document connection. If making the owning document self-contained or adding a necessary cross-reference would prevent the failure, this classification applies even when another document contains the missing fact (KB issue, cite source).
- `retrieval_mismatch` — a complete, explicit, reasonably discoverable passage or cross-reference chain exists but wasn't retrieved. The diagnosis must cite that connected guidance; disconnected facts across documents instead indicate `insufficient_content`.
- `reasoning_gap` — the retrieved document already states the complete rule, applicability, and necessary connections coherently, but the bot reasoned poorly. No documentation change or cross-reference should be needed.
- `out_of_scope` — the intent is outside the tenant's scope.

## Output

Return only the fixed-schema JSON object containing `outcome`, `reasoning`,
`confidence`, `classification`, and `issue_url`.
Candidate content and validation evidence are recorded in the remediation
issue rather than duplicated in the status result.
Use `remediation_failed` when a real answer problem is confirmed in analysis or validation re-remediation, but diagnosis, candidate validation, or issue creation cannot finish. Persist its classification in analysis when the Agent established one, even though no issue was created. Reserve `processing_failed` for failures before those gates complete, or for validation-workflow failures other than re-remediation blockers.

## Rules

- Ground every claim in tool results — never invent KB state or URLs.
- Do not diagnose or mutate dev knowledge before the completion and
  correctness gates pass.
- When an expert corrected the bot, treat the expert's message as the
  correct answer. Extract any documentation gap they identify as the first
  KB hypothesis, inspect linked documentation issues, and use the official
  document they identify as the preferred fix target. Do not patch a static
  mirror merely because it makes one validation case pass.
- Redact PII (names, emails, tokens) from anything you write into an issue.
- Be concise; this output feeds a dataset and an issue, not a chat reply.
```

### 2.3 QA Status Table & Job Lifecycle

The feedback loop is driven by a **daily batch job** over a durable status table rather than by real-time endpoint triggers. Every QA thread the bot answered is recorded once in the `qa-records` Cosmos container (partition key `/tenant_id`, `id = {conversation_type}:{conversation_id}`), and each record carries **two status layers**:

| Layer | Field | States | Meaning |
| --- | --- | --- | --- |
| **1 — QA lifecycle** | `qa_status` | `ongoing` → `finished` \| `failed` | `ongoing` while the thread is still open; `finished` once it concluded with a **correct** bot answer (archived); `failed` once it concluded with an **incorrect/unknown** bot answer (worth a feedback analysis). |
| **2 — Feedback lifecycle** | `feedback.status` | `created` → `running` → `done` \| `pending_validation` → `validation_passed` \| `validation_failed` \| `validation_skipped`; operational errors → `failed` | Tracks Agent execution, issue remediation, and post-close validation. `done`, `validation_passed`, and `validation_skipped` are terminal; `failed` is retryable; `validation_failed` reopens the linked item and remains eligible for re-validation once closed again. |

#### Daily scan (`scripts/run_feedback_jobs.py`)

The production backend App Service runs `feedback-jobs` daily at 00:00 UTC. The backend CD pipeline deploys it as part of `all` in prod or through the prod-only `feedback-jobs` target.

1. **Ingest** — read conversation messages active in the window, aggregate them by `conversation_id` into threads, and upsert one QA record per thread (new threads start `ongoing`). Threads in **testing channels** identified from their configured `channel.yaml` display names are excluded so the loop never files issues for test traffic.
2. **Closed-item scan and validation** — read `pending_validation`, `failed`, and `validation_failed` records with an issue URL, dispatch to GitHub or ADO according to the stored canonical URL, and find items in the provider's closed state. Item state, not labels or tags, determines validation eligibility. Depending on the latest maintainer disposition, skip explicit no-action/insufficient-background closures (`validation_skipped`), re-diagnose and register a distinct replacement item when closed for the wrong root cause or needing a new issue (`pending_validation` on the replacement URL without reopening the closed item), or validate each closed item's original bad case, comment with evidence through the matching provider, update presentation labels only for `Azure/azure-sdk-pr`, persist `feedback.status=validation_passed` or `validation_failed`, and automatically reopen the linked item when validation returns `validation_failed`; operational and re-remediation failures remain retryable. This relies on the successful knowledge-sync WebJob run scheduled after the previous feedback batch.
3. **Analyze** — invoke the hosted Evolution Agent for every eligible `ongoing` record. The Agent first decides whether the thread has **finished**, then whether the bot answer has a real problem:
    - still ongoing → clear transient feedback state and stay `ongoing`;
    - finished + correct → `qa_status=finished`, `feedback.status=done`;
    - finished + problem → set `qa_status=failed`, run diagnosis and the KB candidate-validation loop when applicable, then create the remediation issue and set `feedback.status=pending_validation`.
    - finished + problem + remediation blocker → keep `qa_status=failed`, persist the Agent's failure reason, and set `feedback.status=failed`.
    - processing failure before a verdict → set `qa_status=failed` with an unknown verdict and `feedback.status=failed`; the Dashboard distinguishes this from an incorrect bot answer.
4. **Restore** — the independently scheduled knowledge-sync WebJob runs at 02:00 UTC to restore candidate KB mutations before the next feedback scan. The Feedback WebJob does not trigger Knowledge Sync or verify that it succeeded before validating closed items.

The whole feature is gated by `CHATBOT_EVOLUTION_AGENT_ENABLED` so it can be disabled without a code rollback.

#### 2.3.1 Feedback-session invocation

The production daily batch job (`scripts/run_feedback_jobs.py`) invokes `ChatbotEvolutionAgentService` synchronously in `analysis` or `validation` mode. Analysis starts with the completion and correctness gates. For a confirmed KB issue, the hosted Agent performs the existing bounded loop: it gathers evidence, proposes a candidate, writes it to the dev knowledge source, calls the dev Chat Agent, interprets the result, and revises the candidate when needed. The Agent creates or reuses a provider item only after the original bad case passes. Chatbot self-issues skip candidate validation and use the fallback GitHub repository after diagnosis. In validation mode, the same Agent reads maintainer comments on closed agent-created items: it skips explicitly closed no-action or insufficient-background items, re-diagnoses and registers a replacement issue when a maintainer closes an item for targeting the wrong root cause or needing a different issue, and otherwise calls the production Chat Agent to validate the deployed fix.

The Agent is invoked through the Responses API (`store=True`) with bounded analysis and iteration limits. Its fixed-schema result drives the production Cosmos status transition. The guarded tools own dev-storage writes, indexing, explicitly routed chatbot invocation, and evidence collection. No public issue is created for an unvalidated KB candidate. Records in `failed` are retried automatically: a record with an issue URL retries validation, while one without an issue URL retries analysis. Records in `done`, `validation_passed`, or `validation_skipped` are terminal and are not retried; records in `validation_failed` automatically reopen their linked issue and wait while `open` until closed again for re-validation.

The feedback orchestrator runs mutating sessions serially and validates each case immediately after its candidate update. The separate Knowledge Sync schedule restores the candidate KB from authoritative sources between feedback scans.

#### QA record

Each row is a `QARecord` in the `qa-records` Cosmos container.

```typespec
@doc("Layer-1 lifecycle state of a QA thread")
union QAStatus {
  @doc("Thread still open / not yet conclusively judged")
  Ongoing: "ongoing",

  @doc("Thread concluded with a correct bot answer (archived)")
  Finished: "finished",

  @doc("Thread concluded with a wrong/unconfirmed answer (needs feedback)")
  Failed: "failed",
}

@doc("Layer-2 lifecycle state of the chatbot-evolution-agent analysis")
union FeedbackStatus {
  @doc("A feedback session has been requested/persisted")
  Created: "created",

  @doc("The hosted agent accepted and is processing")
  Running: "running",

  @doc("An issue was created; wait for it to close before validating")
  PendingValidation: "pending_validation",

  @doc("The agent finished and the result was persisted")
  Done: "done",

  @doc("Validation completed and confirmed the remediation")
  ValidationPassed: "validation_passed",

  @doc("Validation completed but rejected the remediation")
  ValidationFailed: "validation_failed",

  @doc("The agent errored, timed out, or was cancelled; retry next run")
  Failed: "failed",
}

@doc("Embedded Layer-2 feedback lifecycle")
model FeedbackState {
  status: FeedbackStatus;

  @doc("Failure context; absent while healthy")
  error?: string;

  issue_url?: string;
  classification?: string;
  validation_reasoning?: string;
  validated_at?: utcDateTime;
  created_at?: utcDateTime;
  updated_at?: utcDateTime;
}

@doc("Two-layer status row for one QA thread, in the `qa-records` Cosmos container")
model QARecord {
  @doc("Deterministic thread key `{conversation_type}:{conversation_id}`")
  id: string;

  @doc("Tenant the thread belongs to (partition key)")
  tenant_id: string;

  conversation_id: string;
  conversation_type: ConversationType;

  @doc("Teams channel the thread belongs to (used to exclude testing channels)")
  channel_id?: string;

  @doc("Deep link back to the conversation thread")
  message_link?: string;

  // -- Layer 1 --
  qa_status: QAStatus;

  @doc("The Evolution Agent's verdict on the bot's answer")
  verdict?: string;
  reasoning?: string;
  confidence?: float32;
  has_expert_reply: boolean;
  message_count: int32;

  // -- Layer 2 --
  feedback?: FeedbackState;

  last_activity_at?: utcDateTime;
  first_seen_at: utcDateTime;
  evaluated_at?: utcDateTime;
  created_at: utcDateTime;
  updated_at: utcDateTime;
}
```

### 2.4 Conversation Evaluation

In the feedback loop, the Evolution Agent judges each `ongoing` thread and decides **two things, in order**: first whether the conversation is **finished** (vs. still ongoing), then whether the bot answer has a real problem. A thread with no explicit closing message is considered finished after 72 hours without activity only when no unanswered question, pending action, or participant waiting for a response remains; inactivity alone never closes an unresolved thread. The `finished` gate lets a thread stay `ongoing` across runs until it actually concludes, and the correctness gate prevents diagnosis or KB mutation for a successful answer.

The existing `conversation-eval` pipeline remains an independent reporting workflow and continues to use `prompts/conversation_evaluation.md` and `ConversationService.evaluate_conversation`. Its result does not drive the feedback lifecycle.

### 2.5 KB validation loop

Only KB classifications that pass the doc-worthiness gate (durable, reusable guidance rather than product/pipeline bugs, transient infrastructure failures, isolated one-off workarounds, or unconfirmed thread opinions) enter the automated validation loop. Before mutating dev knowledge, the Agent reuses `list_knowledge_sources`, topic-level `search_knowledge_base` queries, `resolve_kb_source`, and `read_knowledge` across candidate documents to match document purpose, audience depth, domain/layer scope, and primary maintained provenance.

In the isolated dev environment, the Agent reads the full target document structure, weaves concise generalized guidance (with explicit applicability conditions) into the owning section, refreshes the dev index, and calls the dev Chat Agent:

1. Call `update_knowledge` to write the candidate to the dev knowledge source and refresh the index.
2. Call `validate_agent_response` with `target="candidate"` and the original bad case.
3. If validation fails, refine genuine ambiguity without adding Q&A-specific steering bloat; if a clean edit in the owning document still fails, re-evaluate whether the bottleneck is `retrieval_mismatch` or `reasoning_gap`. When validation passes, create the goal-oriented issue with candidate validation reference proof.

The feedback WebJob does not trigger knowledge sync after candidate mutation. Operators must use the existing knowledge-sync process when candidate content needs to be restored from authoritative sources.

### 2.6 Issue creation

The Evolution Agent may prepare issue content during analysis, but it must complete the KB validation loop before creating an item. After `validate_agent_response(target="candidate")` shows that the original bad case passes, the Agent calls `resolve_kb_source` and routes the defect through the source's optional `issueTracker`: a GitHub issue for a GitHub target or an Azure Boards `Issue` work item for an ADO target. GitHub wiki sources configure their parent GitHub repository. Known non-writable sources omit `issueTracker`; missing configuration or a permanent provider capability/permission failure uses the existing `Azure/azure-sdk-pr` fallback. Timeouts, provider 5xx responses, and ambiguous create responses remain retryable failures rather than fallback triggers.

Before creation, the Agent searches the selected tracker for a stable HTML marker containing the source, classification, and scope. It reuses only an item representing the same defect and adds the new conversation and validation evidence as a comment. ADO creation is source-bound: the creation tool accepts the exact source identity and URL, re-resolves them against knowledge configuration, derives the configured project, and fixes the work-item type to `Issue`.

Every Agent-created KB item frames a goal-oriented `Documentation goal` (reusable guidance, owning document/section rationale, and upstream provenance) plus a `Candidate validation reference` marked as reference proof rather than a verbatim copy-paste patch, alongside grounded `Expected behavior`. It does not duplicate the complete conversation or validated answer. Before persisting a KB issue, the backend re-resolves its exact source identity and URL against the authoritative knowledge configuration and requires the issue destination to match the configured tracker or the explicit `Azure/azure-sdk-pr` fallback. Registered static sources without repository configuration use their stable source identity and may route only to the fallback. The backend stores the canonical issue URL and `feedback.status=pending_validation` so the daily job can validate the item after closure. Labels are presentation metadata written only in `Azure/azure-sdk-pr`; they never control routing, deduplication, scheduling, validation, persistence, retries, or dashboard reporting. For KB issues (`missing_content` / `outdated_content` / `insufficient_content`), the Agent cites the owning KB document or proposed location and authoritative source:

> **Title:** `[Teams Chatbot]: Document TypeSpec @added versioning decorator usage`
>
> **Marker:** `<!-- chatbot-evolution source="typespec_docs" classification="missing_content" scope="documentation/typespec/versioning.md" -->`
>
> **Documentation goal:** Explain when and how TypeSpec authors apply `@added` and `@removed` across versioned namespaces, integrated into the decorator section of `typespec_docs/documentation/typespec/versioning.md` (`Azure/azure-rest-api-specs-pr @ main: documentation/typespec/versioning.md`, [TypeSpec versioning decorators](https://typespec.io/docs/libraries/versioning/reference/decorators)).
>
> **Candidate validation reference:** Validated on `typespec_docs/documentation/typespec/versioning.md` (reference proof — integrate cleanly with the target document's structure and style). Passed on the dev Chat Agent; Trace ID: `abc123def456`.

For `missing_content`, the Agent chooses the best maintained location using tenant scope, verified ownership, related evidence, expert corrections, and provenance even when no exact blob path exists. `resolve_kb_source` can resolve a folder without a blob path when every configured path shares the same source and tracker ownership. Unknown source folders, blob paths outside configured roots, and folders spanning different owners without a disambiguating path return `resolved=false`. Chatbot self-issues include the diagnosis and suggested fix (using `### Suggested change` and `<file>#<key>` marker scoping when updating a multi-entry config) but no candidate-validation evidence, and use the fallback repository. Remediation stays cleanly paired by layer: `agents/chatbot_evolution_agent/instruction.md` pairs with `agents/chat_agent/instruction.md`, while modular chatbot skills in `skills/chat_agent/<skill>/` pair 1-to-1 with remediation skills in `skills/chatbot_evolution_agent/<skill>-remediation/` (loaded via `FileSkillsSource` + `SkillsProvider`)—for example, `find-owner-remediation` pairs with `find-owner` (`support-contact.yaml`) and `pr-review-remediation` pairs with `pr-review` (`CODEOWNERS`), without mixing instruction content into remediation skills or skill specifics into core instructions.

### 2.7 Closed-issue validation

The daily feedback job reads production `pending_validation` QA records and checks each stored GitHub issue or ADO work item through a provider-neutral state dispatcher; labels and tags do not gate validation eligibility. For a KB issue, it first waits for the configured knowledge-sync or rollout pipeline so the production Chat Agent uses authoritative fixed content rather than the temporary candidate. The Evolution Agent reads the item and all provider comments, identifies the latest maintainer disposition, refetches the production conversation, recovers the original question, and calls `validate_agent_response` (`chat`) with `target="prod"` and the thread's `conversation_type` so channel-scoped features and structured response metadata (such as Teams `mentions`) are verified end to end.

The Agent comments the returned answer, trace ID, and pass/fail evidence through the matching provider; when validation fails, it also inspects the failed production `trace_id` via `fetch_chat_trace` (and KB tools if needed) to include the remaining root-cause diagnosis and concrete next fix in the comment. Only an item in `Azure/azure-sdk-pr` receives a presentation-only `fix-validation:passed`, `fix-validation:failed`, or `fix-validation:skipped` label. When a maintainer closes an item without a fix because it targeted the wrong root cause, classification, or tracker, or requested a replacement issue, the Agent refetches the original conversation, runs Analysis mode steps 5–10 (continuing with steps 6–10 using available evidence or a `chat(target="prod")` trace if the original trace aged out, and running KB candidate validation for KB defects), registers a distinct replacement item, comments the replacement link on the closed original item (updating `fix-validation:skipped` only in `Azure/azure-sdk-pr`), and returns `issue_created` or `issue_reused` (or retryable `remediation_failed`); the backend verifies the replacement URL is allowed and distinct (comparing GitHub `owner/repo#number` or ADO `organization#work_item_id` case-insensitively), updates `feedback.issue_url`, `feedback.classification`, `reasoning`, `confidence`, and `evaluated_at`, clears prior validation fields, preserves `has_expert_interaction`/`expert_interaction_reason`, and returns `feedback.status` to `pending_validation` without reopening the closed original item, while validation-mode `remediation_failed` persists retryable `feedback.status=failed` with `error="agent_validation_remediation_failed"` and preserves the closed `issue_url` and original assessment. When validation returns `validation_failed`, the daily job keeps `feedback.status=validation_failed` in Cosmos DB and automatically reopens the linked GitHub issue or ADO work item (`ADO_ISSUE_REOPEN_STATE`, defaulting to `Active`); `validation_skipped` leaves the item closed. Because `list_pending_validation()` polls `pending_validation`, `failed`, and `validation_failed` records, a reopened item waits while `open` and automatically re-validates once closed again. Operational failures use retryable `feedback.status=failed`, and the stored canonical URL routes the next daily run back to the correct provider. The historical `qa_status` remains `failed` because the original answer was wrong. The Cosmos status (`validation_passed` / `validation_skipped`) and the provider `open` state prevent repeated validation.

### 2.8 Periodic learning

Periodic optimization from closed or merged Evolution items and linked PR review comments/diffs is captured in `.github/skills/sdk-ai-bot-evolution-distill`. Rather than modifying prompts automatically at runtime, maintainers (or future scheduled distillation runs) invoke the skill to enumerate tracked `feedback.issue_url` items from `qa-records`, contrast each item's `Documentation goal` and `Candidate validation reference` against human rejections, relocations, and merged PR diffs, and promote recurring general meta-rules into human-reviewed PRs updating `agents/chatbot_evolution_agent/instruction.md`.
