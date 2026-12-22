<!-- cspell:words postdeploy postprovision preprovision WIKIBLOB WIKIINDEX -->

# Deployment Architecture

This document explains the current executable deployment. The source of truth
is `tools/sdk-ai-bots/azure.yaml`, the Bicep entry points under
`deployment/infra/layers`, and the Azure DevOps orchestrators under
`deployment/pipelines`.

## System Components

- **`frontend`:** Teams bot on App Service. A user-assigned managed identity
  provides Azure Bot authentication.
- **`agent-server`:** Python API on App Service protected by Easy Auth. It
  resolves channel configuration and converts Teams activities.
- **`agent`:** Microsoft Foundry hosted chat agent built remotely in ACR.
- **Azure MCP Server agent:** Separate Foundry hosted agent for the Azure MCP
  Server tenant.
- **`logic-app`:** SDK and optional MCP Teams-group workflows share the
  agent-server, Teams connection, and Office 365 Groups connection. Bicep owns the complete workflow
  definitions.
- **Evolution agent:** Production-only Foundry hosted agent with scoped access
  to production and candidate-dev resources.
- **External data jobs:** Package-owned workflows manage knowledge sync,
  generated wiki, feedback/evolution WebJobs, and channel mirroring independently
  of this deployment. The backend CD pipeline deploys all three WebJobs.

Shared infrastructure includes ACR, Storage, Cosmos DB, App
Configuration, Azure AI Search, AI Services, Log Analytics, Application
Insights, alerts, and managed identities.

GitHub App authentication uses a signing key in an externally managed Key
Vault. The deployment references that vault but does not provision it.

## Infrastructure Graph

```mermaid
graph TD
    RG[Existing resource group] --> SHARED[shared-resources]
    SHARED --> AGENT[agent platform]
    SHARED --> FRONTEND[frontend identity and App Service]
    SHARED --> SERVER[agent-server]
    AGENT --> SERVER
    FRONTEND --> SERVER
    SHARED --> LOGIC[logic-app]
    FRONTEND --> LOGIC
    SERVER --> LOGIC
```

The resource group is an external prerequisite, not a provisioning layer. All
five Bicep entry points use resource-group scope and are listed in `azure.yaml`
in this order:

1. `shared-resources`
2. `agent`
3. `frontend`
4. `agent-server`
5. `logic-app`

`dependsOn` is authoritative. `agent` and `frontend` can be provisioned after
shared resources; `agent-server` waits for both; and `logic-app` is last because
it consumes the deployed resource outputs.

## Pipeline Flow

The consolidated deployment pipeline follows the same control flow for
full-stack and component-scoped runs:

```mermaid
flowchart LR
    LOAD[Load environment suite] --> AUTH[WIF authentication]
    AUTH --> VALIDATE[Validate Bicep and configuration]
    VALIDATE --> PREVIEW[azd provision preview]
    PREVIEW --> APPROVE[Manual approval]
    APPROVE --> APPLY[azd provision apply]
    APPLY --> SCOPE{Application deployment enabled?}
    APPLY -. separate operator task .-> ROLES[Manual role assignments]
    ROLES -. access prerequisite .-> DEPLOY
    SCOPE -->|Yes| DEPLOY[Remote build and deploy]
    SCOPE -->|No| VERIFY
    DEPLOY --> VERIFY[Operator verification]
```

Application deployment follows a separate runtime dependency graph after the
infrastructure apply:

```mermaid
flowchart LR
  APPLY --> AGENT[Chat agent]
  AGENT --> MCP[Azure MCP Server agent]
  MCP --> SERVER[Agent server]
  AGENT --> EVOLUTION[Evolution agent, prod only]
  SERVER --> READY[Authenticated /ping readiness]
  READY --> FRONTEND[Frontend]
```

The Azure MCP Server agent follows the chat agent, and agent-server waits for
both hosted agents before frontend readiness. The readiness gate retries the
Easy Auth-protected `/ping` endpoint before the frontend stage proceeds.
The production-only evolution branch does not gate frontend
deployment.

`qa-bot-deploy.yml` defaults to `component=all`. A component-scoped run
provisions the selected layer and its dependencies. Selecting `agent` deploys
both the chat agent and Azure MCP Server agent; selecting `frontend` deploys
only the frontend. `agent-server` deploys only the server in every environment. Selecting
`shared-resources` or `logic-app` provisions that infrastructure scope without
an application deploy. Component CI remains separate from provisioning and
deployment.

Dev uses one Azure SDK Logic App listener for its SDK, MCP, and API Stewardship
Board channels. Preview and production each use a primary SDK listener and a
separate MCP listener, monitoring the same SDK and MCP channels with their own
bot and backend resources. Only production has a dedicated API Stewardship Board
listener. Each Logic App calls
the authenticated agent-server `/config/channel` endpoint
to resolve each channel's tenant. The backend reads
`bot-configs/channel.yaml` with the shared managed identity and caches the
parsed configuration. The shared managed identity authenticates the Logic App's
backend request and the backend's Blob read.

## Reconciled State

Some required state is not safely representable in Bicep and is reconciled by
lifecycle hooks:

- preprovision validates the environment contract, checks quota, detects local
  drift, and records the deployment principal;
- predeploy creates missing bot-routing blobs and compatible Search objects,
  initializes empty App Configuration stores, and preserves existing data-plane
  configuration;
- agent hooks reconcile Foundry settings and tag dev hosted-agent versions
  with their source branch; role assignment is a separate operator follow-up;
- frontend postdeploy probes `/health` and, when interactive Teams provisioning
  is enabled, installs or updates the approved Teams app in each configured
  group.

Application images use azd native remote Docker builds. After infrastructure
apply, the selected application deployment stage establishes runtime state and
postdeploy reconciliation as described in the [deploy runbook](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-deploy.md).
Pipeline deployments skip interactive Teams provisioning by default; tenant
catalog publication and group installation require a Microsoft 365 session.

## Data Flows

```mermaid
flowchart LR
    SOURCES[SDK documentation sources] --> SYNC[Knowledge sync]
    SYNC --> KNOWLEDGE[knowledge blob container]
    KNOWLEDGE --> PRIMARY[Primary Search indexer]
    KNOWLEDGE --> WIKI[Wiki builder]
    WIKI --> WIKIBLOB[wiki blob container]
    WIKIBLOB --> WIKIINDEX[Wiki Search indexer]
    FEEDBACK[Production feedback job] --> EVOLVE[Evolution analysis]
    EVOLVE --> VALIDATE[Validate closed issues]
```

The knowledge-sync package writes source blobs and starts the primary Search
indexer. Its WebJob deployment and SSH setting are owned by the existing backend
CD pipeline, not `qa-bot-deploy.yml`. Wiki generation starts its own indexer.
The package CI builds and tests; it does not provision Search schema, datasources,
indexers, or Azure RBAC. This deployment retains those infrastructure prerequisites
and chatbot query access, but does not provision the external writer's Search
write/indexer grants. Existing grants are not deleted.

## Security Boundaries

- Azure DevOps uses workload identity federation; deployment secrets are not
  stored in pipeline YAML.
- Runtime workloads use managed identities and scoped data-plane roles.
- Deployment and developer principals are separate.
- The backend Entra application is bootstrapped outside unattended deployment;
  no client secret is created.
- Teams managed-API consent and first tenant catalog publication remain
  interactive operator actions.
- Dev permits local operations; preview and production use their mapped
  pipelines and service connections.

## Release and Recovery Model

- Normal layered preview requires deployed layer state and configured core
  resources. Dev supports adopting existing resources into that state.
  Missing core resources and preview/prod without deployed state do not have a
  supplied creation/bootstrap path; see the setup guide's supported-path table.
- Application rollout targets the production service resources directly.
  Release completion requires the endpoint, workflow, Teams, and telemetry
  checks in the [deploy runbook](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-deploy.md).
- Code recovery redeploys the affected component from a known-good source
  revision. Data recovery follows the [rollback runbook](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-rollback.md).

Continue with the [manual setup guide](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/manual-setup.md).
