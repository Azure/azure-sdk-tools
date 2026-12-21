<!-- cspell:words predeploy -->

# Bot Configuration Source

Per-env YAML/JSON files uploaded to the shared storage account's `bot-configs`
blob container by the predeploy configuration step (via
[`hooks/lib/upload-bot-configs.ts`](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/hooks/lib/upload-bot-configs.ts)).

The agent-server reads `channel.yaml`, caches it for five minutes by default,
and exposes the authenticated `/config/channel` endpoint. The SDK, Azure MCP
Server, and production API Stewardship Board Logic Apps use that endpoint to
resolve the tenant for each Teams channel.

## Layout

```text
config/
├── dev/
│   ├── channel.yaml
│   └── tenant.yaml
├── preview/
│   ├── channel.yaml
│   └── tenant.yaml
└── prod/
    ├── channel.yaml
    └── tenant.yaml
```

Subdirectories are preserved as blob paths (e.g. `dev/labelingProjects/<id>/analyzer.json`
uploads to `bot-configs/labelingProjects/<id>/analyzer.json`).

## Why per-env

`channel.yaml` contains Teams channel IDs and a `${SERVER_BASE_URL}` placeholder.
The predeploy step expands that placeholder from the selected environment's
Bicep outputs before upload. Missing placeholders fail deployment rather than
uploading an invalid configuration.

## Adding a new env

1. Add the environment to `infra/environments/environment-suite.yaml`.
    Its resource group must already exist; provisioning will not create it.
2. Create `config/<env>/channel.yaml` and `tenant.yaml` from an existing
    environment.
3. Keep `${SERVER_BASE_URL}` in `channel.yaml`; do not copy another
    environment's resolved URL.
4. Make channel and tenant IDs match both Teams-group route sets in the
    environment suite.
5. Run `npm run validate-env-suite -- --environment <env>` from `deployment/`.
6. Provision resources, complete the manual role-assignment follow-up, then run
    application deployment; predeploy uploads the files using existing access.

## Bypass

Set `BOT_CONFIGS_SOURCE_DIR=<abs-path>` before `azd deploy` to use a different
source root for an operator-controlled run. `npm run validate-env-suite`
requires `channel.yaml` and `tenant.yaml` for each selected environment. The
upload helper treats a missing or empty source directory as a no-op when it is
invoked independently of that validated deployment path.
