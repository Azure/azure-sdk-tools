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

   Do not ask for or pass an API hash.

3. Read the JSON even if the command exits nonzero. Use the source relevant to the user's question:
   - **General approval:** Use `result.isApproved` and identify the source in `result.finalSource`. For example, if they show `true` and `APIView`, say the package name and version are approved through APIView. Do not replace this result with a different source's status.
   - **APIView-specific approval:** Use `result.apiView.isApproved` for API approval and `result.apiView.packageNameApproved` for package-name approval.
   - **API Review Hub (ARH)-specific approval:** Use `result.reviewHub.isPackageNameApproved` for package-name approval. For API approval, find an entry in `result.reviewHub.apiApprovals` whose `version` matches and whose `status` is `approved`; share its review link if available. If there is no matching approved entry (including when `apiApprovals` is empty), say the API is not approved through ARH / there is no approved ARH API record for that version. Ignore `reviewHub.isApiApproved`, `reason`, and `details`, including `missingApiHash`.
4. If a requested source's status is unavailable or its lookup failed, say so explicitly; do not turn unavailable data into approval or rejection.
5. Do not mention release artifact verification unless the user explicitly asks about it. If asked, explain that this lookup checks approval records only. Do not trigger a release.
