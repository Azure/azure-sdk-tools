# Confidence-Aware Participation — Design

## Background

In Teams engineering channels, the QA bot previously stopped auto-replying to a thread as soon as any second human replied. That prevented the bot from helping when a user asked a new technical question later in the same thread, while simply removing the block risked noisy, low-confidence interruptions during active human-to-human discussions.

This design pairs two capabilities:

1. **Single-pass evidence assessment:** The hosted answering agent rates the evidence supporting its answer across five aspects alongside the answer in the same structured response, and application code deterministically derives a provisional confidence band (`High`, `Medium`, or `Low`).
2. **Confidence-aware thread participation:** `IntentionService` continues classifying follow-ups after other humans join (with sender labels and noise-control rules), and `ChatService` + `ReplyHandler` suppress automatic `Low`-band replies once a third person has joined the thread.

## Architecture

```mermaid
flowchart LR
    msg([Teams message]) --> la[Logic App<br/>/conversation/save]
    msg -->|Direct @mention| bot[Teams frontend<br/>RAGModel]
    la -->|No @mention| intent[IntentionService<br/>thread history + sender labels]
    intent -->|should_respond=false| stop([Stay silent])
    intent -->|should_respond=true| bot
    bot -->|/completion<br/>is_direct_mention| chat[ChatService]
    chat --> agent[Hosted Agent<br/>answer + references + 5 aspects]
    agent --> band[provisional_band<br/>High / Medium / Low]
    band --> low{Low band AND<br/>not direct @mention?}
    low -->|No| save[Save to Cosmos<br/>suppress_reply=false]
    low -->|Yes| third{Another human<br/>in thread?}
    third -->|No| save
    third -->|Yes| skip[Skip Cosmos save<br/>suppress_reply=true]
    save --> reply[ReplyHandler<br/>post to Teams]
    skip --> drop[ReplyHandler<br/>suppress Teams post]
```

## Evidence Assessment

### Structured generation

Both hosted agents (`chat_agent` and `azure_mcp_server_agent`) append the shared rubric at [`prompts/evidence_assessment.md`](../azure-sdk-qa-bot-agent/prompts/evidence_assessment.md) and use `ChatAgentOutput` as `response_format`. There is no second assessor model call.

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

### Evidence aspects

Each aspect is rated `pass`, `limited`, or `fail`, paired with a short single-line reason citing the decisive evidence or gap. Exact rating criteria live in [`prompts/evidence_assessment.md`](../azure-sdk-qa-bot-agent/prompts/evidence_assessment.md).

| Aspect | What it checks |
| --- | --- |
| **Support** | Whether gathered evidence establishes all important claims (including recent observations for live state). |
| **Fit** | Whether the guidance applies to the user's stated situation and specificity. |
| **Source quality** | Whether sources are attributable and authoritative for each claim type. |
| **Consistency** | Whether any relevant disagreement remains across the inspected evidence. |
| **Coverage** | Whether the user's main and explicitly required outcomes are resolved. |

### Provisional band

`services/evidence_assessment_service.py` derives `provisional_band` deterministically from `aspects` (never model-generated):

| Aspect values | `provisional_band` |
| --- | --- |
| Any `fail` | `Low` |
| No `fail`, any `limited` | `Medium` |
| All `pass` | `High` |

Because `coverage` is included, `Low` can mean the request could not be resolved even when the response is truthful and helpful; it is a measure of evidence sufficiency, not a calibrated correctness probability.

## Thread Participation & Suppression

### Intention classification after humans join

`IntentionService` no longer hard-blocks threads once another human replies. Instead, `_classify_with_llm` deduplicates the current message from saved history, prepends `[sender: <name>; id: <id>]` to human turns, and lets the classifier (`prompts/intention_classify.md`) distinguish between:

- **Respond:** New or unanswered technical questions, or substantive follow-ups to the bot's reply.
- **Stay silent:** Human helpers answering or asking diagnostic questions, active human-to-human exchanges, requests requiring human approval/authority, and mid-thread replies with no saved root history (`no_history_and_not_root_message`).

### Low-band suppression policy

When `ChatService` finishes postprocessing a turn, `_should_suppress_reply` checks whether `assessment.provisional_band == "Low"` and `not req.is_direct_mention`. Only in that case does it query `ConversationService.has_other_user_reply(conversation_id, conversation_type, user_id)` to see whether a third person (another human) has joined the thread.

| Turn type | `High` / `Medium` / unassessed | `Low` band |
| --- | --- | --- |
| Root post | Save to Cosmos, post to Teams | Save to Cosmos, post to Teams |
| Author-only follow-up (no 3rd human) | Save to Cosmos, post to Teams | Save to Cosmos, post to Teams |
| Automatic follow-up after 3rd human joined | Save to Cosmos, post to Teams | **Skip Cosmos save, suppress Teams post (`suppress_reply: true`)** |
| Direct `@mention` of the bot | Save to Cosmos, post to Teams | Save to Cosmos, post to Teams |

Skipping Cosmos DB persistence when `suppress_reply` is `true` keeps unsent bot drafts out of `IntentionService` history on subsequent turns.

## API & Component Summary

| Component | File | Role |
| --- | --- | --- |
| Rubric prompt | `azure-sdk-qa-bot-agent/prompts/evidence_assessment.md` | Shared assessment instructions loaded by both hosted agents. |
| Models & TypeSpec | `models/chat.py`, `tsp/models.tsp` | Strict `AspectResult`, `EvidenceAspects`, `EvidenceAssessment`; adds `ChatAgentOutput.aspects`, `ChatRequest.is_direct_mention`, `ChatResponse.assessment`, and `ChatResponse.suppress_reply`. |
| Band derivation | `services/evidence_assessment_service.py` | Exports `EVIDENCE_ASSESSMENT_PROMPT_PATH` and deterministic `provisional_band()`. |
| Backend orchestration | `services/chat_service.py`, `services/intention_service.py` | Parses `ChatAgentOutput`, computes `assessment` and `suppress_reply`, skips Cosmos save when suppressed, and classifies multi-human threads. |
| Teams frontend | `azure-sdk-qa-bot/src/models/RAGModel.ts`, `src/turn/ReplyHandler.ts`, `src/backend/rag.ts` | Sends `is_direct_mention` on `/completion` requests and suppresses posting when `reply.suppress_reply` is `true`. |

## Evaluation

Offline assessment reporting is opt-in via `--assessment_report` (enabled with `--cache_result full` in `azure-sdk-qa-bot-evaluation/evaluation.yml`). `AssessmentReport` (`_assessment_report.py`) validates `ChatResponse.assessment` against the backend's strict schema and writes `assessment/<scenario>/<invocation-id>/report.md` and `results.json` locally without modifying Foundry grader inputs or pass/fail gates.

### Known limitations

- **Self-assessment is not independent verification:** Model ratings can still over-rate (for example, marking `coverage: pass` on a refusal or partial answer). Treat aspect values as an operational signal and validate rubric changes with human-reviewed datasets such as `evaluation_datasets/apispecconfidence.jsonl`.
- **No user-facing confidence labels:** Assessment metadata is used only for third-person `Low`-band suppression and offline inspection, not rendered as badges in Teams.
