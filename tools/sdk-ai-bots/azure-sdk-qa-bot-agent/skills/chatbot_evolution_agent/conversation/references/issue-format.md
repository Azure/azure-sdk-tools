# Issue format

Use this content for either provider. Only in `Azure/azure-sdk-pr`, create the issue with labels `feedback-agent`, `classification:<classification>`, and `fix-validation:pending`. During validation of an `Azure/azure-sdk-pr` issue, replace existing `fix-validation:pending`, `fix-validation:passed`, `fix-validation:failed`, or `fix-validation:skipped` labels with the single resulting label while preserving all other labels. Labels are never read by agent logic.

**Title:** `[Teams Chatbot]: <concise summary>` — the doc or behavior gap in plain, developer-facing words (no taxonomy labels or tenant names, no leading `#`).

**Body:**

```markdown
<!-- chatbot-evolution source="<source>" classification="<classification>" scope="<scope>" -->

### Description
<1–2 sentences: what the user needed and what the bot got wrong.>

### Conversation
<`conversation_link` from `fetch_conversation`, or n/a>

### Root cause
<One sentence naming the defect and why, with a source/file citation.>

### Documentation goal
- **Reusable guidance:** <1–3 sentences stating the generalized rule, applicability conditions, and rationale in domain terms, without Q&A-specific artifacts>
- **Owning location:** `<recommended blob_path or proposed path>` (<target section heading>) — <why this document and section own the concept, and how to weave into existing prose, lists, or examples>
- **Upstream:** <GitHub `owner/repo` or ADO `organization/project/repository`, plus `branch:path`, returned by `resolve_kb_source`; use the registered source folder when unavailable>
- **Source:** <the exact `link` from the selected `search_knowledge_base` result, or `n/a` when proposing a new `missing_content` document>

### Candidate validation reference
> Reference proof from the dev KB validation loop—integrate cleanly with the target document's structure and style rather than copying verbatim.
- **Validated KB document:** `<the exact blob_path updated in dev KB>`
- **Candidate summary:** <1–2 concise sentences summarizing the candidate edit validated>
- **Result:** <Passed or Failed> — <criterion-based reasoning identifying how the answer meets the requirements or the material gap that remains>
- **Trace ID:** <validation trace ID>

<If no safe candidate could be applied, keep `### Documentation goal` and replace `### Candidate validation reference` with a concise `### Remediation blocker` section. For a system defect, omit both `### Documentation goal` and `### Candidate validation reference`; when targeting an agent skill, config, or prompt file, replace them with a concise `### Suggested change` section naming the target file, entry/section, concrete change (or maintainer confirmation needed), and scope the marker to `<file>#<key>` when updating a multi-entry config.>

### Expected behavior
<Concise, grounded acceptance criteria: the required outcome, applicable constraints, and material errors to avoid. Allow supported alternatives and conditional recommendations that satisfy the user's requirements; do not prescribe exact wording, presentation order, or one canonical solution unless the verified requirements demand it.>
```
