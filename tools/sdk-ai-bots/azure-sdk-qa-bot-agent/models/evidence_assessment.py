"""Answering-model evidence assessments."""

from __future__ import annotations

from typing import Literal

from pydantic import BaseModel, ConfigDict, Field, field_validator

AspectValue = Literal["pass", "limited", "fail", "not_applicable"]


class StrictAssessmentModel(BaseModel):
    """Base Pydantic model forbidding extra fields and mutation."""

    model_config = ConfigDict(extra="forbid", frozen=True)


class AspectResult(StrictAssessmentModel):
    """Single evidence aspect rating paired with a one-line explanation."""

    value: AspectValue
    reason: str = Field(
        min_length=1,
        description="One short, single-line sentence identifying the evidence or gap behind this value.",
    )

    @field_validator("reason")
    @classmethod
    def validate_reason(cls, value: str) -> str:
        """Ensure each aspect reason is nonblank and single-line."""
        reason = value.strip()
        if not reason or len(reason.splitlines()) != 1:
            raise ValueError("Each aspect reason must be nonempty and single-line.")
        return reason


class EvidenceAspects(StrictAssessmentModel):
    """All five evidence assessment aspects for a generated answer."""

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


class EvidenceAssessment(StrictAssessmentModel):
    """Assessment metadata returned alongside the processed chat answer."""

    aspects: EvidenceAspects
    provisional_band: Literal["High", "Medium", "Low"] | None
