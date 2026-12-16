# SDK IcM ownership

In the Copilot app, ask to open the **SDK IcM ownership** canvas, or use the package IcM ownership skill. The canvas can open with a package and language prefilled, or you can enter them and select **Search**.

An exact match shows the Release Plan and its current values. Select **Update ownership** to edit it. If no match exists, the canvas offers to create a placeholder. Provide a Service Tree ID, a Product Service Tree ID, or both. The IcM team or queue is optional. Review the proposed changes before confirming the save; blank fields do not clear existing values.

The extension uses your local Azure CLI sign-in (`az login`) and your Azure DevOps permissions. No Azure DevOps CLI extension is required for the canvas. For creating a placeholder with multiple language package names, use the skill's terminal workflow. The dashboard can take up to an hour to reflect a work item change.

The extension folder is self-contained, so you can copy it alone into a user extensions directory. `azure-boards.json` duplicates the skill's `references/azure-boards.json` so each can be installed on its own; keep the two identical (a test checks this).

Run the mock-backed tests from the repository root:

```powershell
node --test .github\extensions\azsdk-package-icm-ownership\ownership.test.mjs
```
