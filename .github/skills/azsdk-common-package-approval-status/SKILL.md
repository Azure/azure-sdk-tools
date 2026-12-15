---
name: azsdk-common-package-approval-status
license: MIT
metadata:
  version: "1.0.0"
  distribution: shared
description: 'Check API and package name approval for an Azure SDK release candidate. WHEN: "is my package approved for release", "check API approval", "check package name approval". DO NOT USE FOR: creating an API review or triggering a release.'
compatibility: "Requires the azsdk CLI with package get-approval-status and access to the approval services."
---

# Check Package Approval Status

1. Identify the SDK language, exact package name, and version. Ask only for missing required values.
2. Check the default Azure repository owner. Never pass `--repo-owner`.

   ```sh
   azsdk package get-approval-status --language "<language>" --package-name "<package>" --package-version "<version>" --output json
   ```

   Do not ask for an API hash. Add `--api-hash` only if the user supplies the candidate's API hash; never substitute a commit SHA or an approval record's hash.

3. Read the JSON even if the command exits nonzero. Lead with both statuses for a general approval question. If the user asks about just one, report only that status; omit the other status and the overall release decision.
   - **Package name:** Use `result.reviewHub.isPackageNameApproved`.
   - **API approval:** Use `result.reviewHub.isApiApproved` and check `apiApprovals` for an approved record associated with the requested version. Include its review link if available. Distinguish inherited approval or a review-not-required decision from an approval record for this version.
4. If API Review Hub is unavailable or not applicable, report any available legacy APIView status and label its source. Distinguish unavailable data from a negative decision. If asked about the release gate itself, report it separately: a missing hash means the exact artifact was not verified in API Review Hub, not that either approval was denied. Do not trigger a release.
