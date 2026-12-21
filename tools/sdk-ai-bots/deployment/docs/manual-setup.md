# Manual Setup Guide

Use this guide once for each new deployment environment. Complete the sections
in order. Routine deployments use the [deploy runbook](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-deploy.md).

## 1. Install Local Prerequisites

Local tooling is needed only for dev bootstrap or maintenance from a
workstation. Azure DevOps agents install their own dependencies.

- Azure CLI 2.60 or later
- Azure Developer CLI (`azd`) 1.37.3, matching the exact project pin
- Bicep CLI 0.30 or later (`az bicep install`)
- Node.js 20 or later and npm
- Bash and `yq` v4 for environment loading, extension setup, and deployment checks
- Docker only for optional local image builds; pipelines build remotely in ACR

Install and validate the deployment tooling:

Use the pinned azd installation before installing the required Foundry extensions.
The extension installer reads each exact version from `azure.yaml`, installs
dependencies before agents, and verifies all installed versions. Pipeline jobs
install the pinned CLI and extensions in their own temporary directories rather
than relying on agent-global tooling.

```bash
cd tools/sdk-ai-bots/deployment
npm ci
bash ./scripts/install-azd-extensions.sh
az --version
azd version
```

## 2. Choose Azure Targets and Check Quota

Choose the subscription, tenant, resource-group name, and locations for each of
`dev`, `preview`, and `prod`. Environments may share a subscription, but they
must have isolated resource groups and globally unique resource names.

The selected resource group must already exist and be readable by the
deployment identity. Resource-group creation and management are outside this
pipeline; all five infrastructure layers deploy into that existing group.

Review the model names, versions, SKUs, and capacities in the agent Bicep layer
and the selected environment's `bicepOverrides`. Use the environment-specific
capacities, not only the layer defaults, when checking availability and quota
in each selected AI region:

```bash
az cognitiveservices usage list \
  --subscription <subscription-id> \
  --location <ai-region> \
  --output table
```

Request quota or choose another supported region before proceeding.

## 3. Bootstrap the Backend Entra Application

The agent-server Easy Auth application is external deployment input. Create one
per environment from an identity authorized to create applications in the
target tenant:

```bash
cd tools/sdk-ai-bots/deployment
npm run create-entra-app -- \
  --display-name azuresdkqabot-server-<env> \
  --application-id-uri "api://<tenant-id>/azure-sdk-qa-bot-<env>" \
  --tenant-id <tenant-id> \
  --service-management-reference <reference>
```

The script exposes delegated and application permissions and preauthorizes
Azure CLI. It prints `serverApplicationClientId` and
`serverApplicationIdUri`; record both for the environment suite. Run with
`--dry-run` first when modifying an existing registration.

This backend application is separate from the Azure Bot identity. Azure Bot
uses the frontend user-assigned managed identity directly. The supported
deployment keeps Azure resources and Teams in the same Entra tenant and does
not create a multitenant bot or client secret.

## 4. Define the Environment and Bot Routing

Populate the selected environment in
`deployment/infra/environments/environment-suite.yaml` according to the
[environment contract](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/environment-contract.md). Use `bicepOverrides` for
adopted resource names and set `candidateEnvironment` when chatbot evolution is
enabled.

Update `deployment/config/<env>/channel.yaml` and `tenant.yaml` for the same
Teams routes. The predeploy configuration step substitutes resource placeholders and
uploads these files to the `bot-configs` container. Do not hard-code a different
environment's backend endpoint.

```bash
npm run validate-env-suite -- --environment <env>
```

All `REPLACE_WITH_*` values for the selected environment must be resolved.

## 5. Create Federated Service Connections

Create an Azure Resource Manager workload-identity-federated service connection
for each environment. Define its name in
`pipelines/templates/service-connection.yml` and ensure it targets the
environment suite's `subscriptionId`.

Give the provisioning identity authority to manage resources, not to assign
roles. An independently authorized operator assigns resource and data access
after provisioning through the standalone command in the deploy runbook.

| Bootstrap requirement | Scope | Typical grant |
| --- | --- | --- |
| Create/update infrastructure | Target resource group | Contributor |
| Manage deployment locks | Target resource group | Explicit lock-write permission |
| Assign roles (separate operator only) | Resource and external grant scopes | User Access Administrator or RBAC Administrator; Cosmos SQL role-assignment write permission |
| Read usage and discover shared resources | Subscription | Reader or equivalent existing read access |

No subscription-wide Owner grant is required. Contributor alone cannot create
Azure role assignments. A reused backend/runtime identity should not be given
broad authorization-management authority without an explicit security decision.

Resource deployments and role grants target the existing resource group.
Subscription-level deployment or resource-group creation permission is not
required. Role assignment creation requires `Microsoft.Authorization/roleAssignments/write`,
typically supplied by User Access Administrator or Role Based Access Control
Administrator at the assignment scope.

Authorize only the intended pipeline definitions. Add service-connection
approval and branch-control checks for preview and production. The pipelines
also include their own preview-to-apply manual gate.

The operator assigning evolution-agent candidate access must have the required
permissions in the candidate environment; deployment does not use a candidate
role-assignment service connection.

Backend authentication is configured during the pipeline's `agent-server`
infrastructure provisioning, before backend readiness checks.

## 6. Register the Pipeline Definitions

Register or reuse these five definitions from their YAML paths. Names below
follow the deployment naming convention for new registrations.

| Purpose | Pipeline name | YAML |
| --- | --- | --- |
| Application provision/deploy | `tools - sdk-ai-bots - deploy` | `deployment/pipelines/orchestrators/qa-bot-deploy.yml` |
| Wiki CI | `tools - sdk-ai-bots-wiki-index - ci` | `azure-sdk-qa-bot-wiki-index/ci.yml` |
| Backend and WebJobs | `tools - sdk-ai-bots-agent-server - deploy` | `azure-sdk-qa-bot-agent/pipelines/server-cd.yml` |
| Hosted-agent deploy | `tools - sdk-ai-bots-hosted-agent - deploy` | `azure-sdk-qa-bot-agent/pipelines/agent-cd.yml` |
| Channel mirroring | `tools - sdk-ai-bots-logicapp-mirror - deploy` | `azure-sdk-qa-bot-agent/pipelines/logicapp-mirror-cd.yml` |

Component CI remains in existing package-owned workflows and is not registered
from `deployment/pipelines/orchestrators`.

The application deployment definition accepts `component=all` (the default),
`shared-resources`, `agent`, `frontend`, `agent-server`, or `logic-app`. Use
`all` for the full environment. Selecting `agent` deploys the chat and Azure MCP
Server agents. `agent-server` deploys only the server in every environment. `frontend` deploys the
frontend, while `shared-resources` and `logic-app` are provision-only selections.

Wiki generation, hosted-agent deployment, and feedback jobs use the
package-owned definitions listed in the [deploy runbook](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-deploy.md).

## 7. Bootstrap Dev Layer State

The normal full-stack preflight refreshes existing layer state. Bootstrap a new
dev environment in an existing resource group once from an authorized
workstation. Before initializing a preview or production environment, provide
an approved first-state bootstrap pipeline;
those environments disable local provision and deploy through
`localDeployAllowed`.

The command below is for dev only:

```bash
cd tools/sdk-ai-bots/deployment
azd auth login
azd env new dev \
  --subscription <dev-subscription-id> \
  --location <dev-region> \
  --no-prompt
npm run sync-env-suite -- --environment dev
npm run validate-env-suite -- --environment dev
azd provision --environment dev --no-prompt
```

Provisioning creates the five-layer resource graph inside the existing group
without assigning roles or accessing the new data planes. In a pipeline, select
`component=all, provisionOnly=true` for this first pass. Refresh local azd layer
outputs, then follow the deploy runbook's manual role-assignment step.

Application deployment subsequently uploads bot routing, reconciles Search
objects, and seeds App Configuration with the previously granted access.

## 8. Complete Interactive and External Setup

### Teams and Office 365 Groups managed-API consent

When the Logic App layer is provisioned through a pipeline, the run pauses if
either managed connection is not authorized. Open each supplied Azure portal URL,
authorize as the Teams service account, save, and resume. The next job verifies
that both connections are `Connected`. The Groups connection verifies
`TRUSTED_TEAM_GROUP_ID` membership before marking a conversation as trusted.
Provisioning preserves each authorized connection without issuing another PUT.

For local dev, authorize both connections in the portal and reapply the workflow after
provisioning if consent was completed separately:

```bash
cd ..
azd provision logic-app --environment dev --no-prompt
```

### Teams app publication

Bicep creates the Azure Bot and `MsTeamsChannel`. Verify both after the first
apply. Publish the generated Teams package to the tenant catalog and install it
in each configured Teams group through an authorized Microsoft 365 session.
Pipeline deployments skip interactive Teams provisioning by default. When
enabled in an authenticated session, the frontend postdeploy hook can install
or upgrade an approved package.

### External credentials

- The GitHub App signing key is expected in the vault configured by
  `GITHUB_APP_KEYVAULT_URL` and `GITHUB_APP_KEY_NAME`; this deployment does not
  create it. The frontend identity
  needs key `Sign` permission through a legacy access policy, or Key Vault
  Crypto User on an RBAC-enabled vault, for the remote signing API used by the
  frontend.
- Do not create a Cosmos DB connection-string secret for a Logic App; channel
  mirroring accesses Cosmos DB through authenticated backend routes.

Knowledge-sync credentials, schedule, deployment, and writer permissions are
external prerequisites managed through the
[package-owned workflow](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-knowledge-sync/README.md).
The chatbot deployment does not require an SSH secure file. Search schema and
indexer setup remain deployment-owned because package CI only builds and tests.

Storage soft delete and seven-day continuous Cosmos backup are provisioned. If
the recovery plan requires blob-version restoration, enable and test blob
versioning before production use.

### Existing-environment cutover

Keep a legacy Function App until all configured Logic Apps have successfully called
agent-server `/activity/convert`. After verification, remove obsolete Function
App resources and the `ado-token` secret through an approved cleanup change.
They are not runtime dependencies of this deployment.
The same applies to Integration Accounts after all workflows use backend
`/message/resolve` and `/activity/convert`; do not delete adopted resources
without a separately approved cleanup.

## 9. Validate Readiness and Deploy

Complete the [operational readiness checklist](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/operational-readiness-checklist.md),
then follow the [deploy runbook](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-deploy.md). The runbook owns routine
apply, application deployment, verification, and re-provisioning procedures.
