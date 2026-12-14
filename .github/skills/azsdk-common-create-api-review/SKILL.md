---
name: azsdk-common-create-api-review
license: MIT
metadata:
  version: "1.0.0"
  distribution: shared
description: 'Request an API Review Hub pull request for an Azure SDK package. WHEN: "create API review", "request an API review", "open an API review PR". DO NOT USE FOR: checking release approval or resolving existing review feedback.'
compatibility: "Requires the azsdk CLI with api-review create and access to API Review Hub."
---

# Create an API Review

1. Determine the SDK language, exact package name, and target GitHub branch. Use the branch that contains the SDK changes, not necessarily the branch in the current checkout. Ask if the target is unclear.
2. Use `--target-owner` and `--target-repo` for a fork or a nondefault SDK repository. If omitted, the CLI uses `Azure` and the language's default SDK repository. Add `--package-type` for a new package (`mgmt`, `data`, `client`, `spring`, or `functions`); for an existing package, omit it unless the type is known. Add `--base-tag` only when a specific base tag or ref is requested.
3. Run:

   ```sh
   azsdk api-review create --language "<language>" --package-name "<package>" --target-branch "<branch>" --output json
   ```

4. Share the review PR link if returned. If the operation is still pending, report its status and operation ID rather than claiming a PR was created. If it failed, report the returned error and pipeline link if available.
