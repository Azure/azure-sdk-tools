---
description: "Security, threat-model, and Responsible AI requirements for tools/sdk-ai-bots feature development and Copilot code review"
applyTo: "tools/sdk-ai-bots/**"
---

# Chatbot security and Responsible AI requirements

Apply these requirements when adding, modifying, or reviewing code, prompts, pipelines, or templates under `tools/sdk-ai-bots/`. Read `tools/sdk-ai-bots/azure-sdk-qa-bot-agent/SECURITY.md` before changing routes, identities, agent tools, memory, or external integrations.

## Route, caller, and RBAC boundaries

- Every FastAPI route or `APIRouter` in `azure-sdk-qa-bot-agent` (except `/ping`) must attach `Depends(require_service_caller)` (`idtyp=app` allowlist) or `Depends(require_dashboard_caller)` (`idtyp=user` + `Dashboard.Reader`), with coverage in `tests/route_auth_test.py`.
- Keep OpenAPI/Swagger endpoints disabled (`docs_url=None`, `redoc_url=None`, `openapi_url=None`), single-tenant EasyAuth (`allowedTenants`), and App Service IP restrictions + TLS 1.2 enabled.
- Inbound `azure-sdk-qa-bot` endpoints (`/api/messages`) must enforce Bot Framework JWT validation or `createEntraCallerMiddleware` (`allowedEntraCallerAppIds` + `isTrustedServiceUrl`), and validate outbound backend URLs with `validateBackendEndpoint` before acquiring or sending Managed Identity tokens.
- Keep Q&A agents read-only (least-privilege Blob/Search/AOAI Reader roles and read-only MCP tool allowlists); restrict write-capable Evolution Agent RBAC strictly to candidate sandbox resources.

## Credentials, subprocesses, shell, and path safety

- Use passwordless Entra Managed Identities (`utils/azure_credential.py`, `AZURE_CLIENT_ID`) and Key Vault `Sign`/`Verify` GitHub App tokens (`utils/runtime_env.py`); never introduce static API keys, SSH keys, local-auth fallbacks (`disableLocalAuth: true`), or unguarded `GITHUB_TOKEN` overrides in production/hosted code.
- Pass `build_mcp_subprocess_env()` when spawning stdio MCP subprocesses (`ado_mcp_tools.py`, `azsdk_mcp_tools.py`) so unrelated environment variables and `()` shell functions are stripped.
- Run external commands shell-free (`execFileSync(..., { shell: false })`, `--` separators, leading-`-` branch rejection); never use `execSync` or `shell=True`.
- Validate repository-derived paths, frontmatter `permalink` values, and Blob keys against traversal (`..`, `.`, backslashes, NUL bytes, drive/absolute paths) and verify canonical `realpathSync` containment.

## Prompt injection, memory trust, and outbound boundaries

- Route Evolution Agent external writes through `ToolInputSanitizationMiddleware` (`SanitizationPolicy.PUBLIC`/`INTERNAL`) and fail-closed `EvolutionWritePolicyMiddleware` (`knowledge-config.json` allowlists, `EVOLUTION_ALLOW_EXTERNAL_GITHUB_WRITES`, audit logs, AI provenance footer); restrict KB edits/replays to candidate sandbox clients with path and ETag checks.
- Wrap untrusted external MCP outputs in `<untrusted_tool_output>` (`utils/tool_security.py`), filter GitHub authored bodies by author association, inject retrieved memories strictly as `user`-role `<memory_context>` (never `system`), and gate shared `experience-episodes` extraction on `is_trusted_team_member`.
- Use Foundry hosted `web_search` with curated `config/web-search-domains.yaml` instead of container HTTP fetches; keep `follow_redirects=False`, 5 MiB limits, and `validate_teams_image_url` / current-message scoping on Teams and Graph image URLs.

## Responsible AI, telemetry privacy, and containers

- **Reliability and safety:** Attach blocking `AI_FOUNDRY_RAI_POLICY_ID` to hosted agents, ensure content filtering on direct Azure OpenAI calls (`IntentionService`, `ThreadMemoryService`, `wiki-index`), bound tool-loop iterations, and add safety/XPIA regression cases to `azure-sdk-qa-bot-evaluation/` when fixing safety gaps.
- **Privacy and telemetry:** Validate App Insights `trace_id` values against `^[0-9a-fA-F]{32}$` before constructing KQL and recursively redact secrets/SAS tokens in trace outputs (`fetch_chat_trace`); keep `LogSanitizationFilter` active, log metadata only (never raw prompts, answers, or secrets), and use non-PII data in evaluation datasets.
- **Transparency and accountability:** Ground Q&A answers in retrieved sources with citations rather than fabricating policies or links, preserve the Evolution Agent AI-generated provenance footer and human review before merging changes, and keep kill switches (`EVOLUTION_ALLOW_EXTERNAL_GITHUB_WRITES=false`, Logic App disable) working.
- **Containers:** Run hosted server/agent containers as non-root `USER` where supported and verify downloaded binaries/archives with SHA-256 checksums.

## Threat model and documentation sync

- Update `tools/sdk-ai-bots/azure-sdk-qa-bot-agent/SECURITY.md` in the same PR—and flag updates to `Chatbot-Threat-Model.md` / `.tm7` in `Azure/azure-sdk-pr`—whenever changing trust boundaries, identities/RBAC, routes, external endpoints, direct-AOAI/memory flows, or write-capable tools.
