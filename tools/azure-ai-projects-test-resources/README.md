# Azure AI Projects live-test resources

These language-neutral scripts and Bicep templates provision and clean up Azure
resources for Azure AI Projects sample and live tests. SDK pipelines can fetch
`ci/shared` instead of maintaining their own infrastructure copy. Each SDK still
owns sample selection, test execution, and result attachments. Check the selected
SDK branch to see which resource source its pipeline uses.

## Layout

Everything a test pipeline needs is under `ci/shared/`, so consuming it is a single folder copy. The other folders are never used by test jobs.

| Path | Purpose |
| --- | --- |
| `ci/shared/New-ResourceDeploymentPlan.ps1` | Writes an offline deployment plan for one queue (`q1`..`q4`). It makes no Azure calls. |
| `ci/shared/Invoke-ResourceProvisioning.ps1` | Admission mode (`-BatchPlanDirectory`/`-ResolvedPlanDirectory`) resolves the shared identities read-only and publishes resolved plans. Worker mode (`-PlanPath`/`-StatePath`/`-QueueName`/`-ConfirmProvisioning`) deploys one fresh resource group. |
| `ci/shared/Remove-SampleResources.ps1` | Deletes only the resource group recorded in the state file, using `az group delete --no-wait`, and records `CleanupRequested`. |
| `ci/shared/SampleCiHelpers.ps1` | Shared helpers dot-sourced by the scripts above. |
| `ci/shared/infra/` | Worker Bicep: Foundry account and project, models, AI Search (Standard S1), Function App, Bing, browser automation, and OpenAPI connections. The Linux EP1 Function App uses managed identity for host storage and a dedicated Azure Files share for remote-build content. Only this separate content account enables shared-key access, as required by the EP Azure Files mount; the application-data account remains key-disabled. See [Azure Functions storage considerations](https://learn.microsoft.com/azure/azure-functions/storage-considerations). |
| `ci/shared/function_app/`, `ci/shared/search_documents/` | Assets deployed by `infra/`. Keep the folder layout: the templates reference these folders by relative path. |
| `identities/` | Administrator-only bootstrap for the permanent shared managed identities and their role grants. Not copied to test pipelines. |
| `validation/` | Offline Pester, pytest, and Bicep checks for `ci/shared` and `identities`. Not copied to test pipelines. |

## Consuming from an SDK pipeline

Check out `Azure/azure-sdk-tools`, pinned to a ref, alongside the SDK repository. Copy `ci/shared` to wherever the SDK's adapter expects it (for example `tests/samples/ci/shared`), then call the scripts from there:

```yaml
resources:
  repositories:
    - repository: azure-sdk-tools
      type: github
      name: Azure/azure-sdk-tools
      endpoint: Azure
      ref: refs/heads/<reviewed-tools-branch>

steps:
  - checkout: self
  - checkout: azure-sdk-tools
  - pwsh: |
      $shared = "$(Build.SourcesDirectory)/azure-sdk-for-<language>/<sdk-ci-path>/shared"
      Copy-Item "$(Build.SourcesDirectory)/azure-sdk-tools/tools/azure-ai-projects-test-resources/ci/shared" $shared -Recurse -Force
      & "$shared/New-ResourceDeploymentPlan.ps1" -OutputDirectory $(Build.ArtifactStagingDirectory)/plan `
        -QueueName q1 -IdentityResourceGroupId '${{ parameters.identityResourceGroupId }}'
```

On Python branches that declare `testResourceBranch` in
`sdk/ai/azure-ai-projects/tests.yml`, the adapter script
`tests/samples/ci/Get-SharedTestResources.ps1` sparse-clones `ci/shared` at run
time. It reads `TEST_RESOURCE_REPO` (`https://github.com/Azure/azure-sdk-tools`)
and `TEST_RESOURCE_REPO_FOLDER` (`tools\azure-ai-projects-test-resources`) from
the Foundry SDK Library group. Every job that uses the bundle fetches it
separately because jobs may run on different agents. `testResourceBranch`
selects the branch of that resource repository, not the SDK checkout. Use
`main` only if it already contains the bundle; otherwise pass the published
tools branch explicitly.

A typical run has three stages:

1. **Plan:** `New-ResourceDeploymentPlan.ps1` runs once per queue. It makes only read-only Azure lookups, so it must run under the service connection (for example `AzureCLI@2`).
2. **Admission:** `Invoke-ResourceProvisioning.ps1 -BatchPlanDirectory ... -ResolvedPlanDirectory ...` runs once, read-only.
3. **Workers:** each worker runs `Invoke-ResourceProvisioning.ps1 -PlanPath ... -StatePath ... -QueueName ... -ConfirmProvisioning`, then the SDK's own tests, then `Remove-SampleResources.ps1 -StatePath ... -QueueName ... -ConfirmCleanup` in an `always()` step.

The pipeline must supply these values:

- `identityResourceGroupId`: the full ID of the resource group that holds the shared identities, `/subscriptions/<subscription-guid>/resourceGroups/<name>`.
  - The plan takes the target subscription from this ID.
  - The planner reads the subscription's tenant from Azure and requires it to match the service connection's tenant.
  - The region comes from the shared identities during admission.
  - The scripts never read `AZURE_SUBSCRIPTION_ID`, `AZURE_TENANT_ID` or a region from Library or pipeline variables, and never use the active account's default subscription.
- Secrets passed to Bicep: `MCP_GITHUB_PAT` and `PROJ_CONN_OPEN_API_KEY`.
- An Azure Resource Manager service connection whose principal can read that subscription and create resource groups and deployments in it.

Anyone who can queue the pipeline chooses the target subscription through `identityResourceGroupId`. The reach is limited to subscriptions the service connection can access, so scope the connection to approved test subscriptions.

Steps that run after planning and need the subscription or tenant should read them from the plan (`subscriptionId`, `tenantId`) or from the state's `environment` outputs.

## Shared identities

`identities/Deploy-Identities.ps1` creates the permanent identity resource group and four user-assigned managed identities (`project`, `account`, `search`, `function`), plus the role grants listed in `identities/IdentityConfiguration.json`.

- Only an authorized administrator runs this script, never a pipeline job.
- Without `-Apply` it only previews the changes (`what-if`).
- Pass the resulting resource group ID to the pipeline as `identityResourceGroupId`, for example `/subscriptions/<subscription-guid>/resourceGroups/<name>`.

```powershell
.\tools\azure-ai-projects-test-resources\identities\Deploy-Identities.ps1          # preview
.\tools\azure-ai-projects-test-resources\identities\Deploy-Identities.ps1 -Apply   # create after confirmation
```

`identities/update-search-roles.bicep` lets an administrator add the AI Search data-plane roles to an existing identity set.

## Choose a sample selector and run live tests

These are billable live-test pipelines in `https://dev.azure.com/azure-sdk`,
project `internal`. Select a reviewed **SDK** branch and check its YAML before
queuing. Definition defaults may not point to the branch you need.

| SDK | Pipeline ID | YAML path in the SDK repository |
| --- | --- | --- |
| Python | `8392` | `sdk/ai/azure-ai-projects/tests.yml` |
| .NET | `8470` | `sdk/ai/Azure.AI.Projects/tests.yml` |

### Python selectors

Use `selectionKind=sample-path` for package-relative paths, such as
`samples/agents/tools/sample_agent_mcp_with_project_connection.py`. Use
`selectionKind=test-id` for collected pytest parameter IDs or full node IDs.
Matching is case-insensitive, slash-normalized, and covers the whole value.
Only `*` and `?` are wildcards; semicolons or newlines separate alternatives.
Do not pass a pytest `-k` expression.

With the SDK's development dependencies installed, run the planner's selector
from the package root to check discovery without running live tests:

```powershell
$env:PYTHON_DOTENV_DISABLED = 'true'
$env:PYTEST_ADDOPTS = ''
$outputDirectory = Join-Path ([IO.Path]::GetTempPath()) "foundry-selection-$([guid]::NewGuid())"
$manifest = Join-Path $outputDirectory 'selected-tests.json'
python .\tests\samples\ci\select_samples.py --selection-kind sample-path `
    --selection 'samples/agents/tools/sample_agent_mcp*project_connection*.py' `
    --queue-count 1 --output $manifest
if ($LASTEXITCODE -ne 0) { throw 'Sample collection or selection failed.' }
Get-Content -LiteralPath $manifest
```

Use the manifest's `sample_path`, `test_id`, or `node_id` for the intended test.
A file present on disk may not be collected by the harness. The pipeline Plan
also checks resource bindings before provisioning.

### .NET selectors

Use `selectionKind=test-id` with `FullyQualifiedName` or `Name` test filters,
for example `(FullyQualifiedName~Azure.AI.Projects.Tests.Samples.Sample_AIAgents & Name=AgentsBasics)`.
Use `=`/`!=` for equality and `~`/`!~` for substring comparisons. Combine
filters with parentheses, `&`, and `|`; semicolon-separated filters are ORed.
`selectionKind=sample-path` takes exact `.cs` files or directories relative to
`sdk/ai`, for example `Azure.AI.Projects/tests/Samples`. Do not use Python globs.

For list-only discovery on the reviewed SDK branch, run from the .NET repo root:

```powershell
dotnet test .\sdk\ai\Azure.AI.Projects\tests\Azure.AI.Projects.Tests.csproj `
    --framework net10.0 --configuration Debug --list-tests `
    /p:UseProjectReferenceToAzureClients=false -- NUnit.DumpXmlTestDiscovery=true
if ($LASTEXITCODE -ne 0) { throw '.NET discovery failed.' }
```

Inspect the NUnit discovery XML for test `fullname` and `name`. The planner
keeps runnable sync cases and excludes manual tests. Use the pipeline Plan
output to verify the final selection.

### Queue a live run

In VS Code, open this tool folder as a workspace folder to discover its nested
`.github/skills/`. Use `/provision-sdk-identities` to preview and, after
approval, create a shared identity set. Use `/trigger-sdk-live-tests` to choose
a language and identity set and queue a run. Provisioning identities does not
itself queue tests.

Before queuing, verify that previous Python and .NET runs and their resource
cleanups have finished. Check that the selected pipeline can access the Library
group and service connection, that the identity set is valid, and that the
requested model is available for the target region.

For a Python branch that supports `testResourceBranch`, pass the SDK and tools
branches separately. Replace the placeholders with reviewed branches and an
approved identity group. Use the Azure CLI `azure-devops` extension with your
authenticated context:

```powershell
$sdkBranch = '<reviewed-python-sdk-branch>'
$parameters = @(
    'testResourceBranch=<reviewed-azure-sdk-tools-branch>'
    'selectionKind=sample-path'
    'selection=samples/agents/tools/sample_agent_mcp_with_project_connection.py'
    'testQueueCount=1'
    'identityResourceGroupId=/subscriptions/<subscription-guid>/resourceGroups/<approved-identity-resource-group>'
    'modelName=gpt-5.2'
    'modelVersion=2025-12-11'
    'modelSku=GlobalStandard'
    'modelCapacity=10'
)
az pipelines run --organization https://dev.azure.com/azure-sdk --project internal `
    --id 8392 --branch $sdkBranch --parameters @parameters
if ($LASTEXITCODE -ne 0) { throw 'Pipeline queue request failed.' }
```

For .NET use ID `8470`, the reviewed .NET branch, a .NET selector, and model
settings supported by that YAML. The `howie/live-test` branch fetches a pinned
bundle from Azure Repos and does not declare `testResourceBranch`. Send only
parameters declared by the selected SDK branch. Never pass secrets as parameters.
Record the run URL and check the Plan, test results, and cleanup separately.

## Safety boundaries

- Test jobs never create, replace, or grant roles to identities. During admission and before each write, the scripts look up the identities by their tags and fail closed on duplicates, missing identities, or incomplete metadata.
- Each worker deploys a fresh resource group tagged `purpose=azure-ai-projects-sample-ci`.
- Cleanup deletes only the resource group and deployment recorded in that worker's own state file.

## Offline validation

None of these checks need Azure access:

```powershell
cd tools/azure-ai-projects-test-resources
pwsh -NoProfile -Command "Import-Module Pester -RequiredVersion 4.10.1; Invoke-Pester -Script ./validation"
python -m pytest validation/test_search_indexing.py validation/test_bundle_assets.py validation/test_shared_contract.py -q
pwsh -NoProfile -File validation/Test-BicepTemplates.ps1 -IdentityInfrastructurePath identities
```

The Bicep check requires `az bicep`. The search-indexing tests need the packages in `ci/shared/infra/requirements-search-indexing.txt`.
