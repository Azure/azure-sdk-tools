---
name: azsdk-update-package-icm-ownership
description: "Add or update IcM ownership, Service Tree, and Product Tree details for an SDK package on the Release Plan dashboard. WHEN: \"update package IcM ownership\", \"assign IcM for an SDK package\", \"update package service tree\", \"set package product tree ID\"."
license: MIT
compatibility: "Requires Azure CLI, the azure-devops extension, and access to the Azure SDK Release project."
---

# Update SDK package IcM ownership

1. **Check Azure CLI.** Run `az --version`. If `az` is missing, ask the user to [install Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli) and stop.
2. **Collect inputs in one form.** Ask only for what is missing: SDK language, exact package name, Service Tree ID and/or Product Service Tree ID (at least one GUID), and optional IcM team/queue. Never infer or clear omitted fields.
3. **Look up the plan.** Follow the [Azure Boards workflow](references/azure-boards.md) to find the newest exact package match. Do not run validate-only or dry-run checks.
4. **Ask one confirmation.** Show the lookup result and the exact action:
   - **Found:** work item ID and current → new values for changed fields only. If nothing changes, report that and stop.
   - **Not found:** "No Release Plan exists for this package. Create a placeholder?" Show the proposed title (default `<package>`), fields, and tag; let the user edit the title or add other language packages in the same form.
5. **Write right after approval.** Re-read the work item, then report its link and the verified values.

> **Dashboard refresh:** The Release Plan dashboard may take up to 1 hour to refresh its data after a work item is created or updated.
