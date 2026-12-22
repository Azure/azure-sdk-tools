# Setup and Resource Adoption

## Choose the Supported Path

| Environment state | What to do |
| --- | --- |
| Core resources and azd layer state exist | Use the [deploy runbook](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-deploy.md#routine-deployment) |
| Core resources exist, but local azd state is missing | Prepare the local context below and refresh deployed layer outputs |
| Core resources exist, but no deployed azd layer state exists | Dev can use the resource-adoption procedure below |
| Core resources are missing | Stop. The shipped profiles require existing resources; this repository does not provide a complete new-environment creation procedure |
| Preview/prod have no deployed layer state | Stop until an approved first-state bootstrap pipeline is available; none is supplied here. Local provisioning/deployment is disabled for these environments |

Core resources include the configured Search, AI account, Storage, Cosmos DB,
App Configuration, ACR, frontend, and backend. `provisionOnly=true` does not
bypass their existence checks or the pipeline's layer-state refresh.
Do not disable guards or substitute another environment's resources to pass
these checks.

The procedures below prepare local tools or adopt existing dev resources.
They do not create a resource group or define a new environment topology.

## Local Tooling and Login

**Who:** a developer or role-assignment operator using a workstation. People
who only queue an existing pipeline do not need this local setup.

Install Azure CLI, pinned azd `1.37.3`, Node.js 20+ and npm, Bash, and `yq` v4.
Use Bicep through `az bicep install`. Docker is optional for local builds;
the deployment pipelines build remotely in ACR.

Run local command blocks in the same Bash session from an existing repository
checkout. Initialize absolute paths once; later blocks reuse them:

```bash
REPO_ROOT="$(git rev-parse --show-toplevel)"
PROJECT_ROOT="$REPO_ROOT/tools/sdk-ai-bots"
cd "$PROJECT_ROOT/deployment"
npm ci
bash scripts/install-azd-extensions.sh
az bicep install
az login
azd auth login
```

Use browser sign-in, not device-code authentication. `az` and `azd` both need
authentication because hooks invoke Azure CLI even when azd is signed in.

**Success:** the pinned CLI/extensions are installed and both Azure logins
succeed. Resolve tool or authentication failures before running other commands.

## Check the Target Profile and Access

Read `infra/environments/environment-suite.yaml` for the selected subscription,
tenant, resource group, locations, and resource names.

- Resolve all `REPLACE_WITH_*` values for the selected profile.
- Verify that the backend Entra application's client ID and Application ID URI
  match the profile. Application creation/repair is a separate identity-admin
  task using `scripts/create-entra-app.ts`; normal deployment does not create it.
- Make source tenant/channel routes match the environment suite. Preview uses
  production channel subscriptions with its own bot/backend resources.
- Confirm resource names, identities, model capacities/policies, telemetry links,
  and required quota against the target environment.
- Grant the [deployment identity permissions](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-deploy.md#deployment-identity-permissions)
  before running deployment. The person granting roles separately needs the
  [operator permissions](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-deploy.md#role-assignment-operator-permissions).

**Success:** the profile describes the intended existing resources and the
acting identities have the required access. Stop on missing dependencies,
unresolved inputs, or unexplained resource differences.

## Prepare Local azd Context

**Inputs:** `TARGET_ENV`, subscription ID, and location from the selected profile.
This only prepares local state; it does not provision Azure resources.

```bash
export TARGET_ENV=dev
export AZURE_SUBSCRIPTION_ID='<subscription ID from the selected profile>'
export AZURE_LOCATION='<location from the selected profile>'
az account set --subscription "$AZURE_SUBSCRIPTION_ID"
cd "$PROJECT_ROOT/deployment"
npm run validate-env-suite -- --environment "$TARGET_ENV"
npm run sync-env-suite -- --environment "$TARGET_ENV"
```

The sync command selects or creates the local azd environment and loads the
profile. When deployed layer state already exists, refresh its outputs:

```bash
azd env refresh --environment "$TARGET_ENV" --cwd "$PROJECT_ROOT" --no-prompt
```

**Success:** local state identifies the intended subscription/resource group
and contains the deployed identity/resource outputs. If the deployed layer state
is absent, use dev adoption below; preview/prod require a separate approved
bootstrap pipeline.

## Adopt Existing Dev Resources into azd State

**Who:** an authorized infrastructure operator. **Environment:** dev only.
**Prerequisites:** all configured core resources already exist; the target
profile, application images, and proposed Bicep changes have resource-owner
approval. Complete the local setup above first.

**Your permissions for adoption:** Contributor on the dev resource group,
lock read/write for its frontend lock, and read access for subscription
discovery/quota checks. App Service access must include configuration list/read
so hooks can preserve backend settings; resource-group Contributor covers this.
Access to an
external workspace or attached identity is required only for the corresponding
linked-resource operation. Adoption does not require App Configuration/Blob
data roles or Azure/Cosmos role-assignment permissions.

Adoption is a real infrastructure apply, not a read-only import. Review resource
names, identities, model policies/capacities, and telemetry links before applying.
Do not proceed without approval for any differences.

```bash
test "$TARGET_ENV" = dev
azd provision --environment dev --cwd "$PROJECT_ROOT" --no-prompt
azd env refresh --environment dev --cwd "$PROJECT_ROOT" --no-prompt
```

**Success:** the five layers have deployed state and their outputs are readable.
No role assignments or application deployments are performed by this command.
An authorized operator then follows the runbook's
[resource role-assignment task](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-deploy.md#resource-role-assignments)
before application deployment.

## Service Connections and Pipelines

A DevOps administrator configures an Azure Resource Manager service connection
using workload identity federation, authorizes only the intended pipeline
definitions, and applies required approval/branch checks. Select its alias in
`pipelines/templates/service-connection.yml`.

| Task | Definition |
| --- | --- |
| Chatbot infrastructure/application deployment | `deployment/pipelines/orchestrators/qa-bot-deploy.yml` |
| Backend and knowledge-sync/wiki/feedback WebJobs | `azure-sdk-qa-bot-agent/pipelines/server-cd.yml` |
| Standalone hosted-agent deployment | `azure-sdk-qa-bot-agent/pipelines/agent-cd.yml` |
| Channel mirroring | `azure-sdk-qa-bot-agent/pipelines/logicapp-mirror-cd.yml` |
| Wiki package CI | `azure-sdk-qa-bot-wiki-index/ci.yml` |

Candidate-dev access for the evolution agent is a runtime/operator permission
requirement, not a second service connection used by the deployment pipeline.

## Interactive and External Prerequisites

- **Teams/Office 365 Groups connections:** authorize both managed connections
  with the intended Microsoft 365 account. Pipeline consent jobs provide portal
  links and verify `Connected`; local provisioning requires portal consent and
  another Logic App apply to enable workflows:

  ```bash
  azd provision logic-app --environment dev --cwd "$PROJECT_ROOT" --no-prompt
  ```

- **Teams package:** publish the approved frontend manifest to the tenant
  catalog and install it in the configured teams using an authorized account.
  Pipeline deployments skip interactive Teams packaging by default.
- **GitHub signing key:** the configured external vault/key must exist. Grant
  the consuming runtime identity `Sign`/`Verify` through the vault's access
  policy or appropriate crypto role. Role-assignment scripts do not create
  legacy access policies.
- **Data jobs:** knowledge-sync/wiki/feedback packaging, credentials, schedules,
  and writer roles belong to the backend CD and package workflows.
- **Recovery:** establish the required Blob and Cosmos backup/recovery
  procedures before production use.

## Deploy and Accept the Environment

1. Complete the **pre-deployment** portion of the
   [readiness checklist](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/operational-readiness-checklist.md).
2. Follow [routine deployment](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-deploy.md#routine-deployment),
   including any new hosted-agent identity handoff.
3. Complete **post-deployment acceptance** before promotion.

Working endpoints, active agent versions, and a successful Teams message are
acceptance results, not prerequisites for creating their first deployment.
