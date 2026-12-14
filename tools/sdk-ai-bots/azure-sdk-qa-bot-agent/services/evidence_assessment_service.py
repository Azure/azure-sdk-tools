"""Deterministic evidence-band rules."""

from __future__ import annotations

from pathlib import Path
from typing import Literal

from models.chat import EvidenceAspects

EVIDENCE_ASSESSMENT_PROMPT_PATH = (
    Path(__file__).resolve().parent.parent / "prompts" / "evidence_assessment.md"
)


def provisional_band(aspects: EvidenceAspects | None) -> Literal["High", "Medium", "Low"] | None:
    """Derive a deterministic evidence band from aspect ratings."""
    if aspects is None:
        return None
    values = {result.value for _, result in aspects.items()}
    if "fail" in values:
        return "Low"
    if "limited" in values:
        return "Medium"
    return "High"
