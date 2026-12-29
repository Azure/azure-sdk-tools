# Stale branch cleanup

[Cleanup stale branches](../branch-cleanup.yaml) follows the
[specs repository implementation](https://github.com/Azure/azure-rest-api-specs/blob/main/.github/workflows/src/branch-cleanup.ts).
It runs Mondays at 05:23 UTC in `Azure/azure-sdk-tools`, from the default branch only.
Branches become eligible when their last commit is older than 90 days for `copilot/*`,
or 730 days for other branches. This uses commit age, not branch creation or push time.

The default branch, GitHub-protected branches, and every open PR's head and base
branch names are preserved (including matching fork head names). The script also
preserves `main`, `master`, `develop`, `gh-pages`, `typespec-next`, `RPSaas`,
`RPSaaSMaster`, `RPSaaSCanary`, and `ARMCoreRPDev`, plus names starting with
`release-`, `release/`, `feature-`, `feature/`, `archive/`, or `hotfix/`
(case-insensitive).

Use **Actions > Cleanup stale branches > Run workflow** on the default branch to
preview candidates. Manual runs default to `dry-run: true`; `copilot-days` and
`other-days` accept positive whole days. Scheduled runs delete eligible branches.
The workflow logs candidate names and SHAs, then deletes in atomic batches of up
to 50 with explicit SHA leases: a changed branch rejects its entire batch.
Previously completed batches are not rolled back. Open PRs and protection status
are snapshots; SHA leases guard branch movement, not PRs opened after discovery.

The pinned `actions/github-script` uses Node.js 24 to import this erasable
TypeScript directly, without installing packages. The workflow token needs
`contents: write` and `pull-requests: read`. Repository rules can still block a
deletion; such failures stop the run rather than being ignored.
