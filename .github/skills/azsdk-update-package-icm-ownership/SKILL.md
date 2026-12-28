---
name: azsdk-update-package-icm-ownership
description: "Add or update IcM ownership, Service Tree, and Product Tree details for an SDK package on the Release Plan dashboard. WHEN: \"update package IcM ownership\", \"assign IcM for an SDK package\", \"update package service tree\", \"set package product tree ID\"."
license: MIT
compatibility: "Requires Azure CLI and access to the Azure SDK Release project. The terminal workflow also needs the azure-devops extension."
---

# Update SDK package IcM ownership

If the `azsdk-package-icm-ownership` canvas is available and the request is for one language/package, open it with the known `language` and `packageName` (use the language keys in the [shared Azure Boards configuration](references/azure-boards.json)). Omit canvas input if either is unknown. The panel collects inputs, shows the exact changes for confirmation, and verifies the save. Do not write separately from chat. Use the terminal workflow below when the canvas is unavailable, the user requests terminal use, or a single placeholder needs multiple language packages.

1. **Check Azure CLI.** Run `az --version`. If it reports command not found, stop before lookup and tell the user to [install Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli) before retrying. Include this remediation even when using a simulated CLI. For sign-in errors, see [Azure Boards workflow](references/azure-boards.md).
2. **Collect inputs in one form.** Ask only for what is missing: SDK language, package name (full or partial), Service Tree ID and/or Product Service Tree ID (at least one GUID), and optional IcM team/queue. Never infer or clear omitted fields.
3. **Look up the plan.** Follow the [Azure Boards workflow](references/azure-boards.md) to find the newest exact package match. If there is none, list the packages that contain the name and let the user pick one or confirm the exact name to add. Do not run validate-only or dry-run checks.
4. **Ask one confirmation.** Show the lookup result and the exact action:
   - **Found:** work item ID and current → new values for changed fields only. If nothing changes, report that and stop.
   - **Not found:** "No Release Plan exists for this package. Create a placeholder?" Show the proposed title (default `<package>`), fields, and tag; let the user edit the title or add other language packages in the same form.
5. **Write right after approval.** Re-read the work item, then report its link and the verified values.

> **Dashboard refresh:** The Release Plan dashboard may take up to 1 hour to refresh its data after a work item is created or updated.
