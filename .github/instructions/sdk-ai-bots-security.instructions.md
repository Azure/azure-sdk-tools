---
description: "Security, threat-model, and Microsoft Responsible AI requirements for tools/sdk-ai-bots feature development and Copilot code review"
applyTo: "tools/sdk-ai-bots/**"
---

# Chatbot security and Responsible AI requirements

Apply these rules when editing or reviewing code, prompts, pipelines, or templates under `tools/sdk-ai-bots/`. See [azure-sdk-qa-bot-agent/SECURITY.md](../../tools/sdk-ai-bots/azure-sdk-qa-bot-agent/SECURITY.md) for current control details and [Microsoft Responsible AI Principles](https://www.microsoft.com/ai/principles-and-approach) for the RAI baseline.

## Route, caller, and RBAC boundaries

- Require `Depends(require_service_caller)` or `Depends(require_dashboard_caller)` on every FastAPI route and `APIRouter` in `azure-sdk-qa-bot-agent` except `/ping`, and cover new routes in `tests/route_auth_test.py`.
- Keep FastAPI OpenAPI docs disabled, single-tenant Entra EasyAuth enabled, and App Service IP restrictions plus TLS 1.2 enforced.
- Require Bot Framework JWT validation or `createEntraCallerMiddleware` with `validateTrustedServiceUrl` on `azure-sdk-qa-bot` inbound routes, and validate backend URLs with `validateBackendEndpoint` before acquiring or sending Managed Identity tokens.
- Keep Q&A agents read-only; restrict write-capable Evolution Agent RBAC strictly to candidate sandbox resources.

## Credentials, subprocesses, shell, and path safety

- Use passwordless Entra Managed Identities and Key Vault `Sign`/`Verify` GitHub App tokens; never add static API keys, SSH keys, local-auth fallbacks, or unguarded `GITHUB_TOKEN` overrides in production or hosted runtimes.
- Pass `build_mcp_subprocess_env()` when spawning stdio MCP subprocesses so unrelated environment variables and shell functions are stripped.
- Execute external commands shell-free with argument arrays and `--` separators, and pass git credentials via environment config rather than clone URLs or error logs; never use `exec`, `execSync`, `shell: true`, or `shell=True`.
- Validate local paths and frontmatter `permalink` values against traversal and enforce canonical path containment before reading or writing files; validate Blob keys as safe relative POSIX paths within registered containers or source folders.

## Prompt injection, memory trust, query, and outbound boundaries

- Route Evolution Agent external writes through `ToolInputSanitizationMiddleware` and fail-closed `EvolutionWritePolicyMiddleware`; restrict candidate KB edits to candidate sandbox clients with path and ETag checks.
- Wrap untrusted external MCP outputs in `<untrusted_tool_output>`, filter GitHub authored bodies by author association, inject retrieved memories only as `user`-role `<memory_context>`, and gate shared `experience-episodes` extraction on `is_trusted_team_member`.
- Escape model-supplied AI Search OData filters with `_escape_odata()`, use parameterized Cosmos DB queries, and validate App Insights `trace_id` values against `^[0-9a-fA-F]{32}$` before building KQL.
- Use Foundry hosted `web_search` with curated domain allowlists instead of container HTTP fetches; enforce `validate_teams_image_url` + `ActivityConverterService._resolve_inline_image_url` message-context scoping on Graph image URLs, and `follow_redirects=False` plus size limits in `get_image_data_uri()`.

## Microsoft Responsible AI checks

- **Reliability and safety:** Attach the blocking Foundry guardrail to hosted agents, target content-filtered deployments on direct Azure OpenAI calls without failing open on `content_filter` errors, cap tool-loop iterations, and add safety or XPIA regression cases when fixing safety gaps.
- **Privacy and security:** Redact secrets and SAS tokens in trace results, keep `LogSanitizationFilter` active, log metadata only rather than raw prompts or answers in server and frontend logs, and keep evaluation datasets free of PII and secrets.
- **Transparency:** Ground Q&A answers in retrieved sources with citations instead of fabricating policies or links, and preserve the Evolution Agent AI-generated provenance footer on external issues and comments.
- **Accountability:** Require human review before merging KB or doc changes, keep write kill switches and Logic App disable controls intact, and flag Restricted/Sensitive Use review if a change evaluates individuals or makes consequential decisions.
- **Fairness and inclusiveness:** Treat all contributors equitably, avoid storing or ranking by personal attributes, and keep Teams responses clear, concise, and accessible across regions and channels.

## Containers, threat model, and docs

- Run hosted server and agent containers as non-root `USER` where supported and verify downloaded binaries or archives with SHA-256 checksums.
- Update `tools/sdk-ai-bots/azure-sdk-qa-bot-agent/SECURITY.md` in the same PR—and flag updates to `Chatbot-Threat-Model.md` and `.tm7` in `Azure/azure-sdk-pr`—when changing trust boundaries, identities or RBAC, routes, models, external endpoints, memory or direct-AOAI flows, or write-capable tools.

