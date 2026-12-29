# Developing and testing the chatbot

The **server** (`server.py`) handles API requests, tenant routing, and conversations.
The **agent** (`agents/chat_agent/`) runs in Foundry and answers questions using its
instructions and tools. You can change and test either component independently.

## Develop the agent

1. Make your changes on a working branch. Start with
   [agent instructions](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/agents/chat_agent/instruction.md),
   [tenant prompts](https://github.com/Azure/azure-sdk-tools/tree/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/prompts/tenants), or [tools](https://github.com/Azure/azure-sdk-tools/tree/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/tools), depending on the change.
   Commit and push the branch.
2. Open [azure-sdk-qa-bot-ai-foundry-agent-cd](https://dev.azure.com/azure-sdk/internal/_build?definitionId=8159)
   and select **Run pipeline**. Choose your working branch, set `environment` to
   `dev`, and select the agent you are developing.
3. Wait for deployment to finish. The log shows the created agent version and
   confirms when it is active. Dev deployment records your branch in the Foundry
   agent version's `metadata.branchname`.
   No branch registry is stored in App Configuration, and you do not need to update
   a version number in code. Older versions without branch metadata must be redeployed
   to use branch routing.
4. Test the deployed version using an evaluation pipeline or a dev channel message.

The [Chatbot Super Agent](#chatbot-super-agent) uses the same pipeline but does not use backend branch routing.

### Chatbot Super Agent

Use the shared `requirements-dev.txt` environment from the component root. Start the native Activity host with `python -m agents.chatbot_super_agent.init`. The host listens only on loopback outside Foundry; do not expose it through a tunnel.

| Runtime environment variable | Development App Configuration key |
|---|---|
| `AZURE_AI_MODEL_DEPLOYMENT_NAME` | `AI_FOUNDRY_AGENT_COMPLETION_MODEL` |
| `TEAMS_TENANT_ID` | `TEAMS_TENANT_ID` |
| `TEAMS_PILOT_USER_IDS` | `CHATBOT_SUPER_AGENT_PILOT_USER_IDS` |
| `EVOLUTION_DEMO_ENABLED` | `CHATBOT_SUPER_AGENT_EVOLUTION_ENABLED` |
| `EVOLUTION_PROJECT_ENDPOINT` | `CHATBOT_SUPER_AGENT_EVOLUTION_PROJECT_ENDPOINT` |
| `EVOLUTION_AGENT_NAME` | `CHATBOT_SUPER_AGENT_EVOLUTION_AGENT_NAME` |
| `EVOLUTION_AGENT_VERSION` | `CHATBOT_SUPER_AGENT_EVOLUTION_AGENT_VERSION` |

Use a model deployment that supports the Foundry Responses API and comma-separated Entra object IDs for pilot users. For local inference, set `AZURE_AI_PROJECT_ENDPOINT` to the development project endpoint and use an authorized Azure identity.

Enable Evolution delegation only for the controlled pilot. Configure the fixed production Evolution project, agent name, and version. Grant the Super Agent instance identity **Foundry Agent Consumer** on that project; do not grant project management or write roles. The Evolution Agent keeps its existing write-policy controls and may update candidate knowledge or create or reuse an approved work item.

Run `python -m pytest tests/chatbot_super_agent_test.py -q` for the offline Activity tests. Deploy with Agent CD using `environment=dev` and `agentName=chatbot_super_agent`. The pipeline creates the separate Foundry resource `chatbot-super-agent-activity-poc`; the existing `chatbot-super-agent` resource remains an Autopilot because Foundry does not allow changing that classification across versions. Publish the validation resource to **Teams and Microsoft Copilot** with the **Just you** scope in Foundry, then install the generated Teams app package. This validation deployment uses the standard agent instance identity and `BotServiceRbac`; it does not use an Autopilot agent user identity.

Send synthetic messages at separate times in the agent's direct chat. Every accepted message runs as a resilient task. Verify that a task completing within five seconds returns one normal reply without exposing task metadata. Send `long-running-probe` and verify that the agent first acknowledges the work, then posts the result after about 75 seconds.

For the Evolution demo, select a non-sensitive production QA record that the pilot team may remediate. Report naturally that the QA Bot answer for `teams_channel:<conversation-id>` looks wrong; do not mention Evolution. Verify that the Super Agent acknowledges the work, selects `analyze_chatbot_case`, waits for the production Evolution Agent, and returns its structured result and approved issue link. Do not force a container restart during this demo because the Evolution response ID is not persisted for exact continuation. Do not add the validation agent to a group. See the [design](../docs/chatbot-super-agent-design.md#mvp-scope) for scope.

## Develop the server

Commit and push your server changes, then run
[Server CD](https://dev.azure.com/azure-sdk/internal/_build?definitionId=8128)
from your working branch with `environment=dev` and `deploymentTarget=server`.
This updates the shared dev backend for everyone; agent branch tags select an
agent version, not a separate backend. Server deployment automatically enables
branch routing in dev and disables it in preview and production.

After deployment, test through a dev channel or run an evaluation pipeline from
the same branch. Deploy the agents needed by your selected scenarios from that
branch before running evaluations.

## Run an evaluation pipeline

Open [Azure SDK Pipelines](https://dev.azure.com/azure-sdk/internal/_build) and
find **tools - azure-sdk-ai-bot-evaluation**.

Select **Run pipeline**, choose the **same branch you deployed**, and select the
evaluation `scope` and `scenarios`. The pipeline starts a backend using dev
configuration and tests your branch's deployed agent automatically. It does not
deploy the agent.

Recommended practice:

| Change type | Recommended evaluation |
|---|---|
| **Scenario-specific** | Run **full only for the affected scenarios**. |
| **Agent-wide or shared behavior** | Run **core across all scenarios**. |
| **High-risk cross-cutting change or major production release** | Run **full across all scenarios**. |

After the run, inspect the published per-scenario results, including failed cases
and `server.log`. You can ask Copilot to analyze the failed cases, identify prompt
or tool changes, and improve the implementation. Push the changes, deploy the agent
again, and rerun the same scenarios to compare results.

See the [evaluation guide](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-evaluation/README.md) for grading
details and result formats.

## Test in a dev channel

Deploy your agent branch first, then create a post in the dev channel with the
branch tag at the beginning of the title.

**Title**

```text
[branch:jiaqizhang-dev-api-stewardship-chatbot] test message
```

**Message**

```text
test
```

Replace the example branch with your working branch and the message with your
test question.

The tag selects your branch's newest active Foundry version for that agent and
message only, skipping failed or provisioning versions. If listing omits readiness,
the server checks version details; versions with unknown readiness are not selected.
Without a tag, the server uses the configured agent version, or latest if none is configured.
If no active branch deployment exists, the server logs a warning and falls back to the configured default version of the same agent, or Foundry's latest version if no default is configured.

Each branch-tagged request looks up the matching version directly in Foundry.

For deployment or runtime failures, see [TROUBLESHOOTING.md](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/TROUBLESHOOTING.md).
