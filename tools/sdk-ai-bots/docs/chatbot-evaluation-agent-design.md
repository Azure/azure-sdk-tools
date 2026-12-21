# Chatbot Evaluation Agent Design

## Context and scope

A failed Azure SDK QA Bot evaluator is a signal to investigate, not proof that
the bot answered incorrectly. The actual answer may be wrong or incomplete, but
the expected answer may also contradict current guidance or require details the
question did not ask for. The Chatbot Evaluation Agent reviews one failed
pipeline case at a time and produces an evidence-backed report for triage.

The agent does not rerun the bot, change evaluation scores, update datasets or
knowledge, or file issues. It recommends changes for a reviewer to apply. Unlike
the [Chatbot Evolution Agent](chatbot-evolution-agent-design.md), it starts from
pipeline evaluation artifacts, not production conversation feedback.

This document describes the current implementation in the repository. The
[compact case output](#proposed-compact-case-output) and
[post-resolution verification](#proposed-post-resolution-verification) are
proposed, not implemented.

## Architecture

### Component architecture

![Azure DevOps detects failed cases, the Evaluation Agent analyzes them, and reviewers triage chatbot fixes or case refinements. The proposed verification stage reruns the linked evaluation case after the issue is resolved.](images/chatbot-evaluation-agent-architecture.svg)

The issue boxes are downstream triage actions, not agent capabilities. The
agent produces an evidence-backed report; a reviewer decides whether to file an
issue. Unresolved and routing-only cases do not go directly to either path.

### Proposed post-resolution verification

When a linked chatbot fix or case refinement issue is resolved, trigger the
[Azure DevOps evaluation pipeline](../azure-sdk-qa-bot-evaluation/README.md)
to rerun the affected test case. Use the case ID and original run linked in the
issue to identify the test. Wait until the resolution is available to the
evaluation environment: use the updated chatbot with the original case criteria
for a chatbot fix, or use the revised case criteria for a case refinement.

Record the new run link and case-level result on the issue without replacing
the original report. A passing case verifies the resolution; a failing case
returns to triage. If the run could not complete or did not include the linked
case, leave verification pending. Issue closure alone is not proof of a fix.
The current WebJob does not monitor issues or queue verification runs.

### Runtime components

| Component | Responsibility |
|---|---|
| [QA Bot evaluation pipeline](../azure-sdk-qa-bot-evaluation/README.md) | Runs the existing graders and publishes failed-case JSON in evaluation artifacts. The initial evaluation remains authoritative for pipeline pass/fail. |
| [Evaluation WebJob](../azure-sdk-qa-bot-agent/scripts/run_evaluation_jobs.py) | Discovers configured Azure DevOps builds, reads artifact rows, resolves the tenant, and submits one case per Foundry request. Saves each validated result to Blob Storage. |
| [Hosted Evaluation Agent](../azure-sdk-qa-bot-agent/agents/chatbot_evaluation_agent/init.py) | Accepts one JSON case through the Foundry Responses API. Python handles retrieval, document history, response validation, and verdict selection. The agent calls its evaluation model twice using the same [assessment instructions](../azure-sdk-qa-bot-agent/agents/chatbot_evaluation_agent/instruction.md), passing only one answer per call. |

### Case processing sequence

```mermaid
sequenceDiagram
    participant P as Azure DevOps
    participant W as Evaluation WebJob
    participant A as Foundry Evaluation Agent
    participant K as Azure Sdk knowledgeBase
    participant B as Report Container
    W->>P: Read completed builds and failed-case artifacts
    loop Each case without a saved report
        W->>A: Submit one validated case
        alt Routing-only failure
            A-->>W: Routing-only report
        else Answer-quality review
            A->>K: Retrieve reference passages
            alt No usable passages
                A-->>W: Unresolved report
            else Usable passages
                Note over A: Check available document history
                A->>A: Assess expected answer with the evaluation model
                A->>A: Assess actual answer against the same passages
                A-->>W: Validated assessments and case verdict
            end
        end
        W->>B: Save report without overwriting
    end
```

## Case input

The [input schema](../azure-sdk-qa-bot-agent/models/evaluation.py) accepts one
user message containing one JSON object. Batches, conversation history, and
unknown fields are rejected.

```json
{
  "testcase": "sdk-install-verify",
  "tenant_id": "typespec_channel_qa_bot",
  "evaluation_date": "2026-12-17",
  "question": "How do I install and verify the dependencies?",
  "expected": "Run pnpm ci, then pnpm test.",
  "actual": "Run pnpm ci.",
  "failed_evaluators": ["response_completeness"]
}
```

`expected_reference_doc` is an optional HTTP(S) URL. The WebJob forwards it when
present as a top-level artifact field. Standard exports retain references in
`expected.references`; the WebJob does not infer a single URL from that list.
It uses the build start date in UTC as `evaluation_date`. For older artifacts,
the job can recover failed evaluator names from `*_result` fields and resolve
the tenant through a configured scenario mapping. If neither the row nor the
mapping identifies a tenant, the row fails instead of using another tenant's
knowledge.

## Case-analysis workflow

1. **Retrieve a shared reference.** Search the case tenant's current knowledge
   index by question. When `expected_reference_doc` is supplied, add the URL to
   the search query and keep only passages matching that document. This is an
   index search, not a direct fetch of the submitted URL. No usable passage, or
   no match for a named document, yields `unresolved` rather than a verdict
   based on unrelated evidence. A routing-only case skips this workflow.
2. **Check history and assess the expected answer.** For supported public
   GitHub file links on `main`, `master`, or `vNext`, look up the latest file
   commit. A later commit is a drift signal, not proof that the relevant
   passage changed or that the expected answer was wrong when graded. Same-day
   changes, unsupported links, and unavailable history are `unknown`. The
   judge assesses the expected answer against current retrieved passages.
3. **Assess the actual answer independently.** Use the same question and
   passages, but do not pass the expected answer or its judgment to the model.
   The [judge instructions](../azure-sdk-qa-bot-agent/agents/chatbot_evaluation_agent/instruction.md#assess-one-answer-independently)
   separate factual accuracy from coverage. The judge returns `accuracy`,
   `completeness`, a `reason`, and source IDs with verbatim quotes. Python
   rejects quotes that do not appear in the named passage and confirmed
   assessments without evidence. This verifies quote provenance, not whether
   the model's interpretation is correct.
4. **Distinguish required omissions from optional details.** If the question
   asks how to install *and verify*, omitting verification can make the answer
   incomplete. If the question asks only how to install, omitting a verification
   step does not make the answer incomplete. Equivalent answers are acceptable.
   If the passages cannot settle a claim or requirement, leave the affected
   dimension `unverified`.

Keeping retrieval and verdict selection in Python gives both judgments the
same evidence and makes the verdict rules testable. It costs up to two model
calls per case and cannot reconstruct the original grading context from a
current index search.

## Verdicts and reports

A **sound** answer is both `correct` and `complete`. A **deficient** answer is
`incorrect`, `partially_correct`, or `incomplete`. If neither rule applies, the
answer's validity is undetermined. Accuracy scores do not settle completeness
failures.

| `case_outcome` | When used |
|---|---|
| `failure` | The actual answer has a supported defect, even if the expected answer is also deficient or cannot be verified. |
| `false_positive` | The actual answer is sound under current evidence. If the expected answer is deficient, recommend correcting it. |
| `unresolved` | No usable reference was found, or the actual answer is neither proven sound nor proven deficient. |
| `routing_only` | The only failed evaluator is `route_channel`; no answer-quality judgment is attempted. |

The detailed `verdict` distinguishes `true_failure` (expected sound, actual
deficient), `false_failure_bad_reference` (expected deficient, actual sound),
`both_deficient`, and `no_answer_defect` (both sound). It is `unresolved` when a
comparison cannot establish one of these categories, even when the actual
answer alone supports a `case_outcome`.

The current Responses API returns `EvaluationResult`: case ID, evaluation date,
failed evaluators, outcome and verdict, answer assessments and invalidity flags,
document history, and any case-update recommendation. A deficient expected
answer that cites a document with a later file commit can carry
`reference_may_be_outdated`; this is not a finding of historical error.

**Current completeness limitation:** When the actual answer is sound and a
completeness evaluator failed, the runtime can flag `expected_answer_invalid`
and recommend revising the criteria. It does not independently verify which
optional point the grader penalized. The flag can therefore indicate a
suspected problem with the case criteria, not a factual defect in the
expected answer. Review the assessment and original grader evidence before
editing a case.

### Proposed compact case output

The [instruction's case format](../azure-sdk-qa-bot-agent/agents/chatbot_evaluation_agent/instruction.md#case-output-format)
is intended for resolved cases whose answer validity is known. For the
install-and-verify example, a confirmed required omission would be presented as:

```json
{
  "case_results": "failure",
  "case": "sdk-install-verify",
  "question": "How do I install and verify the dependencies?",
  "expected_answer": {
    "answer": "Run pnpm ci, then pnpm test.",
    "validity": "valid"
  },
  "actual_answer": {
    "answer": "Run pnpm ci.",
    "validity": "invalid",
    "reason": "Omits the requested verification step: run pnpm test."
  }
}
```

Use `failure` or `false_positive` for `case_results`, and `valid` or `invalid`
for answer validity. Include `reason` only for an invalid answer and
`expected_answer.unnecessaryPoint` only when there is evidence of a specific
unnecessary requirement. Preserve the detailed report for routing-only or
unresolved cases, or when either answer's validity is unknown.

The model sees the format in its prompt, but Python serializes the final report
directly. Implement this format as a separate projection from the original case
and validated result rather than asking either single-answer judge to generate
it or replacing the existing report contract. Identifying a specific
`unnecessaryPoint` requires evidence beyond the fact that a completeness
evaluator failed.

## Deployment and failure handling

Deploy the Foundry agent first, then the `evaluation-jobs` App Service WebJob.
The WebJob is singleton and scheduled daily at 04:00 UTC under the default
App Service time zone. See [deployment and configuration](../azure-sdk-qa-bot-agent/README.md#chatbot-evaluation-agent)
for pipeline targets, identities, settings, and manual replay by build ID.

- **Bounded reads and writes.** The job limits artifact and JSON size, reads
  only failed-case JSON entries without extracting the ZIP to disk, and writes
  reports to a configured private container. The agent cannot modify pipeline
  artifacts, knowledge, or issue trackers.
- **Idempotency.** The blob key is `<build-id>/<artifact>/<row-key>.json`, where
  `row-key` hashes the archive member path and row position. A rerun skips saved
  reports and retries unsaved failures while the build remains eligible. A
  saved unresolved report is a result, not a retryable execution error.
- **Failure isolation.** Malformed rows, invalid model responses, and service
  errors are reported as processing failures rather than answer defects.
  Successful rows remain saved even when the batch reports a failure. A
  history lookup failure does not block judgment against current passages.
- **Data boundaries.** Use a Foundry project and tenant index approved for the
  pipeline's case data. Questions and answers go to the judge; reports include
  assessment reasons and source excerpts. Keep artifact access, model
  invocation, index reads, and report writes scoped to the identities that
  require them.

## Verification

The [hosted-agent tests](../azure-sdk-qa-bot-agent/tests/chatbot_evaluation_agent_test.py)
cover the single-case request, shared evidence, required and optional
omissions, reference matching and history, routing-only cases, and rejection
of fabricated quotes. The
[WebJob tests](../azure-sdk-qa-bot-agent/tests/run_evaluation_jobs_test.py)
cover artifact discovery, tenant and reference forwarding, and retrying unsaved
rows without overwriting reports. These offline tests exercise the flow with
mocked retrieval and judgment; they do not establish the accuracy of the
deployed model's assessments.
