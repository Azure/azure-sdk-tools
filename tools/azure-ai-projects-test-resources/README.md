# Azure AI Projects live-test resources

These are language-neutral scripts and Bicep templates that provision, and later remove, the Azure resources needed by the `azure-ai-projects` sample and live tests. Every language SDK (Python, .NET, JavaScript, Java, ...) pulls `ci/shared` during its live-test pipeline, so the SDKs don't keep their own copies.

Each SDK keeps only its language adapter: test or sample selection, the test runner, and result attachments. Everything that creates or deletes Azure resources lives here.

## Layout

Everything a test pipeline needs is under `ci/shared/`, so consuming it is a single folder copy. The other folders are never used by test jobs.

| Path | Purpose |
| --- | --- |
| `ci/shared/New-ResourceDeploymentPlan.ps1` | Writes an offline deployment plan for one queue (`q1`..`q4`). It makes no Azure calls. |
| `ci/shared/Invoke-ResourceProvisioning.ps1` | Admission mode (`-BatchPlanDirectory`/`-ResolvedPlanDirectory`) resolves the shared identities read-only and publishes resolved plans. Worker mode (`-PlanPath`/`-StatePath`/`-QueueName`/`-ConfirmProvisioning`) deploys one fresh resource group. |
| `ci/shared/Remove-SampleResources.ps1` | Deletes only the resource group recorded in the state file, using `az group delete --no-wait`, and records `CleanupRequested`. |
| `ci/shared/SampleCiHelpers.ps1` | Shared helpers dot-sourced by the scripts above. |
| `ci/shared/infra/` | Worker Bicep: Foundry account and project, models, AI Search (Standard S1), Function App, Bing, browser automation, and OpenAPI connections. |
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
      ref: refs/heads/main

steps:
  - checkout: self
  - checkout: azure-sdk-tools
  - pwsh: |
      $shared = "$(Build.SourcesDirectory)/azure-sdk-for-<language>/<sdk-ci-path>/shared"
      Copy-Item "$(Build.SourcesDirectory)/azure-sdk-tools/tools/azure-ai-projects-test-resources/ci/shared" $shared -Recurse -Force
      & "$shared/New-ResourceDeploymentPlan.ps1" -OutputDirectory $(Build.ArtifactStagingDirectory)/plan `
        -QueueName q1 -IdentityResourceGroup '${{ parameters.identityResourceGroup }}'
```

Alternatively, sparse-clone just `ci/shared` at run time from a branch given as a pipeline parameter. The Python SDK does this with [Get-SharedTestResources.ps1](https://github.com/Azure/azure-sdk-for-python/blob/main/sdk/ai/azure-ai-projects/tests/samples/ci/Get-SharedTestResources.ps1), which reads the repository URL and this folder's path from the `TEST_RESOURCE_REPO` and `TEST_RESOURCE_REPO_FOLDER` variables in the Foundry SDK Library group. Every job that uses `ci/shared` must pull it, because jobs run on separate agents.

A typical run has three stages:

1. **Plan:** `New-ResourceDeploymentPlan.ps1` runs once per queue, offline.
2. **Admission:** `Invoke-ResourceProvisioning.ps1 -BatchPlanDirectory ... -ResolvedPlanDirectory ...` runs once, read-only.
3. **Workers:** each worker runs `Invoke-ResourceProvisioning.ps1 -PlanPath ... -StatePath ... -QueueName ... -ConfirmProvisioning`, then the SDK's own tests, then `Remove-SampleResources.ps1 -StatePath ... -QueueName ... -ConfirmCleanup` in an `always()` step.

The pipeline must supply these values:

- `AZURE_SUBSCRIPTION_ID` and `AZURE_TENANT_ID`. They are always taken from saved variables, never from the active account's default subscription.
- Secrets passed to Bicep: `MCP_GITHUB_PAT` and `PROJ_CONN_OPEN_API_KEY`.
- An Azure Resource Manager service connection whose principal can create resource groups and deployments in that subscription.
- `identityResourceGroup`: the resource group that holds the shared identities.

## Shared identities

`identities/Deploy-Identities.ps1` creates the permanent identity resource group and four user-assigned managed identities (`project`, `account`, `search`, `function`), plus the role grants listed in `identities/IdentityConfiguration.json`.

- Only an authorized administrator runs this script, never a pipeline job.
- Without `-Apply` it only previews the changes (`what-if`).
- Pass the resulting resource group name to the pipeline as `identityResourceGroup`.

```powershell
.\tools\azure-ai-projects-test-resources\identities\Deploy-Identities.ps1          # preview
.\tools\azure-ai-projects-test-resources\identities\Deploy-Identities.ps1 -Apply   # create after confirmation
```

`identities/update-search-roles.bicep` lets an administrator add the AI Search data-plane roles to an existing identity set.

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
