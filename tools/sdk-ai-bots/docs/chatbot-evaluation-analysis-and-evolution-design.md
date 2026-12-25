# CChatbot Evolution Agent: Evaluation Case analysis and evolution Workflow

## Context and scope

### Evaluation pipeline purpose

The Azure DevOps evaluation pipeline checks whether the chatbot meets its accuracy and reliability standards. Its purpose is to catch answer-quality regressions before they affect users in production.

### Current challenges

1. **Evaluation results are not yet reliable enough to guard chatbot quality.**
   A case can report a false failure when its expected answer is outdated or includes unnecessary details, or when its scoring criteria reject a valid alternative. Conversely, a case may not reliably detect an incorrect or incomplete answer if its expected answer or criteria do not capture the information that matters.
2. **Failed cases are hard and costly to diagnose.**
   A failing score alone does not show whether the chatbot answered incorrectly or the evaluation produced a false failure. Reviewers must compare the question, expected answer, actual answer, reference documentation, and grader reasoning. Either answer or the grader's assessment may be wrong, and current documentation may differ from what was available when the evaluation ran. Reviewers must determine whether the chatbot needs a fix, the evaluation case or scoring criteria need revision, or the evidence is insufficient to decide.
3. **Evaluation cases become stale, while adding new coverage takes significant effort.**
   Chatbot behavior, product details, and reference documentation can change, so an existing expected answer or scoring criterion may no longer reflect current guidance. At the same time, new questions and newly discovered production failures may expose gaps in the test set. Writing a useful case requires establishing a correct, well-supported expected answer and criteria that distinguish real errors from acceptable alternatives. Creating and reviewing cases manually takes time, so test coverage can lag behind changes and regressions may go undetected.

### Purpose and boundaries

The evaluation analysis and evolution workflow has two purposes:

1. **Analyze failed cases.** Assess the expected and actual answers independently against the same retrieved references. Leave the finding unresolved if the evidence cannot establish whether the chatbot failed.
   
   The analysis supports two goals:
    - **Enhance evaluation quality and make it reliable to guard chatbot quality.** When a evaluation case fails because the expected answer is wrong or the criteria are too restrictive, recommend a case refinement to correct the expected answer or omit un-required points.
    - **Enhance chatbot quality.** When the chatbot gives incorrect guidance or omits required point, if the case is a true failure, report the defect to chatbot to fix.
2. **Expand and maintain evaluation coverage.** Help the dataset keep pace with changes and reduce the effort of adding cases manually. After a fix from a production conversation passes verification, propose a regression case for review and inclusion in the evaluation dataset so future runs can catch the same problem.

The evaluation analysis workflow is read-only. It does not rerun the bot, change the pipeline's original results, update datasets or knowledge, or file issues. It reviews one failed case at a time and recommends changes for a reviewer to apply.


### Relationship to Evolution Agent

Evaluation analysis and evolution is a proposed second path in the chatbot evolution workflow, alongside the [Evolution Agent's conversation analysis](chatbot-evolution-agent-design.md).
Both paths use evidence to decide what needs fixing, then verify the resolution against the original failure. They differ in what triggers the analysis and how the fix is verified:

| Path | Trigger | Remediation and verification |
|---|---|---|
| Conversation analysis | Production QA thread with feedback or an expert correction | Diagnose a chatbot or knowledge defect; replay the original question in production after the fix is available. If verification passes, add a regression case to the evaluation dataset (proposed). |
| Evaluation analysis | Failed chatbot test case in Azure DevOps | Recommend a chatbot fix or a case refinement. After resolution, verify chatbot fixes in production and case refinements by rerunning the affected pipeline test. |

Conversation analysis and evaluation analysis have distinct triggers and maintain separate records. Evaluation analysis uses the pipeline run, case ID, and evidence report; it does not create a conversation record or use the conversation-completion gate.

## Architecture

Extend the existing Azure Chatbot Evolution agent with evaluation cases as a second analysis path alongside production conversations.

### Component architecture

![Chatbot Evolution architecture: production conversations and Azure DevOps evaluation cases follow detection, analysis, remediation, and verification. Only verified conversation fixes can add new regression cases to the evaluation dataset.](images/chatbot-evaluation-agent-architecture.svg)

The top row summarizes the [Evolution Agent architecture](chatbot-evolution-agent-design.md#21-architecture) and proposes a fifth stage, [Add evaluation cases](#proposed-add-evaluation-cases), for verified conversation fixes.
The proposed enhancement adds **evaluation cases** as a second angle for improving the Azure SDK Chatbot, alongside production conversations. The bottom row follows the first four stages and works with cases already in the dataset:

1. **Detect:** The Azure DevOps evaluation pipeline identifies failed cases.
2. **Analyze and diagnose:** The evolution Agent compares the expected and actual answers with retrieved knowledge, distinguishing chatbot defects from invalid case expectations and unresolved findings.
3. **Evolve and triage:** The evolution agent uses the evidence-backed report to file a chatbot fix issue or an evaluation case refinement issue. 
4. **Verify after resolution:** For a chatbot fix, verify it in production and rerun the affected evaluation case. For a case refinement, verify the change in the next evaluation pipeline run after the issue is resolved.


### post-resolution verification

After the linked issue is resolved, use the case ID and original run to recover the evidence and choose the verification path:

- **Chatbot fix:** Wait for the production rollout, then replay the original question against the production chatbot for the same tenant. Check that the answer fixes the reported defect; keep the original case criteria when valid.
- **Case refinement:** Once the revised criteria are available, trigger the [Azure DevOps evaluation pipeline](../azure-sdk-qa-bot-evaluation/README.md) to rerun the affected test case.

Record the result and supporting trace or run link on the issue without replacing the original report. A pass verifies the resolution; a failure returns to triage. If verification cannot complete or does not exercise the linked case, leave it pending. The current WebJob does not monitor issues or trigger either verification path.

### Add evaluation cases

After a conversation fix passes production verification, turn the original question into a regression case for the matching scenario. Keep the details
needed to reproduce the failure, remove private conversation details, and write an expected answer grounded in the verified fix and supporting references rather than copying the replay response.

Use the existing [dataset review process](../azure-sdk-qa-bot-evaluation/README.md#part-1--dataset-preparation) to check for duplicates and promote approved cases into the evaluation dataset.
Future Azure DevOps runs can then catch the same regression. Failed, skipped, or pending verification does not add a case. Findings from the evaluation path already have a test case and do not enter this stage.

### Runtime components

| Component | Responsibility |
|---|---|
| [QA Bot evaluation pipeline](../azure-sdk-qa-bot-evaluation/README.md) | Runs the existing graders and publishes failed-case JSON in evaluation artifacts. The initial evaluation remains authoritative for pipeline pass/fail. |
| [Evaluation WebJob](../azure-sdk-qa-bot-agent/scripts/run_evaluation_jobs.py) | Discovers configured Azure DevOps builds, reads artifact rows, resolves the tenant, and submits one case per Foundry request. Saves each validated result to Blob Storage. |
| [Hosted Evolution Agent](../azure-sdk-qa-bot-agent/agents/chatbot_evolution_agent/init.py) | Accepts one JSON case through the Foundry Responses API. Evolution agent will invoke 'evaluation-case-analysis' skill to analysis the failed cases (see [Case-analysis workflow](#case-analysis-workflow)).

### Case processing sequence

```mermaid
sequenceDiagram
    participant P as Azure DevOps
    participant W as Evaluation WebJob
    participant A as Foundry Evolution Agent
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

The [input schema](../azure-sdk-qa-bot-agent/models/evaluation.py) accepts one user message containing one JSON object. Batches, conversation history, and unknown fields are rejected.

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

`expected_reference_doc` is an optional HTTP(S) URL. The WebJob forwards it when present as a top-level artifact field. Standard exports retain references in `expected.references`; the WebJob does not infer a single URL from that list.
It uses the build start date in UTC as `evaluation_date`. For older artifacts, the job can recover failed evaluator names from `*_result` fields and resolve the tenant through a configured scenario mapping. If neither the row nor the mapping identifies a tenant, the row fails instead of using another tenant's knowledge.

## Case-analysis workflow

1. **Retrieve shared evidence.** Search the case tenant's current knowledge using the question.
2. **Check source history and assess the expected answer.** First, check whether any reference documents retrieved in step 1 have changed recently. If `expected_reference_doc` is supplied, check that document's history as well. If a reference document has changed, the expected answer may be outdated. Then compare the expected answer with the reference documents. If it conflicts with them, treat it as invalid; it may be outdated.
3. **Assess the actual answer independently.** Check whether the actual answer conflicts with the reference documents retrieved in step 1. If the expected answer was found valid in step 2, also compare the actual answer with it. If the actual answer conflicts with reference document or the expected answer, treat the actual answer as invalid.
4. **Check completeness against the question.** Determine whether omitted information was actually requested or required. For example, a question asking how to install *and verify* dependencies requires both steps; a question asking only how to install them does not require verification. Accept equivalent answers. If the passages cannot establish a claim or requirement, mark that assessment dimension `unverified`.

## Verdicts and reports

A **sound** answer is both `correct` and `complete`. A **deficient** answer is `incorrect`, `partially_correct`, or `incomplete`. If neither rule applies, the answer's validity is undetermined. Accuracy scores do not settle completeness failures.

| `case_outcome` | When used |
|---|---|
| `failure` | The actual answer has a supported defect, even if the expected answer is also deficient or cannot be verified. |
| `false_positive` | The actual answer is sound under current evidence. If the expected answer is deficient, recommend correcting it. |
| `unresolved` | No usable reference was found, or the actual answer is neither proven sound nor proven deficient. |

The detailed `verdict` distinguishes `true_failure` (expected sound, actual deficient), `false_failure_bad_reference` (expected deficient, actual sound), `both_deficient`, and `no_answer_defect` (both sound). It is `unresolved` when a comparison cannot establish one of these categories, even when the actual answer alone supports a `case_outcome`.

The current Responses API returns `EvaluationResult`: case ID, evaluation date, failed evaluators, outcome and verdict, answer assessments and invalidity flags, document history, and any case-update recommendation. A deficient expected answer that cites a document with a later file commit can carry `reference_may_be_outdated`; this is not a finding of historical error.

**Current completeness limitation:** When the actual answer is sound and a completeness evaluator failed, the runtime can flag `expected_answer_invalid` and recommend revising the criteria. It does not independently verify which optional point the grader penalized. The flag can therefore indicate a suspected problem with the case criteria, not a factual defect in the expected answer. Review the assessment and original grader evidence before editing a case.

## Verdicts and reports

A **sound** answer is both `correct` and `complete`. A **deficient** answer is `incorrect`, `partially_correct`, or `incomplete`. If neither rule applies, the answer's validity is undetermined. Accuracy scores do not settle completeness failures.

| `case_outcome` | When used |
|---|---|
| `failure` | The actual answer has a supported defect, even if the expected answer is also deficient or cannot be verified. |
| `false_positive` | The actual answer is sound under current evidence. If the expected answer is deficient, recommend correcting it. |
| `unresolved` | No usable reference was found, or the actual answer is neither proven sound nor proven deficient. |

The detailed `verdict` distinguishes `true_failure` (expected sound, actual deficient), `false_failure_bad_reference` (expected deficient, actual sound), `both_deficient`, and `no_answer_defect` (both sound). It is `unresolved` when a comparison cannot establish one of these categories, even when the actual answer alone supports a `case_outcome`.

The current Responses API returns `EvaluationResult`: case ID, evaluation date, failed evaluators, outcome and verdict, answer assessments and invalidity flags, document history, and any case-update recommendation. A deficient expected answer that cites a document with a later file commit can carry `reference_may_be_outdated`; this is not a finding of historical error.

**Current completeness limitation:** When the actual answer is sound and a completeness evaluator failed, the runtime can flag `expected_answer_invalid` and recommend revising the criteria. It does not independently verify which optional point the grader penalized. The flag can therefore indicate a suspected problem with the case criteria, not a factual defect in the expected answer. Review the assessment and original grader evidence before editing a case.

### Case analysis output

The proposed analysis output is one JSON object per resolved answer-quality case.

| Field | Type | Rule |
|---|---|---|
| `case_results` | String | Required. Use `failure` for a confirmed defect in the chatbot's answer or `false_positive` when the chatbot's answer is correct and complete despite the failed evaluation. |
| `case` | String | Required. The original evaluation case ID. |
| `question` | String | Required. The original evaluation question. |
| `expected_answer` | Object | Required. Contains the evaluation case's reference `answer` and a `validity` of `valid` or `invalid`. If invalid, include a `reason` string; otherwise omit it. The optional `pointToOmit` field is an array of strings listing specific details in the expected answer that are not required to answer the question. Omit it or use `[]` when there are no supported entries. A failing completeness score alone does not justify listing a point. |
| `actual_answer` | Object | Required. Contains the chatbot's original `answer` and a `validity` of `valid` or `invalid`. If invalid, include a `reason` string; otherwise omit it. |

For example, when the chatbot omits a required verification step:

```json
{
  "case_results": "failure",
  "case": "sdk-install-verify",
  "question": "How do I install and verify the dependencies?",
  "expected_answer": {
    "answer": "Run pnpm ci, then pnpm test.",
    "validity": "valid",
    "pointToOmit": []
  },
  "actual_answer": {
    "answer": "Run pnpm ci.",
    "validity": "invalid",
    "reason": "Omits the requested verification step: run pnpm test."
  }
}
```

Use the detailed report instead for routing-only or unresolved cases, or when either answer's validity is unknown.

## Deployment

Deploy the Foundry evolution agent first, then the `evaluation-jobs` App Service WebJob.
The WebJob is singleton and scheduled daily at 04:00 UTC every Monday and Thursday under the default App Service time zone after the regular scheduled chatbot evaluation pipeline run.

