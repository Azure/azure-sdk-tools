"""Answering-model evidence assessments."""

from __future__ import annotations

from typing import Literal

from pydantic import BaseModel, ConfigDict, Field

AspectValue = Literal["pass", "limited", "fail", "not_applicable"]


class AspectResult(BaseModel):
    """Single evidence aspect rating paired with a one-line explanation."""

    model_config = ConfigDict(extra="forbid", frozen=True)

    value: AspectValue
    reason: str = Field(
        description="One short, single-line sentence identifying the evidence or gap behind this value.",
    )


class EvidenceAspects(BaseModel):
    """All five evidence assessment aspects for a generated answer."""

    model_config = ConfigDict(extra="forbid", frozen=True)

    support: AspectResult
    fit: AspectResult
    source_quality: AspectResult
    consistency: AspectResult
    coverage: AspectResult

    def items(self) -> tuple[tuple[str, AspectResult], ...]:
        """Return ordered ``(aspect_name, AspectResult)`` pairs."""
        return (
            ("support", self.support),
            ("fit", self.fit),
            ("source_quality", self.source_quality),
            ("consistency", self.consistency),
            ("coverage", self.coverage),
        )


class EvidenceAssessment(BaseModel):
    """Assessment metadata returned alongside the processed chat answer."""

    model_config = ConfigDict(extra="forbid", frozen=True)

    aspects: EvidenceAspects
    provisional_band: Literal["High", "Medium", "Low"] | None
