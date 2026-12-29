# Release History

## 0.2.15 (2026-12-28)

### Bugs Fixed

- Replace raw user messages, search queries, stream payloads, and conversation-derived agent output in application and debug logs with metadata-only diagnostics.
- Preserve safe error codes, incomplete-response reasons, HTTP status codes, response IDs, and token counts without logging free-form error messages or payloads.
- Add typed support-channel resolution diagnostics and retain knowledge-retrieval failure context, JSON error positions, and bounded schema-validation details without exposing model output.

## 0.2.14 (2026-12-25)

### Features Added

- Route hosted-agent web search through an immutable Microsoft Foundry Toolbox version with configured domain restrictions, deterministic outbound sanitization, blocking safety checks, citation preservation, and untrusted-output spotlighting.
- Upgrade hosted agents to the Responses 2.0 runtime with trusted caller identities and an explicit Chat Service input parser for tenant context, conversation replay, text, and inline images.
- Use the official MCP 2 integrations for read-only GitHub and Azure DevOps tools, with `httpx2.Auth` destination validation and disabled redirects for GitHub HTTP connections.

## 0.2.13 (2026-12-23)

### Other Changes

- Remove user memory scopes and participant IDs from chat and episode extraction logs.
- Pseudonymize human sender IDs in Cosmos DB with SHA-256.
- Mask human display names on conversation and feedback writes.
- Return first-reply metadata by querying persisted bot messages so the frontend can send the contact card without Table Storage or an additional state API.

## 0.2.12 (2026-12-22)

### Features Added

- Support re-remediation during Chatbot Evolution Agent validation mode when a maintainer closes an issue because it targeted the wrong root cause or needs a replacement issue: allow `issue_created`, `issue_reused`, and `remediation_failed` in validation mode, reject returning the same closed issue (comparing GitHub `owner/repo#number` and ADO `organization#work_item_id` case-insensitively), update the QA record to `pending_validation` on the replacement issue and classification, persist validation-mode `remediation_failed` as retryable `failed` with `agent_validation_remediation_failed`, and avoid reopening the closed original issue in `scripts/run_feedback_jobs.py`.

## 0.2.11 (2026-12-15)

### Features Added

- Move forwarded message/title resolution (`POST /message/resolve`) and downloaded Teams image embedding (`POST /activity/convert`) to the backend, and remove `JavaScriptCode` actions and `integrationAccount` dependencies from `pipelines/logicapp/template.json`.

## 0.2.10 (2026-12-15)

### Bugs Fixed

- Prevent user memory scope collisions by deriving per-user scopes with SHA-256 (`build_user_memory_scope`) and appending a deterministic SHA-256 suffix in `sanitize_scope` whenever disallowed characters or length limits require normalization.

## 0.2.9 (2026-12-14)

### Features Added

- Validate OTel `trace_id` format (`^[0-9a-fA-F]{32}$`) before App Insights KQL queries in `utils/azure_monitor.py` and `tools/monitor_tools.py`, and recursively redact sensitive span attributes, URLs, and JSON credentials via `utils/content_sanitization.py`.
- Minimize backend operational logging in `server.py` so `handle_chat`, `handle_feedback`, `handle_intention`, `save_conversation`, and `retrieve_knowledge` log lengths and metadata instead of raw user prompts, bot answers, or Teams links.

## 0.2.8 (2026-12-10)

### Features Added

- Enforce route-level caller authorization in `server.py` via `utils/route_auth.py` on top of Azure App Service EasyAuth: service routes require an allowlisted app-only Entra ID principal (`idtyp=app`), dashboard routes require a verified user identity (with optional role/group allowlists), and local runs without `WEBSITE_SITE_NAME` bypass enforcement unless `AUTH_ENFORCE_ROUTE_AUTH` or `x-ms-client-principal` is present.

## 0.2.7 (2026-12-09)

### Features Added

- Automatically reopen the linked GitHub/ADO issue when fix validation fails (`validation_failed`) while keeping `feedback.status = validation_failed` in Cosmos DB, and include `validation_failed` in `list_pending_validation()` and `ChatbotEvolutionAgentService._can_run()` so reopened issues wait while `open` and automatically re-validate once closed again.
- Update Evolution Agent validation mode instructions to inspect the failed production `trace_id` via `fetch_chat_trace` and include the remaining root-cause diagnosis and concrete next fix when validation fails.
- Increase `chat_agent` `MAX_TOOL_CALL_ITERATIONS` to `8` to give PR design reviews and owner lookups enough headroom.

### Bugs Fixed

- Enforce the `api-spec-review` exclusion for TypeSpec authoring, API/resource modeling, and spec folder-layout questions by routing them to `typespec` and `TypeSpec Discussion` (`{{channel:typespec_discussion}}`).
- Prevent unresolved human review threads, merge conflicts, or approval wording from replacing TypeSpec PR design reviews with PR triage or reviewer re-pings.

## 0.2.6 (2026-12-09)

### Features Added

- Scrub prohibited ambient secrets (`SSH_PRIVATE_KEY` and disallowed static `GITHUB_TOKEN`) at startup in `server.py` and `scripts/run_feedback_jobs.py` via `utils/runtime_env.py`, and restrict stdio MCP child processes (`tools/ado_mcp_tools.py`, `tools/azsdk_mcp_tools.py`) to an explicit environment allowlist.
- Reject static `GITHUB_TOKEN` in production and hosted App Service or Foundry runtimes unless explicitly opted in for non-production debugging.

### Other Changes

- Remove retired `SSH_PRIVATE_KEY` App Service provisioning from `pipelines/server-cd.yml` and unused `openssh-clients` from `Dockerfile`.

## 0.2.5 (2026-12-07)

### Features Added

- Gate episode extraction on verified `is_trusted_team_member` group membership, record `expert_names` provenance, and sanitize secrets/PII on memory writes.

### Bugs Fixed

- Inject memories as a `user`-role `<memory_context>` block instead of a `system` message, enforce `ENABLE_USER_MEMORY_SEARCH` in `MemoryContextProvider`, and isolate per-user session memory state.

## 0.2.4 (2026-12-03)

### Bugs Fixed

- Preserve agent-provided reference titles during `ChatService._enrich_references` and strip empty-label Markdown anchors in `strip_markdown_links`.

## 0.2.3 (2026-11-30)

### Bugs Fixed

- Emit structured `ChatAgentOutput` (`answer` and `references`) from `chat_agent` and `azure_mcp_server_agent` and enrich reference metadata in `ChatService` instead of relying on Markdown footer parsing.
- Strip nested Markdown links from reference titles via `strip_markdown_links` so Teams renders reference links reliably.

## 0.2.2 (2026-11-18)

### Features Added

- Add catalog-driven Teams channel handoff via `config/support-channel.yaml`, `models/support_channel.py`, and the on-demand `support-channels` skill (`{{channel:<key>}}`), returning `route_channel_name` and `route_channel_link` while soft-deprecating `route_tenant`.
- Pass `channel_name` from `ChatRequest` into `[tenant_context]` and suppress self-routing back to the current channel.

### Bugs Fixed

- Stop inferring `route_tenant` from `load_skill` calls and decouple `load_skill` from Teams channel handoffs.
- Clarify `api-stewardship-board` as data-plane only and direct ARM/management-plane questions to `typespec`.
- Keep TypeSpec PR design-review requests in `typespec` instead of switching to `api-spec-review` or merge-blocker-only triage.

## 0.2.1 (2026-10-30)

### Features Added

- Add read-only GitHub Actions job log retrieval with generic structured-diagnostic extraction and bounded verbatim excerpts.
- Load shared PR review guidance on demand through a dedicated skill.

### Bugs Fixed

- Preserve GitHub file evidence and pagination metadata while retaining output limits and trusted-author filtering.
- Expand raw static Q&A hits to the complete same-source, same-document question and answer, prioritize answers, and deduplicate repeated topic hits.
- Keep repository-access questions in the current tenant and include API Spec Review engineering guidance without design-title restrictions.
- Improve current-head PR readiness checks, workflow failure diagnosis, and evidence-grounded answer coverage.

## 0.2.0 (2026-10-13)

### Other Changes

- Remove unused Node.js and npm from the backend server container to reduce vulnerable dependencies.

## 0.1.0

### Features Added

- **server**: FastAPI backend with chat, feedback, conversation, and intention endpoints; health check (`/ping`) with version reporting.
- **services**: Chat service via Azure AI Foundry hosted agent; conversation mapping with Cosmos DB; thread memory with episode extraction; intention classification for multi-tenant routing; feedback workflow with GitHub issue creation.
- **tools**: GitHub MCP tools with Key Vault JWT auth; Azure DevOps MCP tools; Azure AI Search knowledge retrieval (hybrid semantic + vector); web search tools.
- **config**: Multi-tenant prompt support (Azure SDK, TypeSpec, API review, language channels).
- **pipelines**: Server CI pipeline with type checking and unit tests; server and hosted agent CD pipelines.
