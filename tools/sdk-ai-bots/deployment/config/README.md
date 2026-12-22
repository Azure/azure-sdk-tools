# Runtime Configuration Operations

## Choose the Operation

| Need | Procedure |
| --- | --- |
| Initialize missing routing blobs | Normal application predeploy creates them from `config/<env>/` |
| Change an existing channel/tenant blob | Update existing routing below |
| Change an App Configuration key | Update App Configuration below |
| Recover a configuration change | Restore the saved prior blob/key, then repeat verification |
| Change Search schema or embedding models | Use an approved migration/reindexing plan; ordinary deployment preserves existing definitions |

Normal deployment does not overwrite existing routing blobs or a populated
App Configuration store. A source change followed by a successful deployment
is not proof that live configuration changed.

## Update Existing Routing

**Who:** an operator with Storage Blob Data Contributor on the target account
and deployment access to affected apps/workflows.
**Prerequisites:** [local tools and context](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/deployment/docs/manual-setup.md#prepare-local-azd-context),
approved source changes, and a change window with no concurrent routing writer.

`channel.yaml` and `tenant.yaml` live under `config/dev`, `config/preview`, and
`config/prod`. They are uploaded as `bot-configs/channel.yaml` and
`bot-configs/tenant.yaml`; the environment directory is not part of the blob name.

1. Update both source files consistently with the environment suite. Keep
   `${SERVER_BASE_URL}` in source, and retain unrelated live routes/tenants
   unless their removal is explicitly approved. Validate source configuration:

   ```bash
   export PROJECT_ROOT="$(git rev-parse --show-toplevel)/tools/sdk-ai-bots"
   export TARGET_ENV=dev
   cd "$PROJECT_ROOT/deployment"
   npm run validate-env-suite -- --environment "$TARGET_ENV"
   ```

2. Select one changed blob and save its content and ETag in a private directory.
   Repeat the per-blob steps for each changed file. Only `channel.yaml` and
   `tenant.yaml` are covered by this procedure.

   ```bash
   set -euo pipefail
   umask 077
   export BLOB_NAME=channel.yaml
   test "$BLOB_NAME" = channel.yaml || test "$BLOB_NAME" = tenant.yaml
   export CHANGE_DIR="$(mktemp -d)"
   STORAGE_ACCOUNT_NAME="$(azd env get-value STORAGE_ACCOUNT_NAME --environment "$TARGET_ENV" --cwd "$PROJECT_ROOT")"
   ETAG="$(az storage blob show --account-name "$STORAGE_ACCOUNT_NAME" \
     --container-name bot-configs --name "$BLOB_NAME" --auth-mode login \
     --query properties.etag --output tsv)"
   printf '%s' "$ETAG" > "$CHANGE_DIR/before.etag"
   az storage blob download --account-name "$STORAGE_ACCOUNT_NAME" \
     --container-name bot-configs --name "$BLOB_NAME" --auth-mode login \
     --if-match "$ETAG" --file "$CHANGE_DIR/before.yaml" --output none
   ```

   Record the environment, account, blob name, and backup directory together
   in the protected change record, so each backup has an unambiguous target.
   Stop if the blob is missing, unreadable, or changed during the download.
   Do not treat those failures as permission to overwrite it.

3. Render a staged copy using the selected local azd values. This command makes
   no Azure writes and does not change the source file:

   ```bash
   node --import tsx --input-type=module <<'JS'
   import { execFileSync } from "node:child_process";
   import { readFileSync, writeFileSync } from "node:fs";
   import { join } from "node:path";
   import { parseAzdEnvironmentValues } from "./hooks/lib/env-suite.ts";
   const env = parseAzdEnvironmentValues(execFileSync("azd", [
     "env", "get-values", "--environment", process.env.TARGET_ENV,
     "--cwd", process.env.PROJECT_ROOT,
   ], { encoding: "utf8" }));
   const source = readFileSync(join("config", process.env.TARGET_ENV, process.env.BLOB_NAME), "utf8");
   const rendered = source.replace(/\$\{([A-Z_][A-Z0-9_]*)\}/g, (_match, key) => {
     if (!env[key]) throw new Error(`Missing azd value: ${key}`);
     return env[key];
   });
   writeFileSync(join(process.env.CHANGE_DIR, "after.yaml"), rendered, { mode: 0o600 });
   JS
   ```

   Review `before.yaml` against `after.yaml` locally. Confirm target endpoints,
   approved additions/removals, and tenant/channel consistency. Do not copy
   private configuration into public logs.

4. If multiple blobs must change together, disable affected Logic App listeners
   for the change window so they cannot observe a partial routing update.
   Apply each reviewed blob only if its saved ETag still matches:

   ```bash
   az storage blob upload --account-name "$STORAGE_ACCOUNT_NAME" \
     --container-name bot-configs --name "$BLOB_NAME" --auth-mode login \
     --file "$CHANGE_DIR/after.yaml" --overwrite true --if-match "$ETAG" \
     --content-type application/yaml --query etag --output tsv \
     > "$CHANGE_DIR/after.etag"
   test -s "$CHANGE_DIR/after.etag"
   ```

   On an ETag conflict, stop and review the intervening change; never retry with
   an unconditional overwrite.

5. After all related blobs are consistent, restart the affected frontend and
   backend App Services in the portal during the change window to clear cached
   configuration. Account for backend-hosted WebJob interruption. Enable the
   listeners, verify `/health`, authenticated `/ping` and `/config/channel`, then
   send a Teams test through each changed route. Source listener subscriptions
   also require a reviewed Logic App deployment when their channel list changes.

**Success:** live configuration contains only the approved changes and the
affected routes work. Retain the protected before/after files with the approved
change record until recovery is no longer needed; do not commit them.

### Restore Routing

Use the saved prior content and the ETag from this change's upload:

```bash
az storage blob upload --account-name "$STORAGE_ACCOUNT_NAME" \
  --container-name bot-configs --name "$BLOB_NAME" --auth-mode login \
  --file "$CHANGE_DIR/before.yaml" --overwrite true \
  --if-match "$(cat "$CHANGE_DIR/after.etag")" \
  --content-type application/yaml --output none
```

An ETag conflict means another change occurred; investigate rather than
overwriting it. Restore all related blobs consistently, clear caches, and
repeat the same endpoint/Teams checks before enabling listeners.

## Update App Configuration

**Who:** an operator with App Configuration Data Owner on the selected store.
**Inputs:** the environment's store, exact key, label (including a null label),
approved value/content type/tags, affected consumers, and recovery value.

1. Coordinate a single-writer change window. In the Azure portal, open the
   environment's App Configuration store and **Configuration explorer**.
   Confirm the store against `APP_CONFIG_NAME` in the selected profile.
2. Find the exact key and label. Save the prior value, label, content type, and
   tags in the access-controlled change record, not source control or public
   logs. For a new key, record that it did not exist.
3. Edit only that key/label and save the approved value. Do not import bootstrap
   defaults into the whole store. Stop if another operator changes the target
   during the change window.
4. Read back that exact key/label. Restart affected backend consumers or deploy
   a new hosted-agent version when needed to refresh process-cached settings.
   A new agent identity requires the runbook's role handoff.
5. Verify the affected behavior, not just HTTP health. For an agent-version key,
   verify the selected version's image, runtime access, and activation before
   directing requests to it. Keep the prior selection available for recovery.

**Success:** the exact key/label has the approved metadata/value and its
consumers exhibit the intended behavior.

**Recovery:** restore the saved value/label/content type/tags through the same
targeted edit; remove a newly created key only when no other approved change
depends on it. Refresh affected consumers and repeat verification.

## Bootstrap Source Rules

For missing blobs, predeploy renders `${VAR}` placeholders using azd outputs and
rejects missing values. `BOT_CONFIGS_SOURCE_DIR` selects another source root;
it does not enable overwriting existing blobs. Missing/empty directories are
no-ops for the standalone upload helper, so use environment validation before
deployment. Configuration bootstrap and explicit live updates are different tasks.
