---
name: trigger-sdk-live-tests
description: "Queue and monitor Foundry SDK Azure DevOps live-test pipelines for Python (8392) and .NET (8470). Use when asked to trigger Python or dotnet sample tests, choose a sample selector, or run SDK samples in ADO. Not for offline validation of the shared test resources."
---

# Trigger SDK live tests

## Scope and prerequisites

These pipelines deploy billable Azure resources. They are in organization
`https://dev.azure.com/azure-sdk`, project `internal`, with YAML in the SDK
repositories, not in `azure-sdk-tools`. Use the existing definitions, not new
pipelines. Do not queue a live run merely because this skill was loaded.

Read [the repository README](../../../README.md#choose-a-sample-selector-and-run-live-tests)
for selector discovery, parameter examples, identity prerequisites, and cleanup.
Use Azure CLI and its `azure-devops` extension with the user's authenticated
context; request `az login` if necessary. Never retrieve, print, save, or pass
tokens in parameters. Do not change Library secrets, service connections, branch
policies, RBAC, or pipeline defaults.

## Procedure

1. Complete the mandatory [language and identity prompts](#mandatory-language-and-identity-prompts)
   on **every invocation**, before discovery or queueing. Then establish the
   reviewed SDK branch, intended samples, `selectionKind`, `selection`, existing
   identity resource group, worker count (1 through 4), and explicit model
   name/version/SKU/capacity. Ask for missing values rather than inventing identity
   groups, broadening selectors, or assuming `main` contains development work.
   Default to one worker when no count was requested. Handle only the prompted
   language in this invocation.
2. Resolve and inspect each selected definition:

   ```powershell
   az pipelines show --organization https://dev.azure.com/azure-sdk --project internal `
       --id 8392 --query '{id:id,repository:repository.name,branch:repository.defaultBranch,yaml:process.yamlFilename}'
   ```

   Use `8470` for .NET. Read `tests.yml` and the selector implementation on the
   selected SDK branch, not an unrelated local checkout. Verify the branch exists,
   record its commit, and confirm the parameter schema. The SDK branch passed to
   `--branch` is independent of the resource source:
   - If the YAML supports `testResourceBranch`, verify the authorized Library
     values `TEST_RESOURCE_REPO` and `TEST_RESOURCE_REPO_FOLDER` and the selected
     tools branch. Confirm that the branch contains the bundle under `ci/shared`;
     use `main` only after confirming the bundle is there.
   - If the YAML does not support `testResourceBranch`, use only its configured
     resource source. If the user specifically requested a tools branch, stop
     and explain the mismatch rather than queuing with different resources.
   - Pass the identity group in the form the YAML declares. If it declares
     `identityResourceGroupId` (Python), pass the full ID
     `/subscriptions/<subscription-guid>/resourceGroups/<name>`. The run then
     takes the subscription from that ID and reads the tenant from Azure. If
     it declares `identityResourceGroup` (.NET), pass only the group name.
3. Derive and verify the selector using README instructions and list-only
   discovery. Python uses whole-string wildcard matching of actual collected
   sample paths or pytest IDs. .NET uses its test-filter expressions or exact
   sample files/directories. Never substitute one language's selector syntax for
   the other or fall back to all tests after zero matches.
4. Inspect both definitions for active runs:

   ```powershell
   az pipelines runs list --organization https://dev.azure.com/azure-sdk --project internal `
       --pipeline-ids 8392 8470 `
       --query "[?status!='completed'].{id:id,status:status,url:url}" --output json
   ```

   Also require evidence that previous runs' per-queue cleanup completed and no
   run-owned resource groups remain. A completed or canceled run is not proof of
   cleanup. If a run is active, cleanup is uncertain, or permission to inspect is
   missing, stop and report the blocker; do not cancel another owner's run.
5. Summarize the exact target, SDK branch/commit, resource source and ref,
   selector, model, identity group, workers, and billable provisioning/cleanup
   behavior. Obtain confirmation to queue if the current user request has not
   already authorized that exact run. Never start both pipelines concurrently or
   replay failed samples automatically.
6. Queue once with `az pipelines run --id <id> --branch <branch> --parameters`
   and separate `name=value` arguments, following the README command. Include
   only the supported non-secret template parameters. Check the CLI exit code
   and capture the returned run ID and web URL. If the request times out with
   uncertain acceptance, inspect recent runs before retrying to avoid duplicate
   deployments. Once queue acceptance is confirmed, save that language's
   resource group as described below, even if the run later fails.
7. Monitor the returned run, not the latest run of the definition:

   ```powershell
   az pipelines runs show --organization https://dev.azure.com/azure-sdk --project internal `
       --id <run-id> --query '{id:id,status:status,result:result,sourceVersion:sourceVersion}'
   ```

   Verify the Plan selected the intended tests exactly once across workers.
   Follow the run until completion when requested; otherwise clearly report that
   it is still running. Inspect test results and cleanup task/artifact evidence.
8. Report language, run link, SDK source commit, shared-resource commit (if
   logged), selection, outcome, and per-queue cleanup status separately. Do not
   equate successful queueing/provisioning with successful tests. If cleanup
   failed or cannot be verified, explicitly flag possible billable leftovers and
   do not queue the next language.

## Mandatory language and identity prompts

Use the interactive question tool (`ask_user` when available), not plain-text
questions. Wait for each required answer. Do not infer consent from pipeline
defaults, previous runs, or values already mentioned in the request. If the user
cancels, declines, or leaves a required answer blank, stop without queuing.

### Language: always ask

On every invocation, present a single-choice **Language** question with exactly
two choices: **Python** (`python`) and **.NET** (`dotnet`). Do not silently reuse
the last language or skip this prompt even when the request names a language.
Run only the selected language. A request to run both requires separate
invocations and prompts, with cleanup verified between runs.

### Identity resource group: choose after language

Ask the language question first and wait for its answer before reading or
presenting resource-group choices. Keep the last group used to queue a run
**separately for Python and .NET** in a user-local state file. Never offer the
other language's group as this language's last-used group.
Resolve the local application-data folder
with `[Environment]::GetFolderPath('LocalApplicationData')` in PowerShell; if it
is empty, report the persistence problem rather than guessing a path. Under that
folder, keep using `foundry-sdk-test-resources/trigger-sdk-live-tests.json` so the
repository move does not reset existing history.
On Windows this normally resolves beneath `%LOCALAPPDATA%`. Never store this
state in the repository, skill file, or Git; never store credentials, tokens, or
other pipeline parameters there. The JSON shape is (omit languages with no
confirmed queued run):

```json
{
  "python": {"identityResourceGroupId": "/subscriptions/<subscription-guid>/resourceGroups/<last-group-used-for-python>"},
  "dotnet": {"identityResourceGroup": "<last-group-used-for-dotnet>"}
}
```

A Python entry that has only `identityResourceGroup` (a name) predates the ID
parameter. Offer it as last-used only after the user supplies the subscription
GUID to form the full ID.

1. If the selected language has a saved group from a confirmed queued run,
   present exactly these choices:
   - **Last resource group used: `<actual-group-name>`** (replace the placeholder
     with that language's saved name in the question and option label).
   - **Create a new resource group by skill**.
   - **Type in an existing resource group**.
   If this language has no saved history, explain that no last-used group is
   recorded for it and offer only the create-new and type-existing choices.
   Never invent prior history from another language or the CLI defaults.
2. For last-used, use the displayed name only after the user selects it.
   For type-existing, prompt for the required value as free text and wait for
   the answer. Python requires the full resource group ID; .NET requires a
   bare name. Reject blank or placeholder values, paths, other resource IDs, and
   names where the YAML expects an ID (or IDs where it expects a name).
3. For create-new, invoke the separate
   [provision-sdk-identities skill](../provision-sdk-identities/SKILL.md) and follow
   its subscription/region prompts, preview, approval, and verification.
   Choosing create-new is not approval for subscription-scoped RBAC writes.
   Resume this invocation with the same selected language and the actual
   verified applied group name; do not ask the language again during handoff.
   If provisioning is canceled, fails, or cannot be verified, stop without
   queueing. Do not retry creation automatically.
4. If state is unreadable or malformed, report the error explicitly, do not
   offer an invalid last-used choice, and ask permission before replacing
   corrupt state. The previous flat `identityResourceGroup` format has no
   language attribution: explain that it cannot establish per-language history.
   Do not assign its value to either language automatically; users may type it
   through the existing-group choice.
5. After queue acceptance is confirmed, save the actual group under only the
   selected language key, preserving the other language's valid entry. Create
   the parent directory as needed. Merely choosing or creating a group is not
   a previous test run; cancellation or preflight failure must not overwrite
   last-used history. Surface any persistence failure and do not claim a save
   succeeded if writing failed.
6. Reuse is only input convenience, not proof that the group still exists or
   has the right identities, grants, subscription, or region. Recheck the
   selected group's validity through the normal live-run preflight every time.
