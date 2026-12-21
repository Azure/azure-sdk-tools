"""Single-case contract for the hosted chatbot evaluation agent."""

from datetime import date
from typing import Annotated, Literal

from pydantic import AnyHttpUrl, BaseModel, ConfigDict, Field, StringConstraints

from config.tenant_config import TenantID

AGENT_NAME = "azure-sdk-chatbot-evaluation-agent"
NonEmpty = Annotated[str, StringConstraints(strip_whitespace=True, min_length=1)]


class EvaluationCase(BaseModel):
    """A single failed case with an optional expected-reference URL."""

    model_config = ConfigDict(extra="forbid", hide_input_in_errors=True)

    testcase: NonEmpty
    tenant_id: TenantID
    evaluation_date: date
    question: NonEmpty
    expected_reference_doc: AnyHttpUrl | None = None
    expected: str
    actual: str
    failed_evaluators: list[NonEmpty]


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
