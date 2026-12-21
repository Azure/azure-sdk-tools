# Operational Readiness Checklist

Complete this checklist before approving a production deployment. Record any
exception with an owner and due date.

## Source and Configuration

- [ ] The candidate source revision is recorded and all relevant build and test
      checks are green.
- [ ] `npm run validate-env-suite -- --environment prod` passes.
- [ ] No selected production value contains `REPLACE_WITH_*`.
- [ ] Production tenant/channel YAML matches the environment suite.
- [ ] Resource names and `bicepOverrides` identify the intended existing
      production resources.
- [ ] The production preview has been reviewed for Create, Modify, and Delete
      operations by someone other than the requester.

## Pipeline Controls

- [ ] Production and candidate-dev service connections use workload identity
      federation and are authorized only for the required definitions.
- [ ] Production service-connection approval and branch-control checks are
      active.
- [ ] The pipeline manual preview-to-apply gate has designated approvers.

## Identity and Access

- [ ] The deployment principal can provision resources at
      the intended scope; no human developer identity is used by automation.
- [ ] Frontend Azure Bot authentication uses the declared user-assigned managed
      identity and the same Entra tenant as Teams.
- [ ] Agent-server Easy Auth uses the expected backend application client ID and
      Application ID URI.
- [ ] Runtime identities have only the required App Configuration, Storage,
      Search, Cosmos DB, ACR, and AI Services roles, plus signing access to the
      external GitHub App key.
- [ ] The evolution-agent identity has production access plus only the required
      candidate-dev access.
- [ ] No client secrets or credentials appear in repository or pipeline YAML.

## Runtime Configuration and Integrations

- [ ] Manual role assignment was completed by an authorized operator, including
      the final hosted-agent runtime identities.
- [ ] Predeploy completed App Configuration, Search reconciliation,
      and bot-config upload without skipped required values.
- [ ] Hosted web search uses the approved domains in `config/web-search-domains.yaml`.
- [ ] Backend service-caller and frontend backend-host allowlists match the
      selected environment.
- [ ] The configured GitHub App signing key exists and the frontend identity
      can sign with it.
- [ ] Teams and Office 365 Groups connections report `Connected`, and the
      configured trusted-member group is correct.
- [ ] The Azure Bot `MsTeamsChannel` exists.
- [ ] The approved Teams app version is published in the tenant catalog.

## Data and Recovery

- [ ] External knowledge and wiki ingestion are healthy and the Search index
      contains the expected source data.
- [ ] The production daily feedback WebJob has completed with the evolution
      gate enabled and the required primary/candidate access.
- [ ] Cosmos DB continuous backup is enabled and its restore procedure is known.
- [ ] The selected Blob recovery method is enabled, tested, and documented in
      the [rollback runbook](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-rollback.md).
- [ ] A known-good source revision is recorded for each deployed component.
- [ ] Operators have reviewed the known-good redeployment and data-recovery
      procedures in the [rollback runbook](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/runbook-rollback.md).

## Observability and Verification

- [ ] Application Insights and diagnostic settings are connected for each
      service.
- [ ] Frontend availability test and deployment alerts report healthy.
- [ ] Alert destinations and on-call ownership have been exercised.
- [ ] Operators can verify frontend `/health` and agent-server `/ping`.
- [ ] The Teams message path and Logic App trigger have been tested in the
      target tenant.
- [ ] Dashboard or saved-query links are recorded in the team's operational
      system.

## Ownership and Capacity

- [ ] Every component and data job has a primary and backup DRI.
- [ ] Model quota covers the capacities declared in the agent Bicep layer.
- [ ] App Service, Search, Cosmos DB, and ACR capacity are reviewed
      for expected production load.
- [ ] The release owner and production approver sign off below.

| Date | Source revision | Release owner | Approver | Exceptions |
| --- | --- | --- | --- | --- |
| | | | | |
