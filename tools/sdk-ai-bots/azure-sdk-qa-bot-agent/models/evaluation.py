"""Single-case contracts for Evolution Agent analysis and validation."""

from datetime import date
from typing import Annotated, Literal

from pydantic import (
    AnyHttpUrl, BaseModel, ConfigDict, Field, StringConstraints, field_validator, model_validator,
)

from config.tenant_config import TenantID
from models.feedback import parse_issue_reference

NonEmpty = Annotated[str, StringConstraints(strip_whitespace=True, min_length=1)]


class EvaluationCase(BaseModel):
    """A single failed case with an optional expected-reference URL."""

    model_config = ConfigDict(extra="forbid", hide_input_in_errors=True)

    testcase: NonEmpty
    tenant_id: TenantID
    evaluation_date: date
    question: NonEmpty
    expected_reference_docs: list[AnyHttpUrl] | None = None
    expected: str
    actual: str
    failed_evaluators: list[NonEmpty]


class EvaluationAnalysisRequest(EvaluationCase):
    """Request for the read-only evaluation-cases skill."""

    mode: Literal["analysis"]


class EvaluationValidationRequest(EvaluationCase):
    """Request to verify a linked chatbot fix using the original evaluation case."""

    mode: Literal["validation"]
    issue_url: str

    @field_validator("issue_url")
    @classmethod
    def validate_issue_url(cls, value: str) -> str:
        parse_issue_reference(value)
        return value


class EvaluationValidationResult(BaseModel):
    """Result of replaying the case against the production chatbot."""

    model_config = ConfigDict(extra="forbid", hide_input_in_errors=True)

    testcase: NonEmpty
    status: Literal["passed", "failed", "pending"]
    trace_id: NonEmpty | None = None
    reason: NonEmpty

    @model_validator(mode="after")
    def require_trace_for_completed_validation(self) -> "EvaluationValidationResult":
        if self.status != "pending" and self.trace_id is None:
            raise ValueError("Completed validation requires a production trace ID")
        return self


class Evidence(BaseModel):
    source: NonEmpty
    quote: Annotated[str, StringConstraints(min_length=1)]


class AnswerAssessment(BaseModel):
    model_config = ConfigDict(hide_input_in_errors=True)

    accuracy: Literal["correct", "partially_correct", "incorrect", "unverified"]
    completeness: Literal["complete", "incomplete", "unverified"]
    reason: NonEmpty
    evidence: list[Evidence]

    @property
    def score(self) -> float | None:
        return {
            "correct": 1.0, "partially_correct": 0.5,
            "incorrect": 0.0, "unverified": None,
        }[self.accuracy]

    @property
    def sound(self) -> bool:
        return self.accuracy == "correct" and self.completeness == "complete"

    @property
    def deficient(self) -> bool:
        return (
            self.accuracy in {"incorrect", "partially_correct"}
            or self.completeness == "incomplete"
        )

    @property
    def invalid(self) -> bool | None:
        if self.deficient:
            return True
        if self.sound:
            return False
        return None


class ScoredAnswer(AnswerAssessment):
    accuracy_score: float | None


class DocumentHistory(BaseModel):
    status: Literal[
        "unknown", "changed_since_evaluation", "no_changes_found_since_evaluation"
    ] = "unknown"
    commit_url: str | None = None
    committed_at: str | None = None
    reason: str | None = None


class EvaluationDocument(BaseModel):
    source_id: str
    title: str
    link: str
    blob_path: str
    history: DocumentHistory


class EvaluationResult(BaseModel):
    model_config = ConfigDict(hide_input_in_errors=True)

    testcase: NonEmpty
    evaluation_date: date
    failed_evaluators: list[NonEmpty]
    verdict: Literal[
        "true_failure", "false_failure_bad_reference", "both_deficient",
        "no_answer_defect", "routing_only", "unresolved",
    ]
    case_outcome: Literal[
        "failure", "false_positive", "routing_only", "unresolved"
    ] = "unresolved"
    expected_answer_invalid: bool | None = None
    actual_answer_invalid: bool | None = None
    case_update_recommendation: str | None = None
    reason: NonEmpty
    judgment_basis: Literal["current_retrieved_knowledge"] | None = None
    accuracy_comparison: Literal["expected", "actual", "tie"] | None = None
    expected: ScoredAnswer | None = None
    actual: ScoredAnswer | None = None
    documents: list[EvaluationDocument] = Field(default_factory=list)
    reference_may_be_outdated: Literal[True] | None = None

    def triage_actions(self) -> list[Literal["chatbot_fix", "case_refinement"]]:
        """Return reviewer actions supported by the report."""
        actions: list[Literal["chatbot_fix", "case_refinement"]] = []
        if self.case_outcome == "failure":
            actions.append("chatbot_fix")
        if self.case_outcome in {"failure", "false_positive"} and self.expected_answer_invalid:
            actions.append("case_refinement")
        return actions


class CompactAnswer(BaseModel):
    answer: str
    validity: Literal["valid", "invalid"]
    reason: str | None = None

    @classmethod
    def from_assessment(cls, answer: str, assessment: ScoredAnswer) -> "CompactAnswer":
        invalid = assessment.invalid
        if invalid is None:
            raise ValueError("Cannot project an unverified answer as valid or invalid")
        return cls(
            answer=answer,
            validity="invalid" if invalid else "valid",
            reason=assessment.reason if invalid else None,
        )


class CompactCaseResult(BaseModel):
    case_results: Literal["failure", "false_positive"]
    case: str
    question: str
    expected_answer: CompactAnswer
    actual_answer: CompactAnswer

    @classmethod
    def project(cls, case: EvaluationCase, result: EvaluationResult) -> "CompactCaseResult | None":
        """Project resolved answers separately from flags about the case criteria."""
        outcome = result.case_outcome
        if outcome != "failure" and outcome != "false_positive":
            return None
        if (
            result.expected is None or result.expected.invalid is None
            or result.actual is None or result.actual.invalid is None
        ):
            return None
        return cls(
            case_results=outcome,
            case=case.testcase,
            question=case.question,
            expected_answer=CompactAnswer.from_assessment(case.expected, result.expected),
            actual_answer=CompactAnswer.from_assessment(case.actual, result.actual),
        )
