# Agent Framework and Memory Design

## 1 Background

We are building an agent service (`azure-sdk-qa-bot-agent`) based on the Azure AI Foundry Agent framework, replacing an earlier RAG-based implementation. The motivations for this design are:

- **Flexible workflow** — The agent framework favors configuration over hard-coded workflows, so new capabilities can be added without modifying core code.
- **Tool abstraction** — Search, analysis, prompt building, and LLM calls are separated into discrete tools with clear separation of concerns.
- **Ecosystem alignment** — Python aligns with the AI/LLM ecosystem (Azure AI Agents SDK, prompt frameworks, evaluation tooling).

### 1.1 Agent Framework — GitHub Copilot SDK vs Azure AI Foundry Agent SDK

> **References:**
> - [GitHub Copilot SDK](https://github.com/github/copilot-sdk)
> - [Azure AI Foundry Agents](https://learn.microsoft.com/azure/foundry/agents/overview)

| | GitHub Copilot SDK | Azure AI Foundry Agent SDK |
|---|---|---|
| **Description** | Embeds the same agentic core that powers GitHub Copilot CLI into any application, removing the need to build custom agent infrastructure. | A full platform for building, deploying, and governing general-purpose enterprise AI agents across any business domain. |
| **Key Capabilities** | Agent execution loop (production-tested multi-turn engine), multi-model support, custom agents & skills via Skill files, tool integration (file system, Git, web requests), streaming responses. | Conversation visibility (user-to-agent and agent-to-agent), multi-agent coordination, server-side tool orchestration with retries, trust & safety guardrails (XPIA protection), enterprise integration (BYOS, VNet, AI Search), observability (Application Insights), identity & policy control (Entra ID, RBAC, audit logs). |
| **Scenario** | Developer tools, Copilot Extensions, and developer-facing software. | Business-wide automation — customer support agents, document processing, HR/finance/IT workflows, RAG-based knowledge management. |
| **Best For** | TypeSpec authoring, code review, and other developer workflows. | Teams chatbots, customer support. |

**Decision:** We chose Azure AI Foundry Agent Service (`azure-ai-agents`) because it provides:

1. **Complete Agent Lifecycle Management** — Server-side persistent agents with create/list/update/delete; no need to rebuild per request.
2. **Rich Tool Definition Framework** — `FunctionTool`, `CodeInterpreterTool`, `FileSearchTool`, `AzureAISearchTool`, `BingGroundingTool`, `OpenApiTool`, `AzureFunctionTool`, `LogicAppTool`, with MCP Server compatibility.
3. **Server-side Orchestration** — Tool call execution, retries, and state management handled server-side; no manual polling required on the client.
4. **Enterprise-grade Authentication** — Microsoft Entra ID / Managed Identity / RBAC, with seamless integration into Azure resources.
5. **Observability** — Native OpenTelemetry tracing + Application Insights integration to trace every agent decision and tool invocation.
6. **Security & Compliance** — Built-in content safety guardrails, network isolation (VNet), XPIA protection, and data encryption.

![Agent overview](images/agent.png)

#### AI Foundry Agent SDK — Key Concepts

> **Reference:** [Azure AI Projects SDK (Python)](https://github.com/Azure/azure-sdk-for-python/blob/main/sdk/ai/azure-ai-projects/README.md)

| Concept | Description |
| --- | --- |
| **Agent** | A persistent, versioned entity that binds a model, instructions, and tools. Created via `project_client.agents.create_version(...)` and retrieved by name for reuse via `project_client.agents.get(...)`. |
| **Conversation** | An isolated session container for multi-turn interactions between a user and an agent. Created via `openai_client.conversations.create(...)`. |
| **Conversation Item** | A single message within a conversation. Appended via `openai_client.conversations.items.create(...)`. |
| **Response** | Triggers the agent to reason over conversation context and generate a reply. Created via `openai_client.responses.create(...)`. Supports streaming. |
| **Tool** | Capabilities attached to an agent definition. Built-in tools include `CodeInterpreterTool`, `AzureAISearchTool`, `BingGroundingTool`, `OpenApiTool`. Custom logic uses `FunctionTool`. |
| **Function Call** | When the agent invokes a custom tool, the response output contains a `function_call` item. Results are submitted back via `responses.create(...)` with `function_call_output`. |

#### AI Foundry Agent SDK — Workflow

![Agent lifecycle](images/agent_lifecycle.png)

### 1.2 Memory — Hybrid Approach (AI Foundry Memory + Cosmos DB Episodes)

> **References:**
> - [AI Foundry Memory](https://learn.microsoft.com/azure/foundry/agents/concepts/what-is-memory?tabs=conversational-agent)
> - [AI Agent Memory Concepts](https://www.geeksforgeeks.org/artificial-intelligence/ai-agent-memory/)

AI Agent Memory is the ability of an agent to store, recall, and use information from past interactions to make better decisions. Without memory, an agent treats every interaction as if it were the first. With memory, an agent can maintain context, adapt to users, and improve over time — gaining continuity, context-awareness, and learning abilities.

| Requirement | AI Foundry Memory | Self-hosted (Cosmos DB / AI Search) |
| --- | --- | --- |
| Manage memory items | Search returns items, but no update/patch per item | Full CRUD per item |
| Compression / retention policy | Not supported — LLM-driven consolidation, opaque and uncontrollable | Fully customizable (keep N most recent, TTL, age-based purge) |
| Structured schema | Unstructured text only | Fully customizable structure |
| Filtered queries (by repo, language, service) | Semantic search only, no field-level filters | Structured filters + semantic search |
| Stability | Public preview — API and behavior may change | Production GA services |

**Decision:** We adopted a **hybrid memory architecture** that combines both approaches:

1. **AI Foundry Memory Store** — used for **user-scoped memory** (personal preferences, SDK/language context, working patterns). Foundry handles automatic user-profile extraction and chat-summary consolidation, providing low-cost per-user personalisation.
2. **Self-hosted Cosmos DB** — used for **expert experience episodes** (structured problem-solution pairs with reasoning chains). Episodes require a custom schema, deterministic IDs for upsert, vector embeddings for similarity search, and tenant-scoped partitioning — capabilities that Foundry Memory does not support.

This gives us the simplicity of Foundry for per-user context while retaining full control over the structured knowledge base that drives expert-level answer quality.

## 2 Design

### 2.1 Architecture

![Architecture diagram](images/architecture_diagram.png)

The system consists of two deployable services and a set of offline pipelines:

| Component | Description |
| --- | --- |
| **Backend Server** (`azure-sdk-qa-bot-agent/server.py`) | A FastAPI service that the Teams App communicates with. Handles chat requests by calling the hosted Chat Agent via the Azure AI Foundry SDK, manages conversations, feedback, and memory episode extraction. |
| **Chat Agent** (`azure-sdk-qa-bot-agent/agents/chat_agent/`) | A Foundry Responses host that runs a Copilot SDK session for each turn. |
| **Knowledge Sync** (`azure-sdk-qa-bot-knowledge-sync/`) | A scheduled App Service WebJob that syncs documents from sources daily, detects changes, updates Azure Storage, and triggers Azure AI Search reindexing. |

### 2.2 Agent Design

`ResponsesAgentServerHost` reads the current input and conversation history. The host resolves the tenant from system messages and takes the user memory scope only from the current request. Copilot SDK runs the tool loop and returns a typed `ChatAgentOutput`. The host emits matching knowledge calls and results so the backend can resolve citations and evaluation context.

#### 2.2.1 Agent Configuration

The agent is configured with the following components:

| Component | Purpose |
| --- | --- |
| **Instruction** | System prompt defining the agent's role, behavior, and response format. |
| **Tools** | `KnowledgeTools.search_knowledge_base` and `KnowledgeTools.wiki_search` (AI Search), `web_search` (versioned Foundry Toolbox), ADO MCP tool, Azure SDK MCP tool, GitHub MCP tool. |
| **Skills** | Tenant-specific skills auto-generated from tenant config. Each tenant becomes a `Skill` with a description (for routing) and content (QA guideline + knowledge source names). The agent self-routes to the correct tenant. |
| **Context** | The server supplies the initial tenant skill. Copilot loads additional skills from a request-scoped provider, except for the locked TypeSpec authoring tenant. `ChatMemory` retrieves user and expert memories. The Copilot session manages context compaction. |

#### 2.2.2 Tools

Tools are capabilities the agent can invoke during reasoning:

| Tool | Type | Description |
| --- | --- | --- |
| `search_knowledge_base` | `FunctionTool` | Retrieves raw source chunks with fused vector and BM25 search, plus agentic retrieval in deep mode. Automatically expands results by header hierarchy to return full section context. |
| `wiki_search` | `FunctionTool` | Retrieves synthesized wiki pages and the bounded source chunks referenced by those pages. |
| `azsdk_analyze_pipeline` | `FunctionTool` | Analyzes Azure SDK CI pipeline runs to diagnose failures. |
| `web_search` | Foundry Toolbox | The host sanitizes arguments before calling the deployment's bound Toolbox version. The Toolbox applies the blocking safety policy and `config/web-search-domains.yaml` domain allowlist. |
| ADO MCP | MCP Server | Read-only Azure DevOps pipeline and build lookup. |
| GitHub MCP | MCP Server | GitHub integration for issue/PR lookup. |

#### 2.2.3 Skills

Each tenant (Teams channel) is mapped to a `Skill` that bundles:

- A **description** (~100 tokens) advertised in the system prompt for the agent to match incoming questions.
- A **QA guideline** (`azure-sdk-qa-bot-agent/prompts/tenants/*.md`) defining the bot's role, scope, and response style for that channel.
- **Knowledge sources** so the agent passes the correct sources to `search_knowledge_base`.

Supported tenants include: TypeSpec Discussion, Azure SDK Onboarding, Azure TypeSpec Authoring, API Spec Review, Python SDK, .NET SDK, and more.

### 2.3 Knowledge Base

#### 2.3.1 Data Sources

Imported knowledge sources include:

- TypeSpec related documents
- Azure Specs Docs
- API Guidelines
- RPC guidelines
- ......

The Knowledge Sync Service runs as a scheduled WebJob to sync documents from sources daily. It detects changed and deleted files and updates them in Azure Storage, then triggers Azure AI Search to reindex the changed documents.

#### 2.3.2 Data Preprocessing & Indexing

All knowledge is converted to markdown format for consistency.

**Chunking** — Content is split into blocks for two reasons:

1. **Token limit** — Embedding models have token limits (e.g., OpenAI `text-embedding-ada-002` has an 8191 token input limit).
2. **Semantic clarity** — Long content with many topics produces vectors that cannot represent the content meaning clearly, affecting retrieval performance.

An Azure AI Search Indexer automatically splits markdown files into chunks using **Markdown** parsing mode with **H3** header depth.

#### 2.3.3 Knowledge Retrieval

The `search_knowledge_base` tool supports two search modes:

- **Quick** — Vector and BM25 keyword search in parallel.
- **Deep** — Agentic, vector, and BM25 keyword search in parallel. The agentic retriever decomposes a complex query into focused subqueries for better coverage.

The ranked lists are fused with reciprocal-rank fusion before deduplication and hierarchy expansion. `wiki_search` uses the same retrieval pipeline over wiki pages, then routes each selected page through `chunk_refs` to its original source chunks.

Both modes use:

- **Proper Noun Replacement** — Abbreviations in queries are replaced with proper nouns via configuration (e.g., ARM → Azure Resource Management, TCGC → typespec-client-generator-core) to improve search performance.
- **Vector + Keyword Search** — Queries Azure AI Search with both keyword and vectorized queries.
- **Semantic Reranking** — A semantic configuration ranks results by title, content, and keyword fields.
- **Context Expansion** — High-scoring chunks are expanded to their full document section via the header hierarchy, giving the agent richer context.

### 2.4 Memory Design

#### 2.4.1 Memory Types

AI Foundry Memory Store provides two built-in types of long-term memory (see [Foundry Memory — Memory Types](https://learn.microsoft.com/azure/foundry/agents/concepts/what-is-memory?tabs=conversational-agent#memory-types)):

- **User profile memory** — Information and preferences *about the user* (e.g., preferred name, SDK language, working patterns). These are considered "static" with respect to a conversation because they don't depend on the current chat context. They are retrieved **once at the start of each session**.
- **Chat summary memory** — A distilled summary of each topic covered in prior chat sessions. These allow users to continue conversations or reference earlier sessions without repeating context. They are retrieved **every turn** using the current input messages as search items.

In addition to the two Foundry-managed types, we maintain a third type — **expert episodes** — in a self-hosted Cosmos DB store for structured knowledge that requires custom schema and vector search.

The two memory categories differ in their **data source**:

- **User memory** (profile + chat summary) is derived from **the user's messages and the agent's responses**. Every time a user interacts with the bot, the exchange is used to build and update that user's memory. It captures what this specific user cares about and what they've discussed with the bot.
- **Expert episodes** are derived from **the full conversation thread including all participants**. They are only extracted when a human expert (someone other than the original poster or the bot) replies in the thread. The value comes from expert reasoning, so the entire multi-party thread is sent for episode extraction.

| Memory Type | Store | Scope | Description |
| --- | --- | --- | --- |
| **User profile** (static) | AI Foundry Memory Store | Per user (`user_{user_id}`) | Personal preferences, SDK/language, project context. Fetched once per session via `search_memories` with no query items. |
| **User contextual** (chat summary) | AI Foundry Memory Store | Per user (`user_{user_id}`) | Conversation-relevant memories retrieved every turn using input messages as search items. Incremental via `previous_search_id`. |
| **Expert episodes** (tenant) | Cosmos DB `experience-episodes` | Per tenant (`tenant_id` partition key) | Structured problem-solution pairs extracted from expert-resolved threads. Retrieved via cosine vector similarity search against the user's current question. |

#### 2.4.2 Key Components

| Component | Purpose |
| --- | --- |
| `utils/memory_context_provider.py` | `MemoryContextProvider` — retrieves and injects memories before each agent turn, updates user store after. |
| `utils/azure_memory_store.py` | Foundry Memory Store helpers — store creation, config accessors, scope sanitization. |
| `services/thread_memory_service.py` | `ThreadMemoryService` — extracts episodes from expert-resolved threads and stores in Cosmos DB. |
| `prompts/episode_extraction.md` | LLM prompt for structured episode extraction. |

#### 2.4.3 Memory Lifecycle

##### Write Path — User Memory

After each agent response, `MemoryContextProvider.after_run` collects the current turn's user messages (after the last `[memory_scope]` marker or `assistant` message) plus the assistant reply, redacts secrets and sensitive PII, and submits them to the Foundry Memory Store via `begin_update_memories`. Foundry asynchronously extracts and consolidates user-profile facts. A configurable `update_delay` (default 300 s) controls how soon updates are processed.

##### Write Path — Expert Episodes

When a conversation message is saved via `/conversation/save`, `ThreadMemoryService.process_thread_update` runs as a background task:

1. **Quality gate** — Only triggers when the latest message is from a verified trusted team member (`is_trusted_team_member == True`, checked by the Logic App against the configured Entra group) who is neither the original poster nor the bot.
2. **LLM extraction & sanitization** — Redacts secrets and sensitive PII from the formatted thread transcript (labeling verified responders as `[Trusted User: <name>]` and escaping spoofed speaker headers) before calling `chat.completions` with `prompts/episode_extraction.md`, then sanitizes all fields of the returned `Episode` (or skips when `null`).
3. **Embedding** — Generates a vector embedding of `trigger + symptoms` using the configured embedding model (default `text-embedding-3-small`).
4. **Upsert** — Stores the `EpisodeDocument` (including `expert_names` provenance) in the `experience-episodes` Cosmos DB container with a deterministic ID (`episode-{tenant_id}-{source_thread_id}`), so re-extractions as the thread grows replace previous versions.

##### Read Path — Before Each Agent Turn

`MemoryContextProvider.before_run` assembles memory context before model invocation:

1. **Resolve scopes** — Extracts `user_scope` from `[memory_scope] value=…` marker (when `ENABLE_USER_MEMORY_SEARCH` is enabled) and `tenant_scope` from `[tenant_context] original_tenant_id=…` marker in input messages.
2. **Fetch static user memories** — Once per `(session, user_scope)`, queries the user store with no items to retrieve user-profile memories, keeping cached state and cursors isolated per `user_scope`.
3. **Search contextual user memories** — Every turn, searches the user store using input messages as items (incremental via per-scope `previous_search_id`).
4. **Search expert episodes** — Generates an embedding of the latest user message and performs a Cosmos DB `VectorDistance` query within the tenant partition. Results are filtered by a similarity threshold (default 0.80, top-k default 2).
5. **Inject context** — Formats all memories into a `user`-role `<memory_context>` block (escaping any embedded `<memory_context>` tags) with `## User memories` and `## Expert experience` sections and injects it into the agent context.

#### 2.4.4 Episode Schema

Episodes stored in Cosmos DB follow a structured schema (`models/episode.py`):

| Field | Description |
| --- | --- |
| `trigger` | The symptom or question that started the thread. |
| `symptoms` | Observable signs — error messages, unexpected behavior. |
| `reasoning_chain` | Step-by-step diagnostic process the expert followed (min 2 steps). |
| `resolution` | What ultimately fixed the problem or answered the question. |
| `key_insight` | Generalizable takeaway that applies beyond this specific case. |
| `confidence` | Extraction confidence (0–1). Episodes below 0.5 are discarded. |

The `EpisodeDocument` extends this with storage and provenance fields: `id`, `tenant_id`, `source_thread_id`, `expert_names`, `message_count`, `embedding`, and timestamps.

### 2.5 Workflows & Interaction Design

#### 2.5.1 Q&A

![Q&A workflow — after](images/qa_workflow_after.png)

![Q&A interaction diagram](images/qa_interact_diagram.png)

#### 2.5.2 Feedback

![Feedback workflow — after](images/feedback_workflow_after.png)

![Feedback interaction diagram](images/feedback_interact_diagram.png)

### 2.6 API Design

See the [TypeSpec definitions](https://github.com/Azure/azure-sdk-tools/tree/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/tsp).

## 3 Project Structure

See the [Project directory](https://github.com/Azure/azure-sdk-tools/tree/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent).

## 4 Evaluation

The backend API response retains the same structure (`answer` + `references`), so the current accuracy evaluation approach continues to work. Additionally, we plan to introduce a new **usefulness evaluator** that analyzes full conversation threads to measure the bot's overall helpfulness.