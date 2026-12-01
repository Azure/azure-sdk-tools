---
name: azsdk-common-sdk-release
license: MIT
metadata:
  version: "1.0.0"
  distribution: shared
description: 'Check release readiness and trigger the release pipeline for Azure SDK packages. **UTILITY SKILL**. USE FOR: "release SDK", "trigger release", "check release readiness", "release pipeline", "publish package", "ship SDK". DO NOT USE FOR: SDK development, code generation, pipeline debugging, release plan creation. INVOKES: azure-sdk-mcp:azsdk_release_sdk.'
compatibility: "azure-sdk-mcp server, SDK package merged on release branch. Supports .NET, Java, JavaScript, Python, Go"
---

# SDK Release

## MCP Tools

| Tool                              | Purpose                                                     |
| --------------------------------- | ----------------------------------------------------------- |
| `azure-sdk-mcp:azsdk_release_sdk` | Check release readiness and/or trigger the release pipeline |

## Steps

1. **Collect Info** — Get `packageName` and `language` from the user. Optionally get `branch` (defaults to main).
2. **Determine Intent** — If the user explicitly asks to "check readiness" or "check if ready", run `azure-sdk-mcp:azsdk_release_sdk` with `checkReady: true`. Otherwise, continue with release-plan confirmation.
3. **Confirm Release Plan** — If no ID is in context, ask the user to check whether a release plan exists for this package and provide its ID if it does. If an ID is already in context, show it and ask the user to confirm it is correct. Wait for the answer before queueing. If the user confirms no plan exists, continue without an ID.
4. **Trigger Release** — Run `azure-sdk-mcp:azsdk_release_sdk` with `checkReady: false` and the confirmed `releasePlanId` when available; omit `releasePlanId` when the user confirms no plan exists. Show pipeline link and inform user they must approve the release stage.
5. **Review Results** — If the release fails due to readiness issues, display failing checks and guide user to resolve.

## Examples

- "Check if azure-storage-blob is ready for release"
- "Trigger release for @azure/core-rest-pipeline on JavaScript"

## Troubleshooting

- If readiness check fails, review each failing prerequisite individually before re-triggering.
- Requires `azure-sdk-mcp` server. No CLI fallback — prompt user to configure MCP if unavailable.