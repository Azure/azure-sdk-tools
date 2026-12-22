# Recovery Runbook

**Who:** the deployment operator, supported by the affected resource/data owner.
**Inputs:** failed source/run, affected component, known-good source/image/agent
version, and any configuration/data backup required for the change.

## 1. Contain and Choose the Recovery

Stop promotion on health, authentication, message-delivery, data-integrity or
latency regression. Preserve relevant logs and identify the affected scope.
Disable affected Logic Apps when continued processing could cause harm.

| Failure | Recovery |
| --- | --- |
| Application code/image | Redeploy known-good code |
| Routing/tenant settings or App Configuration | Restore the exact prior configuration |
| New agent lacks access | Repair access for the existing registered version |
| Search schema/embedding or application data | Use the resource owner's migration/data-recovery plan |
| Deployment identity switch | Restore the previous connection selection; retain runtime grants |

These are different operations. Redeploying code does not restore populated
configuration stores, routing blobs, Search definitions, or application data.

## 2. Redeploy Known-good Code

Use `qa-bot-deploy.yml` from an approved branch/revision containing the known-good
code and select the affected scope. It builds/publishes a new deployment artifact;
do not assume it simply points the app back at an old image.

| Component | Selection |
| --- | --- |
| Frontend | `component=frontend`; restore its Teams package too if the manifest changed |
| Backend | `component=agent-server` |
| Chat/MCP agents | `component=agent`; verify newly created versions and their roles |
| Evolution | Production standalone hosted-agent workflow from the known-good revision |
| Logic App | `component=logic-app`, or keep it disabled until the repair is approved |

Review the infrastructure preview even for a code rollback. A known-good source
revision can contain older Bicep or role/configuration behavior. Reject unintended
resource reversions; if that revision cannot be safely deployed with the current
infrastructure, stop and prepare a reviewed compatibility fix.

WebJob recovery uses the package-owned backend CD pipeline, not the chatbot
application pipeline. Production recovery remains pipeline-only.

## 3. Restore Configuration

Use the [configuration-update and restore procedures](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/config/README.md).

- **Routing/tenant blobs:** restore saved prior content using the expected ETag;
  stop on a concurrent change. Restore related files together, clear consumer
  caches, and test affected routes before enabling listeners.
- **App Configuration:** restore the exact key/label/value/content type/tags,
  refresh affected consumers, and test the behavior controlled by the setting.
- **Agent selection:** point version keys only to a registered, verified version
  with the intended image and working runtime access. Keep the matching name and
  version together; do not select an arbitrary `latest`.

If no known-good configuration is available, stop and obtain an approved value
from its owner. Do not repopulate the store from bootstrap defaults.

## 4. Repair an Existing Hosted-Agent Version

1. Identify the final version created by the failed run and retrieve its runtime
   principal using the [role handoff procedure](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-deploy.md#hosted-agent-role-handoff).
2. Assign only that identity's required profile and allow propagation.
3. Verify that same version's activation and runtime data access.
4. If publication of its version setting was skipped, use the targeted
   configuration procedure to select the verified version.
5. Resume downstream work where supported. Do not repeatedly rerun agent
   creation: it can register another version with another identity.

If the failure is not caused by access, use its runtime logs to establish the
cause before registering a replacement version.

## 5. Recover Data

Code or configuration rollback does not reconstruct data.

- **Knowledge sync:** use the package-owned recovery process with known-good
  authoritative inputs or tested Blob-version backups, then run and verify the
  Search indexer.
- **Wiki:** rebuild only the approved generated state from known-good inputs,
  then verify indexing completion and query results.
- **Search:** use an approved compatible-index/cutover or reindexing plan. Do
  not delete a populated index as the first emergency action.
- **Cosmos:** use the configured continuous-backup restore process to a separate
  account; validate it before redirecting consumers.

If the required backup or recovery workflow is unavailable, escalate to the
resource owner instead of improvising destructive cleanup.

## 6. Accept Recovery

Repeat the applicable
[post-deployment acceptance checks](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/operational-readiness-checklist.md#post-deployment-acceptance):
endpoints, Teams routes, exact agent versions/roles, configuration, ingestion,
and telemetry. Keep affected traffic/workflows disabled until those checks pass.
Record the recovery result in the incident/change system, not in this runbook.
