# Deployment Readiness and Acceptance

Use the two gates at different times. Initial deployment needs the prerequisites
below; it does not require the new service's endpoints or agents to be healthy
before they are deployed. Complete post-deployment acceptance before promotion.
Record approvals/exceptions in the pipeline or operational tracking system.

## Pre-deployment Approval

### Source and Target

- [ ] The reviewed source revision has passing component checks.
- [ ] The target profile has no unresolved placeholders and
      `npm run validate-env-suite -- --environment <env>` passes.
- [ ] Configured core resources exist and match the intended environment.
- [ ] Required deployed layer state exists; otherwise complete the supported
      adoption/bootstrap path before normal deployment.
- [ ] Resource names, identities, model policies/capacities and external
      telemetry references match the approved plan.
- [ ] An authorized reviewer understands every preview Create/Modify/Delete.

### Identities and Authorization

- [ ] The deployment WIF connection is authorized for the pipeline and branch,
      with the required approval/check policy.
- [ ] The deployment identity has its
      [operation-specific permissions](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-deploy.md#deployment-identity-permissions),
      including access required at external resource scopes.
- [ ] A role operator with the required Azure/Cosmos/vault permissions is
      available for any new runtime identity handoff.
- [ ] The backend Entra registration and deployment/runtime caller allowlists
      are configured for the selected environment.
- [ ] Microsoft 365 administrators/operators can provide required connector
      consent and Teams package publication/installation.
- [ ] Required external signing keys, ingestion-writer access, and evolution
      candidate-environment access are configured or have an explicit setup plan.
- [ ] No secrets are committed or printed in logs.

### Capacity and Recovery

- [ ] Model quota and App Service/Search/Storage/Cosmos capacity cover the change.
- [ ] Component and data-job owners are identified.
- [ ] The known-good source/image/version and configuration recovery values are
      available.
- [ ] Required Blob/Cosmos recovery protection and procedures are established.
- [ ] The change window accounts for restarts, connector interruptions, and
      hosted-agent role propagation.

## Post-deployment Acceptance

- [ ] The run used the approved source, environment, and deployment principal.
- [ ] Resulting images and selected Foundry versions match the run.
- [ ] Required runtime grants exist for the final identities, not predecessor
      versions.
- [ ] Frontend `/health` and authenticated backend `/ping` succeed.
- [ ] Selected chat/MCP agents are active and can access their required data.
- [ ] Production evolution has the required primary and candidate access.
- [ ] Required Logic Apps are enabled and Teams/Groups connections are `Connected`.
- [ ] The approved Teams package is installed and each changed route passes a
      message test; image handling is tested when affected.
- [ ] Required routing blobs, Search definitions and App Configuration values
      exist without unintended overwrites.
- [ ] Affected Search ingestion and external WebJobs are healthy. A successful
      indexer-start request is not proof that indexing completed.
- [ ] Telemetry reaches the intended Application Insights/Log Analytics target,
      with no unexplained startup, authorization, dependency or 5xx regression.
- [ ] Monitoring, alert destinations and recovery ownership are operational.
- [ ] The release owner and production approver accept the result.

On failure, stop promotion and follow the
[rollback runbook](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-rollback.md).
