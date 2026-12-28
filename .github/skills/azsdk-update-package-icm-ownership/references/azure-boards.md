# Azure Boards workflow

Source: [Release Plan dashboard ownership wiki](https://dev.azure.com/azure-sdk/internal/_wiki/wikis/internal.wiki/1329/How-to-update-IcM-team-details-on-Release-plan-dashboard).

Use `https://dev.azure.com/azure-sdk` throughout. If `az extension show --name azure-devops` fails, install it with `az extension add --name azure-devops`. The azure-sdk organization uses the Microsoft tenant. On authentication failure, ask the user to run `az login --tenant 72f988bf-86f1-41af-91ab-2d7cd011db47` and `az account set --subscription a18897a6-7e44-457d-9260-f2854c0aca42` (Azure SDK Engineering System), then retry. If Azure DevOps still returns 401 or 403, the signed-in account cannot read the Release project; ask the user to sign in with an account that can. Stop on other CLI errors and report them; a failed lookup is not evidence that no plan exists.

Use the [shared Azure Boards configuration](azure-boards.json) for the language fields, ownership fields, and lookup query. The SDK IcM ownership canvas bundles an identical copy at `.github/extensions/azsdk-package-icm-ownership/azure-boards.json`; update both together. Use `Custom.IcmNote` for the IcM team/queue, not `--assigned-to`. When setting Product Service Tree ID, set Product Type to `Offering` if it is not already set to that value.

## Find the plan

Run `az boards query --org https://dev.azure.com/azure-sdk --project Release --wiql <query> -o json`, passing `lookupQuery` as one argument after replacing `{{field}}` with the full package field for the selected language. Before replacing `{{package}}`, trim the name, require only letters, digits, or `@/._-` (ask the user to correct unexpected characters), and double any single quote. Pass user values as literal CLI arguments, not executable shell text.

The query uses `CONTAINS`, so results can include longer names. Working newest first, read each result with `az boards work-item show --org https://dev.azure.com/azure-sdk --id <id> -o json`, skip it unless the package field equals the trimmed name exactly (case-insensitive), and compare the current ownership fields of the first exact match. If several exact matches share the newest date, list them in the confirmation and let the user pick one. If no result matches exactly, list up to 25 distinct package names from the results, newest first, each with its newest Release Plan ID and ownership; the user can pick one (look it up again by that exact name) or confirm the exact typed name for a new placeholder. If the query returns more than 1,000 results, ask the user to refine the name instead of offering a placeholder.

## Write and verify

- **Update:** `az boards work-item update --org https://dev.azure.com/azure-sdk --id <id> --fields <field=value> ...`. Pass each changed field as a separate argument; keep spaces and backslashes in values. Do not send omitted or unchanged fields.
- **Create:** `az boards work-item create --org https://dev.azure.com/azure-sdk --project Release --type "Release Plan" --title <title> --fields <field=value> ...`. Include `System.Tags=placeholder release plan`, `Custom.<suffix>=<package>` for each confirmed language, and the supplied ownership fields. If the user adds other language packages, look them up first and show any conflicts in the confirmation.
- **Verify:** Run `az boards work-item show --org https://dev.azure.com/azure-sdk --id <id> -o json` again using the updated or created ID. Do not pass `--fields`; it conflicts with the default `--expand all`. Check the submitted fields and link to `https://dev.azure.com/azure-sdk/Release/_workitems/edit/<id>`.
