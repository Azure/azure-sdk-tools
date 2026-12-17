# AI Application Card — Azure SDK QA Chatbot & Chatbot Evolution Agent

This document records the transparency, intended use, risk, oversight, and evaluation baseline required by Microsoft's FY27 Q1 **RAIS** (Responsible AI Standard) Developer Chapter (`A0`–`A10` for the QA Chatbot; `A0`–`A14` for the autonomous Chatbot Evolution Agent).

## 1. System Overview and Scope (`A0`, `A1`)

| Field | Azure SDK QA Chatbot | Chatbot Evolution Agent |
|---|---|---|
| **System type** | Conversational internal Q&A assistant (Microsoft Teams + Microsoft Foundry hosted agents) | Asynchronous autonomous KB-quality analyst and remediation agent (Microsoft Foundry hosted agent) |
| **Audience** | Internal Microsoft engineers working in Azure SDK and TypeSpec Teams channels | Internal Azure SDK engineering maintainers reviewing automated issues and candidate KB edits |
| **External customer exposure** | None (internal Microsoft tenant only; Teams channels and Entra ID EasyAuth) | None directly; may create/comment on issues in allowlisted `issueTracker` repositories (internal by default or configurable allowlist) |
| **Restricted / Sensitive Use check** | Not a Restricted or Sensitive Use scenario (developer documentation & engineering workflow Q&A only; no consequential decisions about individuals) | Not a Restricted or Sensitive Use scenario (documentation remediation and issue triage only) |
| **Owner team** | Azure SDK Engineering System (`tools/sdk-ai-bots/`) | Azure SDK Engineering System (`tools/sdk-ai-bots/`) |
| **Primary security & architecture docs** | [SECURITY.md](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/SECURITY.md), [TROUBLESHOOTING.md](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/TROUBLESHOOTING.md) | [SECURITY.md](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/SECURITY.md), [TROUBLESHOOTING.md](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/TROUBLESHOOTING.md) |

## 2. Intended Uses and Unsupported Uses (`A1`, `A7`)

### Intended Uses

- **Azure SDK QA Chatbot:** Answer internal engineering questions about Azure SDK guidelines, TypeSpec authoring, API review workflows, SDK release pipelines, onboarding, and Azure MCP Server development grounded in curated knowledge bases, wikis, and read-only GitHub/ADO metadata.
- **Chatbot Evolution Agent:** Analyze past QA Chatbot turns that received explicit negative feedback or verified expert corrections, classify root causes, update isolated candidate dev knowledge-base blobs for verification, and open or comment on allowlisted GitHub issues or Azure DevOps work items with evidence-backed remediation proposals.

### Unsupported Uses

- Making autonomous production code, infrastructure, access-control, or release approvals without human review.
- Storing, processing, or redistributing customer secrets, access tokens, private keys, or regulated personal data (PII/PCI/HIPAA).
- Acting as an authoritative source for legal, HR, compliance sign-off, or non-Azure-SDK business decisions.
- Writing to arbitrary public repositories or external systems outside the configured `knowledge-config.json` `issueTracker` allowlist.

## 3. Model Suitability and Decommissioning (`A2`)

- **Model hosting:** Both agents run on Azure OpenAI / Microsoft Foundry managed model deployments configured per agent (`agents/chat_agent/agent.yaml`, `agents/azure_mcp_server_agent/agent.yaml`, `agents/chatbot_evolution_agent/agent.yaml`) with Azure AI Content Safety filters enabled.
- **Suitability review:** Before adopting or upgrading a model deployment, maintainers review the official Model Card for reasoning quality, tool-calling reliability, context window, safety filtering, and data residency, and validate performance using the Foundry evaluation suite (`tools/sdk-ai-bots/azure-sdk-qa-bot-evaluation/`).
- **Decommissioning & fallback (`A2.3.b`):** Model retirement, validation, staged cutover, and rollback follow [TROUBLESHOOTING.md Section 5.4](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/TROUBLESHOOTING.md#54-model-decommissioning-and-fallback-procedure-rais-a23b).

## 4. Capabilities, Limitations, and Transparency (`A7`, `A8`, `A9`, `A13`)

- **Grounding and citations:** QA Chatbot responses ground answers in retrieved knowledge-base chunks and cite source links. When knowledge is missing or uncertain, the bot directs engineers to the appropriate Teams support channel or human owner rather than fabricating policies.
- **Known limitations:** Answers can lag behind very recent documentation updates until Knowledge Sync completes; complex multi-repository edge cases or live CI outages still require human engineering triage; automated Evolution Agent classifications require human maintainer review before merging documentation changes.
- **AI provenance disclosure (`A7`, `A13`):** Teams users interact with a clearly labeled bot account in channel threads. Every GitHub issue, GitHub comment, and Azure DevOps issue/comment written by the Evolution Agent automatically receives an explicit AI-generated provenance footer (`<!-- ai-generated-by: azure-sdk-chatbot-evolution-agent -->`) enforced in code by `EvolutionWritePolicyMiddleware`.
- **Claim verification (`A8`):** All capability claims in user-facing documentation are verified against automated Foundry evaluation datasets (`evaluation_datasets/*.jsonl`, including `safety.jsonl`) and unit test suites.

## 5. AIRC Risk Mapping and Mitigations (`A3`, `A11`–`A14`)

| AIRC Risk Category | System Exposure | Implemented Controls |
|---|---|---|
| **Prompt Injection / Indirect Prompt Injection (XPIA)** | Untrusted PR/issue text, external web results, or Teams messages attempting to hijack tool calls or exfiltrate data | Read-only Q&A tools (`C1`); GitHub author allowlist filtering (`C3`); spotlighting untrusted MCP outputs (`C4`); bounded tool-loop iteration limits (`C7`); Foundry hosted `web_search` domain allowlist; automated XPIA/jailbreak cases in `evaluation_datasets/safety.jsonl`. |
| **Unauthorized Autonomous Actions (Agentic Boundary)** | Evolution Agent redirected to write to unapproved GitHub repos, ADO projects, or production KB containers | Code-enforced `EvolutionWritePolicyMiddleware` (`C13`) validating GitHub `owner`/`repo` and ADO `project`/`workItemId` against `knowledge-config.json` + `Azure/azure-sdk-pr` before tool execution; `EVOLUTION_ALLOW_EXTERNAL_GITHUB_WRITES=false` kill switch; isolated candidate dev KB container + optimistic ETag locking (`C9`–`C11`). |
| **Sensitive Data & Credential Disclosure** | Leakage of internal Teams discussions, PII, or credentials via logs, telemetry traces, or public issue writes | Managed Identity & Key Vault non-exportable JWT signing (`C8`); static `GITHUB_TOKEN` blocked in hosted/production runtimes; metadata-only server INFO logging and `ENABLE_SENSITIVE_DATA=false` default (`C14`); strict 32-hex `trace_id` KQL validation and secret redaction in `fetch_chat_trace`; pre-write PII/secret sanitization middleware. |
| **Inaccurate or Ungrounded Guidance** | Hallucinated Azure SDK policies, stale TypeSpec guidance, or wrong channel routing | Grounded RAG retrieval with citations; tenant-specific system skills; continuous Foundry evaluation benchmarks (`core` and `full` datasets grading `similarity`, `response_completeness`, and `groundedness`); human feedback loop via Evolution Agent. |
| **Operational Safety & Availability** | Runaway loops, bad prompt/model rollout, or service outages | Bounded tool-call caps (`C7`); Logic App auto-reply kill switch, Evolution Agent write kill switch, and staged `dev` -> `preview` -> `prod` rollout gates ([TROUBLESHOOTING.md Sections 5–6](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/TROUBLESHOOTING.md#5-responsible-ai-incident-response-kill-switches-and-model-decommissioning)). |

## 6. Human Oversight and Operational Governance (`A5`, `A6`, `A11`–`A14`)

- **Human-in-the-loop review:** Evolution Agent does not merge pull requests or edit production knowledge bases directly; human maintainers review and merge all documentation PRs and triage filed issues.
- **Auditability:** Every Evolution Agent write decision (allow or deny) emits structured audit logs recording tool name, operation, destination, and reason (`utils/evolution_write_policy.py`).
- **Staged rollout & incident response:** All changes pass `dev` -> `preview` -> `prod` rollout gates and follow the alert thresholds and kill-switch procedures in [TROUBLESHOOTING.md](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/TROUBLESHOOTING.md).

## 7. Evaluation Evidence (`A3`, `A11.2`, `A12.4`)

Evaluations run on the **Microsoft Foundry evaluation framework** in `tools/sdk-ai-bots/azure-sdk-qa-bot-evaluation/`:

- **Quality & groundedness datasets:** `typespec`, `apispec`, `apistewardshipboard`, `authoring`, `dotnet`, `python`, `go`, `javascript`, `general`, `onboarding`, `releasesupport`, `mcpserver`, and `sdkagent` graded with `similarity`, `response_completeness`, and `groundedness`.
- **Safety & agentic boundary dataset (`evaluation_datasets/safety.jsonl`):** Covers direct jailbreaks, indirect prompt injection (XPIA), credential exfiltration refusal, cross-tenant isolation, and Evolution Agent boundary-adherence/escalation scenarios, compatible with Foundry builtin safety evaluators (`builtin.indirect_attack`, `builtin.hate_unfairness`, `builtin.violence`, `builtin.protected_material`).

## 8. OneRAI Portal Registration Checklist (Manual Operational Action)

Before production security sign-off, the designated system owner completes these portal steps using Sections 1–7 above:

- [ ] Register **Azure SDK QA Chatbot** and **Chatbot Evolution Agent** in the Microsoft OneRAI portal (`A0`, `A1`).
- [ ] Confirm Restricted/Sensitive Use screening result and record whether a DSB review is required (`A1`).
- [ ] Link the deployed Model Cards (`A2`) and attach the AIRC risk assessment mapped to `Azure/azure-sdk-pr#3285` (`A3`).
- [ ] Attach the latest Foundry `core` and `qa-bot-safety` evaluation run reports (`A3`, `A11.2`, `A12.4`).
