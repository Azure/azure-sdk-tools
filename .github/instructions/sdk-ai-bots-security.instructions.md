---
description: "Security requirements for tools/sdk-ai-bots feature development and Copilot code review"
applyTo: "tools/sdk-ai-bots/**"
---

# Chatbot security requirements

Apply these requirements when adding, modifying, or reviewing code and templates under `tools/sdk-ai-bots/`. Read `tools/sdk-ai-bots/azure-sdk-qa-bot-agent/SECURITY.md` when changing routes, auth, agent tools, or external integrations.

## Route and caller authorization

- Every FastAPI route or `APIRouter` in `azure-sdk-qa-bot-agent` (except `/ping`) must attach `Depends(require_service_caller)` for bot/Logic App/pipeline endpoints or `Depends(require_dashboard_caller)` for read-only user dashboard endpoints, with coverage in `tests/route_auth_test.py`.
- Inbound endpoints on `azure-sdk-qa-bot` (`/api/messages`) must enforce Bot Framework JWT validation or `createEntraCallerMiddleware` with `allowedEntraCallerAppIds`, and validate outbound backend URLs with `validateBackendEndpoint` before attaching Managed Identity tokens.

## Credentials, subprocesses, and shell execution

- Use passwordless Entra Managed Identities (`utils/azure_credential.py`) and Key Vault-signed GitHub App tokens (`utils/runtime_env.py`); never introduce static API keys, SSH keys, or unguarded `GITHUB_TOKEN` fallbacks in production/hosted code.
- Pass `build_mcp_subprocess_env()` when spawning stdio MCP subprocesses so unrelated environment variables and shell functions are stripped.
- Never run `git` or external commands with `shell=True` or `execSync`; use argument arrays (`execFileSync(..., { shell: false })`) with path-traversal and leading-`-` argument checks.

## Outbound writes, URLs, and data privacy

- Route Evolution Agent write tools through `ToolInputSanitizationMiddleware` and `EvolutionWritePolicyMiddleware` (fail-closed allowlists), and restrict KB edits/replays to candidate-sandbox clients.
- Use Foundry hosted `web_search` with domain allowlists (`config/web-search-domains.yaml`) rather than direct outbound HTTP fetches from agent containers; keep `follow_redirects=False` and `validate_teams_image_url` checks on Teams image handling.
- Validate App Insights `trace_id` values against `^[0-9a-fA-F]{32}$` before KQL queries, keep `LogSanitizationFilter` active, and never log raw user prompts, answers, or secrets.

## Containers and documentation

- Keep hosted server/agent containers running as non-root `USER` (where supported by the runtime) and verify downloaded binaries/archives with SHA-256 checksums.
- Update `tools/sdk-ai-bots/azure-sdk-qa-bot-agent/SECURITY.md` in the same PR whenever adding routes, external destinations, or write-capable tools.
