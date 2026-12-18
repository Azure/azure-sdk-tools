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
assert.equal(values.output, "json");

const version = values["package-version"];
assert.ok(["1.0.0", "1.1.0", "1.2.0"].includes(version));
const reviewHubByVersion = {
  "1.0.0": {
    statusCode: 200,
    isApproved: false,
    isApiApproved: false,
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
  "1.1.0": {
    statusCode: 200,
    isApproved: false,
    isApiApproved: false,
    isPackageNameApproved: true,
    reason: "missingApiHash",
    apiApprovals: [],
  },
  "1.2.0": {
    statusCode: 503,
    isApproved: false,
    isApiApproved: false,
    isPackageNameApproved: false,
    reason: "queryFailed",
    error: "Service unavailable",
  },
};

console.log(
  JSON.stringify({
    result: {
      isApproved: true,
      finalSource: "APIView",
      reason: "approved",
      reviewHub: reviewHubByVersion[version],
      apiView: {
        statusCode: 200,
        isApproved: true,
        packageNameApproved: true,
        reason: "approved",
      },
    },
  }),
);
