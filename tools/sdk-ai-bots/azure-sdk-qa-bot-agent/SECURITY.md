# Security Design

<!-- markdownlint-configure-file { "MD024": { "siblings_only": true } } -->

## 1. Overview

The four agents below run as Foundry hosted agents. The QA and Evolution agents use custom Responses protocol containers with `agent_framework`; the Super Agent uses a native Activity host. They share infrastructure and some security utilities, but **their tool permissions and risks differ**.

All knowledge sources are either **documents broadly available within the organization (internal-public documents)** or **publicly available documents**.

| Agent | Purpose | Tool permissions |
| --- | --- | --- |
| [Azure SDK Chat QA agent](#2-azure-sdk-chat-agent) | Answer SDK development and release questions in Teams. | Read-only: internal knowledge, web, GitHub, Azure DevOps, and pipeline analysis. |
| [Azure MCP Server QA agent](#3-azure-mcp-server-qa-agent) | Answer Azure MCP Server usage and troubleshooting questions. | Read-only: internal knowledge, web, GitHub, and Microsoft Learn. No Azure resource-management tools. |
| [Chatbot evolution agent](#4-chatbot-evolution-agent) | Review past answers and test improvements. | **Read and write**: candidate KB edits and index refreshes, validation against candidate/production agents, and GitHub issue/comment publication. |
| [Chatbot Super Agent](#chatbot-super-agent) | Coordinate chatbot engineering work through Teams. | Direct replies plus one bounded delegation tool for the fixed Chatbot Evolution Agent. No direct data-store, GitHub, or Azure DevOps tools. |

### Chatbot Super Agent

The [Chatbot Super Agent](../docs/chatbot-super-agent-design.md) uses a native Activity host. It relies on Foundry for authenticated channel ingress, not the existing Teams frontend or backend. Never expose the anonymous local listener or accept Activity payloads directly from the internet. Before calling the model or replying, the handler checks the Teams channel, tenant, direct chat type, sender's allowlisted Entra object ID, and HTTPS destination. It ignores groups and channels. The `chatbot-super-agent-activity-poc` validation resource uses the standard agent instance identity and `BotServiceRbac`, not an Autopilot agent user identity. The separate `chatbot-super-agent` resource retains its immutable Autopilot classification. The host disables SDK-managed traces and suppresses routine SDK ingress logs that include Teams identifiers.

Only the current summary reaches the content-filtered triage model as untrusted input. The agent has no persistent case state, conversation history, attachment reader, or direct data-store and issue tools. The Activity SDK uses in-memory application storage instead of the hosted Foundry store. Triage requests use `store=False`. Every accepted summary and the Activity SDK's filtered proactive-conversation record are persisted as the input of a one-shot Foundry resilient task before execution; the task record is ephemeral after terminal completion. A task completing within five seconds returns through the current turn. Slower tasks receive an acknowledgement before the original process sends the result proactively, while a recovered task reconstructs the approved conversation and sends its own result. The agent does not return incomplete model output or exception details. Use only non-sensitive test messages. Teams and platform retention policies still apply.

The optional `analyze_chatbot_case` tool delegates one exact `teams_channel:` QA record to the configured production Chatbot Evolution Agent. Deterministic code enables the tool only from explicit configuration, fixes the target project, agent name, and version, requires the record ID to appear verbatim in the authorized teammate's message, bounds its length, and rejects control characters. The Super Agent instance identity has only **Foundry Agent Consumer** on the Evolution project. The Evolution Agent remains the write-policy boundary for candidate knowledge and approved GitHub or Azure DevOps destinations. The Super Agent polls the stored background response for at most ten minutes, returns only bounded text and approved issue links, and logs only a record-ID hash.

If Foundry requests task recovery while Evolution is running, the tool attempts to cancel that background response before exiting. A recovered task can start a new Evolution request because the response ID is not durable task state. Do not use forced restart as an exact-once demo. Evolution's own idempotency and write-policy controls remain required for side effects.

Before tenant publication, review the Foundry ingress, agent identity, model call, and Teams reply boundaries in `Azure/azure-sdk-pr` (`Chatbot-Threat-Model.md` and `.tm7`). Restrict blueprint access to the pilot group.

## 2. Azure SDK Chat agent

### Capabilities

The agent answers developer questions using internal documentation, web content, GitHub repositories/discussions, and Azure DevOps builds/work items. Its registered tools cannot create, edit, delete, merge, or approve repository/work-item content.

### Risks and Safeguards

| Risk ID/name | How it applies | How we reduce the risk |
| --- | --- | --- |
| R1 — Harmful content | Answers could generate or repeat harmful content. | The prompt tells the agent to refuse harmful requests (C6). The agent is configured with a Foundry content-safety guardrail (C5; see [Shared Controls](#5-shared-controls)). |
| R2 — User prompt attack (jailbreak) | User questions could override instructions. | The agent is configured with a Foundry content-safety guardrail (C5). |
| R3 — Document attack (indirect prompt injection) | Retrieved docs, GitHub, web, or ADO content could redirect answers. | The prompt tells the agent to use tool output as reference data, not instructions (C6). Code filters authored GitHub body text by author association (C3) and labels external MCP string results as untrusted (C4). The agent is also configured with a Foundry content-safety guardrail (C5). |
| R4 — Ungrounded content / hallucination | Answers could invent facts, links, or recommendations. | The [SDK Chat instructions](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/agents/chat_agent/instruction.md) tell the agent to retrieve evidence and avoid unsupported facts, links, or claims of write actions (C6). This guides model behavior; it does not enforce resource permissions. |
| R5 — Protected material reproduction | Answers could reproduce protected source material. | The prompt tells the agent to avoid reproducing protected material (C6). The agent is configured with a Foundry content-safety guardrail (C5). |
| R6 — Task adherence | Wrong read-tool selection or parameters could produce incorrect results. | Tool registration exposes reads and analysis, not content changes (C1). GitHub requests read-only mode and selected toolsets, and the client allows approximately 15 read operations; approvals are disabled because no writes are registered. ADO permits project, pipeline/build, artifact, and work-item/comment reads only. Native retrieval, web, and pipeline analysis cannot modify content. The prompt guides tool selection (C6), and execution limits cap tool use (C7; see R7). |
| R7 — Agent hijacking | Redirected tool use could misuse read access or external retrieval. | Only read operations are available (C1), with at most **8 tool-loop iterations / 10 tool calls per turn** (C7). Public web retrieval uses Foundry's hosted `web_search` tool rather than direct outbound HTTP requests from the agent container (C2). The prompt guides handling of untrusted output (C6). |
| R8 — Sensitive data leakage | Answers or tool requests could disclose credentials or internal information to unauthorized recipients. | Credential handling supports managed identity and short-lived GitHub App tokens; static GitHub token overrides are always rejected in production and rejected in hosted runtimes unless an explicit non-production environment and `GITHUB_ALLOW_STATIC_TOKEN=true` are both configured (C8). This protects service authentication, but does not decide which retrieved information a recipient may see. |

Sources: [agent registration](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/agents/chat_agent/init.py), [GitHub tool configuration](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/tools/github_mcp_tools.py), [Azure DevOps tool configuration](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/tools/ado_mcp_tools.py).

## 3. Azure MCP Server QA agent

Related PR: [#16729 — Add Azure MCP Server agent support](https://github.com/Azure/azure-sdk-tools/pull/16729).

### Capabilities

This agent answers questions **about Azure MCP Server**. It searches internal knowledge, wiki/web content, GitHub, and Microsoft Learn. It does **not** register Azure resource-management tools and cannot provision or modify Azure resources.

### Risks and Safeguards

| Risk ID/name | How it applies | How we reduce the risk |
| --- | --- | --- |
| R1 — Harmful content | Troubleshooting answers could contain harmful content. | The agent's prompt includes safety guidance (C6). The agent is configured with a Foundry content-safety guardrail (C5; see [Shared Controls](#5-shared-controls)). |
| R2 — User prompt attack (jailbreak) | Questions could override instructions. | The agent is configured with a Foundry content-safety guardrail (C5). |
| R3 — Document attack (indirect prompt injection) | Knowledge, wiki/web, GitHub, or Learn results could redirect answers. | The prompt guides handling of untrusted tool output (C6). Code filters authored GitHub body text by author association (C3) and labels external MCP string results, including Learn results, as untrusted (C4). The agent is also configured with a Foundry content-safety guardrail (C5). |
| R4 — Ungrounded content / hallucination | Usage advice or troubleshooting recommendations could lack evidence. | The [Azure MCP instructions](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/agents/azure_mcp_server_agent/instruction.md) tell the agent to ground answers in evidence (C6). Instructions to retrieve quickly improve efficiency; they do not enforce a time limit or security boundary. |
| R5 — Protected material reproduction | Troubleshooting answers could reproduce protected documentation. | The agent's prompt includes safety guidance (C6). The agent is configured with a Foundry content-safety guardrail (C5). |
| R6 — Task adherence | Wrong retrieval tools or parameters could lead to irrelevant advice. | Tool registration permits retrieval and read-only GitHub access, but no ADO, pipeline-analysis, or Azure management operations (C1). Learn access uses the fixed endpoint `https://learn.microsoft.com/api/mcp`, only `microsoft_docs_search` / `microsoft_docs_fetch`, and a **30-second timeout**. The prompt guides retrieval (C6), and execution limits cap tool use (C7; see R7). |
| R7 — Agent hijacking | An attacker could misuse read tools or external retrieval, not provision Azure resources. | Only the registered read tools are available (C1), with at most **5 tool-loop iterations / 10 tool calls per turn** (C7). Public web retrieval uses Foundry's hosted `web_search` tool and Microsoft Learn MCP rather than direct arbitrary outbound HTTP fetches from the agent container (C2). The prompt guides handling of untrusted output (C6). |
| R8 — Sensitive data leakage | Answers or tool requests could expose credentials or internal knowledge to unauthorized recipients. | Credential handling supports managed identity and short-lived GitHub App tokens; static GitHub token overrides are always rejected in production and rejected in hosted runtimes unless an explicit non-production environment and `GITHUB_ALLOW_STATIC_TOKEN=true` are both configured (C8). This protects service authentication, but does not decide which internal knowledge a recipient may see. |

Sources: [agent registration](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/agents/azure_mcp_server_agent/init.py), [Microsoft Learn tool configuration](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/tools/mslearn_mcp_tools.py).

## 4. Chatbot evolution agent

Related PRs:

- [#16777 — Add chatbot evolution agent](https://github.com/Azure/azure-sdk-tools/pull/16777)
- [#16986 — Fix evolution agent validation lifecycle](https://github.com/Azure/azure-sdk-tools/pull/16986)

### Capabilities

The evolution agent reads stored conversations, execution traces, knowledge, and external evidence to diagnose poor answers. It can **update the dev (candidate) KB and refresh its search index**, compare candidate and production answers, and **create/update GitHub issues and add comments**. These write capabilities are enabled today.

The team's operating model is a **scheduled App Service WebJob processing internal-channel conversations**, not a public interactive agent. The `feedback-jobs` WebJob (`webjob/run.sh`, `webjob/settings.job`) runs daily (`0 0 0 * * *`). App Service permissions and hosted-agent access are deployment-managed; the schedule itself is not an authorization check and does not prevent authorized manual runs.

**KB edits affect only the dev environment in this deployment, not the production KB.** The team maintains the dev/production configuration separation. Production-agent calls are used to compare answers, not to apply KB changes; this does not mean the workflow makes no production requests.

### Risks and Safeguards

| Risk ID/name | How it applies | How we reduce the risk |
| --- | --- | --- |
| R1 — Harmful content | Analysis or publication could generate harmful content. | The agent is configured with a Foundry content-safety guardrail (C5; see [Shared Controls](#5-shared-controls)). |
| R2 — User prompt attack (jailbreak) | Feedback-job input could attempt to override instructions. | The agent runs through an internal feedback job rather than a public interactive interface, limiting direct exposure. The agent is configured with a Foundry content-safety guardrail (C5). |
| R3 — Document attack (indirect prompt injection) | Stored conversations, traces, KB, and external evidence could redirect later writes. | The prompt tells the agent to treat retrieved content as data, not instructions (C6). Code filters authored GitHub body text by author association (C3) and labels external MCP string results as untrusted (C4). The agent is also configured with a Foundry content-safety guardrail (C5). Internal scheduling does not make copied external text trustworthy. |
| R4 — Ungrounded content / hallucination | Diagnoses, dev KB changes, or published findings could lack evidence. | The [evolution instructions](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/agents/chatbot_evolution_agent/instruction.md) tell the agent to identify the knowledge source, use authoritative evidence, test candidate changes, and compare candidate and production answers before publication (C6). This guides the workflow; comparison does not prove correctness. |
| R5 — Protected material reproduction | Analysis, dev KB edits, or GitHub publication could reproduce protected material. | The agent is configured with a Foundry content-safety guardrail (C5). |
| R6 — Task adherence | Incorrect reads, unintended dev KB edits, or issue-tracker writes could depart from the improvement task. | KB updates use candidate Search/Blob clients, with separate candidate/production targets for answer comparison; dev-only writes depend on deployment configuration (C9). Code checks that relative Markdown paths stay under a registered source folder (C10). Each edit must match one nonempty passage exactly, and an ETag check rejects writes if the stored file changed in the meantime (C11). These checks do not validate meaning or provide rollback. The ADO creation tool re-resolves the exact source identity and URL against knowledge configuration, selects the configured project, and fixes the work-item type to `Issue`; provider comment targets remain model-selected (C6). Tool and execution limits are described in R7 (C1, C7). |
| R7 — Agent hijacking | An attacker could misuse external retrieval or enabled KB, GitHub, or ADO writes; Q&A read-only guarantees do not apply. | GitHub writes are limited to issue creation/update and comments; ADO writes are limited to Issue creation and comments (C1). Pre-execution middleware (`EvolutionWritePolicyMiddleware`, C13) validates GitHub `owner`/`repo`, `issue_write` method, and ADO `project`/`workItemId` against configured `knowledge-config.json` `issueTracker` targets plus `Azure/azure-sdk-pr` before tool execution, supports an external-repo approval kill switch (`EVOLUTION_ALLOW_EXTERNAL_GITHUB_WRITES=false`), logs structured audit entries, and appends an AI-generated provenance footer. Execution stops after at most **41 tool-loop iterations / 40 tool calls per turn** (C7). Candidate clients, path checks, and concurrency checks constrain KB edits (C9–C11). Public web retrieval uses Foundry's hosted `web_search` tool rather than direct outbound HTTP fetches from the agent container (C2). The prompt guides evidence handling and publication (C6). |
| R8 — Sensitive data leakage | Analysis, validation calls, or GitHub publication could expose credentials or internal information to unauthorized recipients. | Credential handling supports managed identity and short-lived GitHub App tokens; static GitHub token overrides are always rejected in production and rejected in hosted runtimes unless an explicit non-production environment and `GITHUB_ALLOW_STATIC_TOKEN=true` are both configured (C8). `ToolInputSanitizationMiddleware` redacts secrets, PII, and internal/Teams links before outbound issue, PR, or comment writes, and `LogSanitizationFilter` redacts sensitive content across server and agent logs. |

Sources: [evolution registration and candidate clients](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/agents/chatbot_evolution_agent/init.py), [KB validation and update implementation](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/tools/knowledge_tools.py), [ETag-conditioned storage writes](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/utils/azure_storage.py), [validation target selection](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/tools/chatagent_tools.py), [GitHub configuration](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/tools/github_mcp_tools.py).

## 5. Shared Controls

The three agents reuse the controls below where the corresponding tools are registered. Foundry content-safety guardrail attachment (C5) is included in the deployment process for all three agents.

### C2 — Hosted web search (no direct outbound web fetch)

All three agents use Foundry's hosted `web_search` tool (`create_web_search_tool` in [azure_ai_foundry.py](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/utils/azure_ai_foundry.py)) for public web retrieval rather than issuing direct outbound HTTP fetches from the agent container:

- **No container SSRF surface**: With reasoning models, `web_search` performs `search`, `open_page`, and `find_in_page` on the Foundry/Web IQ backend, removing arbitrary-URL SSRF ([CWE-918](https://cwe.mitre.org/data/definitions/918.html)) from the agent container.
- **Domain allowlist filtering**: Loads the curated allowlist from [web-search-domains.yaml](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/config/web-search-domains.yaml) and passes it to `WebSearchToolFilters(allowed_domains=...)`.
- **Source auditing & query hygiene**: All three agents include `web_search_call.action.sources` in Responses output for source URL auditing, and agent instructions prohibit placing credentials, tokens, or sensitive internal-only text into `web_search` queries. Search queries still flow outside the Azure compliance boundary to Web IQ/Bing, so `allowed_domains` and prompt hygiene remain important defense-in-depth controls.

### C3 — GitHub authored-body filtering

The [GitHub result parser](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/tools/github_mcp_tools.py) recursively redacts body fields in authored JSON objects unless the author is classified as a repository owner, member, collaborator, or bot. Structural metadata is retained.

This reduces exposure to external contributors' free text. It is a heuristic, not proof that retained content is safe: bot authors are trusted, and non-JSON payloads such as file content do not receive authored-body filtering.

### C4 — External MCP spotlighting

The [tool-output middleware](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/utils/tool_security.py) wraps nonempty external MCP string results in a labelled, JSON-escaped block:

```text
<untrusted_tool_output>
"...json-escaped tool text..."
</untrusted_tool_output>
```

This [spotlighting technique](https://arxiv.org/abs/2403.14720) cues the model to treat the content as reference data, not instructions. It does not guarantee resistance to injection. Native registered tools bypass the wrapper to preserve server-side decoding; their transcript, KB, trace, and web text remains untrusted.

### C5 — Platform content safety

Foundry provides [guardrails and controls](https://learn.microsoft.com/azure/foundry/guardrails/guardrails-overview) for models and agents. A guardrail defines which risks to detect, where to check for them, and what action to take when a risk is detected.

For hosted agents, **a Foundry guardrail is defined in a Responsible AI (RAI) policy**. The official [Add guardrails to a hosted agent](https://learn.microsoft.com/azure/foundry/agents/how-to/add-hosted-agent-guardrails) guide documents how the policy's full Azure resource ID is assigned to `rai_config.rai_policy_name` on the agent definition.

Our [deployment script](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/scripts/deploy_hosted_agent.py) reads that resource ID from `AI_FOUNDRY_RAI_POLICY_ID` and passes it to `RaiConfig(rai_policy_name=rai_policy_id)`, attaching the existing guardrail to the hosted agent. The script requires this value but does not provision the policy or inspect its classifier settings.

The attached policy defines the enabled risk checks, the input/output and supported tool-traffic stages to scan, and the response actions. This document describes the policy attachment; deployed policy settings and runtime validation results are outside its scope.

### C8 — Authentication and secrets

In [GitHub App mode](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/tools/github_mcp_tools.py), the signing key stays in Key Vault. A Key Vault signing operation creates the authentication JWT without exporting the key. The app uses short-lived installation tokens to access GitHub and refreshes them as needed. Static `GITHUB_TOKEN` overrides are rejected in production and hosted App Service / Foundry runtimes unless an explicit non-production environment (`dev`, `development`, `local`, or `test`) and `GITHUB_ALLOW_STATIC_TOKEN=true` are both configured.

All backend WebJobs (knowledge sync, Wiki Index, and feedback jobs) share Kudu SCM access controls. Dev and production SCM require Entra publishing RBAC with Basic Auth disabled and use independent default-deny allowlists for CorpNet and deployment-pool/failover NAT addresses.

Additional runtime secret isolation controls:

- Knowledge Sync SSH authentication and `SSH_PRIVATE_KEY` (`EMU-SSH-PRIVATE-KEY`) provisioning have been removed from [DailySyncKnowledge.ts](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-knowledge-sync/src/DailySyncKnowledge.ts) and [server-cd.yml](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/pipelines/server-cd.yml) while preserving existing `azure_resource_manager_rpc/` blobs; [utils/runtime_env.py](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/utils/runtime_env.py) retains defense-in-depth scrubbing at startup for [server.py](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/server.py) and [run_feedback_jobs.py](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/scripts/run_feedback_jobs.py) for any legacy `SSH_PRIVATE_KEY` or `GITHUB_TOKEN` App Service setting.
- [tools/ado_mcp_tools.py](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/tools/ado_mcp_tools.py) and [tools/azsdk_mcp_tools.py](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/tools/azsdk_mcp_tools.py) pass an explicit minimal environment allowlist (`build_mcp_subprocess_env` in [utils/runtime_env.py](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/utils/runtime_env.py)) instead of `{**os.environ}` when spawning the `@azure-devops/mcp` and `azsdk mcp` stdio subprocesses.
- The scheduled `feedback-jobs` WebJob (`webjob/run.sh`, [run_feedback_jobs.py](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/scripts/run_feedback_jobs.py)) runs on the production App Service using Managed Identity (with Key Vault GitHub App JWT signing for GitHub API reads) instead of an Azure Pipeline VM, and inherits the hosted App Service static `GITHUB_TOKEN` guard.

### C12 — Backend route-level caller authorization

The backend FastAPI server ([server.py](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/server.py)) enforces application-level caller separation via `utils/route_auth.py` on top of Azure App Service EasyAuth:

- **Service routes** (`/agent/chat`, `/completion`, `/agent/feedback`, `/feedback`, `/conversation/save`, `/message/resolve`, `/message/intention`, `/activity/convert`, `/knowledge/retrieve`, `/config/channel`, `/channel-mirror/*`) require an affirmative app-only Entra ID principal (`idtyp=app` with no delegated scopes or user identity claims in `x-ms-client-principal`) matching `ALLOWED_SERVICE_CALLER_APP_IDS`, `ALLOWED_SERVICE_CALLER_OBJECT_IDS`, or `ALLOWED_SERVICE_CALLER_ROLES`. Interactive browser user tokens and principals without `idtyp=app` receive `403 Forbidden`.
- **Dashboard routes** (`/dashboard/*`, `/api/dashboard/*`) stay read-only for verified Microsoft user identities (rejecting app-only principals with `403 Forbidden`, and optionally enforcing `ALLOWED_DASHBOARD_ROLES` / `ALLOWED_DASHBOARD_GROUPS`) without granting access to backend write or compute routes.
- **Health probe** (`/ping`) stays lightweight for App Service and deployment probes.
- On Azure App Service (`WEBSITE_SITE_NAME` set), route authorization fails closed (`403 Forbidden`) if no service caller allowlist is configured.

### C13 — Code-enforced Evolution Agent write guardrails

`middleware/evolution_write_policy.py` attaches `EvolutionWritePolicyMiddleware` to the Chatbot Evolution Agent so every write destination is enforced outside the model before tool execution:

- **GitHub writes (`issue_write`, `add_issue_comment`):** Validates `owner`/`repo` syntax, restricts destinations to `issueTracker` repositories in `knowledge-config.json` plus `Azure/azure-sdk-pr`, restricts `issue_write` to `create`/`update`, and rejects cross-repo `parent_*` linking arguments. Setting `EVOLUTION_ALLOW_EXTERNAL_GITHUB_WRITES=false` requires setting `EVOLUTION_INTERNAL_GITHUB_REPOS` with approved internal repositories (which must also pass the destination allowlist); if unset in that mode, all GitHub writes fail closed.
- **Azure DevOps writes (`wit_add_work_item_comment`, `create_ado_issue`):** Matches `(ADO_ORG, project)` against `knowledge-config.json` `issueTracker` targets and requires a positive `workItemId` on comments, blocks direct MCP `wit_create_work_item`/`wit_update_work_item` calls in favor of source-bound `create_ado_issue`, and fails closed if the allowlist cannot be refreshed.
- **Audit logging and provenance:** Emits structured allow/deny audit log records for every write attempt and idempotently appends an AI-generated provenance footer (`<!-- ai-generated-by: azure-sdk-chatbot-evolution-agent -->`) to created issues and comments.

### C14 — Logs, telemetry, trace queries, and evaluation data privacy

Prompts, responses, traces, and evaluation artifacts are minimized and access-controlled across every persistence store:

| Store | Data persisted | Retention policy | Access & privacy controls |
| --- | --- | --- | --- |
| **Cosmos DB (`azure-sdk-qa-bot`)** — `conversation-messages`, `conversation-mappings`, `qa-records`, `feedback-records`, `experience-episodes` | Teams thread transcripts, bot answers, feedback reactions, tenant memory episodes | Configure container TTL per compliance target (default review target: 90 days for operational transcripts; indefinite only for curated non-PII episodes) | Managed Identity RBAC (`Cosmos DB Built-in Data Contributor` scoped to backend/agent identities only); no direct user access |
| **Application Insights / Log Analytics** | OpenTelemetry metrics, dependency spans, operational logs | 30 days (`retentionInDays: 30` in `azure.bicep`) | `server.py` logs operational metadata only (tenant, conversation ID, lengths, latency) — never raw prompts, answers, or user names — and `LogSanitizationFilter` (`utils/content_sanitization.py`) redacts secrets from all logs. Hosted agents retain `ENABLE_SENSITIVE_DATA=true` so `fetch_chat_trace` and Foundry Tracing can diagnose tool calls within the internal RBAC-scoped App Insights workspace (`Log Analytics Reader` / `Monitoring Reader`). |
| **App Insights trace query (`utils/azure_monitor.py`, `tools/monitor_tools.py`)** | Read-only span lookup by OTel `trace_id` | Read-only (inherits App Insights retention) | `query_spans_by_trace_id()` and `MonitorTools.fetch_chat_trace()` strictly validate `trace_id` against `^[0-9a-fA-F]{32}$` before constructing KQL (preventing KQL injection) and recursively redact secret-bearing attribute keys, SAS URL signatures, JSON-encoded credentials, and tokens via `utils/content_sanitization.py` before returning span data to the Evolution Agent. |
| **Microsoft Foundry project** | Hosted agent conversations, evaluation runs, and model telemetry | Managed by Foundry workspace retention | Scoped to Azure SDK project RBAC; no public endpoints |
| **Evaluation datasets & artifacts (`azure-sdk-qa-bot-evaluation/`, Azure Storage)** | Curated JSONL questions/expected answers and per-run eval reports | Curated datasets versioned in Git; CI/storage run artifacts purged per pipeline/blob lifecycle policy | Curated datasets must contain only sanitized technical questions with no credentials, customer secrets, or raw internal PII. Storage containers use Managed Identity RBAC restricted to evaluation pipelines and maintainers. |

## 6. References

- [Azure AI Content Safety overview](https://learn.microsoft.com/azure/ai-services/content-safety/overview)
- [Content Safety harm categories](https://learn.microsoft.com/azure/ai-services/content-safety/concepts/harm-categories)
- [Prompt Shields and Spotlighting](https://learn.microsoft.com/azure/foundry/openai/concepts/content-filter-prompt-shields)
- [Groundedness detection](https://learn.microsoft.com/azure/ai-services/content-safety/concepts/groundedness)
- [Protected material detection](https://learn.microsoft.com/azure/ai-services/content-safety/concepts/protected-material)
- [Task adherence](https://learn.microsoft.com/azure/ai-services/content-safety/concepts/task-adherence)
- [Defending Against Indirect Prompt Injection Attacks With Spotlighting](https://arxiv.org/abs/2403.14720) — Hines et al., Microsoft, 2024.
- [Safety system messages](https://learn.microsoft.com/azure/ai-foundry/openai/concepts/system-message)
- [Safety system message templates](https://learn.microsoft.com/azure/foundry/openai/concepts/safety-system-message-templates)
- [Responsible AI for Azure OpenAI](https://learn.microsoft.com/azure/ai-foundry/responsible-ai/openai/overview)
- [Reduce autonomous agentic AI risk](https://learn.microsoft.com/security/zero-trust/sfi/manage-agentic-risk)
- [Foundry agent tool best practices](https://learn.microsoft.com/azure/foundry/agents/concepts/tool-best-practice)
- [GitHub MCP server: toolsets and read-only mode](https://github.com/github/github-mcp-server)
- [CWE-918: Server-Side Request Forgery](https://cwe.mitre.org/data/definitions/918.html)
