---
name: provision-sdk-identities
description: "Create a shared identities resource group for Foundry SDK Python and .NET live tests using Deploy-Identities.ps1. Use when asked to provision shared managed identities, create an identities RG, or bootstrap live-test identity resources. Previews first and requires explicit approval before deploying identities and subscription-scoped RBAC."
---

# Provision shared SDK identities

Use the existing [deployment script](../../../identities/Deploy-Identities.ps1)
and [identity configuration](../../../identities/IdentityConfiguration.json).
This creates a permanent identity resource group shared by Python and .NET, not
a language-specific test workload. Do not trigger SDK pipelines as part of this
skill or modify the script, configuration, or grants.

## Prerequisites and input

1. Require PowerShell 7.2+, Azure CLI with Bicep, and an authenticated Azure CLI
   context. If login is needed, request `az login`; never retrieve or persist
   access tokens. Use the existing authenticated user, not embedded credentials.
2. Always use the interactive question tool (`ask_user` when available) to
   select the target subscription and Azure region. List enabled subscriptions
   with `az account list` and regions with
   `az account list-locations --subscription <subscription-id>`. Display names
   and IDs so the user can distinguish subscriptions. Do not infer the target
   from the CLI default or choose a region silently.
3. Require permissions to deploy at subscription scope, create a resource group
   and managed identities, and create the configured subscription-scoped role
   assignments. If authorization is missing, report the blocker; do not broaden
   privileges, change the configuration, or use another identity to bypass it.
4. Read the script, configuration, and Bicep before executing. Summarize the
   actual identities and grants, including subscription scope and the conditioned
   Blob Owner grant. The group is retained permanently, not removed by live-test
   workload cleanup. The script skips the `pipeline` grant; it does not configure
   the pipeline service principal or authorize a service connection.

## Preview, then apply

Run commands from this repository's root. Pass explicit values to avoid the
script's interactive console picker, which cannot run in redirected agent shells:

```powershell
& .\tools\azure-ai-projects-test-resources\identities\Deploy-Identities.ps1 `
    -SubscriptionId $subscriptionId -Location $location
```

The default is preview-only: it compiles Bicep and runs subscription deployment
`what-if`, then reports that no resources were created. Check for terminating
PowerShell errors and Azure CLI failures; do not proceed after a failed preview.
Show the proposed subscription, region, generated resource-group name, identity
names, role-grant count, and any relevant what-if findings to the user.

Ask explicitly whether to **Create the identities resource group and the
configured subscription-scoped role assignments**. Decline/cancel means stop
without deploying. Preview permission is not deployment approval.

Only after that approval run:

```powershell
& .\tools\azure-ai-projects-test-resources\identities\Deploy-Identities.ps1 `
    -SubscriptionId $subscriptionId -Location $location -Apply -Confirm:$false
```

`-Confirm:$false` is allowed only because the interactive question already
obtained approval for this subscription, region, and configuration. Do not use
it to bypass consent. The apply invocation performs its own what-if and generates
a fresh timestamp, so its resource-group and identity names can differ from the
preview. Explain this before approval and capture the actual applied names; do
not assume the preview name was deployed.

## Verify and hand off

1. Record the actual group name printed by the successful apply invocation and
   query that exact group in the selected subscription with `az group show`.
   Verify its region and the tags `purpose=azsdk-sample-identities` and
   `sample-ci-retention=permanent`.
2. List managed identities in that group and compare them with the deployment's
   `names`, `principalIds`, and `clientIds` outputs and the configured targets.
   Query each new principal's role assignments and verify the configured roles,
   scopes, and conditions. Do not report readiness based solely on a successful
   queue request or a what-if result. Report RBAC propagation delays separately.
3. If apply fails or verification is incomplete, report the actual group name
   and possible partial resources/grants. Do not retry automatically: each
   invocation can generate another permanent group. Do not delete the group or
   subscription role assignments without explicit cleanup approval.
4. Report subscription, region, actual group name, identity names, verification
   result, and portal link. Supply the actual group as `identityResourceGroupId`
   (`/subscriptions/<subscription-guid>/resourceGroups/<name>`) for Python, or as
   the name `identityResourceGroup` for .NET, when using the separate
   [live-test trigger skill](../trigger-sdk-live-tests/SKILL.md).
5. Do not overwrite the trigger skill's per-language run history. When called
   from its **Create a new resource group by skill** choice, return the actual
   verified group name to that pending invocation without restarting its language
   prompt. The trigger skill saves the group for the selected language only
   after a test run is successfully queued. Standalone provisioning does not
   record a previous Python or .NET test run.
