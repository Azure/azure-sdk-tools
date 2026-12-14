# Confidence Assessment for Chatbot Answers

**Status:** Assessment and Low-band automatic follow-up display rule implemented.
**Updated:** 2026-12-08

Related issues: [Azure/azure-sdk-pr#2964](https://github.com/Azure/azure-sdk-pr/issues/2964) and [Azure/azure-sdk-pr#2965](https://github.com/Azure/azure-sdk-pr/issues/2965).
This document covers evidence assessment, its evaluation, and the Low-band automatic follow-up visibility rule.
Guided next steps and support-contact mentions were implemented separately in [#17453](https://github.com/Azure/azure-sdk-tools/pull/17453).

## 1. Goal

Describe the evidence supporting the chatbot's answer and whether it resolves the user's requested outcomes.
The answering agent supplies five aspect values and brief reasons alongside its answer in the same final generation.
Application code derives a provisional confidence band from those values.
This is not an independently verified correctness grade or a calibrated probability.

## 2. Design

### 2.1 Overview

Keep the normal answering workflow, including tenant instructions, skills, tools, memory, conversation handling and persistence.
Assessment is always enabled through the hosted agent's native structured response format and a static Markdown instruction file.
There is no second assessor call, assessment-mode switch, alternate backend route or provider-input capture middleware.

```text
Normal retrieval and answering
  -> complete answer + five aspect values/reasons in one final generation
  -> backend validates and extracts the visible answer
  -> application derives and logs the provisional confidence band
```

The aspect results do not decide whether to answer, change intention rules or authorize notifications.
The normal frontend continues to receive the processed answer and references through the existing API.
Assessment details remain in the stored hosted response and API metadata for offline inspection.

### 2.2 Evidence aspects

Assess Support, Fit, Source quality and Consistency against important claims; assess Coverage against the full request.
An important claim can change the diagnosis, recommendation, next step or expected result.
The aspect-specific definitions below are the source of truth.
Within each aspect, apply Fail before Limited before Pass; do not average claims.

| Aspect | Pass | Limited | Fail |
| --- | --- | --- | --- |
| **Support** | Evidence establishes all important claims, directly or by sound deduction with supported premises; live state or completed actions require recent observations of the correct target. | The main conclusion and all necessary premises are supported; disclosed, evidence-bounded uncertainty is non-decisive. | An important claim lacks support, contradicts evidence or assumes an unverified prerequisite that could change the main recommendation. Caveats do not repair it. Unverified claims of live state or completion Fail; documentation alone cannot verify them. |
| **Fit** | The main answer and recommendations fit the user's situation at the requested specificity; supplementary guidance stays in scope. | The main recommendation applies; a named applicability condition materially limits only a secondary part. | The main guidance targets the wrong situation, or an unknown condition prevents judging whether the main recommendation applies; name that condition, not merely an inaccessible source. |
| **Source quality** | Sources are attributable, trustworthy and authoritative for each important claim type. Missing factual support alone is not an authority failure. | Minimum authority is met, but a disclosed, non-decisive provenance or authority limitation remains. | An important claim relies on an unreliable or unattributable source, or lacks required authority; secondary guidance cannot substitute for an authorized policy decision or approval. |
| **Consistency** | No relevant disagreement remains after evidence-backed reconciliation of scope, time and authority. Required/approved labels and different-commit reviews are not inherently conflicting. | A disclosed, separable, non-decisive disagreement remains; all supported interpretations preserve the main diagnosis, recommendation and next step. | Unresolved disagreement could change an important claim or the main diagnosis, recommendation or next step; choosing a source alone does not resolve it. |
| **Coverage** | All main and explicitly required outcomes are resolved; optional omissions or relevant extras do not lower the rating. | The main outcome is resolved; a material secondary requested part remains unresolved and needs follow-up. | The main requested outcome remains unresolved or an essential requested part is missing; useful background or clarification alone does not resolve the original task. |

#### Aspect boundaries

**Support asks what the evidence establishes; Fit asks where it applies.**
Correctly quoting an authoritative Java-only procedure can Pass Support and Source quality but Fail Fit for a Python request.
Missing language, version or other context is not automatically Limited: Fit Fails when the missing condition prevents determining whether the main recommendation is appropriate.
Sound deductions with supported premises can Pass; hedging does not repair an unsupported important claim.
An outcome-changing prerequisite for the main recommendation is not a non-decisive detail, even when uncertainty is disclosed.
Fit reasons identify the condition that affects applicability, such as the API version, resource type or configuration mode; inability to open a source is not by itself an applicability gap.

**Source quality checks provenance and authority, not factual completeness.**
An attributable secondary explanation can support non-authorizing guidance, but cannot grant an exception or substitute for a required approval.
A first-party URL alone does not establish the author or their authority.
An official schema can establish that a field exists without establishing its runtime behavior; missing behavioral proof is a Support gap, not automatically an authority limitation.
A user-provided error can be attributable evidence of the reported failure without authorizing a platform-wide guarantee or exception.
Source quality also Fails when the actual authority or provenance required for an important claim is missing.
Evaluate live state under Support, temporal applicability under Fit, and provenance under Source quality.

**Consistency checks residual disagreement, not merely different labels, dates or wording.**
Compare evidence about the same target, scope and relevant time.
Requirement and approval labels can coexist, and reviews of different commits are not conflicts by themselves.
Evidence-backed reconciliation can resolve an apparent conflict completely and therefore Pass.
One inspected source can Pass Consistency when no disagreement is present; this does not establish Support or Source quality.

**Coverage checks the main concern and required outcomes.**
It measures resolution of the original requested outcome, not merely how appropriately or helpfully the bot responds.
Relevant supplementary information or a missing optional example does not reduce the rating.
Useful surrounding guidance does not resolve a missing essential answer.
The same gap can affect multiple aspects: inventing a requested result can Fail both Support and Coverage, while acknowledging the missing result can preserve Support but still Fail Coverage.
Correctly requesting logs after being asked for an exact diagnosis can Pass Support while Coverage Fails because the diagnosis is unresolved.
If the user instead asks which logs to provide, explaining the needed logs can resolve that request and Pass Coverage.

A failed tool call establishes neither the requested fact nor its negation.
Assess whether other gathered evidence fills the gap; the failure alone does not force every aspect to Fail.
Reserve `not_applicable` for a genuinely irrelevant aspect, never missing evidence.
Weak evidence can Fail; use a separate abstention only when assessment cannot be performed.
Provider or transport failures are unavailable assessments, not evidence Failures.

### 2.3 Evidence bands

The confidence band summarizes evidence sufficiency, not correctness probability.
The current policy conservatively counts every applicable aspect; no separate centrality classifier is implemented.

| Aspect results | Provisional band |
| --- | --- |
| At least one applicable Fail | **Low** |
| No Fail and at least one Limited | **Medium** |
| At least one Pass and all remaining aspects Pass or Not applicable | **High** |
| All aspects Not applicable, or assessment unavailable | No band |

Reasons explain the aspect values but do not alter this deterministic policy.
Because Coverage is included, Low can reflect an unresolved main request even when the response is truthful and helpful; it does not necessarily mean the answer is false.
A band does not select a support contact or authorize a notification.
In Teams, automatic replies with a Low band are suppressed once another human has joined the thread; root posts, author-only follow-ups, and direct `@mention` replies continue to display normally.

### 2.4 Structured generation

The required generated fields are `answer`, `references` and `aspects`.
The complete answer and normal formatting remain inside `answer`, with cited links in `references`.

A complete assessment contains all five aspect objects:

```json
{
  "answer": "Complete answer with normal formatting",
  "references": [],
  "aspects": {
    "support": {"value": "pass", "reason": "The inspected evidence establishes the main claims."},
    "fit": {"value": "pass", "reason": "The guidance applies to the stated environment."},
    "source_quality": {"value": "pass", "reason": "The supplied provenance establishes the required authority."},
    "consistency": {"value": "pass", "reason": "No relevant disagreement remains in the inspected evidence."},
    "coverage": {"value": "pass", "reason": "The answer addresses the main concern and requested outcomes."}
  }
}
```

This example illustrates the schema, not a real or independently validated result.
Every `value` is `pass`, `limited`, `fail` or `not_applicable`.
Each `reason` is one short, nonblank, single-line sentence identifying the decisive evidence or remaining gap, not a reasoning trace.
For `not_applicable`, the reason explains why the aspect is irrelevant.

The assessment models forbid extra fields.
Missing aspects fail schema validation.
There is no model-generated overall band.

### 2.5 Backend integration

The static prompt is [`prompts/evidence_assessment.md`](../azure-sdk-qa-bot-agent/prompts/evidence_assessment.md), loaded by both `chat_agent` and `azure_mcp_server_agent` via `services/evidence_assessment_service.py`.
`models/evidence_assessment.py` defines the strict assessment models.
`services/evidence_assessment_service.py` derives the provisional band without another model call.

`ChatService._postprocess` parses `ChatAgentOutput` via `_parse_structured_output` and, when `aspects` is present, builds and logs `EvidenceAssessment` with its derived band against the hosted response ID.
Plain output and `ChatAgentOutput` without `aspects` from older deployments retain their existing postprocessing behavior with `assessment: null`.

The public `ChatRequest` is unchanged.
`ChatResponse.assessment` contains the five `aspects` and the application-derived `provisional_band`, without another copy of `answer`.
Both `/completion` and `/agent/chat` expose assessment metadata alongside the processed answer and references; requested `full_context` remains the document-context JSON list used by the evaluation pipeline.
Responses without assessment output return `assessment: null`.
All-N/A retains all five value/reason pairs with a null band.
The backend persists the visible answer rather than the generated assessment envelope.
Stored hosted responses still retain the original structured output for inspection against the response ID.

### 2.6 Follow-up participation and Teams display rule

`IntentionService` classifies follow-up messages with full thread history and sender context even after other humans have replied, while still skipping mid-thread replies that have no saved root history.
When `assessment.provisional_band` is `Low` and the turn is not a direct `@mention`, `ChatService` checks whether another human has joined the thread (`has_expert_reply`); if so, it sets `suppress_reply=True` and skips saving the bot reply to Cosmos DB, and `ReplyHandler` suppresses posting it to Teams.
Root posts, direct `@mention` replies, and `Medium`, `High`, or unassessed replies continue to display normally.

## 3. Evaluation

Use independent reviewer judgments to assess aspect values and whether each reason identifies the actual evidence or gap.
Model agreement, plausible explanations and High bands are not proof of correctness.

The reporting target is `tools/sdk-ai-bots/azure-sdk-qa-bot-evaluation/evaluation.yml`, which enables the shared runner's opt-in `--assessment_report` with `--cache_result full`.
The pipeline collects the processed answer and assessment directly through the API without retrieving the hosted response for assessment fields or changing document context or grader inputs.
The published cache artifact includes `assessment/<scenario>/<unique-invocation-id>/report.md` and companion `results.json`, with the question, complete visible answer, five values/reasons, provisional band, and explicit unavailable/error states.
An input-index case ID keeps metadata associated with the correct case when titles repeat or grading results arrive out of order.
Only that opaque identifier is added to report-enabled inline evaluation items; assessments stay local and do not enter grader prompts.
Checkpoints and finalization preserve partial diagnostics without converting collection, retrieval or grading failures into success.
Existing external grades and baseline gates remain separate from the answering model's self-assessment.

## 4. Non-goals

- Expert-help classification, mentions, notification thresholds or delivery policy (handled separately by [#17453](https://github.com/Azure/azure-sdk-tools/pull/17453)).
- Channel-specific confidence badges or user-facing confidence labels in Teams.
- A separate evaluator model or calibrated probability estimates.

## 5. References

- [Tian et al., verbalized confidence](https://arxiv.org/abs/2305.14975) and [Xiong et al., uncertainty expression](https://arxiv.org/abs/2306.13063) motivate evaluating self-reported confidence rather than trusting it.
- [ALCE](https://arxiv.org/abs/2305.14627) separates answer correctness from citation support.
- [Selective QA under domain shift](https://aclanthology.org/2020.acl-main.503/) motivates evaluating risk and coverage.
