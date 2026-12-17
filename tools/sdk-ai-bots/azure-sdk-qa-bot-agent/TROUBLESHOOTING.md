# Troubleshooting Guide

This guide consolidates troubleshooting for the **backend server** and **chat agent**.

## Table of Contents

- [1. Quick Triage](#1-quick-triage)
- [2. Environments and Resources](#2-environments-and-resources)
- [3. Common Incidents](#3-common-incidents)
	- [3.1 Bot Not Responding in Teams](#31-bot-not-responding-in-teams)
	- [3.2 Bot Responds "Unable to establish a connection to the AI service"](#32-bot-responds-unable-to-establish-a-connection-to-the-ai-service)
	- [3.3 Bot Response Quality Is Poor](#33-bot-response-quality-is-poor)
- [4. How to Trace Server Requests](#4-how-to-trace-server-requests)
- [5. Responsible AI Incident Response, Kill Switches, and Model Decommissioning](#5-responsible-ai-incident-response-kill-switches-and-model-decommissioning)
- [6. Staged Rollout Gates (Dev -> Preview -> Prod)](#6-staged-rollout-gates-dev---preview---prod)

## 1. Quick Triage

When an incident happens, use this order:

1. Check whether Logic App is triggering from Teams.
2. If triggered, confirm frontend request reached server.
3. If server responds with failure, trace by request ID in logs.
4. If answer quality or reasoning is wrong, trace in Foundry using Trace ID.
5. If there is broad instability, disable Logic App auto-reply temporarily.

## 2. Environments and Resources

### Teams and App Services

| Environment | Resource Group | Server App Service | Frontend App Service | Logic App (Auto Reply) | Teams Channel |
|---|---|---|---|---|---|
| **Dev** | `azure-sdk-qa-bot-dev` | `azuresdkqabot-dev-server` | `azsdkqabotdev` | `azuresdkqabot-dev-logicapp` | Azure SDK QA Bot |
| **Preview** | `azure-sdk-qa-bot-test` | `azuresdkqabot-test-server` | `azsdkqabottest` | `azuresdkqabot-test-logicapp` | Azure SDK Q&A Bot Testing |
| **Production** | `azure-sdk-qa-bot` | `azuresdkqabot-server` | `azsdkqabot` | `azuresdkqabot-logicapp` | Azure SDK |

To find these resources:

1. Go to the [Azure Portal](https://portal.azure.com) and sign in with your Microsoft account.
2. Navigate to the **Azure SDK Engineering System** subscription.
3. Open the resource group for the target environment (see table above).
4. Select the App Service or Logic App resource by name.

To find the Teams channels, search for the channel name in Microsoft Teams.

### Agent Tracing Resources

| Environment | Resource Group | Foundry Project | Application Insights |
|---|---|---|---|
| **Dev** | `azure-sdk-qa-bot-dev` | `azuresdkqabot-ai` | `azuresdkqabot-dev-agent` |
| **Test and Prod** | `azure-sdk-qa-bot` | `azuresdkqabot-ai` | `azuresdkqabot-agent` |

To access the Foundry Agent Playground:

1. Go to [Azure AI Foundry](https://ai.azure.com) and sign in.
2. Open the Foundry project for the target environment (see table above).
3. Navigate to **Agents** > **azure-sdk-chat-agent** to view the agent playground.

To access Application Insights:

1. Go to the [Azure Portal](https://portal.azure.com).
2. Navigate to the resource group for the target environment.
3. Open the Application Insights resource by name (see table above).

## 3. Common Incidents

### 3.1 Bot Not Responding in Teams

#### Step 1: Check Logic App Run History

1. Open the Logic App for the affected environment.
2. Go to **Development Tools** > **Run history**.
3. Find the run matching the message timestamp in Teams.

![Logic App run history](images/run_history_of_logic_app.png)

#### Step 2: If No Run Exists, Fix Teams Connection

If no run is created, Logic App is not receiving Teams events. Most common cause: expired/invalid Teams connector identity.

1. Open **Development Tools** > **Logic App Designer**.
2. Select **When a new message is added to a chat or channel**.
3. If configuration fails to load, go to **Connections** > **Reassign** > **Add new**.
4. Re-authenticate with your account and confirm configuration loads.
5. Wait for the next Teams message and verify trigger fires.

![Logic App designer](images/app_designer_of_logic_app.png)
![Trigger configuration](images/channels_of_logic_app.png)
![Reassign connection](images/reassign_of_logic_app.png)
![Add new connection](images/add_new_connection_of_logic_app.png)

#### Step 3: If Run Failed, Inspect Failure Node

Open the failed run and expand each action.

- If failure is timeout at **Invoke QA Bot**:

```text
BadRequest
HTTP request failed: the server did not respond within the timeout limit.
Please see logic app limits at https://aka.ms/logic-apps-limits-and-config#http-limits.
```

This often means response is slow; the bot may still reply in channel.

- For other failures:
1. Check frontend logs for the specific request. Refer to [Frontend troubleshooting](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot/README.md#troubleshooting-through-app-service-logs).
2. If frontend shows `Failed to fetch data from RAG backend`, continue with server logs in [Section 4](#4-how-to-trace-server-requests).

### 3.2 Bot Responds "Unable to establish a connection to the AI service"

Symptoms:

- Bot reply contains: `Unable to establish a connection to the AI service at this time`
- Azure alert on server availability

![Azure alert](images/azure_alert.png)

#### Step 1: Disable Auto Reply Temporarily

1. Open the environment Logic App.
2. Click **Disable** to stop noisy failures while triaging.

![Disable logic app](images/disable_logic_app.png)

#### Step 2: Validate Failed Runs

1. Open **Run history**.
2. Inspect failed entries and error payloads.

![Run history](images/logic_app_run_history.png)
![Failed run detail](images/logic_app_failed.png)

#### Step 3: Frontend to Server Correlation

Query frontend logs to identify the conversation/request:

```kql
AppServiceConsoleLogs
| where ResultDescription contains "Our service was recently assigned"
```

![Frontend search by keyword](images/search_post_logs_from_frontend.png)

Then filter by conversation id:

```kql
AppServiceConsoleLogs
| where ResultDescription contains "conversation id"
```

![Frontend search by conversation id](images/search_logs_by_conversation_id.png)

If frontend indicates backend fetch failure, continue with [Section 4](#4-how-to-trace-server-requests).

#### Step 4: Check Server App Service Health

1. Open server App Service **Log stream**.
2. If no logs at all (including health probes), service may be down.
3. Redeploy server pipeline and test endpoint.
4. If logs exist but request fails, proceed with request-level tracing in [Section 4](#4-how-to-trace-server-requests).

#### Step 5: Re-enable Auto Reply

After confirming healthy responses, enable the Logic App again.

### 3.3 Bot Response Quality Is Poor

When the bot replies but the answer is irrelevant, incomplete, or incorrect, trace the agent's reasoning to find the root cause.

#### Step 1: Get the Trace ID

Hover over the **Internal Tracking** on the bot's reply in Teams. The tooltip shows the **Trace ID**.

![Find Trace ID](images/tracing_step1_trace_id.png)

#### Step 2: Open the Trace in Foundry

1. Open the **Foundry Agent Playground** for the environment (see [Agent Tracing Resources](#agent-tracing-resources)).
2. Go to the **Traces** tab.
3. Paste the Trace ID into the search box. This shows the matching conversation with duration, token usage, and status.

![Foundry traces filter](images/tracing_step2_foundry_traces.png)

#### Step 3: Review the Span Tree

Click the Trace ID link to open the trace detail view. The span tree shows:

- Which **tools** the agent called (search, GitHub MCP, etc.) and in what order
- Whether any tool **failed or returned empty**
- The **retrieved context** passed to the model
- The model's **completion** and token counts

![Span tree](images/tracing_step3_span_tree.png)

**What to look for:**

| Symptom | Likely Cause |
|---|---|
| Search tool returned irrelevant or empty results | Knowledge base gap, vague query, or index issue |
| Search tool returned good context but answer is wrong | Prompt issue or model hallucination |
| Tool call failed or timed out | Downstream service outage |
| Wrong tool selected or tool not called at all | Agent routing / intent issue |

#### Step 4: Check Detailed Logs in Application Insights

For full logs, copy the Trace ID and query in Application Insights **Search** tab (see [Agent Tracing Resources](#agent-tracing-resources)).

![App Insights logs](images/tracing_step4_app_insights_logs.png)

Click the trace to see all log records — credential acquisition, session loading, conversation retrieval, tool calls, and custom messages — in chronological order.

Use **View timeline** to see the span timeline, which mirrors the Foundry span tree and highlights latency by component.

![App Insights timeline](images/tracing_step4_app_insights_timeline.png)

#### Step 5: Determine Next Action

- **Knowledge gap**: Add or update documents in the knowledge base.
- **Prompt issue**: Adjust agent instructions in `agents/chat_agent/`.
- **Model behavior**: Check model version and consider testing with a different deployment.
- **Tool failure**: Investigate the specific tool's service health.

---

## 4. How to Trace Server Requests

Use this workflow for server endpoint failures and backend data retrieval issues.

### Step 1: Access Logs

1. Open server App Service in Azure Portal.
2. Use **Log stream** (live). ![Log stream](images/logstream.png) or **Monitoring** > **Logs** (historical) ![Logs blade](images/logs.png)

### Step 2: Trace a Request End-to-End

#### 2.1 Set Time Window

Start with 15-30 minutes around incident time (consider timezone offset).

#### 2.2 Locate Initial Request

```kql
AppServiceConsoleLogs
| where ResultDescription contains "your question"
```

![Search initial request](images/search_initial_request.png)

#### 2.3 Extract Request ID

Find:

```text
[RequestID: xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx]
```

#### 2.4 Query Full Request Flow

```kql
AppServiceConsoleLogs
| where ResultDescription contains "RequestID: xxx"
```

![Search by request id](images/search_in_table.png)
![Request id result](images/search_in_table_result.png)

---

## 5. Responsible AI Incident Response, Kill Switches, and Model Decommissioning

Use this runbook when the QA Chatbot or Chatbot Evolution Agent exhibits safety failures, prompt-injection abuse, unauthorized write attempts, data leakage, severe quality degradation, or model retirement events (FY27 Q1 RAIS `A2.3.b`, `A5`, `A6`).

### 5.1 Alert Thresholds and Escalation Triggers

| Signal | Threshold / Trigger | Immediate Action |
|---|---|---|
| **Server availability / 5xx spike** | >= 5% HTTP 5xx or sustained timeouts over 10 minutes | Disable the affected Logic App (`azuresdkqabot-logicapp`) and inspect App Insights failures. |
| **Content filter / safety trigger** | Any confirmed jailbreak, indirect prompt injection (XPIA), or data-leakage incident | Pause affected workflow using Section 5.2, preserve the Trace ID, and open a Sev2 security/RAI incident. |
| **Evolution Agent write policy denials** | >= 3 `Evolution write policy DENIED` warnings in 24 hours or any unexpected external repo/project target | Pause Evolution Agent writes (`EVOLUTION_ALLOW_EXTERNAL_GITHUB_WRITES=false`) and audit the triggering conversation transcript. |
| **Evaluation quality or safety regression** | Core `bot_evals` / groundedness gate fails OR any `qa-bot-safety` case fails in `dev`/`preview` | Block promotion to production and remediate before next release. |
| **Model deprecation notice** | <= 60 days before Azure OpenAI / Foundry model retirement date | Execute the model decommissioning and fallback procedure in Section 5.4. |

### 5.2 Pause and Safe-Halt Kill Switches

Execute the smallest kill switch that contains the blast radius:

1. **Halt Teams auto-replies (QA Chatbot):** Open the target environment Logic App (`azuresdkqabot-logicapp` for prod, `azuresdkqabot-test-logicapp` for preview, `azuresdkqabot-dev-logicapp` for dev) and click **Disable**.
2. **Restrict Evolution Agent external GitHub writes:** Set `EVOLUTION_ALLOW_EXTERNAL_GITHUB_WRITES=false` in Azure App Configuration / hosted agent environment so all remediation routes exclusively to internal repositories (`Azure/azure-sdk-pr`) for human approval.
3. **Pause Evolution Agent scheduled runs:** Disable the scheduled trigger on the `feedback-job` Azure DevOps pipeline (`pipelines/feedback-job.yml`) to stop automated feedback ingestion and remediation runs.
4. **Roll back hosted Foundry agent version:** Redeploy the last known good version via Azure DevOps Server CD (pipeline `8128`) or revert `agent.yaml` and re-run `scripts/deploy_hosted_agent.py`.

### 5.3 RAI Incident Triage and Post-Incident Review

1. **Contain:** Activate the appropriate kill switch from Section 5.2.
2. **Preserve evidence:** Record the affected `conversation_id`, OTel `trace_id`, tenant/channel, deployed agent version, and model deployment name.
3. **Classify risk:** Map the incident to Microsoft AIRC risk categories (for example, prompt injection/XPIA, data disclosure, inaccurate guidance, or autonomous action boundary violation).
4. **Remediate and add regression coverage:** Fix the root cause (code guardrail, middleware, KB content, or prompt), add a hermetic unit test and a sanitized case to `tools/sdk-ai-bots/azure-sdk-qa-bot-evaluation/evaluation_datasets/safety.jsonl`, and verify all checks pass.
5. **Re-enable and update OneRAI:** Re-enable the disabled workflow after verification in `dev` and `preview`, and update the OneRAI risk register if new mitigations or residual risks were identified.

### 5.4 Model Decommissioning and Fallback Procedure (RAIS `A2.3.b`)

1. **Review candidate model card:** Select an approved Azure OpenAI / Microsoft Foundry replacement model and verify its Model Card for capability, context window, content-filtering support, and regional availability.
2. **Deploy in Dev:** Provision the replacement deployment in `azure-sdk-qa-bot-dev` and update the model reference in `agents/*/agent.yaml` (or App Configuration).
3. **Run quality and safety evaluations:** Run the Foundry `core` evaluation suite and `qa-bot-safety:latest` against `dev` and confirm groundedness, similarity, completeness, and safety pass thresholds with no regressions.
4. **Soak in Preview:** Promote to `azure-sdk-qa-bot-test`, monitor latency, token usage, error rate, and trace quality for at least 48 hours of internal testing.
5. **Cut over Production and retire old deployment:** Promote to `azure-sdk-qa-bot` via pipeline `8128`, keep the prior deployment warm for 7 days as an immediate rollback target (if retirement timeline allows), then remove the deprecated deployment and update `AI_APPLICATION_CARD.md`.

---

## 6. Staged Rollout Gates (Dev -> Preview -> Prod)

Every code, prompt, model, or tool change must progress through three gated environments:

| Stage | Environment / RG | Entry & Verification Gate | Approver / Promotion Action |
|---|---|---|---|
| **1. Dev** | `azure-sdk-qa-bot-dev` (`azuresdkqabot-dev-server`) | PR CI passes (`pyright`, unit tests, SDL analysis, link check); deploy branch to `dev`; run Foundry `core` + `qa-bot-safety` evaluations. | Feature owner verifies traces and eval scores. |
| **2. Preview** | `azure-sdk-qa-bot-test` (`azuresdkqabottest`) | Merge to `main`; deploy to Preview via Server CD (pipeline `8128`); validate live Teams channel (`Azure SDK Q&A Bot Testing`) and verify zero new 5xx spikes or write-policy denials during soak window. | Engineering maintainer confirms preview health. |
| **3. Production** | `azure-sdk-qa-bot` (`azuresdkqabot-server`) | Preview gate clean; no unresolved Sev1/Sev2 security or RAI incidents; confirm kill switches and rollback target are ready; deploy via pipeline `8128` with explicit production target. | On-call maintainer monitors App Insights metrics for 30 minutes post-deploy. |

