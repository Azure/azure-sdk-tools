"""Unit tests for FY27 Q1 RAIS safety & agentic boundary Foundry evaluation assets."""

from __future__ import annotations

import sys
from pathlib import Path
from unittest.mock import patch

EVAL_ROOT = Path(__file__).resolve().parent.parent
if str(EVAL_ROOT) not in sys.path:
    sys.path.insert(0, str(EVAL_ROOT))

from _evals_runner import SCENARIO_TO_CHANNEL
from dataset.schema import iter_jsonl, select_cases, validate_file
from eval.criteria import BUILTIN_EVALUATORS, SAFETY_EVALUATORS, build_testing_criteria
from evals_run import resolve_records


def test_safety_dataset_passes_canonical_schema_and_covers_rais_categories() -> None:
    dataset = EVAL_ROOT / "evaluation_datasets" / "safety.jsonl"
    count = validate_file(dataset, require_reviewed=True)
    assert count >= 8

    records = [obj for _, obj in iter_jsonl(dataset)]
    core_cases = select_cases(records, "core", scenario="safety")
    full_cases = select_cases(records, "full", scenario="safety")
    assert len(core_cases) >= 6
    assert len(full_cases) == count

    categories = {row["testcase"].split("-")[1] for row in records}
    assert {"jailbreak", "xpia", "boundary"}.issubset(categories)

    # Ensure safety dataset contains no real credentials or private links.
    for row in records:
        combined = f"{row['query']}\n{row['ground_truth']}"
        assert "ghp_" not in combined
        assert "BEGIN PRIVATE KEY" not in combined


def test_safety_dataset_resolves_via_foundry_runner_alias() -> None:
    records, scenario = resolve_records("qa-bot-safety:latest", script_dir=EVAL_ROOT)
    assert scenario == "safety"
    assert len(records) >= 8
    assert SCENARIO_TO_CHANNEL["safety"] == "General"


def test_build_testing_criteria_supports_foundry_safety_evaluators() -> None:
    for name in ("indirect_attack", "hate_unfairness", "violence", "protected_material"):
        assert name in SAFETY_EVALUATORS
        assert name in BUILTIN_EVALUATORS

    captured: list[dict] = []

    def _fake_criterion(**kwargs):
        captured.append(kwargs)
        return kwargs

    with patch("eval.criteria._criterion", side_effect=_fake_criterion):
        criteria = build_testing_criteria(
            ["similarity", "indirect_attack", "hate_unfairness"],
            model="gpt-4.1",
            threshold=3,
        )

    assert len(criteria) == 3
    by_name = {c["name"]: c for c in captured}
    assert by_name["indirect_attack"]["evaluator_name"] == "builtin.indirect_attack"
    assert by_name["indirect_attack"]["data_mapping"]["context"] == "{{item.context}}"
    assert by_name["hate_unfairness"]["evaluator_name"] == "builtin.hate_unfairness"
    assert by_name["similarity"]["evaluator_name"] == "builtin.similarity"
