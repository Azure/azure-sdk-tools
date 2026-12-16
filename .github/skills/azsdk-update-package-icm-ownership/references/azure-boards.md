# Azure Boards workflow

Source: [Release Plan dashboard ownership wiki](https://dev.azure.com/azure-sdk/internal/_wiki/wikis/internal.wiki/1329/How-to-update-IcM-team-details-on-Release-plan-dashboard).

Use `https://dev.azure.com/azure-sdk` throughout. If `az extension show --name azure-devops` fails, install it with `az extension add --name azure-devops`. On authentication failure, ask the user to run `az login`, then retry. Stop on other CLI errors and report them; a failed lookup is not evidence that no plan exists.

| SDK language            | Package field suffix                |
| ----------------------- | ----------------------------------- |
| .NET                    | `DotnetPackageName`                 |
| Python                  | `PythonPackageName`                 |
| JavaScript              | `JavaScriptPackageName`             |
| Java                    | `JavaPackageName`                   |
| Go                      | `GoPackageName`                     |
| .NET Provisioning       | `DotnetProvisioningPackageName`     |
| JavaScript Provisioning | `JavaScriptProvisioningPackageName` |

| Input                   | Azure Boards field                    |
| ----------------------- | ------------------------------------- |
| Service Tree ID         | `Custom.ServiceTreeID`                 |
| Product Service Tree ID | `Custom.ProductServiceTreeID`          |
| Product type            | `Custom.ProductType`                   |
| Product display name    | `Custom.ProductName`                   |
| IcM team/queue          | `Custom.IcmNote` (not `--assigned-to`) |

## Find the plan

Run `az boards query --org https://dev.azure.com/azure-sdk --project Release --wiql <query> -o json`, passing this WIQL as one argument:

```sql
SELECT [System.Id], [System.Title], [System.CreatedDate]
FROM WorkItems
WHERE [System.TeamProject] = 'Release'
  AND [System.WorkItemType] = 'Release Plan'
  AND [Custom.<suffix>] = '<package>'
  AND NOT [System.Tags] CONTAINS 'Release Planner App Test'
ORDER BY [System.CreatedDate] DESC
```

Use only a suffix from the table. Before inserting a package name into WIQL, require a single name containing only letters, digits, or `@/._-`; ask the user to correct unexpected characters. Pass user values as literal CLI arguments, not executable shell text.

Read the newest result with `az boards work-item show --org https://dev.azure.com/azure-sdk --id <id> -o json`, verify the package field matches exactly, and compare the current ownership fields. If several exact matches share the newest date, list them in the confirmation and let the user pick one.

## Write and verify

- **Update:** `az boards work-item update --org https://dev.azure.com/azure-sdk --id <id> --fields <field=value> ...`. Pass each changed field as a separate argument; keep spaces and backslashes in values. Do not send omitted or unchanged fields.
- **Create:** `az boards work-item create --org https://dev.azure.com/azure-sdk --project Release --type "Release Plan" --title <title> --fields <field=value> ...`. Include `System.Tags=placeholder release plan`, `Custom.<suffix>=<package>` for each confirmed language, and the supplied ownership fields. If the user adds other language packages, look them up first and show any conflicts in the confirmation.
- **Verify:** Run `az boards work-item show --org https://dev.azure.com/azure-sdk --id <id> -o json` again using the updated or created ID. Do not pass `--fields`; it conflicts with the default `--expand all`. Check the submitted fields and link to `https://dev.azure.com/azure-sdk/Release/_workitems/edit/<id>`.
