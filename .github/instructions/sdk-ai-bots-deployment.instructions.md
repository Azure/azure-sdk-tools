---
applyTo: "tools/sdk-ai-bots/**"
---

# Deploying Azure SDK QA Bot components

Always deploy QA bot changes through the repository's Azure DevOps CD pipelines rather than running direct local deployments (such as direct App Service deployments or ad-hoc local script runs).

## 1. Choose the CD pipeline for the component being changed

- **Server CD** (`tools/sdk-ai-bots/azure-sdk-qa-bot-agent/pipelines/server-cd.yml`): Use for changes to the FastAPI backend (`azure-sdk-qa-bot-agent`) or its WebJobs (such as `azure-sdk-qa-bot-knowledge-sync`).
- **Agent CD** (`tools/sdk-ai-bots/azure-sdk-qa-bot-agent/pipelines/agent-cd.yml`): Use for changes to Azure AI Foundry hosted agents (`chat_agent`, `chatbot_evolution_agent`).
- **Logic App CD** (`tools/sdk-ai-bots/azure-sdk-qa-bot-agent/pipelines/logicapp-cd.yml`): Use for changes to the Teams channel mirroring Logic App.

## 2. Queue with the intended branch, commit, environment, and narrowest target

- Run the selected pipeline against the intended branch and commit.
- Select the target `environment` and the narrowest supported deployment target parameter (for example, `deploymentTarget: server` or `deploymentTarget: knowledge-sync` instead of `all` when only one component changed, or the specific `agentName` in Agent CD).
- See [azure-sdk-qa-bot-agent/README.md](../../tools/sdk-ai-bots/azure-sdk-qa-bot-agent/README.md#deployment) for pipeline links, environment options, and parameter details.
