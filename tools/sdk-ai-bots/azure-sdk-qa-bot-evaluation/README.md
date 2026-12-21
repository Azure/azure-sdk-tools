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

### Adjudicate pipeline failures

The [Chatbot Evaluation Agent and WebJob](../azure-sdk-qa-bot-agent/README.md#chatbot-evaluation-agent)
provide read-only follow-up, separate from the Chatbot Evolution Agent. The WebJob
finds `*-failed-cases-*.json` in completed pipeline runs' `evaluation-results-*`
artifacts, calls the hosted agent once per failed row, and saves each result to Blob
Storage. New rows include the tenant used for the evaluation. Older rows require a
configured scenario-to-tenant mapping.

The agent calls the same tenant-scoped service as the bot's `/knowledge/retrieve`
endpoint. It sends the same question and passages to two independent AI judge
requests, one per answer. No passages means `unresolved`; retrieval errors fail
the case rather than silently switching to model knowledge.
Each answer gets an accuracy label and ordinal score (`1`, `0.5`, `0`, or `null`
when unverified), a separate completeness rating, and source quotations. The scores
are compared only when both answers could be scored.

The report includes the retrieved document links. For GitHub file links on `main`,
`master`, or `vNext`, it looks up the latest publicly accessible file commit and
compares its UTC date with the UTC date of the evaluation build's start. Same-day
changes, other links, missing access, or failed lookups are `unknown`. A deficient reference whose
cited evidence changed after the evaluation is flagged `reference_may_be_outdated`;
this is a lead for investigation, **not proof** that the reference relied on that
document or that the change affected the answer. The retrieval service returns
current indexed passages, not historical snapshots: verdicts reflect current
knowledge and do not establish which answer was correct on the evaluation date.

- `true_failure`: the reference is correct and complete and the bot answer has a material error or omission.
- `false_failure_bad_reference`: the bot answer is correct and complete and the reference has a material error or omission.
- `both_deficient` or `no_answer_defect`: both answers fall short or both satisfy the question, respectively.
- `routing_only` or `unresolved`: the recorded failure is routing-only, or the evidence is insufficient to settle the comparison.

The report does not change original grader results, update the dataset, or file
issues. A verdict describes the answers, not the hidden rationale for the original
grader score.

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
| `evaluation.yml` | Monday and Thursday 08:00 UTC+08:00 (00:00 UTC) on `main`, plus manual core/full evaluation for selected scenarios. |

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
python -m unittest discover -s unit_tests -p test_chatbot_evaluation_agent.py
```

## Pre-commit

```bash
pre-commit install
pre-commit run --all-files
```
