# Deploy Runbook

## Routine Deployment

**Who:** an operator authorized to queue/approve the deployment pipeline.
**Use for:** an environment whose required Azure resources and deployed azd
layer state exist. For missing local or deployed state, use
[setup and adoption](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/manual-setup.md).

**Your permissions:** Azure DevOps queue permission and approval permission
when acting as an approver. No Azure resource or role-assignment permission is
needed merely to queue the run. The selected service connection must already
be authorized for the pipeline and configured for the selected scope.

### Choose the Scope

Use `deployment/pipelines/orchestrators/qa-bot-deploy.yml`:

| Task | `component` | Application scope |
| --- | --- | --- |
| Coordinated infrastructure/application change | `all` | Chat agent, MCP agent, backend, frontend; evolution agent in prod |
| Agent platform or chat-agent update | `agent` | Chat agent and MCP agent |
| Backend update | `agent-server` | Backend only |
| Frontend update | `frontend` | Frontend only |
| Shared-resource change | `shared-resources` | No application deployment |
| Listener/workflow change | `logic-app` | No application deployment |

| Run input | Selection |
| --- | --- |
| `environment` | `dev`, `preview`, or `prod` |
| `provisionOnly` | `true` applies infrastructure only; `false` also deploys applications |
| `imageTag` | `auto` selects the component's automatic tag; an explicit value selects the tag for all application images in the run |

`provisionOnly=true` is not preview-only and does not bypass missing-resource or
missing-state checks. A component run can still change its infrastructure.
Review its preview even when the intent is only an application update.

### Run, Observe, and Verify

1. Select the reviewed source revision and target environment. Confirm its
   component checks passed, configuration has no unresolved placeholders, and
   the service connection is ready for that scope. If it is not, stop for the
   connection administrator rather than assigning new permissions as part of
   a routine run.
2. Queue the selected scope. The pipeline loads configuration, authenticates
   through its WIF service connection, validates inputs, and publishes a Bicep
   preview. Reject unexpected resources, identities, regions, or unexplained
   Modify/Delete operations.
3. Approve apply only after reviewing the preview. Complete Teams/Office 365
   Groups consent when the pipeline requests it. Role assignment is not an
   automatic pipeline step.
4. When a new hosted-agent identity is registered, complete the
   [hosted-agent role handoff](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-deploy.md#hosted-agent-role-handoff)
   for that exact version. Do not repeatedly redeploy to repair missing roles.
5. Complete [post-deployment verification](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-deploy.md#post-deployment-verification).
   Stop promotion and use the [rollback runbook](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-rollback.md)
   on failure.

Full-stack application order is:

```text
Chat agent -> MCP agent -> backend -> authenticated /ping -> frontend
           -> evolution agent (prod, independent of the frontend branch)
```

Only the full-stack path includes the backend readiness stage. A component-only
success does not replace the endpoint and integration checks below. Promote
environments sequentially: dev -> preview -> prod.

### Related Pipelines

| Task | Entry point |
| --- | --- |
| Knowledge-sync WebJob | `azure-sdk-qa-bot-agent/pipelines/server-cd.yml`, `deploymentTarget=knowledge-sync` |
| Wiki WebJob | Same definition, `deploymentTarget=wiki-index` |
| Feedback/evolution WebJob, prod only | Same definition, `deploymentTarget=feedback-jobs` |
| Standalone hosted-agent update | `azure-sdk-qa-bot-agent/pipelines/agent-cd.yml` |
| Channel mirroring | `azure-sdk-qa-bot-agent/pipelines/logicapp-mirror-cd.yml` |

These workflows own their packaging, schedules, credentials, and writer access.
The chatbot deployment does not deploy their WebJobs.

## Role-Assignment Tasks

### Resource Role Assignments

**Who:** the role-assignment operator. **When:** after resource identities exist,
before applications need their access. Prepare the
[local context](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/manual-setup.md#prepare-local-azd-context)
and both Azure logins first.

**Your permissions for this command:**

- Role Based Access Control Administrator or User Access Administrator at each
  selected assignment scope, subject to assignment conditions. Required actions
  are role-assignment read/write and role-definition read.
- Resource-group, deployment, and resource read access for the output refresh.
- Cosmos account read and `sqlRoleAssignments/read`, `sqlRoleAssignments/write`,
  and `sqlRoleDefinitions/read` under `Microsoft.DocumentDB/databaseAccounts`
  when using the default command, `--layer shared-resources`,
  `--layer deployment`, or `--layer developer`. The `agent` and `frontend`
  layers do not assign Cosmos roles.

No App Configuration/Blob data role, Foundry data role, or directory-admin role
is needed merely to bind these existing role definitions. Azure RBAC
administrator access alone does not grant Cosmos SQL assignment actions.

```bash
REPO_ROOT="$(git rev-parse --show-toplevel)"
PROJECT_ROOT="$REPO_ROOT/tools/sdk-ai-bots"
export TARGET_ENV=dev
az account set --subscription "$(azd env get-value AZURE_SUBSCRIPTION_ID --environment "$TARGET_ENV" --cwd "$PROJECT_ROOT")"
azd env refresh --environment "$TARGET_ENV" --cwd "$PROJECT_ROOT" --no-prompt
cd "$PROJECT_ROOT/deployment"
npm run assign-roles -- --environment "$TARGET_ENV"
```

The default command targets provisioned runtime identities, not the signed-in
operator or pipeline. Select only the operation needed:

| Need | Additional arguments |
| --- | --- |
| One resource-role layer | `--layer shared-resources`, `--layer agent`, or `--layer frontend` |
| Explicit deployment recipient | `--layer deployment --deployment-principal-id <object-id>` |
| Configured developer recipient | `--layer developer` |

The deployment bootstrap profile is broader than minimum deployment access:
it also includes a Cosmos data grant. Assign the required roles directly when
that broader profile is not appropriate. See the
[profile reference](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/identity-and-access.md#deployment-roles).

**Success:** each required principal/role/scope tuple exists. Use
`az role assignment list --assignee <object-id> --scope <resource-id> --include-inherited`
for Azure grants and `az cosmosdb sql role assignment list` for native Cosmos
grants. Commands reuse existing assignments and never revoke grants. Allow
propagation before testing data access.

### Hosted-Agent Role Handoff

**Who:** the deployer identifies the version; the role operator grants access.
**When:** a deployment registers a version with a new runtime identity. There
is no automatic pipeline pause for this handoff. Activation/readiness can fail
before the deployment script prints its principal ID.

Use the local shell/context from the resource-role task (`PROJECT_ROOT`,
`TARGET_ENV`, both logins, and refreshed outputs). The metadata lookup is
read-only and can be performed by the deployer separately from role assignment.

**Permissions for this handoff:** retrieving the version needs Foundry
version-read access (for example Foundry User on the project). The deployer can
supply the principal ID instead. The role operator needs resource/deployment
read access for local outputs and the permissions for the chosen profile:

| Profile | Operator permissions |
| --- | --- |
| Chat | Azure role-assignment read/write and role-definition read on the target App Configuration, AI account, Storage, and Search resources; Role Based Access Control Administrator or User Access Administrator can provide these |
| Candidate | Azure role-assignment read/write and role-definition read on the target App Configuration, AI account, Storage, and Search resources, plus App Configuration Data Reader on that store |
| Primary | Azure role-assignment read/write and role-definition read on the target App Configuration, AI account, Storage, Search, agent Application Insights, and RBAC-enabled signing vault; App Configuration Data Reader; signing-vault discovery/configuration read; Cosmos account read and SQL role-assignment read/write plus SQL role-definition read |

For a legacy-policy signing vault, its administrator must separately grant the
agent `Sign`/`Verify`; the `primary` script checks but does not create that policy.
Only the selected profile's permissions are required.

1. Take the agent name and **final created version** from that run's deployment
   output. Native chat-agent postdeploy can create a follow-up version; use
   that version, not its predecessor or an unrelated `latest` version.
2. A caller with Foundry metadata access retrieves its identity:

   ```bash
   export AGENT_NAME='<agent name from the run>'
   export AGENT_VERSION='<final created version from the run>'
   PROJECT_ENDPOINT="$(azd env get-value FOUNDRY_PROJECT_ENDPOINT --environment "$TARGET_ENV" --cwd "$PROJECT_ROOT")"
   AGENT_PRINCIPAL_ID="$(az rest --method GET \
     --resource https://ai.azure.com \
     --url "${PROJECT_ENDPOINT}/agents/${AGENT_NAME}/versions/${AGENT_VERSION}?api-version=2025-11-15-preview" \
     --query instance_identity.principal_id --output tsv)"
   test -n "$AGENT_PRINCIPAL_ID" && test "$AGENT_PRINCIPAL_ID" != null
   ```

   If identity metadata is not available yet, wait and repeat the same GET.
   Do not register another version to obtain it. The deployer can supply this
   object ID to an operator who lacks Foundry read access.
3. From `deployment/`, run the command for that identity and environment:

   | Recipient | Command |
   | --- | --- |
   | Chat agent | `npm run assign-roles -- --environment "$TARGET_ENV" --agent-principal-id "$AGENT_PRINCIPAL_ID"` |
   | MCP agent | Same command with `--profile primary` |
   | Production evolution agent | Use `--environment prod --profile primary` |
   | Evolution candidate access | Use the same evolution object ID with `--environment dev --profile candidate` |

   Refresh local state for each selected environment first. Never use a dev
   principal from a different agent version for production grants.
4. Verify the grants and then the **same version's** activation and runtime
   access. If a standalone deployment failed before publishing its version
   setting, use the [configuration-update procedure](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/config/README.md#update-app-configuration)
   to select that verified version: `AZURE_MCP_SERVER_AGENT_NAME`/
   `AZURE_MCP_SERVER_AGENT_VERSION` for MCP, or
   `AI_FOUNDRY_CHATBOT_EVOLUTION_AGENT_VERSION` for evolution.
5. Continue or retry downstream work only after verification. Rerunning a
   hosted-agent creation job can create another version/identity; if the run
   cannot resume without doing that, stop and plan recovery rather than looping
   deployments.

## Post-Deployment Verification

**Who:** the deployment operator. Verify the selected change before promotion:

1. Confirm the source revision, target environment, resulting image/version,
   and expected deployment principal.
2. Verify frontend `/health` and authenticated backend `/ping`. Full-stack
   deployment runs the backend probe automatically; component-only paths do not.
3. Verify the intended chat/MCP versions are active and their runtime identities
   have access. Verify evolution and its primary/candidate access in prod.
4. Verify required Logic Apps are enabled, Teams/Groups connections are
   `Connected`, and messages reach `/activity/convert`. Send a Teams test through
   each changed route; include an image when image handling changes.
5. Check Application Insights for startup, authentication, and dependency errors.
   Confirm expected Search content and external data-job health when affected.
6. Publish/install the approved Teams package when its manifest changes.

Production promotion requires the applicable
[post-deployment acceptance checks](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/operational-readiness-checklist.md#post-deployment-acceptance).
On failure, stop promotion and follow the rollback runbook.

## Special Operations

### Switching Dev Deployment to qa-bot-dev

This changes deployment authentication, not runtime identities.

**Who:** a repository maintainer updates the selection; a service-connection
administrator authorizes pipeline use; an Azure role operator grants any
missing resource roles. These can be different people.

| Input | Value |
| --- | --- |
| WIF service connection | `qa-bot-dev` |
| Client ID | `2a0eb32e-233f-4ccf-8977-0588c3d554b5` |
| Service-principal object ID | `f177a89e-2025-447c-ab31-a4b8dba3751a` |

**Prerequisites for this switch:** verify the following for `qa-bot-dev`.
Reuse existing grants; do not add another role when its actions are already
covered.

| Target | Required access for the new deployment principal |
| --- | --- |
| `azure-sdk-qa-bot-dev` resource group | Contributor for provisioning, App Service configuration read/list/update, Search definition management, and ACR build/publish operations on its resources |
| Frontend lock in that group | `Microsoft.Authorization/locks/read` and `Microsoft.Authorization/locks/write`; Contributor alone does not cover lock writes |
| `azuresdkqabot-dev-config` | App Configuration Data Owner |
| `azuresdkqabotdevstorage` | Storage Blob Data Contributor |
| `azuresdkqabot-dev-ai-resource` | Foundry User |
| Subscription discovery/quota endpoints | Read access for the preprovision discovery/quota checks |
| Dependencies outside the dev group | Only the permissions required by the referenced operation. The backend links to a Log Analytics workspace in `DefaultResourceGroup-WUS2`; this reference alone does not justify Contributor on that group |

The person assigning missing roles needs role-assignment read/write and
role-definition read at those scopes, normally through Role Based Access
Control Administrator or User Access Administrator, subject to conditions.
The deployment principal itself does not need role-assignment administration,
Cosmos data access, or new runtime-identity grants for this switch.

1. Verify the prerequisites in this task and have an authorized role operator
   grant only the missing access. Allow permission propagation.
2. Authorize pipeline **8265** under **Project settings -> Service connections
   -> qa-bot-dev -> Pipeline permissions**, with the required branch/check policy.
3. Change only dev's `AZURE_SERVICE_CONNECTION` in
   `pipelines/templates/service-connection.yml`. Add the client ID to dev's
   `AGENT_SERVER_ALLOWED_CLIENT_IDS` JSON array in the environment suite,
   retaining other approved callers.
4. Keep `MANAGED_IDENTITY_*`, `BOT_ID`, and runtime `AZURE_CLIENT_ID` settings
   unchanged. Update the connection/caller contract tests and type-check.
5. To switch package-owned CD too, set `SERVICE_CONNECTION=qa-bot-dev` in
   **Azure SDK QA Bot Dev Variables** and authorize each affected pipeline.
6. Run a reviewed dev full-stack deployment. Verify the authentication task's
   deployment object ID and the authenticated backend readiness check.

For rollback, restore the previous connection selection. Do not revoke shared
runtime grants. No new service-connection secret is needed.

### Local Dev Deployment

Use only for an existing, bootstrapped dev environment after
[local setup](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/manual-setup.md#local-tooling-and-login).

**Your permissions for the commands below:** read deployed outputs and update
the selected App Service (Contributor at the app/group); run/publish remote
builds at its ACR; App Configuration Data Owner on the store; Storage Blob Data
Contributor on Storage; and Search Service Contributor on Search (covered by
resource-group Contributor). Predeploy checks the shared data configuration
even for a backend-only deployment. No role-assignment administrator permission
is needed. Selecting `agent` additionally requires Foundry User on the AI
account/project.

```bash
cd "$PROJECT_ROOT/deployment"
export TARGET_ENV=dev
npm run sync-env-suite -- --environment dev
npm run validate-env-suite -- --environment dev
az account set --subscription "$(azd env get-value AZURE_SUBSCRIPTION_ID --environment dev --cwd "$PROJECT_ROOT")"
azd env refresh --environment dev --cwd "$PROJECT_ROOT" --no-prompt
azd deploy agent-server --environment dev --cwd "$PROJECT_ROOT" --no-prompt
```

Replace `agent-server` with `frontend` for a frontend-only update, or `agent` for
the native chat agent. A chat-agent deployment does not deploy the separate MCP
agent and can require a new identity handoff. Use the unified pipeline for the
complete application graph. Preview/prod application deployment is pipeline-only.

### Re-provisioning and Configuration Changes

Provisioning preserves running images and the backend's auth/WebJob settings.
Predeploy preserves existing routing, Search definitions, and populated App
Configuration stores. Use the [configuration procedures](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/config/README.md)
for intentional changes; rerunning deployment is not a configuration-update or
configuration-rollback operation. Review schema/model migrations separately.

## Permission Reference

This catalog is for administrators checking a particular operation. Task
procedures state their prerequisites where they are used; this is not a
combined grant list to assign to every caller.

### Deployment Identity Permissions

| Operation | Scope | Required access |
| --- | --- | --- |
| Provision/update resources | Existing target resource group | Contributor or equivalent resource-management permissions |
| Manage the frontend lock | Target resource group | `Microsoft.Authorization/locks/read` and `Microsoft.Authorization/locks/write`; Contributor alone does not grant lock writes |
| Preserve App Service settings | Target apps | Configuration read/list and update access, including `Microsoft.Web/sites/config/list/action`; covered by Contributor at the app/group |
| Discover resources/check quota | Subscription and referenced external resources | Read access for the operations performed; linked-resource or identity-assignment permissions where required |
| Build/publish images | Selected ACR | Remote-build, image-read, and publish permissions; registry Contributor covers control-plane build actions. AcrPull alone is insufficient; check repository/ABAC restrictions separately |
| Read/write runtime settings | App Configuration store | App Configuration Data Owner |
| Read/bootstrap routing blobs | Storage account | Storage Blob Data Contributor |
| Manage Search definitions through Entra | Search service | Search Service Contributor or equivalent; resource-group Contributor covers these management actions. No admin key is used |
| Manage hosted-agent versions | AI account/project | Foundry User or equivalent data-plane access |
| Call backend readiness endpoints | Backend application | Deployment client ID allowed by Easy Auth and the service-caller policy through `AGENT_SERVER_ALLOWED_CLIENT_IDS` |

The pipeline does not require Azure or Cosmos role-assignment administration.
Resource-group grants do not extend to external dependencies; determine access
from the actual operation, not just the presence of a resource ID.

### Role-Assignment Operator Permissions

| Operation | Required access |
| --- | --- |
| Bind Azure roles at each scope | `Microsoft.Authorization/roleAssignments/read`, `Microsoft.Authorization/roleAssignments/write`, and `Microsoft.Authorization/roleDefinitions/read`; Role Based Access Control Administrator or User Access Administrator can supply these, subject to conditions |
| Refresh identity/resource outputs | Read access to the resource group, deployments, and referenced resources |
| Assign Cosmos SQL roles | Account read plus `Microsoft.DocumentDB/databaseAccounts/sqlRoleAssignments/read`, `Microsoft.DocumentDB/databaseAccounts/sqlRoleAssignments/write`, and `Microsoft.DocumentDB/databaseAccounts/sqlRoleDefinitions/read` |
| Inspect hosted-agent version metadata | Foundry version-read access; alternatively, the deployer supplies the exact version/principal |
| Read profile target settings | App Configuration Data Reader; only `primary`/`candidate` scripts need this |
| Discover/check signing-vault access | Vault discovery/configuration read; only `primary` needs this |

Azure RBAC administrator roles do not themselves grant Cosmos SQL assignment
actions or service data access. Cosmos DB Operator excludes SQL assignment
writes. The scripts bind existing definitions; no custom-role creation or
directory-admin permission is needed when using existing object IDs.
