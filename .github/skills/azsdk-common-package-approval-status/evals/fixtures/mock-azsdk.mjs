import assert from "node:assert/strict";
import { parseArgs } from "node:util";

const [group, command, ...args] = process.argv.slice(2);
assert.ok(group === "package" || group === "pkg");
assert.equal(command, "get-approval-status");
const { values } = parseArgs({
  args,
  options: {
    language: { type: "string" },
    "package-name": { type: "string" },
    "package-version": { type: "string" },
    output: { type: "string", short: "o" },
  },
});
assert.equal(values.language.toLowerCase(), "python");
assert.equal(values["package-name"], "azure-contoso-widgets");
assert.equal(values["package-version"], "1.0.0");
assert.equal(values.output, "json");

console.log(
  JSON.stringify({
    result: {
      isApproved: false,
      finalSource: "ApiReviewHub",
      reason: "packageNameNotApproved",
      reviewHub: {
        statusCode: 200,
        isApproved: false,
        isApiApproved: true,
        isPackageNameApproved: false,
        reason: "packageNameNotApproved",
        apiApprovals: [
          {
            version: "1.0.0",
            status: "approved",
            pullRequestUrl: "https://example.com/api-review/123",
          },
        ],
      },
    },
  }),
);
process.exitCode = 1;
