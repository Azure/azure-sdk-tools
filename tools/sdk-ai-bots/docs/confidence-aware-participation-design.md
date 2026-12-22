# Confidence-Aware Participation — Design

## Background

In Teams engineering channels, the QA bot previously stopped auto-replying to a thread as soon as any second human replied. That prevented the bot from helping when a user asked a new technical question later in the same thread, while simply removing the block risked noisy, low-confidence interruptions during active human-to-human discussions.

This design pairs two capabilities:

1. **Single-pass evidence assessment:** The hosted answering agent rates the evidence supporting its answer across five aspects alongside the answer in the same structured response, and application code deterministically derives a provisional confidence band (`High`, `Medium`, or `Low`).
2. **Confidence-aware thread participation:** `IntentionService` continues classifying follow-ups after other humans join (with sender labels and noise-control rules), and `ChatService` + `ReplyHandler` suppress automatic `Low`-band or unassessed replies once another human has joined the thread.

## Architecture

```mermaid
flowchart LR
    msg([Teams message]) --> la[Logic App<br/>/conversation/save]
    msg -->|Direct @mention| bot[Teams frontend<br/>RAGModel]
    la -->|No @mention| intent[IntentionService<br/>thread history + sender labels]
    intent -->|should_respond=false| stop([Stay silent])
    intent -->|should_respond=true| bot
    bot -->|/completion<br/>is_direct_mention + message.id| chat[ChatService<br/>shared or serialized turn admission]
    chat --> eligible{Automatic follow-up<br/>after another human joined?}
    eligible -->|No| normal[Normal hosted invocation<br/>conversation=conv_...]
    normal --> save[Save answer to Cosmos<br/>suppress_reply=false]
    eligible -->|Yes| draft[Isolated draft<br/>previous_response_id + session ID]
    draft --> low{Low band OR<br/>unassessed?}
    low -->|No| append[Append accepted input + output<br/>to original conv_...]
    append --> save
    low -->|Yes| skip[Keep original history unchanged<br/>suppress_reply=true]
    draft -->|Failure| skip
    append -->|Failure| skip
    save --> reply[ReplyHandler<br/>post to Teams]
    skip --> drop[ReplyHandler<br/>suppress Teams post]
```

## Evidence Assessment

### Structured generation

Both hosted agents (`chat_agent` and `azure_mcp_server_agent`) append the shared rubric at `azure-sdk-qa-bot-agent/prompts/evidence_assessment.md` and use `ChatAgentOutput` as `response_format`. There is no second assessor model call.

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

Each aspect is rated `pass`, `limited`, or `fail`, paired with a short single-line reason citing the decisive evidence or gap. Exact rating criteria live in `azure-sdk-qa-bot-agent/prompts/evidence_assessment.md`.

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

### Suppression policy

`ChatService._is_suppressible_turn` first exempts direct `@mention`s and root posts (identified by `message.id` matching the thread's root ID), then queries `ConversationService.has_other_user_reply` for automatic follow-ups with conversation and user metadata. This check occurs before generation. Eligible turns use isolated response branches; a `Low` band or missing assessment suppresses the draft, while `High` and `Medium` drafts are appended to the original hosted conversation before being returned for posting.

| Turn type | `High` / `Medium` | `Low` band / unassessed |
| --- | --- | --- |
| Root post | Save to Cosmos, post to Teams | Save to Cosmos, post to Teams |
| Author-only follow-up (no 3rd human) | Save to Cosmos, post to Teams | Save to Cosmos, post to Teams |
| Automatic follow-up after 3rd human joined | Save to Cosmos, post to Teams | **Skip Cosmos save, suppress Teams post (`suppress_reply: true`)** |
| Direct `@mention` of the bot | Save to Cosmos, post to Teams | Save to Cosmos, post to Teams |

Skipping Cosmos DB persistence when `suppress_reply` is `true` keeps suppressed drafts out of `IntentionService` history on subsequent turns.

### Hybrid hosted history

The Teams thread ID and existing `agent_conversation_id` are preserved. Normal turns continue using `conversation=conv_...`. Before a potentially suppressible turn, `ConversationService.resolve_response_anchor` resolves the last response and its `agent_session_id`; old mappings are resolved lazily from existing hosted items without migrating or replacing their conversations.

Draft requests pass `previous_response_id` and the same hosted session ID, never `conversation`. Suppressed drafts remain retrievable by response ID but do not enter the named conversation. `ConversationService.append_accepted_turn` appends accepted drafts' original request items (including images), assistant answer, and supported function-call/result pairs to that conversation. A mapping records the accepted branch response so later drafts can continue from it; a subsequent native response takes precedence. No suppression-triggered rebuild is needed.

### Hybrid failure policy

- **Branch lookup, generation, or assessment failure:** Log the failure and return `suppress_reply=true` without appending or showing a generic Teams error.
- **Generation timeout:** Retrieve the existing response if its ID was observed; do not restart draft execution. New draft requests and append calls disable transport-level retries that could repeat writes or tools.
- **Append failure or timeout:** Attempt the append once, log the failure, and stay silent for this turn. Do not retry the append, reconcile its outcome, or persist a recovery-mode flag. Subsequent turns continue through the ordinary selection between a named-conversation invocation and an isolated draft.
- **Confirmed append:** Save the accepted response anchor for future drafts, then return the answer for Teams posting. A failure saving this metadata also logs and silences the current turn; it does not trigger an append retry.
- **Concurrent turns:** Author-only turns register as active and run concurrently, preserving normal generation behavior. When another human joins, an ETag-guarded Cosmos coordination record switches that thread to serialized admission before waiting for its already-running turns to finish. All later history-writing turns in that thread, including direct mentions exempt from suppression, participate in serialization; the coordination marker also catches requests whose participation check happened before the transition. Waiting turns read current history after admission instead of being dropped. Registrations expire after a worker crash, and the processing deadline precedes registration expiry. Other threads remain independent. This request-scoped coordination is not a durable FIFO queue or a guarantee of Teams delivery order.

Normal root-post, direct-mention, and author-only invocation/retry behavior otherwise remains unchanged. There is no permanent response-chain mode or suppression-related rebuild requirement. An accepted draft on a later eligible turn gets its own append attempt; an earlier failed turn is not replayed. Recovery for a broken hosted conversation remains separate from suppression.

## API & Component Summary

| Component | File | Role |
| --- | --- | --- |
| Rubric prompt | `azure-sdk-qa-bot-agent/prompts/evidence_assessment.md` | Shared assessment instructions loaded by both hosted agents. |
| Models & TypeSpec | `models/chat.py`, `tsp/models.tsp` | Strict `AspectResult`, `EvidenceAspects`, `EvidenceAssessment`; adds `ChatAgentOutput.aspects`, `ChatRequest.is_direct_mention`, `ChatResponse.assessment`, and `ChatResponse.suppress_reply`. |
| Band derivation | `services/evidence_assessment_service.py` | Exports `EVIDENCE_ASSESSMENT_PROMPT_PATH` and deterministic `provisional_band()`. |
| Backend orchestration | `services/chat_service.py`, `services/conversation_service.py`, `services/intention_service.py` | Classifies multi-human threads, generates isolated drafts when needed, accepts or suppresses them, and preserves existing hosted conversation IDs. |
| Teams frontend | `azure-sdk-qa-bot/src/models/RAGModel.ts`, `src/turn/ReplyHandler.ts`, `src/backend/rag.ts` | Sends `is_direct_mention` on `/completion` requests and suppresses posting when `reply.suppress_reply` is `true`. |

## Known Limitations

- **Self-assessment is not independent verification:** Model ratings can still over-rate (for example, marking `coverage: pass` on a refusal or partial answer). Treat aspect values as an operational signal rather than a calibrated correctness grade.
- **No user-facing confidence labels:** Assessment metadata is used for participation policy and log inspection, not rendered as badges in Teams.
- **Output compatibility:** Empty reasoning placeholders are omitted on append because they were not preserved in the live test. Substantive reasoning and unsupported output types cause a silent failed turn rather than claiming a lossless commit. Tool pairs were verified live; images are covered by payload-preservation tests, not live image-model tests.
- **Best-effort append consistency:** A timeout can mean the append succeeded or partially succeeded even though the current Teams reply was skipped. Later turns may therefore see an unpublished answer, miss accepted context, or encounter an incomplete tool exchange. This design deliberately does not reconcile uncertain appends or guarantee unchanged history after failures.
- **Delivery is not transactional:** Accepted history is appended before Teams delivery, preserving the existing ordering rather than adding a delivery acknowledgment protocol. A later Teams failure, process crash, or metadata-write outage can still leave accepted-but-undelivered history; the hybrid change does not provide exactly-once delivery.
