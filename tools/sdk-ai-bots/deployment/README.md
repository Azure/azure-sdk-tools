# SDK AI Bots Deployment

The Azure SDK chatbot answers questions in Microsoft Teams. Its deployed system
includes a Teams bot frontend and API backend on App Service, hosted agents in
Microsoft Foundry, and Logic Apps that connect Teams channels to the bot.
Shared Azure services provide configuration, storage, knowledge search,
managed identities, and monitoring.

This directory contains the deployment definitions and operator procedures for
dev, preview, and prod. Azure DevOps pipelines use Azure Developer CLI (`azd`)
to provision infrastructure through five Bicep layers and build, publish, and
deploy application images.

Resource provisioning changes Azure resources; application deployment updates
their code or images. Role assignment is a separate task for an authorized
operator—the deployment pipeline does not assign Azure or Cosmos roles.

Knowledge-sync, wiki-index, feedback WebJobs, and channel mirroring use their
package-owned pipelines. The deploy runbook identifies each entry point.

## Choose Your Task

| I need to... | Start here |
| --- | --- |
| Deploy application code or change infrastructure | [Routine deployment](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-deploy.md#routine-deployment) |
| Check the deployment identity's permissions | [Deployment identity permissions](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-deploy.md#deployment-identity-permissions) |
| Assign roles to provisioned or hosted-agent identities | [Role-assignment tasks](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-deploy.md#role-assignment-tasks) |
| Switch dev deployment to `qa-bot-dev` | [Switch deployment identity](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-deploy.md#switching-dev-deployment-to-qa-bot-dev) |
| Change routing, tenant settings, or App Configuration | [Configuration updates](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/config/README.md) |
| Set up local tooling or adopt resources without azd state | [Setup and adoption](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/manual-setup.md) |
| Recover a failed deployment | [Rollback](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-rollback.md) |
| Approve production promotion | [Readiness checks](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/operational-readiness-checklist.md) |

## Know Which Identity Acts

| Identity | Responsibility |
| --- | --- |
| Deployment identity | The service connection's principal provisions resources and deploys applications |
| Role-assignment operator | An authorized Azure login grants access to the intended recipient |
| Runtime identities | The backend, frontend, Search, and hosted agents access their dependencies |

Deployments preserve existing routing blobs, Search definitions, and populated
App Configuration stores. Editing their source defaults and rerunning deployment
does not update that live configuration; use the configuration-update procedure.
New hosted-agent identities require a separate role-assignment handoff.

## Check the Environment State

| State | Supported path |
| --- | --- |
| Required resources and azd layer state exist | Normal deployment pipeline |
| Required resources exist, but azd layer state is absent | Dev adoption procedure; preview/prod require an approved bootstrap pipeline |
| Required core resources are missing | Stop. The shipped profiles require existing resources; they are not a complete new-environment creation workflow |

`provisionOnly=true` applies infrastructure without deploying applications. It
does not bypass missing-resource or missing-state checks.

## Layout

The azd project definition is
[`../azure.yaml`](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure.yaml).
It registers the services, five infrastructure layers, and lifecycle hooks.
The deployment source is organized as follows; installed dependencies and
local azd state are omitted:

```text
deployment/
|-- config/                       # dev/preview/prod channel and tenant bootstrap YAML
|-- docs/                         # setup, deployment, access, verification, recovery
|-- hooks/                        # azd lifecycle handlers
|   `-- lib/                      # shared configuration, state, and role-plan helpers
|-- infra/
|   |-- environments/
|   |   `-- environment-suite.yaml # target resources, identities, routing, overrides
|   `-- layers/                   # main.bicep and main.bicepparam in each layer
|       |-- shared-resources/
|       |-- agent/
|       |-- frontend/
|       |-- agent-server/
|       `-- logic-app/
|-- pipelines/
|   |-- orchestrators/
|   |   `-- qa-bot-deploy.yml      # deployment pipeline entry point
|   `-- templates/                # authentication, preview, approval, apply, deploy
|-- scripts/                      # manual role assignments and deployment utilities
|-- test/                         # Node.js deployment contract and behavior tests
|-- package.json                  # npm commands and hook/tool dependencies
|-- package-lock.json             # locked dependencies
`-- tsconfig.json                 # TypeScript configuration
```

## Reference Material

Read these when the task requires their details:

- [Environment contract](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/environment-contract.md): names, locations, routing, and variable ownership.
- [Identity and access](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/identity-and-access.md): runtime role profiles and authentication.
- [Architecture](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/deployment-architecture.md): components, dependencies, and data flows.
- [Maintainer reference](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/maintainer-guide.md): hooks, image selection, and pipeline internals.

Local utilities run from `tools/sdk-ai-bots/deployment` after tooling setup:

| Command | Purpose |
| --- | --- |
| `npm run validate-env-suite -- --environment dev` | Validate the environment and routing |
| `npm run sync-env-suite -- --environment dev` | Load source configuration into local azd state; does not provision Azure resources |
| `npm run smoke-test -- --component frontend --environment dev` | Probe the selected endpoint; `--resolve-only` makes no Azure calls |
| `npm run detect-drift -- --environment dev` | Preview the Bicep layers and report Modify/Delete operations |
