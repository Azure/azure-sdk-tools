# Plugins

This directory contains agent plugins for Azure SDK development.

## Installation

### Via GitHub Copilot CLI

1. Add this repository as a plugin marketplace:

    ```bash
    copilot plugin marketplace add Azure/azure-sdk-tools
    ```

2. Install the desired plugin:

    ```bash
    copilot plugin install azure-sdk-tools@azure-sdk-plugins
    ```

3. Verify installation:

    ```bash
    copilot plugin list
    ```

### Via VS Code

1. Open the Command Palette (`Ctrl+Shift+P` / `Cmd+Shift+P` on Mac).
2. Run `Chat: Install Plugin from Source`.
3. Enter the marketplace repository: `Azure/azure-sdk-tools`.
4. Select the `azure-sdk-tools` plugin from the list.

## Available Plugins

### azure-sdk-tools

A plugin for Azure SDK development workflows including SDK generation, build, test, release planning, and pipeline management. It bundles MCP server configurations and reusable skills for AI-assisted development agents.

See the [plugin skills README](https://github.com/Azure/azure-sdk-tools/blob/main/plugins/azure-sdk-tools/skills/README.md) for the full list of skills and development details.

## Syncing Skill Content

From the repository root, preview the mapped plugin updates with:

```powershell
./eng/scripts/Sync-PluginSkills.ps1 -WhatIf
```

Run without `-WhatIf` to apply the updates locally. The script requires the
`powershell-yaml` module. The mapping in
[The skill synchronization map](https://github.com/Azure/azure-sdk-tools/blob/main/plugins/azure-sdk-tools/skill-sync-map.json) owns only its listed
content paths; plugin skill names, plugin-only skills, evals, and tasks are preserved.
Only obsolete files inside mapped directories are removed.

Run the focused tests with `Invoke-Pester ./eng/scripts/tests/Sync-PluginSkills.Tests.ps1`.
This is the local transform stage of #15966. Push-to-main automation and its bot
identity/branch-protection decisions remain a follow-up; this script never commits,
pushes, or starts a sync pipeline.
