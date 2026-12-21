# SDK AI Bots Deployment

This directory is the source of truth for provisioning, deploying, and
operating the SDK AI chatbot in Azure. The supported workflow pins
`azd 1.37.3` and the required Foundry extensions to `1.0.0`, using five ordered
Bicep layers, Azure DevOps workload identity federation,
and lifecycle hooks for state that cannot be expressed safely in Bicep.
The selected resource group must already exist; this deployment does not create
or manage the resource group itself.

Resource provisioning/deployment and role assignment are independent tasks.
The deployment pipeline never creates Azure or Cosmos role assignments.
For initial setup, use `component=all, provisionOnly=true`, then have an
authorized operator run `npm run assign-roles -- --environment <env>`.
This binds only provisioned runtime identities to their required roles.
Pipeline and developer grants are separate, explicit operations described in
the deploy runbook. Rerun application deployment
after access has propagated. Configuration seeding runs before application
deployment, not during resource provisioning.

New hosted-agent identities need a separate role follow-up after registration.
See the [deploy runbook](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-deploy.md#manual-role-assignment-follow-up)
for resource and hosted-agent commands. No role-assignment pipeline is added.

Knowledge-sync deployment is outside this directory. Its package owns
[builds, tests, and runtime behavior](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-knowledge-sync/README.md),
and the existing [backend CD pipeline](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/pipelines/server-cd.yml)
owns knowledge-sync, wiki-index, and feedback-jobs WebJob packaging and deployment. The chatbot deployment
does not duplicate those steps or grant shared-runtime Search write access for
that job. Existing external jobs and grants are not revoked by this change.

Search schema, datasource, indexer, and knowledge-base provisioning remain here:
the knowledge-sync package consumes those resources but does not create them.
Adopted Search datasources retain their explicit identity on updates. When the
shared user-assigned identity is attached to Search, new datasources use it and
reuse its Blob access instead of requiring an unused system-identity grant.

The Logic App uses authenticated backend calls for message resolution and image
conversion; it no longer requires an Integration Account. Teams and Office 365
Groups connections require separate delegated consent. Verified membership in
`TRUSTED_TEAM_GROUP_ID` controls trusted shared-memory input.

## Layout

```text
deployment/
├─ config/                       ← source-controlled Teams tenant/channel routing
├─ docs/                         ← setup, readiness, deploy, and rollback guides
├─ hooks/                        ← azd lifecycle reconciliation
├─ infra/
│  ├─ environments/              ← dev/preview/prod contract
│  └─ layers/                    ← five resource-group-scoped Bicep entry points
├─ pipelines/
│  ├─ orchestrators/             ← unified deployment entry point
│  └─ templates/                 ← reusable authentication and deployment stages
├─ scripts/                      ← validation and operator utilities
└─ test/                         ← deployment contract tests
```

## Documentation

Start with setup for a new environment or the deploy runbook for an existing
one. The references describe the configuration, permissions, and lifecycle
steps used by those procedures.

| Document | Use it for |
| --- | --- |
| [Manual setup](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/manual-setup.md) | One-time environment, identity, service-connection, pipeline, and consent setup. |
| [Environment contract](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/environment-contract.md) | Environment-suite schema, azd values, and variable ownership. |
| [Identity and access](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/identity-and-access.md) | Principals, authentication, RBAC, consent, and grant lifecycles. |
| [Deployment architecture](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/deployment-architecture.md) | Deployed topology, layer graph, service order, data flows, and release model. |
| [Deployment process reference](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/maintainer-guide.md) | Pipeline execution, lifecycle hooks, image selection, and operational boundaries. |
| [Operational readiness](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/operational-readiness-checklist.md) | Production approval checklist. |
| [Deploy runbook](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-deploy.md) | Routine pipeline and local dev deployment procedures. |
| [Rollback runbook](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-rollback.md) | Known-good redeployment and data recovery procedures. |
| [Bot configuration](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/config/README.md) | Source-controlled Teams routing uploaded during provisioning. |

## Local Utilities

Run local deployment utilities from this directory through npm after completing
the tooling setup. Their CLI options use kebab-case.

| Command | Purpose |
| --- | --- |
| `npm run validate-env-suite -- --environment dev` | Validate one environment and its Teams routing. Omit `--environment` to validate all environments. |
| `npm run sync-env-suite -- --environment dev` | Synchronize the suite into the selected local azd environment. |
| `npm run smoke-test -- --component frontend --environment dev` | Probe a component endpoint; add `--resolve-only` to inspect the target without Azure calls. |
| `npm run detect-drift -- --environment dev` | Preview every Bicep layer and fail on Modify or Delete operations. |
