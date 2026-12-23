# Azure SDK Chat Agent

The Azure SDK Chat Agent helps developers with Azure SDK questions. It is built on the [Microsoft Agent Framework](https://learn.microsoft.com/agent-framework/overview/agent-framework-overview) with Azure AI Foundry. It leverages Azure AI Search for knowledge retrieval and Foundry Memory for conversation context.

> **Note:** This project is currently in draft / active development.

## Project Structure

```
azure-sdk-qa-bot-agent/
├── agents/          # Agent definition, instructions, and tool implementations
├── config/          # Configuration (Azure App Configuration integration)
├── services/        # Core business logic (chat, conversation, feedback)
├── utils/           # Azure service clients (AI Foundry, AI Search, Cosmos DB, Storage, Memory)
├── models/          # Data models
├── pipelines/       # CI/CD pipeline definitions
├── tests/           # Test files
├── server.py        # Backend API entrypoint (FastAPI)
└── TROUBLESHOOTING.md
```

The project has three independently runnable components:

| Component | Description | Entrypoint | Port |
|-----------|-------------|------------|------|
| **Chat Agent** | AI chat agent (Microsoft Agent Framework, Responses protocol) | `agents/chat_agent/init.py` | 8088 |
| **Chatbot Evolution Agent** | KB-quality analyst that diagnoses negative-feedback turns and files KB-gap GitHub issues | `agents/chatbot_evolution_agent/init.py` | 8088 |
| **Evaluation analysis** | Read-only adjudication of one failed pipeline case through the Evolution Agent | `agents/chatbot_evolution_agent/init.py` | 8088 |
| **Server** | Backend API that the Teams App communicates with (FastAPI) | `server.py` | 8089 |

> Both hosted agents bind port `8088`. Run **one at a time** locally.

## Getting Started

### Prerequisites

- Python 3.10 or higher
- Azure CLI installed and authenticated (`az login`)
- Azure subscription with access to:
  - Azure App Configuration
  - Azure AI Search
  - Azure Storage
  - Azure OpenAI / Azure AI Foundry
  - Microsoft Foundry Project

### Required Azure Roles

Ensure your Azure identity has:

- App Configuration Data Reader
- Storage Blob Data Contributor
- Azure AI User (on the Foundry Project)
- Cosmos DB Built-in Data Contributor

### Setup

1. Navigate to the project:

   ```bash
   cd tools/sdk-ai-bots/azure-sdk-qa-bot-agent
   ```

2. Create and activate a virtual environment:

   **Windows (PowerShell):**

   ```powershell
   python -m venv .venv
   .\.venv\Scripts\Activate.ps1
   ```

   **macOS/Linux:**

   ```bash
   python -m venv .venv
   source .venv/bin/activate
   ```

3. Install dependencies:

   ```bash
   pip install -r requirements-dev.txt
   ```

   This installs all production dependencies plus development tools (`debugpy`, `agent-dev-cli`). CI/CD pipelines and Docker images use `requirements.txt` (production only).

4. Create a `.env` file in the project root:

   ```dotenv
   AZURE_APPCONFIG_ENDPOINT=https://azuresdkqabot-dev-config.azconfig.io
   ```

   Optional variables:

   | Variable | Purpose | Default |
   |----------|---------|---------|
   | `GITHUB_TOKEN` | [GitHub PAT](https://github.com/settings/tokens) for local GitHub MCP tool testing. Without it, the agent uses GitHub App JWT via Key Vault (production only). | — |
   | `MEMORY_UPDATE_DELAY` | Seconds before processing memory updates. Set to `0` for immediate updates during development. | `300` |

5. Log in to Azure:

   ```bash
   az login  # select the Azure SDK Engineering System subscription
   ```

## Running and Debugging Locally

### Debugging the Chat Agent

Use this to develop and test the AI agent itself (prompt tuning, tool integration, etc.).

1. Install the [AI Toolkit](https://marketplace.visualstudio.com/items?itemName=ms-windows-ai-studio.windows-ai-studio) extension for VS Code.
2. Use this instruction to let your copilot set up local debugging with the AI Toolkit: `Help me configure the azure-sdk-qa-bot-agent/agents to work with AI Toolkit Agent Inspector. 1) Ensure the agent is serverized as an HTTP server. 2) Install 'agent-dev-cli' and use 'agentdev' to launch the agent. 3) Add VS Code configuration (tasks.json and launch.json) for debugging.`
3. Copilot will automatically generate the debug configuration (`.vscode/launch.json` and `.vscode/tasks.json`) for the project.
4. Press **F5** and select the agent to debug:
   - **Debug Chat Agent HTTP Server** launches `agents/chat_agent/init.py`.
   - **Debug Azure MCP Server Agent HTTP Server** launches `agents/azure_mcp_server_agent/init.py`.

This launches the agent via `agentdev run` on `http://localhost:8088/` with `debugpy` attached, and opens the AI Toolkit Agent Inspector for interactive testing.

![Agent Playground](images/agent_playground.png)

### Debugging the Chatbot Evolution Agent

The Chatbot Evolution Agent is one hosted Foundry agent with two skills. The
daily feedback-job scan (`scripts/run_feedback_jobs.py`) calls the
[conversation skill](skills/chatbot_evolution_agent/conversation/SKILL.md) with
`analysis` or `validation` requests. The evaluation WebJob calls the
[evaluation-cases skill](skills/chatbot_evolution_agent/evaluation-cases/SKILL.md)
with `evaluation_analysis` requests. The agent routes by the input mode.

**1. Iterate on the agent itself (Agent Inspector).**

Same AI Toolkit workflow as the chat agent, just pointed at the chatbot evolution agent entrypoint.

1. Install the [AI Toolkit](https://marketplace.visualstudio.com/items?itemName=ms-windows-ai-studio.windows-ai-studio) extension for VS Code.
2. Use this instruction to let your copilot set up local debugging with the AI Toolkit: `Help me configure the azure-sdk-qa-bot-agent/agents/chatbot_evolution_agent to work with AI Toolkit Agent Inspector. 1) Ensure the agent is serverized as an HTTP server. 2) Install 'agent-dev-cli' and use 'agentdev' to launch the agent. 3) Add VS Code configuration (tasks.json and launch.json) for debugging.`
3. Copilot will generate the debug configuration (`.vscode/launch.json` and `.vscode/tasks.json`) pointing at `agents/chatbot_evolution_agent/init.py`. If you already have the chat agent config, just swap the task command to:

   ```text
   ${command:python.interpreterPath} -m debugpy --listen 127.0.0.1:5679 -m agentdev run agents/chatbot_evolution_agent/init.py --verbose --port 8088
   ```

4. Press **F5** to start debugging, then use the Agent Inspector to send a JSON payload shaped like a `ChatbotEvolutionAgentInput`:

```json
{
  "mode": "analysis",
  "conversation_id": "<a real conversation id from Cosmos>",
  "conversation_type": "teams_channel",
  "evaluation_time": "2026-01-01T00:00:00+00:00",
}
```

The agent derives `tenant_id` from `fetch_conversation`, then calls `fetch_chat_trace` / `search_knowledge_base` and may file a real GitHub issue or ADO work item — use a throwaway conversation when iterating.

**2. Debug the feedback loop end-to-end.**

`ChatbotEvolutionAgentService` runs the hosted chatbot evolution agent synchronously against the *deployed* Foundry agent, using the chat agent's shared streaming response client with a 600-second job limit and a 40-tool-call budget. For explicit HTTP 424 `session_not_ready` rejections, the wrapper allows up to three readiness attempts with 10- and 20-second backoffs. These additional retries apply only before stream acceptance; the OpenAI SDK's default HTTP retry policy is unchanged. Its settings (`AI_FOUNDRY_CHATBOT_EVOLUTION_AGENT_NAME`, `AI_FOUNDRY_CHATBOT_EVOLUTION_AGENT_VERSION`, `CHATBOT_EVOLUTION_AGENT_ENABLED`, `AGENT_APPLICATIONINSIGHTS_RESOURCE_ID`) are read from Azure App Configuration and are already provisioned per environment — you do not need to set them locally.

The daily poller treats the global `ADO_ISSUE_CLOSED_STATE` App Configuration value as terminal (defaulting to `Closed`) and uses `ADO_ISSUE_REOPEN_STATE` (defaulting to `Active`) when reopening Azure Boards work items. When validation returns `validation_failed`, the poller keeps `feedback.status = validation_failed` in Cosmos DB and automatically reopens the linked GitHub issue or ADO work item; `list_pending_validation()` polls `pending_validation`, `failed`, and `validation_failed` records so reopened items wait while `open` and re-validate automatically once `closed` again.

Trace lookup searches retained history rather than only the last 30 days. The WebJob logs retryable per-item failures without failing the batch.

The scan refreshes ongoing thread metadata after human-only replies as well as bot replies. Before processing enabled Agent jobs, it recovers `created`/`running` feedback inactive for at least 20 minutes into retryable `failed` state; conditional writes prevent overwriting concurrent updates.

Ongoing threads without an active feedback workflow are automatically marked `finished`/`correct` after at least 144 hours since the latest conversation message, without invoking the Evolution Agent and regardless of user feedback. The scan verifies the actual transcript. Automatic closures are marked with `auto_closed_at`; a newer reply reopens them on ingestion and restarts the inactivity clock, including replies persisted while closure was in progress. Agent-assessed conclusions remain immutable to message ingestion. The recorded reasoning identifies automatic closure, and no confidence score is assigned. Negative feedback is still saved, but does not reopen automatically closed records; it can reopen Agent-assessed correct records. Dry runs and disabled Agent processing do not auto-close records.

To exercise the loop locally:

1. Run `python scripts/run_feedback_jobs.py --days 2` for a wider lookback, or pass `--start` and `--end` for a specific UTC backfill window. The scheduled scan uses `FEEDBACK_JOB_DAYS` from Azure App Configuration (default: `1`); `--days` overrides it. `--dry-run` still writes QA records but skips agent processing and issue checks.
2. Inspect outcomes in:
   - **Script logs** — the service logs a bounded preview of the Agent's structured result.
   - **Cosmos `qa-records` container** — partitioned by `/tenant_id`; each thread row carries `qa_status` (`ongoing → finished | failed`) and an embedded `feedback.status` for Agent work (`created → running → pending_validation → done | failed`).
   - **Foundry tracing** — the hosted agent's tool calls are visible in the Foundry portal under the agent's run history.

### Debugging the Server

1. Add a launch configuration for the FastAPI server:

   ```json
   {
       "name": "Debug Backend Server",
       "type": "debugpy",
       "request": "launch",
       "module": "uvicorn",
       "args": ["server:app", "--host", "0.0.0.0", "--port", "8089"],
       "cwd": "${workspaceFolder}"
   }
   ```

2. Press **F5** to start debugging the server.
3. Install the [REST Client](https://marketplace.visualstudio.com/items?itemName=humao.rest-client) extension.
4. Run tests under `tests/api_test.rest` to verify the server is working.
5. Open `http://localhost:8089/dashboard/qa-records` to inspect QA and
   feedback lifecycle records. The dashboard supports tenant, status,
   updated-time, and conversation ID filters.

## Testing Remote Endpoints

The main endpoint for querying the bot is `/agent/chat`. See [tests/api_test.rest](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/tests/api_test.rest) for example requests.

### Remote Endpoints

| Environment | Resource Group | App Service Name |
|---|---|---|
| **Dev** | `azure-sdk-qa-bot-dev` | `azuresdkqabot-dev-server` |
| **Preview** | `azure-sdk-qa-bot-test` | `azuresdkqabot-test-server` |
| **Prod** | `azure-sdk-qa-bot` | `azuresdkqabot-server` |

To find the App Service in the Azure Portal:

1. Go to the [Azure Portal](https://portal.azure.com) and sign in with your Microsoft account.
2. Navigate to the **Azure SDK Engineering System** subscription.
3. Open the resource group for the target environment (see table above).
4. Select the App Service resource.
5. The endpoint URL is the **Default domain** field in the App Service overview.

### Access Tokens

```bash
# Dev
az account get-access-token --resource api://azure-sdk-qa-bot-dev

# Preview
az account get-access-token --resource api://azure-sdk-qa-bot-test

# Prod
az account get-access-token --resource api://azure-sdk-qa-bot
```

## Deployment

The project has three independently deployable components, each with its own CD pipeline. All pipelines are manually triggered and parameterized by environment.

### Agent Deploy

Builds the agent container image, pushes to ACR, and deploys a new hosted agent version to Azure AI Foundry.

- **Pipeline**: [agent-cd.yml](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/pipelines/agent-cd.yml) | [Run in ADO](https://dev.azure.com/azure-sdk/internal/_build?definitionId=8159)
- **Deploy script**: [scripts/deploy_hosted_agent.py](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/scripts/deploy_hosted_agent.py)
- **Parameters**: `environment` (dev/prod), `agentName` (`chat_agent`, `azure_mcp_server_agent`, or `chatbot_evolution_agent`). The Evolution Agent is production-only.
- **What it does**:
  1. Builds the Docker image from `agents/<agentName>/Dockerfile`
  2. Pushes to `azuresdkqabotcontainer.azurecr.io`
  3. Runs `deploy_hosted_agent.py` to create a new agent version via Foundry API

**Manual deploy** (from project root):

```bash
python scripts/deploy_hosted_agent.py chat_agent --tag <image-tag>
python scripts/deploy_hosted_agent.py chatbot_evolution_agent --tag <image-tag>
```

### Server Deploy

Builds the backend API (FastAPI) container image and deploys to Azure App Service.

- **Pipeline**: [server-cd.yml](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/pipelines/server-cd.yml) | [Run in ADO](https://dev.azure.com/azure-sdk/internal/_build?definitionId=8128)
- **Parameters**: `environment` (dev/preview/prod), `deploymentTarget` (all/server/knowledge-sync/wiki-index/feedback-jobs/evaluation-jobs; default: `all`)
- **Deployment targets**:
   - `all`: deploy the server, knowledge sync, and Wiki Index in that order, followed by feedback jobs in prod only. Each job must succeed before the next starts. Preview deploys only the server.
   - `server`: deploy only the backend container.
   - `knowledge-sync`: build, test, and deploy only the knowledge sync WebJob in dev/prod.
   - `wiki-index`: package and deploy only the Wiki Index WebJob in dev/prod.
   - `feedback-jobs`: build and deploy only the feedback jobs WebJob in prod. Direct dev and preview deployments are rejected.
   - `evaluation-jobs`: build and deploy only the evaluation jobs WebJob in prod. Not included in `all`.
- **What it does**:
   1. `DeployServer` resolves the image tag from `_version.py` (preview/prod) or git short SHA (dev), builds and pushes to ACR (except prod, which reuses the image), validates the image, updates App Service, and checks server health.
   2. `DeployKnowledgeSync` builds, tests, packages and publishes the knowledge sync ZIP, and deploys the scheduled WebJob. With `all`, it runs after server success; with `knowledge-sync`, it runs independently using existing settings. Preview omits this job.
   3. `DeployWikiIndex` packages and publishes the Wiki Index ZIP and deploys the scheduled WebJob. With `all`, it waits for knowledge sync deployment to succeed; with `wiki-index`, it deploys independently. Preview omits this job.
   4. `DeployFeedbackJobs` deploys the production Feedback WebJob, which runs daily at 00:00 UTC. With `all`, deployment waits for Wiki Index; with `feedback-jobs`, it runs independently.

WebJob deployment may restart the backend when applying App Service prerequisites,
even when its container image is unchanged. See the [knowledge sync deployment guide](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-knowledge-sync/README.md).

### Evolution Agent evaluation-cases skill

See the [Evaluation Case Analysis and Evolution design](../docs/chatbot-evaluation-analysis-and-evolution-design.md)
for the adjudication workflow, report contract, and limitations.

Deploy `agentName: chatbot_evolution_agent` to production via `pipelines/agent-cd.yml`, then
deploy `deploymentTarget: evaluation-jobs` to production via
`pipelines/server-cd.yml`. Both skills ship in the same container. The agent
uses `AI_FOUNDRY_PROJECT_ENDPOINT` and the
`AZURE_EVALUATION_MODEL_NAME` judge deployment from App Configuration (defaults to
`AI_FOUNDRY_AGENT_COMPLETION_MODEL`).

The hosted agent (`azure-sdk-chatbot-evolution-agent`) accepts a single JSON user
message through the Foundry Responses API. Send `mode: "evaluation_analysis"`,
`testcase`, `tenant_id`,
`evaluation_date` (`YYYY-MM-DD`), `question`, `expected`, `actual`, and
`failed_evaluators`. Do not send an array or conversation history. It returns one
JSON verdict with independent accuracy and completeness judgments and verified
source quotes. Evaluation requests never reach the conversation model or write
tools. There is no separate evaluation agent to deploy. See the
[verdict and document-history limits](../azure-sdk-qa-bot-evaluation/README.md#adjudicate-pipeline-failures).

The singleton `evaluation-jobs` WebJob runs at 04:00 UTC on Monday and Thursday
(App Service's default time zone). Its App Configuration settings are:

| Key | Purpose |
|---|---|
| `EVALUATION_PIPELINE_DEFINITION_IDS` | Required comma-separated Azure DevOps evaluation pipeline definition IDs, not build run IDs. |
| `EVALUATION_PIPELINE_ORG`, `EVALUATION_PIPELINE_PROJECT` | Default `azure-sdk` and `internal`. |
| `EVALUATION_PIPELINE_BRANCH`, `EVALUATION_PIPELINE_LOOKBACK_DAYS` | Default `refs/heads/main` and `7`. The job reads completed runs, including runs where grader failures only produced warnings. |
| `EVALUATION_PIPELINE_TENANTS` | Optional JSON mapping for artifacts predating the exported `tenant_id`, e.g. `{"typespec":"typespec_channel_qa_bot"}`. Legacy rows without a mapping fail rather than using another tenant. |
| `EVALUATION_REPORT_STORAGE_URL`, `EVALUATION_REPORT_CONTAINER` | Required Blob Storage account URL and an existing private container (defaults to `chatbot-evaluation-reports`). |
| `AI_FOUNDRY_CHATBOT_EVOLUTION_AGENT_NAME`, `AI_FOUNDRY_CHATBOT_EVOLUTION_AGENT_VERSION` | Use the same hosted agent as the conversation workflow. Any pinned version must support `evaluation_analysis`. If no version is set, the WebJob resolves the latest deployed version. |

Grant the WebJob identity App Configuration read access, build/artifact read access in Azure DevOps, permission to
invoke the Foundry agent, and blob data contributor access to the report container.
Grant the hosted agent identity read access to App Configuration and the knowledge
index, and model inference access. The WebJob writes one JSON blob per row under
`<build-id>/<artifact>/<row-key>.json`. A saved row is skipped on reruns; a failed
row is retried on the next scan while its build remains in the lookback window.
From the bot agent directory, `python -m scripts.run_evaluation_jobs --build-id
7149103` processes one completed build from a configured definition regardless of
branch or age, using the same settings and identity permissions.

For a confirmed chatbot failure, a reviewer links the report to a fix issue.
After the issue closes and the fix reaches production, use production App
Configuration and run:

```shell
python -m scripts.run_evaluation_jobs --replay-report report.json --issue-url <issue-url>
```

Use the private report downloaded from Blob Storage. This verifies the issue
is closed, recovers the original case from its build artifact, and prints the
verification status and production trace ID for the reviewer to record on the
issue. Failed or pending verification returns a nonzero exit; the original
report is unchanged. For case refinements, rerun the specific testcase in the
[evaluation pipeline](../azure-sdk-qa-bot-evaluation/README.md#pipelines).

### Logic App Deploy

Deploys the Logic App ARM template for Teams channel message mirroring.

- **Pipeline**: [logicapp-cd.yml](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/pipelines/logicapp-cd.yml) | [Run in ADO](https://dev.azure.com/azure-sdk/internal/_build?definitionId=8177)
- **Parameters**: `team` (azure_sdk/azure_mcp_server), `environment` (dev/test/prod)
- **What it does**:
   1. Runs `az deployment group create` with environment-specific ARM template parameters
   2. Idempotent — safe to re-run

### Channel Mirror Logic App Deploy

Deploys the ARM template for the workflow that copies Teams channel posts and replies to configured target channels.

- **Pipeline**: [logicapp-mirror-cd.yml](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/pipelines/logicapp-mirror-cd.yml)
- **Parameter**: `team` (`azure_sdk` or `azure_mcp_server`). Each manual run deploys only the selected team's Mirror Logic App to production.

### CI Pipeline

Runs linting (pyright) and unit tests on PRs that touch the bot agent code.

- **Pipeline**: [server-ci.yml](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/pipelines/server-ci.yml) | [View in ADO](https://dev.azure.com/azure-sdk/internal/_build?definitionId=8156)
- **Triggers**: PRs to `main` touching `tools/sdk-ai-bots/azure-sdk-qa-bot-agent`

## Troubleshooting

For incident response, agent tracing, and server log analysis, see [TROUBLESHOOTING.md](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/TROUBLESHOOTING.md).

## Contributing

1. Fork the repository
2. Create your feature branch (`git checkout -b feature/amazing-feature`)
3. Commit your changes (`git commit -m 'Add some amazing feature'`)
4. Push to the branch (`git push origin feature/amazing-feature`)
5. Open a Pull Request
