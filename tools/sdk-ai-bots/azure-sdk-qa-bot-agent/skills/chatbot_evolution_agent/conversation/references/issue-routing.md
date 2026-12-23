# Issue routing

For `missing_content`, `outdated_content`, and `insufficient_content`, call `resolve_kb_source` for the authoritative source before issue search or creation. Use its `issue_target` when present. For `retrieval_mismatch`, `reasoning_gap`, and `out_of_scope`, use the GitHub fallback `Azure/azure-sdk-pr`.

For every KB issue result, return `source_id` as the exact `folder` from `resolve_kb_source`. When `resolve_kb_source` returns a `source_url`, return it exactly; the backend re-resolves the `source_id` and URL against the authoritative configuration and accepts only the configured tracker or the explicit `Azure/azure-sdk-pr` fallback. For a registered static source with no `source_url`, use only the fallback repository and return `source_url=null`.

For `missing_content`, always select the best maintained source even when there is no exact document to update. Rank candidate sources by tenant scope, verified ownership, related search evidence, expert corrections, and provenance. Prefer the primary maintained source over mirrors, generated content, historical answers, or static snapshots. A missing `blob_path` alone is not a reason to use the fallback; identify the proposed document or directory in the issue.

If the selected source has no `issue_target`, or the configured tracker has a permanent permission/capability failure, use `Azure/azure-sdk-pr` and explain the intended source and fallback reason. Do not fall back on timeouts, provider 5xx responses, or an ambiguous create response; return `remediation_failed` so the operation can retry without creating a duplicate.

Build the stable marker from [Issue format](issue-format.md) using the source folder or repository, classification, and exact blob path or proposed location, and include it verbatim in the item body.

Before creating anything, search only the selected target for that marker and matching provenance:

- GitHub: use `search_issues` scoped to the selected owner/repository.
- ADO: use `wit_query_by_wiql` scoped to the selected project, then read plausible work items.

Reuse only an item that represents the same defect. Add the new conversation and validation evidence as a provider comment. Return `issue_reused` after the provider-specific completion steps below.

## GitHub target

Create or reuse the issue in the configured repository with `issue_write`. Apply labels only as specified in [Issue format](issue-format.md); never use labels as workflow input.

## ADO target

Create an ADO work item with `create_ado_issue`, passing the exact `source_id` and `source_url` returned by `resolve_kb_source`. The tool deterministically selects the configured project, always creates the `Issue` work-item type, and stores the description as Markdown. Pass the complete issue body as the description and do not set evolution tags. For comments, use `wit_add_work_item_comment`. Return the canonical URL from the creation result.
