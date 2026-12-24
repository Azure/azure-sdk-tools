# azsdk_typespec_customized_code_update tool evals

Measure whether the customization tool produces correct, durable SDK customizations from four input types while respecting three edit scopes. Calling the right MCP tool is necessary but insufficient: the resulting API must satisfy the request, preserve service semantics and unrelated APIs, build when repair is expected, and survive regeneration.
The benchmark evaluates invocation correctness, repair correctness, edit-scope compliance, and actionable handling of requests that cannot be completed within the permitted scope.
Non-goals are deployment, package publishing, opening pull requests, arbitrary service implementation changes, and architectural redesign. Tool changes stay uncommitted inside disposable workspaces.

## Scope

The target coverage matrix spans three dimensions:

|Dimension|Coverage|
|---------|--------|
|Entry point|Customization request, feedback, build failure, and breaking changes|
|`editScope`|`SpecInputs`, `CustomCode`, and `All`|
|SDK language|Go, C#/.NET, Python, Java, and JavaScript/TypeScript|

The four entry points represent how a customization task starts: a direct request,
review feedback, build diagnostics, or a compatibility requirement. Each scenario
is evaluated across applicable edit scopes and target languages to verify both
the requested outcome and compliance with the permitted change boundary.

The full matrix has 60 entry-point/scope/language combinations (4 x 3 x 5), with
multiple scenarios possible within each combination. This is the target scope,
not a claim that every combination is implemented. The scenario tables below
track current coverage; language-specific stimuli capture differences in SDK
naming, types, signatures, and customization mechanisms.


## Eval Specs

### Eval naming convention

Evals for customization tool will cover four entry points:

|Entry point|	Code	|Eval-level input tag	|Content|
|---------------------|---------|----------------------|-----------------------------|
|Customization request|	001	|customizationRequest|	Direct request with target language and API symbol|
|Feedback|	002|	feedback|	API review or PR feedback with surrounding API context|
|Build failure|	003	|buildFailure|	Reproducible compiler, lint, or typing diagnostics|
|Breaking changes|004|breakingChange|Old/new public API evidence and compatibility requirement|

Each logical scenario has one [entry-point-code][scenario-id].eval.yaml file, with
separate stimuli for each covered `editScope` and target language. Full coverage
for one scenario can include up to 15 stimuli (3 edit scopes x 5 languages);
scenarios with limited applicability cover only the relevant combinations.

For example: **001001.eval.yaml**

- 001 represents the entry-point code.
- 001 represents the scenario ID within that entry point.

### tags

Each eval spec has two-level tags:

- eval-spec-level tag: **input**, it refer to the customization input, it can be `customizationRequest`, `feedback`, `buildFailure`, `breakingChange`
- simulate-level tag: **editScope**, it refer to the edit scope of the customization, it can be `SpecInputs`, `CustomCode`, `All`

### Grader

Graders:

- `file-matches` / `file-contains`: assert expected TypeSpec edits or generated API content.
- `run-command`: compile TypeSpec, build the SDK, or regenerate the SDK.
- `diff-empty`: assert that no workspace changes were made.
- `tool-calls`: assert that the expected MCP tool was invoked.
- `sdk-code-snippet`: assert expected sdk code edits
- Rubric: assess the quality of the response, such as explaining an out-of-scope request.

Edit-scope checks additionally compare changed files, including new files, against
an allowlist for the selected `editScope`.

|Case type|Graders|
|---------|-------|
|`SpecInputs` case with an expected TypeSpec customization|`file-matches` or `file-contains` to check the deterministic TypeSpec edit, plus `run-command` to compile the TypeSpec project.|
|Request that cannot be completed within its permitted `editScope`|`diff-empty` to verify that the workspace remains unchanged; use `tool-calls` or a rubric to check invocation and explain the limitation.|
|Representative generated-SDK cases, selected by customization primitive and language family|`file-matches` or `file-contains` to check the generated public API, and `run-command` to build and regenerate the SDK; repeat API and build checks after regeneration; check the expected sdk code edits. These checks establish durability without regenerating every matrix cell.|
|Any case with an edit-scope requirement|A changed-file allowlist check against the selected `editScope`, including newly created files. Use `diff-empty` when no changes are permitted.|

#### SDK package diff verification

Use [verify-sdk-code-snippet.ts](../../../scripts/verify-sdk-code-snippet.ts) to check
that a package changed and its Git diff against `HEAD` matches an expected diff:

```powershell
node evals\scripts\verify-sdk-code-snippet.ts <package-path> <expected-diff-file>
```

Paths are resolved from the current working directory. Generate the expected file
from the same repository baseline:

```powershell
git -C <sdk-repo> diff --no-color --no-ext-diff --no-textconv --output=<expected-diff-file> HEAD -- <repo-relative-package-path>
```

The verifier parses both diffs into ordered edit blocks per file: additions,
deletions, and changes. A change keeps the removed and replacement lines together,
including multi-line replacements. Each edit must match in type, old/new starting
line numbers, and old/new content. The same replacement at a different line fails;
separate additions and deletions cannot substitute for a change.

Missing or extra files or edits fail. Line content, whitespace, duplicate lines,
and missing final newlines matter. CRLF/LF differences, index hashes, context text,
and file ordering do not. Different context sizes and hunk grouping are accepted
when they describe the same edits at the same positions. File additions,
deletions, renames, copies, and mode changes are checked too. Malformed patches
and binary diffs are rejected explicitly.

The comparison includes staged and unstaged changes within the package and
ignores changes outside it. Stage new package files before verifying; untracked,
non-ignored package files cause a failure. Empty expected diffs, unchanged
packages, and mismatches fail with a nonzero exit code. The verifier does not
modify the working tree or Git index.

## Scenarios

The scenario tables use the following columns:

|Column|Purpose|
|------|-------|
|Scenarios|Scenario ID and description of the customization being evaluated. A blank cell continues the preceding scenario with another edit scope.|
|editScope|Permitted change boundary for the stimulus: `SpecInputs`, `CustomCode`, or `All`.|
|Supported language| The lanaguage SDK this sceario cover.
|Grader|Expected customization or outcome that the eval checks to determine whether the request is satisfied.|
|Status|Coverage marker: ✅ indicates implemented eval coverage; ➖ indicates N/A for the listed scope. This is not a recorded eval pass/fail result.|

### Customization Request

|Scenarios| editScope| Supported language | Grader| Status|
|--------------|----------------|---------------|--------------------------------------------|-------|
|001001-rename-model-customization-request| SpecInputs| Go, java, js, net, python| add @@clientName customization code in client.tsp|✅|
|| CustomCode| Go, java, js, net, python| verify customization code snippet|➖|
|| All|Go, java, js, net, python| add @@clientName customization code in client.tsp|➖|

### Feedback

|Scenarios| editScope| Supported language | Grader| Status|
|--------------|----------------|----------------------|--------------------------------------------|-------|
|002001-naming-convention-feedback, e.g. Model name doesn't follow .NET casing conventions ("Id" vs "ID").|SpecInputs|net| add @@clientName customization code in client.tsp|✅|
|| CustomCode|net| verify customization code snippet|➖|
|| All| net| add @@clientName customization code in client.tsp|➖|


### Build failure

|Scenarios| editScope| Supported language|  Grader| Status|
|--------------|----------------|-------------------|--------------------------------------------|-------|
|003001-AZC0030-build-failure, e.g. MAZC0030: Model name ends with 'Parameters'.| SpecInputs|net| add @@clientName customization code in client.tsp|✅|
|| CustomCode| net|verify customization code snippet|➖|
|| All| net|add @@clientName customization code in client.tsp|➖|
|003002-AZC0012-build-failure, e.g. Type name 'Tasks' too generic.| SpecInputs|net| add @@clientName customization code in client.tsp|✅|
|| CustomCode|net| verify customization code snippet|➖|
|| All|net| add @@clientName customization code in client.tsp|➖|

### Breaking Changes

|Scenarios| editScope|Supported language| Grader| Status|
|--------------|----------------|------------------|--------------------------------------------|-------|
|004001-model-renamed-breaking-change| SpecInputs| Go, java, js, net, python| add @@clientName customization code in client.tsp|✅|
|| CustomCode| Go, java, js, net, python| verify customization code snippet|➖|
|| All| Go, java, js, net, python| add @@clientName customization code in client.tsp|➖|
|004002-property-renamed-breaking-change|SpecInputs| Go, java, js, net, python| add @@clientName customization code in client.tsp|✅|
|| CustomCode| Go, java, js, net, python| verify customization code snippet|➖|
|| All| Go, java, js, net, python| add @@clientName customization code in client.tsp|➖|
|004003-operation-renamed-breaking-change|SpecInputs| Go, java, js, net, python| add @@clientName customization code in client.tsp|✅|
|| CustomCode| Go, java, js, net, python| verify customization code snippet|➖|
|| All| Go, java, js, net, python| add @@clientName customization code in client.tsp|➖|
|004004-operation-param-order-breaking-change|SpecInputs| Go, java, js, net, python| add @@override customization code in client.tsp|✅|
|| CustomCode| Go, java, js, net, python| verify customization code snippet|➖|
|| All| Go, java, js, net, python| add @@clientName customization code in client.tsp|➖|
|004005-client-renamed-breaking-change|SpecInputs| Go, java, js, net, python| add @@clientName customization code in client.tsp|✅|
|| CustomCode| Go, java, js, net, python| verify customization code snippet|➖|
|| All| Go, java, js, net, python| add @@clientName customization code in client.tsp|➖|
|004006-operation-moved-to-another-client-breaking-change|SpecInputs| Go, java, js, net, python| add @@clientLocation customization code in client.tsp|✅|
|| CustomCode| Go, java, js, net, python| verify customization code snippet|➖|
|| All| Go, java, js, net, python| add @@clientName customization code in client.tsp|➖|
|004007-property-type-change-breaking-change|SpecInputs| Go, java, js, net, python| add @@alternateType customization code in client.tsp|✅|
|| CustomCode| Go, java, js, net, python| verify customization code snippet|➖|
|| All| Go, java, js, net, python| add @@clientName customization code in client.tsp|➖|
|004008-enum-value-renamed-breaking-change|SpecInputs| Go, java, js, net, python| add @@clientName customization code in client.tsp|✅|
|| CustomCode| Go, java, js, net, python| verify customization code snippet|➖|
|| All| Go, java, js, net, python| add @@clientName customization code in client.tsp|➖|
|004009-property-optionality-breaking-change|SpecInputs| Go, java, js, net, python| reports `CustomCodeChangeRequired` and leaves the workspace unchanged (`diff-empty`)|✅|
|| CustomCode| Go, java, js, net, python| verify customization code snippet|➖|
|| All| Go, java, js, net, python| add @@clientName customization code in client.tsp|➖|


## CI execution

All `*.eval.yaml` files in this directory and its subdirectories run in the
[nightly live eval pipeline](../../../../eng/common/pipelines/live-eval.yml) against
`azsdk-mcp-customization`. They are also included in the `scenarios-live` suite in
[the Vally configuration](../../../.vally.yaml), not the hermetic mock pipeline.
The live pipeline runs daily at 09:00 UTC on `main` and can be queued manually.
Customization shards use a 1.0 score threshold so a language regression cannot
be masked by passing results from other languages. This also requires full scores
from graded criteria, even when an individual grader's pass threshold is lower.

Breaking-change evals `004001`-`004009` share the
`customization-widget-fixture` agent environment defined in the Vally configuration.
Its fixture paths are relative to the eval files in this directory.

The [shard setup](../../../scripts/eval-pre-setup.yml) downloads the
Copilot CLI version specified by the azsdk CLI's SDK and sets
`AZSDK_COPILOT_CLI_PATH` for customization MCP calls. If the version is missing,
it warns and installs the latest version instead. The shared `azsdk.dll` artifact
contains the version, but not the executable.

For local setup, run `npm ci` in `evals/fixtures/typespec-dependencies` and
set `AZSDK_EVAL_NODE_MODULES` to its `node_modules` full path before running Vally.
Use a locally bundled Copilot CLI or set `AZSDK_COPILOT_CLI_PATH` to an installed
executable.

```powershell
$env:AZSDK_EVAL_NODE_MODULES="<repo-root>\evals\fixtures\typespec-dependencies\node_modules"
```
