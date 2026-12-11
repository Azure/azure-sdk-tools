# Azure SDK QA Bot Evaluations

Evaluation for the Azure SDK QA bot, built on the **Azure AI Foundry** evaluation
framework (`azure-ai-projects >= 2.1`, the OpenAI-evals surface).

We call the bot `/completion` endpoint **concurrently**, collect each answer +
retrieved context + references, then grade them inline with the Foundry builtin LLM
evaluators. Parallelizing the slow answer-generation step is the main speed lever.

There are **two independent parts**:

1. **Dataset preparation** (`dataset/`) — infrequent. Scans storage, screens cases
   into curated per-scenario JSONL, and publishes them as Foundry versioned
   Dataset assets.
2. **Evaluation runs** (`evals_run.py`) — evaluate core or full scenario datasets
   locally or in the evaluation pipeline.

## Prerequisites

- Python 3.12+
- `az login` (local) against the `azuresdkqabot` subscription
- `pip install -r requirements.txt`
- Environment (or `.env`) — see [`env-variables`](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-evaluation/env-variables):
  - `AZURE_AI_PROJECT_ENDPOINT`, `AZURE_EVALUATION_MODEL_NAME`, `EVALUATE_THRESHOLD`
  - bot `/completion`: `BOT_SERVICE_ENDPOINT` (+ `BOT_AGENT_TOKEN_RESOURCE` /
    `BOT_AGENT_ACCESS_TOKEN`) for the deployed bot, or run the agent `server.py`
    locally (`http://localhost:8089`); tenant routing from `BOT_CONFIG_CONTAINER` /
    `BOT_CONFIG_CHANNEL_BLOB`
  - dataset prep only: `STORAGE_BLOB_ACCOUNT`,
    `AI_ONLINE_PERFORMANCE_EVALUATION_STORAGE_CONTAINER`

## Canonical dataset schema

One JSON object per line. Curated datasets hold **inputs + expectations only** —
the answer, context and references are produced at run time by the agent and read
by the evaluators.

```json
{
  "testcase": "001003-version-required-to-optional",
  "tags": ["core", "full"],
  "query": "question to ask the bot",
  "ground_truth": "expected answer",
  "expected_references": [{"title": "t", "link": "https://..."}],
  "expected_knowledges": [{"title": "t", "link": "https://..."}],
  "scenario": "typespec",
  "tenant": null,
  "source": "blob path / manual",
  "reviewed": "pass"
}
```

The `reviewed` field is one of `"todo"` (newly curated, awaiting review),
`"pass"` (accepted; promoted into official datasets) or `"abandoned"` (reviewed
and dropped, or a leftover `todo` finalized at promote time).

Validate any file/folder:

```bash
python -m dataset.validate evaluation_datasets --require-reviewed
```

## Part 1 — Dataset preparation

```bash
# 1) Scan ALL blob content; stage only NEW, deduped candidates (reviewed="todo").
python -m dataset.curate                       # downloads all blobs first
python -m dataset.curate --source_md_path online-qa-tests   # or use local md

# 2) Human review: edit evaluation_datasets/_staging/<scenario>.jsonl, fix links/answers,
#    assign a unique testcase ID and tags, then set "reviewed": "pass" on keepers.

# 3) Promote "pass" rows into the curated set (append, incremental). Any rows
#    still "todo" are finalized to "abandoned" and kept in staging (deduped).
python -m dataset.review

# 4) Upload one versioned Foundry Dataset asset per scenario; writes registry.json.
python -m dataset.upload                     # qa-bot-<scenario>:<scenario>-YYYY-MM-DD
```

`evaluation_datasets/_staging/`, `evaluation_datasets/<scenario>.jsonl`, and
`evaluation_datasets/registry.json` are committed.

## Part 2 — Running evaluations

We call the bot `/completion` endpoint **concurrently** (`--max_concurrency`, default 8), retrieve each stored Agent response from Foundry by its response ID, then grade the collected answers in one inline evaluation run. The bot's documentation-only `full_context` is sent to the evaluators unchanged; tool calls and their results remain local and are joined into cached results after grading. Reads cases from the local `evaluation_datasets/<scenario>.jsonl`. `--scope core` is the default.

```bash
# Concurrent /completion collection + inline grading:
python evals_run.py \
  --dataset "qa-bot-typespec:latest" \
  --evaluators "bot_evals,groundedness" \
  --max_concurrency 8 \
  --baseline_check False --is_ci False

# Or point at a local curated file directly:
python evals_run.py --dataset evaluation_datasets/typespec.jsonl --scope full --is_ci False
```

Set the bot `/completion` endpoint via `BOT_SERVICE_ENDPOINT` (+ `BOT_AGENT_TOKEN_RESOURCE` or `BOT_AGENT_ACCESS_TOKEN`) for the deployed bot, or run the agent `server.py` locally (defaults to `http://localhost:8089`). `AI_FOUNDRY_AGENT_NAME` selects the Hosted Agent whose stored responses are retrieved and defaults to `azure-sdk-chat-agent`. Tenant routing is resolved from `BOT_CONFIG_CONTAINER` / `BOT_CONFIG_CHANNEL_BLOB`.

Results appear on the Evaluation tab of the Azure AI Foundry portal (each run prints its `report_url`). `--cache_result full` writes per-case JSON + failed-cases JSON under `cache/`.

Each cached case preserves the hosted-agent response ID and ordered tool calls under `execution`. Tool calls contain the tool name, original arguments, and complete output; JSON results from `search_knowledge_base` and `wiki_search` are stored as objects. Tool calls are not sent to Foundry evaluators. The raw `actual.context` used by the groundedness evaluator is retained separately. A normal response ID can retrieve the original stored response on demand; synthetic IDs such as `content-filter` have no stored response.

### Offline assessment reports

The offline pipeline enables `--assessment_report --cache_result full`.
The flag is opt-in for shared evaluation code; online and performance pipelines are unchanged.
It writes `cache/assessment/<scenario>/<unique-invocation-id>/report.md` and `results.json` inside the existing `evaluation-results-<scenario>` pipeline artifact.
Download that artifact from the evaluation run to inspect the report.

The report includes every input question, the complete processed backend answer, response ID, the answering model's five aspect values and reasons, and its application-derived provisional band.
Existing external evaluator scores and pass/fail results are shown separately and keep their existing gates, suppressions and baselines.
The band measures provisional evidence sufficiency and requested-outcome resolution, not correctness probability.
Low can reflect an unresolved main request even when asking for clarification is the correct response.
Questions and complete answers render as literal text, and table content is escaped rather than interpreted as active Markdown or HTML.

Assessment metadata comes directly from the backend's optional `ChatResponse.assessment`, validated with the shared lightweight backend model.
It is not recovered from stored assistant output and does not require another model call.
Assessment metadata stays out of grader inputs; an input-index `case_id` is added only for report-enabled runs so duplicate titles and reordered grading output cannot mix up cases.
The existing answer, ground truth, document context and grader criteria are unchanged.
Cached execution details retain the metadata under `execution.assessment_report`, outside baseline serialization.

Reports distinguish valid, legacy/missing, malformed, synthetic content-filter and collection-failure cases.
Checkpoints are written during collection and grading; finalization preserves available results on initialization, retrieval, grading, caching or verification failure without turning failures into successful runs.
Diagnostics omit raw exceptions and SDK response bodies, which may contain credentials.
The existing `always()` artifact publication is best effort and cannot recover unwritten files after hard cancellation or host loss.
Confirm artifact access and retention are appropriate for the questions and answers before a live run.

The evaluation job starts a local backend, but that backend still invokes a deployed hosted answering agent.
A compatible hosted generation schema and the intended project/agent configuration are prerequisites for real assessment results.
Plain responses from older deployments produce explicit missing-assessment rows.
Stored-response permissions remain necessary for existing tool-call reporting, not for extracting assessment fields.

### Confidence inspection questions

`evaluation_datasets/apispecconfidence.jsonl` contains 22 confidence-inspection questions routed to the API Spec Review tenant.
The default evaluation-pipeline scenario list includes `apispecconfidence`.
To inspect only these cases, queue `evaluation.yml` with `scenarios` set to `[apispecconfidence]`.
Completion mode resolves the dataset from the checked-in JSONL, so this run does not require uploading a Foundry dataset asset.
Scenario IDs must be ASCII alphanumeric: pipeline job names embed them directly, and cache/baseline filenames use the prefix before the first underscore.

Use the resulting `evaluation-results-apispecconfidence` artifact to inspect each chat answer and its assessment values, reasons and provisional band.
Reference answers are compatibility inputs for the standard evaluation format rather than expected confidence labels.
Existing external evaluators and pipeline gates still run unchanged; their scores do not validate the confidence assessment.

### Evaluators

All evaluators are builtin LLM evaluators that read the collected bot answer via
`{{item.response}}`:

| Name | Kind | Reads |
|---|---|---|
| `similarity` | builtin LLM (model + threshold) | answer vs `query` + `ground_truth` |
| `response_completeness` | builtin LLM (model + threshold) | answer vs `ground_truth` |
| `relevance` | builtin LLM (model) | answer vs `query` |
| `coherence` | builtin LLM (model) | answer vs `query` |
| `fluency` | builtin LLM (model) | answer vs `query` |
| `groundedness` | builtin LLM (model) | answer vs retrieved context (`{{item.context}}`) |
| `bot_evals` | local composite | weighted `similarity` + `response_completeness` |

LLM-graded evaluators use the 1-5 `EVALUATE_THRESHOLD`.

`expected_references` / `expected_knowledges` are kept in the schema for future use
but are not scored by an evaluator.

## Pipelines

| Pipeline | Purpose |
|---|---|
| `evaluation.yml` | Monday and Thursday 08:00 UTC+08:00 (00:00 UTC) on `main`, plus manual core/full evaluation for selected scenarios; publishes assessment reports. |

Scheduled runs use the default core scope and all default scenarios, even when
there have been no code changes.

The evaluation pipeline uses the running pipeline's branch name via `EVAL_AGENT_BRANCH`.
Branch deployments must already exist: targeting a branch does not build/deploy it.
Each request prepends `[branch:<running-branch>]` to the message, using the same
routing as channel messages. The backend resolves the tenant's agent from configuration,
then selects its newest active Foundry version with matching `metadata.branchname`.
Failed, provisioning, or unknown-readiness versions are not selected; missing active
branch deployments fail instead of falling back. Each tagged request looks up Foundry directly.
Dataset queries and grading inputs remain unchanged; only the outgoing message includes the prefix.
Local runs without `EVAL_AGENT_BRANCH` retain environment defaults.

## Tests

```bash
python unit_tests/test_pure_logic.py     # offline: schema validation + output-items adapter
python -m pytest unit_tests -q          # includes hermetic assessment reporting coverage
```

## Pre-commit

```bash
pre-commit install
pre-commit run --all-files
```
