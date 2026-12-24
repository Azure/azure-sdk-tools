---
description: "System-layered security, threat-model, and Microsoft Responsible AI requirements for tools/sdk-ai-bots feature development and Copilot code review"
applyTo: "tools/sdk-ai-bots/**"
---

# Chatbot security and Responsible AI requirements

Apply these requirements to the system layer you are designing, modifying, or reviewing under `tools/sdk-ai-bots/`. See [azure-sdk-qa-bot-agent/SECURITY.md](../../tools/sdk-ai-bots/azure-sdk-qa-bot-agent/SECURITY.md) for current control details and [Microsoft Responsible AI Principles](https://www.microsoft.com/ai/principles-and-approach) for the RAI baseline.

## 1. Ingress and APIs (`azure-sdk-qa-bot`, `server.py`, Logic Apps)

- Require explicit authentication and caller-role authorization in code on every HTTP route, webhook, or trigger; never rely solely on network/IP filters, obscurity, or scheduling.
- Reuse `require_service_caller` for backend service endpoints, `require_dashboard_caller` for read-only user endpoints, and Bot Framework JWT or Entra caller validation on frontend endpoints, with authorization tests in `tests/route_auth_test.py`.
- Minimize exposed attack surface by disabling unneeded schema, debug, or anonymous endpoints, restricting access to the corporate tenant, and validating inbound callback or service URLs against trusted hosts.

## 2. Agents, LLM, and Memory (`agents/*`, `ChatService`, Direct LLM, Memory)

- Never treat LLM prompts or instructions as a security boundary; enforce permissions, destination allowlists, and output/write controls in deterministic code or middleware.
- Treat user messages, attachments, and external content as untrusted data: spotlight or filter untrusted inputs before model consumption and cap tool-loop iterations.
- **Reliability and transparency (RAI):** Require blocking safety guardrails on hosted agents, target content-filtered deployments on direct LLM calls without failing open on safety errors, ground answers in retrieved sources with citations, and add safety regression cases for new prompt/agent risks.
- **Memory trust boundaries:** Isolate persisted memory by trust level—gate shared experience extraction on trusted identities and inject retrieved memories strictly as untrusted user context.

## 3. Tools, Data Stores, and External Actions (MCP, DB/Search, Storage, HTTP/Git)

- **Cross-boundary writes:** Sanitize and enforce destination allowlists, sandbox isolation, AI provenance notices, kill switches, and human review before internal data or agent actions reach external or less-restricted systems (reusing `ToolInputSanitizationMiddleware` and `EvolutionWritePolicyMiddleware`).
- **Sensitive data storage:** Never persist credentials, raw user identifiers, or unnecessary PII in plaintext. Sanitize, mask, or pseudonymize them before every write.
- **Injection and storage safety:** Parameterize or validate queries across AI Search OData filters, Cosmos DB, and Application Insights KQL; enforce path and key containment on local files, frontmatter permalinks, and Blob keys; run external commands shell-free with argument arrays.
- **Outbound network and SSRF:** Prefer platform-hosted search over container HTTP fetches; enforce HTTPS host allowlists, resource/message ownership checks, disabled redirects, and byte/timeout limits on outbound calls.

## 4. Identity, Telemetry, and Runtime (Entra MI, Key Vault, Logs/Traces, Containers)

- **Least-privilege identity:** Authenticate with passwordless Entra Managed Identities and Key Vault signing, keep Q&A components read-only, isolate write-capable automation from production data planes, and never expose static secrets in code, config, URLs, or logs.
- **Subprocess isolation:** Pass an explicit minimal environment allowlist when spawning child processes such as stdio MCP servers via `build_mcp_subprocess_env()`.
- **Privacy (RAI) and runtime:** Log metadata only in application/frontend logs, redact PII and credentials across logs, traces, and evaluation datasets, run containers as non-root users where supported, and verify downloaded artifacts with checksums.

## 5. Governance, Fairness, and Threat-Model Sync

- **Accountability and fairness (RAI):** Treat contributors equitably without storing or ranking by personal attributes, keep responses clear and accessible across channels, and flag Restricted or Sensitive Use review if a feature evaluates individuals or makes consequential decisions.
- **STRIDE boundary check:** Before adding a new endpoint, identity, external dependency, memory/LLM flow, or write capability, review new trust boundaries, update `tools/sdk-ai-bots/azure-sdk-qa-bot-agent/SECURITY.md`, and flag threat-model updates in `Azure/azure-sdk-pr`.
