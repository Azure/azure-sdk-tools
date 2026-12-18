# skill-eval (CI-only workspace package)

This folder exists solely to give the [Skill Evaluations GitHub Actions workflow](../../.github/workflows/skill-eval.yml) a `package.json` for `@microsoft/vally-cli`. Its dependency tree is pinned by the repository's root pnpm workspace lockfile.

- Do not add runtime code here.
- The only dependency should be `@microsoft/vally-cli`, pinned to the version CI should validate skills with.
- Keep the Vally dependency tree in the root `pnpm-lock.yaml` so installs are deterministic.

## Updating the Vally CLI version

1. Bump `@microsoft/vally-cli` in `package.json`.
2. Run `pnpm install` from the repository root to refresh `pnpm-lock.yaml`. The
   workspace deduplicates compatible versions when updating the lockfile.
3. Commit both files in the same PR. The workflow's path triggers include `eng/skill-eval/**`, so CI will re-run `vally lint` against the new version automatically.

## Local skill linting

Use Node.js 24 to match the lint, coverage-check and trusted-reporting jobs. The
coverage checker requires Node 24.14.1 or later. Dependency `engines` entries state
minimum supported versions; they do not select the runtime used by these jobs.

CI installs the pnpm version pinned by `packageManager` in the root
[`package.json`](../../package.json). Use that version to reproduce the install
from the repository root and invoke the local binary:

```sh
pnpm install --frozen-lockfile
./eng/skill-eval/node_modules/.bin/vally lint .
```

This matches the CI job step-for-step, so a green local run on the current lockfile means a green CI run.

A global install (`npm install -g @microsoft/vally-cli@<version>`) still works for ad-hoc iteration, but it won't match the transitive dependency tree CI uses and isn't a substitute for the steps above when validating a version bump.

## Skill Eval coverage warnings

The same workflow also runs the separate
[skill Eval coverage checker](../common/scripts/skill-eval-coverage/README.md).
It reports whether changed skills have associated Evals in their own folders,
without reading pipeline configuration; it does not run those
Evals. Missing coverage is warning-only, and the existing lint job remains blocking.
A trusted follow-up workflow updates one PR comment for either outcome, including
the Eval dashboard and authoring-guide links. See the checker guide for local
commands, folder conventions, fork safety and rollout limits. Script tests run in
a separate workflow, and the checker package uses a frozen pnpm install. Semantic
coverage is a separate advisory follow-up, not part of this presence check.
