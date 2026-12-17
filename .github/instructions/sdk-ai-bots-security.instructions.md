---
description: "Security, threat-model, and Microsoft Responsible AI requirements for tools/sdk-ai-bots feature development and Copilot code review"
applyTo: "tools/sdk-ai-bots/**"
---

# Chatbot security and Responsible AI requirements

Apply these principles when designing, implementing, or reviewing any feature, agent, route, pipeline, or template under `tools/sdk-ai-bots/`. See [azure-sdk-qa-bot-agent/SECURITY.md](../../tools/sdk-ai-bots/azure-sdk-qa-bot-agent/SECURITY.md) for current control implementations and [Microsoft Responsible AI Principles](https://www.microsoft.com/ai/principles-and-approach) for the RAI baseline.

## 1. Minimize attack surface and enforce authorization at every entry point

- Enforce explicit authentication and caller-role authorization in application code on every HTTP route, webhook, or trigger; never rely solely on network/IP filters, obscurity, or scheduling.
- Reuse `require_service_caller` for backend service endpoints, `require_dashboard_caller` for read-only user endpoints, and Bot Framework JWT or Entra caller validation on frontend endpoints, with authorization tests in `tests/route_auth_test.py`.
- Disable unneeded public schema, debug, or anonymous endpoints and restrict access to the corporate tenant and explicit caller allowlists.

## 2. Use least-privilege identities and isolate credentials

- Authenticate with passwordless Entra Managed Identities and Key Vault signing; never embed static secrets, keys, or unguarded token overrides in code, config, URLs, or error logs.
- Grant each process, agent, and data store the narrowest permissions required; keep Q&A agents read-only and isolate write-capable automation from production data planes.
- Prevent ambient credential leakage by passing an explicit minimal environment allowlist when spawning child processes such as stdio MCP servers via `build_mcp_subprocess_env()`.

## 3. Enforce data-classification and write boundaries in code

- Never treat LLM prompts or instructions as a security boundary; enforce authorization, destination allowlists, and sanitization in deterministic code or middleware before tool execution.
- Prevent sensitive internal data from crossing to less-restricted destinations without sanitization and explicit policy or human approval; reuse `ToolInputSanitizationMiddleware`, `EvolutionWritePolicyMiddleware`, and candidate-sandbox isolation for write-capable agents.
- Keep persistent memory, shared knowledge, and telemetry isolated by trust level: gate shared-memory extraction on trusted identities, inject retrieved memories strictly as untrusted user context, and never log raw secrets or unredacted sensitive payloads.

## 4. Validate all untrusted inputs, paths, queries, and outbound requests

- Treat user input, Teams attachments, external repositories/issues, LLM outputs, and tool arguments as untrusted data.
- Spot-wrap untrusted external tool outputs and filter untrusted third-party bodies before passing them to models.
- Parameterize or strictly validate queries before execution across Azure AI Search OData filters, Cosmos DB queries, and Application Insights KQL.
- Execute external commands shell-free with argument arrays and `--` separators, and validate all file paths, frontmatter permalinks, and Blob keys against traversal and outside-root writes.
- Prevent SSRF and confused-deputy fetches: prefer platform-hosted search over container HTTP requests, validate URL schemes/hosts against explicit allowlists, verify resource/message ownership, disable HTTP redirects, and enforce byte/timeout limits.

## 5. Apply Microsoft Responsible AI principles

- **Reliability and safety:** Require blocking safety guardrails on hosted agents, use content-filtered deployments on direct LLM calls without failing open on safety errors, cap agent tool loops, and add regression tests for safety or prompt-injection risks.
- **Privacy and security:** Minimize persisted and logged data to operational metadata, redact PII and credentials across logs, traces, and external writes, and keep evaluation datasets free of secrets and PII.
- **Transparency:** Ground responses in retrieved evidence with citations instead of guessing, and attach clear AI-generated provenance notices to automated external issues or comments.
- **Accountability:** Require human review before merging automated documentation or knowledge changes, preserve operational kill switches, and flag Restricted or Sensitive Use review if a feature evaluates individuals or makes consequential decisions.
- **Fairness and inclusiveness:** Treat contributors equitably without storing or ranking by personal attributes, and keep responses clear, concise, and accessible across channels.

## 6. Harden containers and review threat boundaries

- Run containers as non-root users where supported and verify downloaded artifacts with checksums.
- Before adding a new endpoint, identity, external integration, LLM/memory flow, or write capability, walk STRIDE across each new trust boundary, update `tools/sdk-ai-bots/azure-sdk-qa-bot-agent/SECURITY.md`, and flag threat-model updates in `Azure/azure-sdk-pr`.

