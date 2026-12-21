# Deploy Runbook

Use this runbook for routine deployments after the one-time
[manual setup](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/manual-setup.md) is complete.

## 1. Select the Deployment Path

Use the deployment pipeline with `component=all` when infrastructure contracts
or multiple services change. Select one component for an isolated application
or infrastructure change. Agent-server deployments update only the server.

| Scope | Pipeline | `component` |
| --- | --- | --- |
| Full environment | `deployment/pipelines/orchestrators/qa-bot-deploy.yml` | `all` |
| Agent platform, chat agent, and Azure MCP Server agent | `deployment/pipelines/orchestrators/qa-bot-deploy.yml` | `agent` |
| Agent-server | `deployment/pipelines/orchestrators/qa-bot-deploy.yml` | `agent-server` |
| Frontend | `deployment/pipelines/orchestrators/qa-bot-deploy.yml` | `frontend` |
| Shared resources | `deployment/pipelines/orchestrators/qa-bot-deploy.yml` | `shared-resources` |
| Logic App | `deployment/pipelines/orchestrators/qa-bot-deploy.yml` | `logic-app` |

Production evolution-agent deployment is included in the full-stack path. Wiki
generation and feedback processing run as scheduled App Service WebJobs.

| Related job | YAML definition |
| --- | --- |
| External knowledge-sync WebJob (dev/prod) | `azure-sdk-qa-bot-agent/pipelines/server-cd.yml`, `deploymentTarget=knowledge-sync` |
| Generated wiki WebJob (dev/prod) | `azure-sdk-qa-bot-agent/pipelines/server-cd.yml`, `deploymentTarget=wiki-index` |
| Hosted-agent deployment | `azure-sdk-qa-bot-agent/pipelines/agent-cd.yml` |
| Feedback/evolution WebJob (prod only) | `azure-sdk-qa-bot-agent/pipelines/server-cd.yml`, `deploymentTarget=feedback-jobs` |
| Channel mirroring | `azure-sdk-qa-bot-agent/pipelines/logicapp-mirror-cd.yml` |

Knowledge-sync deployment is owned by that external backend CD definition, not
`qa-bot-deploy.yml`. Its variable groups, service connection, App Service
settings, schedule, and writer permissions must be configured
through the package-owned workflow. Package CI builds and tests only; Search
schema and indexer provisioning remain in this deployment. Existing external
jobs and Azure role assignments are not removed.

## 2. Pre-deployment Checks

### Required permissions

`provisionOnly=true` still applies Azure infrastructure; it is not preview-only.
`false` additionally runs the selected application stages. `shared-resources`
and `logic-app` are always infrastructure-only. Neither value grants access or
changes which service-connection identity is used.

The person queuing a pipeline, its Azure service-connection identity, the
operator assigning roles, and the runtime managed identities are distinct.
The signed-in operator authorizes a role assignment; the provisioned identity
is its recipient. Running a script locally does not make the operator a
recipient.

| Operation | Acting identity | Access required before running |
| --- | --- | --- |
| Queue or approve a run | Azure DevOps user | Permission to queue the pipeline and approve its manual gate, as applicable. The pipeline must be authorized to use the selected service connection and branch. These permissions do not grant Azure access. |
| Provision resources, including `provisionOnly=true` | WIF service-connection identity | Contributor or equivalent resource-management access on the existing target resource group; `Microsoft.Authorization/locks/read` and `Microsoft.Authorization/locks/write` for the frontend's resource-group lock; subscription read access for quota/discovery checks. Reused dependencies outside that group need their own read, identity-assignment, or build permissions for the operations performed. |
| Deploy applications, with `provisionOnly=false` | Same service-connection identity | Provisioning permissions above, plus the application-deployment access listed below. No automatic role assignment occurs. |
| Run resource or chat-agent role assignments | Local operator's Azure login | `Microsoft.Authorization/roleAssignments/read`, `Microsoft.Authorization/roleAssignments/write`, and role-definition read access at every target scope. Role Based Access Control Administrator or User Access Administrator can supply Azure RBAC assignment access, subject to assignment conditions. Also provide Cosmos account read access, `Microsoft.DocumentDB/databaseAccounts/sqlRoleAssignments/read`, `Microsoft.DocumentDB/databaseAccounts/sqlRoleAssignments/write`, and `Microsoft.DocumentDB/databaseAccounts/sqlRoleDefinitions/read` when the selected operation assigns Cosmos SQL roles. Resource/deployment read access is needed to refresh azd outputs. |
| Run hosted-agent `primary` or `candidate` profiles | Same local operator | Assignment access above at all scopes used by that profile, plus App Configuration Data Reader on the selected store. `primary` also requires subscription resource-discovery access for vault lookup, read access to the configured Application Insights resource and external GitHub signing vault, Azure RBAC assignment access at that vault when it uses RBAC, and Cosmos SQL assignment access. |

Important distinctions:

- **Contributor alone is not sufficient for the whole workflow.** It does not
  include Azure RBAC assignment writes, resource-lock writes, or service data
  permissions such as App Configuration access. Conversely, Role Based Access
  Control Administrator and User Access Administrator do not themselves grant
  Cosmos native SQL role-assignment writes.
  Cosmos DB Operator also excludes those writes; use a separately approved
  account-management/custom role containing the required actions.
- The scripts bind existing role definitions. They do not require permission
  to create custom role definitions and never delete assignments. A human or
  pipeline identity's Cosmos data-reader/contributor role is not permission to
  manage Cosmos role assignments.
- No Entra directory-admin role is needed merely to bind existing principal
  object IDs to these roles. Creating Entra applications and granting
  Microsoft 365 consent are separate setup operations.
- Activate any required PIM access before running the operation. Subscription
  Owner is not a blanket prerequisite; scope grants to the actual resources
  and required actions. Check external resources separately.
- For a signing vault using legacy access policies, a vault administrator must
  grant the final agent identity `Sign` and `Verify` before its `primary`
  follow-up. The script checks this policy; it does not add the policy itself.
- Teams and Office 365 Groups consent requires an authorized Microsoft 365
  account with access to the monitored teams and trusted-member group.
  Teams catalog publication/installation needs the corresponding Microsoft 365
  permissions. Azure RBAC does not supply these permissions; normal pipeline
  runs skip interactive Teams app provisioning.

Application deployment additionally requires:

- **App Configuration Data Owner** on the environment's store for seeding,
  and **Storage Blob Data Contributor** on its storage account for bot routing.
- **Search Service Contributor**, or equivalent permissions including Search
  admin-key retrieval, for the current Search reconciliation implementation.
- Permission on the selected **ACR** to read images and run/publish remote
  builds. Contributor at that registry covers its control-plane build actions;
  AcrPull alone does not. Reused registries are not automatically granted new
  deployment access; check any repository/ABAC restrictions separately.
- **Foundry User** or equivalent agent-version management access on the AI
  account/project, plus the model access needed by the selected workflow.
- Permission to update the target App Services and read their deployment state,
  covered by the resource-management grant above. For authenticated backend
  readiness, the service connection's application/client ID must also be an
  allowed Easy Auth caller. Configure `AGENT_SERVER_ALLOWED_CLIENT_IDS` when it
  is not already one of the allowed runtime/frontend identities. This client ID
  is different from the object ID used by `--deployment-principal-id`.

The explicit `--layer deployment` command below grants the configured deployment
role plan after resources exist. It does **not** bootstrap the initial
resource-group Contributor, lock-write, external-registry, or backend API
allowlist prerequisites. These requirements describe what must exist; a
successful WIF login alone does not prove that the current connection has them.

References: [Azure privileged built-in roles](https://learn.microsoft.com/azure/role-based-access-control/built-in-roles/privileged),
[resource locks](https://learn.microsoft.com/azure/azure-resource-manager/management/lock-resources),
and [Cosmos control-plane and native data-plane RBAC](https://learn.microsoft.com/azure/cosmos-db/how-to-connect-role-based-access-control).

### First-time execution order

Complete each environment before promoting to the next: **dev -> preview ->
prod**, never in parallel.

1. **Administrator: bootstrap access and configuration.** Create the resource
   group, authorize the WIF service connection, grant its infrastructure
   permissions above, and complete the environment/Entra application setup.
   Register required resource providers and approve quotas first; resource-group
   Contributor does not grant subscription-level provider registration.
   The role-assignment operator must separately have assignment permissions.
2. **Provision infrastructure without applications.** With existing layer state,
   queue `qa-bot-deploy.yml` with `component=all`, the selected environment, and
   `provisionOnly=true`; review and approve its preview. This still deploys
   Bicep resources, not just a preview. If no layer state exists, use the
   [first-state bootstrap procedure](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/manual-setup.md#7-bootstrap-dev-layer-state)
   instead: normal full-stack preview requires prior state. Preview/prod need
   an approved bootstrap pipeline; the flag does not bypass this requirement.
3. **Operator: assign runtime access.** Refresh local azd outputs and run
   `npm run assign-roles -- --environment <env>`. Its recipients are the
   provisioned runtime identities, not the operator or pipeline.
4. **Operator: bootstrap application-deployment access if missing.** Use the
   separate `--layer deployment --deployment-principal-id <pipeline-object-id>`
   operation below, or equivalent approved grants. Skip it when the pipeline
   already has the required access. Developer grants are optional and separate.
   Allow new grants to propagate before continuing.
5. **Deploy application code.** Queue `component=all, provisionOnly=false`, or
   the intended component. Predeploy now uploads routing, reconciles Search,
   and seeds App Configuration using previously granted access.
6. **Operator: grant access to new hosted-agent identities after registration.**
   Use the final version's principal ID and the hosted-agent commands below.
   This is an external operator handoff, **not an automatic pipeline gate**:
   deployment may wait or fail readiness while a new identity lacks access.
   Inspect the registered version even if the run has not succeeded, apply
   its grants, and verify that same version before retrying a deployment that
   could create another identity. Do not repeatedly redeploy to fix missing RBAC.
7. **Verify and continue.** Complete connector consent, reapply the Logic App
   after consent when needed, and finish the readiness and Teams checks in
   section 5 before promoting the next environment.

### Routine execution order

For an existing environment with unchanged identities and sufficient access,
run the selected component with `provisionOnly=false`, then verify it. There
is no need to rerun all role assignments on every deployment.

If provisioning replaces an identity or introduces a resource scope, use the
provision-only -> targeted role follow-up -> application-deployment sequence.
For each new hosted-agent identity, perform its post-registration follow-up.
Existing assignments are reused; running the scripts does not revoke old grants.

### Checks for every run

1. Record the candidate source revision.
2. Confirm the relevant component build and test checks passed for that revision.
3. Confirm the target environment contains no unresolved placeholders.
4. Run `npm run validate-env-suite -- --environment <env>` for local verification.
5. For production, complete the
   [operational readiness checklist](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/operational-readiness-checklist.md).
6. Confirm the source revision is permitted by the target service connection's
   branch-control policy.
7. Verify that the selected resource group already exists and is readable by
   the deployment identity. The pipeline will not create it.
8. When migrating dev to the shared SDK/MCP listener, disable any
   retired standalone MCP workflow through an approved operator action.
   Incremental provisioning omits that workflow but does not delete or disable
   an already deployed resource.

## 3. Preview, Approve, and Apply

Queue the selected pipeline with `environment=dev`, `preview`, or `prod`. For
`qa-bot-deploy.yml`, also select `component`. Optionally set `imageTag` to use
one tag for every selected application image; keep the default `auto` to use
automatic tagging. The pipeline performs these stages:

1. Load the environment suite and authenticate with WIF.
2. Compile Bicep and validate the selected environment.
3. Run `azd provision --preview` for the complete graph or selected layer.
4. Publish the preview summary.
5. Pause for manual approval.
6. Apply with `azd provision` after approval.
7. Pause for Teams and Office 365 Groups consent when the Logic App layer requires it.

Reject the run if the preview targets an unexpected subscription, resource
group, region, identity, or resource name, or if a Delete/Modify operation is
not understood.

For a new environment, select `component=all, provisionOnly=true`. This applies
resources without deploying applications or seeding data planes. Complete the
manual role follow-up below, then rerun with `provisionOnly=false`. Existing
environments can continue normal deployment when their required grants exist.

### Manual role-assignment follow-up

This is an operator task, not a pipeline stage. Use the operator permissions
in section 2; the pipeline identity itself does not need role-assignment
administration rights.

Refresh the provisioned environment's local azd outputs, then run:

```bash
az login
azd auth login
az account set --subscription <environment-subscription-id>
cd tools/sdk-ai-bots
azd env refresh --environment <env> --no-prompt
cd deployment
npm run assign-roles -- --environment <env>
```

Select the environment's Azure subscription before running the command.
It rejects mismatched saved state and reuses existing assignments. For a
targeted resource layer, add `--layer shared-resources|agent|frontend`.
By default, every recipient is a provisioned runtime identity read from the
environment outputs. The operator's identity and saved deployment/developer
principal settings do not affect these bindings. The command never deletes
assignments.

Pipeline and developer access are separate, optional bootstrap operations. Run
them only when that access is needed and has not already been assigned:

```bash
npm run assign-roles -- --environment <env> --layer deployment --deployment-principal-id <pipeline-object-id>
npm run assign-roles -- --environment <env> --layer developer
```

Deployment grants require an explicit recipient object ID, even if a
`DEPLOYMENT_PRINCIPAL_ID` was saved by provisioning. The recipient type defaults
to `ServicePrincipal`; use `--deployment-principal-type User|Group` when needed.
Developer grants use only the configured `DEVELOPER_PRINCIPAL_ID` and
`DEVELOPER_PRINCIPAL_TYPE`. Neither operation falls back to the signed-in user.

Hosted-agent principals exist only after version registration. Read the
**final** version's `instance_identity.principal_id` through Foundry or the
deployment output, then run the appropriate follow-up:

```bash
npm run assign-roles -- --environment <env> --agent-principal-id <chat-agent-object-id>
npm run assign-roles -- --environment <env> --agent-principal-id <mcp-agent-object-id> --profile primary
npm run assign-roles -- --environment prod --agent-principal-id <evolution-object-id> --profile primary
npm run assign-roles -- --environment dev --agent-principal-id <evolution-object-id> --profile candidate
```

Repeat for each new runtime identity. Allow propagation and rerun readiness
checks or the application deployment as needed; a newly registered hosted agent
may not become healthy before its manual follow-up. Never treat a registered
version as verified healthy solely because its resource exists.

The preview covers infrastructure changes and preprovision checks. It does not
preview predeploy writes to App Configuration, Search, or bot
routing, or postdeploy changes to Foundry and Teams. Review the selected
environment's reconciliation steps before approving apply.

Normal preview requires existing layer state. Use the manual setup procedure for
a new dev environment. A new preview or production environment enters the
normal deployment path after its approved first-state bootstrap pipeline has
completed.

## 4. Deploy Application Code

After apply, `qa-bot-deploy.yml` deploys the selected application service.
`shared-resources` and `logic-app` stop after provisioning. With `component=all`,
chat-agent deployment starts first. The Azure MCP Server agent follows the chat
agent, and agent-server waits for both hosted agents. The production-only
evolution agent follows the chat agent on an independent branch. Before
frontend deployment, the pipeline acquires an Easy
Auth token and retries agent-server `/ping`; a failed readiness probe stops the
rollout.

Each service uses an `azd` native remote build or the shared hosted-agent
deployment helper. Bicep owns the configured SDK, MCP, and Stewardship workflows.
Pipeline deployments normally set `AZD_SKIP_TEAMS_PROVISION=1`; complete Teams
catalog publication and group installation separately using the manual setup
procedure. The frontend postdeploy hook performs that work only when enabled
in an authenticated Microsoft 365 session. It invokes Microsoft 365 Agents
Toolkit (`atk`) through `@microsoft/m365agentstoolkit-cli`, using `--env azd`;
it does not provision Azure resources.

The rollout deploys directly to each service's production target. Frontend
postdeploy also probes `/health`; release completion requires the full
verification sequence below.

The pipeline does not perform a slot swap or automatic rollback. Stop promotion
and use the rollback runbook if verification fails.

### Preserving existing environments

The existing dev, preview, and prod profiles set
`REQUIRE_EXISTING_CORE_RESOURCES=true`. Preprovision checks require their
configured Search, AI, Storage, Cosmos, App Configuration, registry, and apps
to exist and be readable. A missing dependency stops provisioning; creating
replacement or isolated dependencies requires a separately reviewed migration.
The current preview Search/AI profile is not yet verified and must not be
treated as an approved first-state bootstrap.

App-layer hooks capture the running image before infrastructure provisioning,
including an image in a different registry. Backend hooks also preserve the
live Easy Auth response and non-secret WebJob storage, Kudu, and timeout settings.
These reads require App Service configuration access, including
`Microsoft.Web/sites/config/list/action`; access failures stop the operation.
Image publication remains an application-deployment task.

Predeploy preserves existing routing/tenant blobs, Search definitions, and
populated App Configuration stores. Search uses Entra authentication, not admin
keys. Only missing compatible Search resources and empty configuration stores
are bootstrapped; interrupted store initialization resumes missing keys.
Schema, embedding, model, memory, or routing changes require an explicit
reviewed update rather than an incidental component deployment.

### Coordinated Feature Rollouts

Teams image input requires updated agent-server and frontend images, the
deployment-owned Logic App workflows, and Teams catalog publication and
installation of manifest version `1.0.5` (schema `1.25`, channel features
`tier1`). Use `component=all` for this rollout; a frontend-only deployment does
not update the workflows or backend. The Teams connector downloads up to four
Graph-hosted images, with a 5 MiB per-image limit. Download outputs and bot
request inputs are secured; bot requests do not use chunked transfer.
Non-image messages bypass downloads, and failed downloads retain the original
activity or successfully downloaded images.

PR-review skills are included in the hosted-agent image, while result decoding
and retrieval changes also require the matching backend image. Evolution
readiness retries and retained-history trace lookup require the backend and
production evolution-agent images; partial feedback-job failures are reported
as `SucceededWithIssues`, not a fully successful scan. Confirm the upstream knowledge configuration includes
Azure DevOps `areaPath`; the backend reads that configuration from GitHub with a
one-hour cache. Retain work-item permissions under the configured area.

## 5. Verify the Deployment

1. Confirm the pipeline used the expected source revision and environment.
2. Confirm frontend `/health` is healthy.
3. Call agent-server `/ping` with an Easy Auth token for the backend
   Application ID URI.
4. Confirm the Search index contains the expected externally ingested knowledge
   and wiki data.
5. Confirm the primary Logic App is enabled and both managed connections are
   `Connected`. Dev uses one listener including MCP and API Stewardship Board;
   preview and production each use a separate MCP listener. Production also
   has a dedicated API Stewardship Board listener that is enabled only when the
   shared connections are authorized. If provisioning created a connection while
   disconnected, rerun Logic App provisioning after consent to enable the
   workflows. Verify activities from every configured group reach the
   agent-server `/activity/convert` endpoint.
6. Send a test Teams message through each newly changed route.
7. Confirm the hosted chat and Azure MCP Server agent versions are active. For
   production, also confirm the evolution-agent version and its
   primary/candidate RBAC.
8. Inspect Application Insights for new 4xx/5xx, authentication, dependency, or
   startup errors.
9. In production, confirm the daily feedback WebJob runs with
   `CHATBOT_EVOLUTION_AGENT_ENABLED=true` and its latest scan completed.
10. Record the source revision and resulting App Service or Foundry versions.

For dev branch routing, confirm the deployed version has `metadata.branchname`
matching the source branch, then send `[branch:<branch-name>] <question>`.
Preview and production must keep `ENABLE_AI_FOUNDRY_AGENT_ROUTING=false`.

For a knowledge or wiki run, also confirm the expected blobs were written and
the corresponding Search indexer start request was accepted.

For image-input rollout, send both a text-only message and a message with an
inline Teams image through each listener. Confirm the image reaches the bot
as a data URL without appearing in workflow history, and verify that a failed
image download does not prevent the message from reaching the bot.

## 6. Local Dev Deployment

Local azd commands update individual services in an already bootstrapped dev
environment. Confirm its hosted agents and external integrations are ready
before deploying consumers:

```bash
cd tools/sdk-ai-bots/deployment
azd auth login
azd env select dev
npm run sync-env-suite -- --environment dev
npm run validate-env-suite -- --environment dev
azd provision --environment dev --no-prompt
azd deploy agent --environment dev --no-prompt
azd deploy agent-server --environment dev --no-prompt
azd deploy frontend --environment dev --no-prompt
```

These commands do not deploy the separate Azure MCP Server agent. The unified
pipeline owns that step. Use it for a complete chatbot deployment or follow the hosted-agent path
above for an isolated hosted-agent update. Preview and production use their
mapped pipelines and service connections.
The local developer needs the same operation-specific resource/data permissions
as the pipeline, not role-administrator permissions. If provisioning or agent
registration creates a new identity, stop and complete the applicable operator
follow-up above before expecting the application to be healthy.

## 7. Re-provisioning

After infrastructure apply, run the corresponding application deployment
stages and repeat post-deployment verification. This establishes the selected
application images. External data jobs are operated through their package-owned
workflows. If backend reprovisioning changes App Service settings used by an
external WebJob, restore those prerequisites through its owner workflow.

If verification fails, stop promotion and follow the
[rollback runbook](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-rollback.md).
