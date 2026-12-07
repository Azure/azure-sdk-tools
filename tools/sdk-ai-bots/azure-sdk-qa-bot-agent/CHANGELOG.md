# Release History

## 0.2.5 (2026-12-07)

### Features Added

- Gate episode extraction on `is_trusted_team_member` (wired in `pipelines/logicapp/template.json` via `office365groups` for dev) and record `expert_names` provenance on `EpisodeDocument`.
- Sanitize secrets and sensitive PII on memory write paths using `utils/content_sanitization.py` (`SanitizationPolicy.INTERNAL`).

### Bugs Fixed

- Inject retrieved memory as a `user`-role `<memory_context>` block (escaping embedded `<memory_context>` tags) instead of `system`-role prose, and align safety-subordination rules in hosted-agent instructions.
- Enforce `ENABLE_USER_MEMORY_SEARCH` inside `MemoryContextProvider`, decouple tenant episode search from `MEMORY_USER_STORE_NAME`, isolate cached session memory state per `user_scope`, and scope `after_run` updates to the current turn.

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
