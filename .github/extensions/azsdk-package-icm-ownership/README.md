# SDK IcM ownership

In the Copilot app, ask to open the **SDK IcM ownership** canvas, or use the package IcM ownership skill. The canvas can open with a package and language prefilled, or you can enter them and select **Search**. You can search with part of a package name: if no package matches exactly, the canvas lists up to 25 packages containing the text, each with its newest Release Plan. Select one to see or update it.

An exact match shows the Release Plan and its current values. Select **Update ownership** to edit it. If no exact match exists, the canvas offers to create a placeholder Release Plan for the exact name you typed. Provide a Service Tree ID, a Product Service Tree ID, or both. The IcM team or queue is optional. Review the proposed changes before confirming the save; blank fields do not clear existing values.

## Sign-in

The extension uses your local Azure CLI sign-in and your Azure DevOps permissions. It always requests the Azure DevOps token for the Microsoft tenant, so the selected subscription doesn't matter. If you see a sign-in error, run these commands and select **Retry**:

```powershell
az login --tenant 72f988bf-86f1-41af-91ab-2d7cd011db47
az account set --subscription a18897a6-7e44-457d-9260-f2854c0aca42  # Azure SDK Engineering System
```

If Azure DevOps still denies access, the signed-in account can't read the azure-sdk Release project. To use another credential, set `AZSDK_ADO_TOKEN` (and `AZSDK_ADO_TOKEN_TYPE=pat` for a personal access token), or set `AZSDK_ADO_TENANT` to request the token for a different tenant.

No Azure DevOps CLI extension is required for the canvas. For creating a placeholder with multiple language package names, use the skill's terminal workflow. The dashboard can take up to an hour to reflect a work item change.

The extension folder is self-contained, so you can copy it alone into a user extensions directory. `azure-boards.json` duplicates the skill's `references/azure-boards.json` so each can be installed on its own; keep the two identical (a test checks this).

Run the mock-backed tests from the repository root:

```powershell
node --test .github\extensions\azsdk-package-icm-ownership\ownership.test.mjs
```
