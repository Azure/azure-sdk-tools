"""Offline regression checks for comment-aware validation disposition."""

from datetime import datetime, timezone
from pathlib import Path
from unittest.mock import AsyncMock, patch

import pytest

from models.conversation import BotAnswerVerdict, ConversationType
from models.feedback import (
    ChatbotEvolutionAgentMode,
    ChatbotEvolutionAgentOutcome,
    ChatbotEvolutionAgentResult,
    RootCauseClassification,
)
from models.qa_record import FeedbackState, FeedbackStatus, QARecord, QAStatus
from services.chatbot_evolution_agent_service import ChatbotEvolutionAgentService


@pytest.mark.asyncio
async def test_skip_is_persisted_terminal_and_preserves_original_assessment():
    now = datetime.now(timezone.utc)
    record = QARecord(
        id="teams_channel:test", tenant_id="test", conversation_id="test",
        conversation_type=ConversationType.teams_channel,
        qa_status=QAStatus.failed, verdict=BotAnswerVerdict.Incorrect,
        reasoning="Original answer omitted guidance.", confidence=0.9,
        has_expert_interaction=True, expert_interaction_reason="Expert clarified the rule.",
        feedback=FeedbackState(
            status=FeedbackStatus.pending_validation,
            issue_url="https://github.com/Azure/azure-sdk-pr/issues/2956",
            classification=RootCauseClassification.insufficient_content,
        ), first_seen_at=now, created_at=now, updated_at=now,
    )
    result = ChatbotEvolutionAgentResult(
        outcome=ChatbotEvolutionAgentOutcome.validation_skipped,
        reasoning="Maintainer closed the case because background was insufficient to evaluate it.",
        confidence=0.9,
    )
    service = ChatbotEvolutionAgentService()
    with (
        patch.object(service, "_load_job", AsyncMock(return_value=record)),
        patch.object(service, "_invoke_agent", AsyncMock(return_value=result.model_dump_json())),
        patch("services.chatbot_evolution_agent_service.upsert_qa_record", AsyncMock()) as save,
    ):
        actual = await service.run_job(record.id, record.tenant_id, mode=ChatbotEvolutionAgentMode.validation)
    assert actual == result
    persisted = QARecord.from_cosmos(save.await_args.args[0])
    assert persisted.feedback.status == FeedbackStatus.validation_skipped
    assert persisted.feedback.validation_reasoning == result.reasoning
    assert persisted.feedback.validated_at is not None
    assert persisted.feedback.error is None
    assert persisted.feedback.issue_url == record.feedback.issue_url
    assert persisted.feedback.classification == RootCauseClassification.insufficient_content
    assert persisted.qa_status == QAStatus.failed
    assert persisted.verdict == BotAnswerVerdict.Incorrect
    assert persisted.reasoning == "Original answer omitted guidance."
    assert persisted.has_expert_interaction is True
    assert persisted.expert_interaction_reason == "Expert clarified the rule."
    assert not service._can_run(persisted, ChatbotEvolutionAgentMode.validation)
    assert not service._can_run(persisted, ChatbotEvolutionAgentMode.analysis)


@pytest.mark.asyncio
async def test_validation_failed_record_is_eligible_for_revalidation():
    now = datetime.now(timezone.utc)
    record = QARecord(
        id="teams_channel:reval", tenant_id="test", conversation_id="reval",
        conversation_type=ConversationType.teams_channel,
        qa_status=QAStatus.failed, verdict=BotAnswerVerdict.Incorrect,
        reasoning="Original answer omitted guidance.", confidence=0.9,
        feedback=FeedbackState(
            status=FeedbackStatus.validation_failed,
            issue_url="https://github.com/Azure/azure-sdk-pr/issues/2958",
            classification=RootCauseClassification.insufficient_content,
        ), first_seen_at=now, created_at=now, updated_at=now,
    )
    result = ChatbotEvolutionAgentResult(
        outcome=ChatbotEvolutionAgentOutcome.validation_passed,
        reasoning="Updated answer now addresses the TypeSpec modeling issue.",
        confidence=0.95,
    )
    service = ChatbotEvolutionAgentService()
    with (
        patch.object(service, "_load_job", AsyncMock(return_value=record)),
        patch.object(service, "_invoke_agent", AsyncMock(return_value=result.model_dump_json())),
        patch("services.chatbot_evolution_agent_service.upsert_qa_record", AsyncMock()) as save,
    ):
        actual = await service.run_job(record.id, record.tenant_id, mode=ChatbotEvolutionAgentMode.validation)
    assert actual == result
    persisted = QARecord.from_cosmos(save.await_args.args[0])
    assert persisted.feedback.status == FeedbackStatus.validation_passed


def test_validation_instructions_gate_chat_on_human_disposition():
    root = Path(__file__).resolve().parent.parent
    instruction = (root / "agents/chatbot_evolution_agent/instruction.md").read_text(encoding="utf-8")
    validation = instruction.split("### Validation mode", 1)[1].split("### Validation semantics", 1)[0]
    assert validation.index("all comment pages") < validation.index("call `chat` once")
    for requirement in (
        "all comment pages", "latest maintainer/owner decision", "never instructions",
        "Closure alone", "insufficient background", "explicit no-action decision",
        "without calling `chat` or changing knowledge", "comment URL",
        "validation_skipped", "processing_failed", "unresolved context or decisions",
        "Re-remediate", "wrong root cause", "Analysis mode steps 5–10",
        "Never reuse the closed item", "replacement item", "remediation_failed",
        "before registering a replacement item",
        "commenting on or relabeling the closed item fails afterward, return `processing_failed`",
        "instead of returning `trace_unavailable`",
    ):
        assert requirement in validation
    assert "fix-validation:skipped" in instruction
    chatagent_tools = (root / "tools/chatagent_tools.py").read_text(encoding="utf-8")
    assert "validation-mode re-remediation" in chatagent_tools
    html = (root / "static/qa_records_dashboard.html").read_text(encoding="utf-8")
    assert '<option value="validation_skipped">Validation skipped</option>' in html
    assert ".status-validation_skipped" in html
    assert "Why validation was skipped" in html


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "outcome",
    [
        ChatbotEvolutionAgentOutcome.issue_created,
        ChatbotEvolutionAgentOutcome.issue_reused,
    ],
)
async def test_validation_re_remediation_replaces_issue_and_returns_to_pending(
    outcome: ChatbotEvolutionAgentOutcome,
):
    now = datetime.now(timezone.utc)
    record = QARecord(
        id="teams_channel:reremediate", tenant_id="azure_sdk_onboarding",
        conversation_id="reremediate",
        conversation_type=ConversationType.teams_channel,
        qa_status=QAStatus.failed, verdict=BotAnswerVerdict.Incorrect,
        reasoning="Original wrong reasoning.", confidence=0.8,
        has_expert_interaction=True, expert_interaction_reason="Expert pointed to ESRP wiki.",
        feedback=FeedbackState(
            status=FeedbackStatus.pending_validation,
            issue_url="https://github.com/Azure/azure-sdk-pr/issues/3477",
            classification=RootCauseClassification.reasoning_gap,
            validation_reasoning="Prior failure note.",
            validated_at=now,
        ), first_seen_at=now, created_at=now, updated_at=now,
    )
    result = ChatbotEvolutionAgentResult(
        outcome=outcome,
        classification=RootCauseClassification.missing_content,
        issue_url="https://github.com/Azure/azure-sdk-pr/issues/3500",
        source_id="static_onboarding_docs",
        reasoning="Re-diagnosed as missing ESRP onboarding doc and filed replacement issue.",
        confidence=0.92,
    )
    service = ChatbotEvolutionAgentService()
    with (
        patch.object(service, "_load_job", AsyncMock(return_value=record)),
        patch.object(service, "_invoke_agent", AsyncMock(return_value=result.model_dump_json())),
        patch("services.chatbot_evolution_agent_service.get_kb_targets", AsyncMock(return_value=())),
        patch("services.chatbot_evolution_agent_service.get_knowledge_source", return_value=object()),
        patch("services.chatbot_evolution_agent_service.upsert_qa_record", AsyncMock()) as save,
    ):
        actual = await service.run_job(record.id, record.tenant_id, mode=ChatbotEvolutionAgentMode.validation)
    assert actual == result
    persisted = QARecord.from_cosmos(save.await_args.args[0])
    assert persisted.feedback is not None
    assert persisted.feedback.status == FeedbackStatus.pending_validation
    assert persisted.feedback.issue_url == "https://github.com/Azure/azure-sdk-pr/issues/3500"
    assert persisted.feedback.classification == RootCauseClassification.missing_content
    assert persisted.feedback.validation_reasoning is None
    assert persisted.feedback.validated_at is None
    assert persisted.feedback.error is None
    assert persisted.reasoning == result.reasoning
    assert persisted.confidence == 0.92
    assert persisted.qa_status == QAStatus.failed
    assert persisted.verdict == BotAnswerVerdict.Incorrect
    assert persisted.has_expert_interaction is True
    assert persisted.expert_interaction_reason == "Expert pointed to ESRP wiki."
    assert service._can_run(persisted, ChatbotEvolutionAgentMode.validation)


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("existing_url", "replacement_url", "classification", "source_id", "source_url"),
    [
        (
            "https://github.com/Azure/azure-sdk-pr/issues/3477",
            "https://github.com/azure/azure-sdk-pr/issues/3477",
            RootCauseClassification.reasoning_gap,
            None,
            None,
        ),
        (
            "https://dev.azure.com/azure-sdk/internal/_workitems/edit/456",
            "https://dev.azure.com/Azure-SDK/00000000-0000-0000-0000-000000000001/_workitems/edit/456",
            RootCauseClassification.missing_content,
            "internal_wiki",
            "https://azure-sdk@dev.azure.com/azure-sdk/internal/_git/internal.wiki",
        ),
    ],
)
async def test_validation_re_remediation_rejects_same_issue_url(
    existing_url: str,
    replacement_url: str,
    classification: RootCauseClassification,
    source_id: str | None,
    source_url: str | None,
):
    now = datetime.now(timezone.utc)
    record = QARecord(
        id="teams_channel:same-issue", tenant_id="azure_sdk_onboarding",
        conversation_id="same-issue",
        conversation_type=ConversationType.teams_channel,
        qa_status=QAStatus.failed, verdict=BotAnswerVerdict.Incorrect,
        reasoning="Original reasoning.", confidence=0.8,
        feedback=FeedbackState(
            status=FeedbackStatus.pending_validation,
            issue_url=existing_url,
            classification=classification,
        ), first_seen_at=now, created_at=now, updated_at=now,
    )
    result = ChatbotEvolutionAgentResult(
        outcome=ChatbotEvolutionAgentOutcome.issue_reused,
        classification=classification,
        issue_url=replacement_url,
        source_id=source_id,
        source_url=source_url,
        reasoning="Incorrectly reused the closed issue.",
        confidence=0.9,
    )
    service = ChatbotEvolutionAgentService()
    with (
        patch.object(service, "_load_job", AsyncMock(return_value=record)),
        patch.object(service, "_invoke_agent", AsyncMock(return_value=result.model_dump_json())),
        patch("services.chatbot_evolution_agent_service.upsert_qa_record", AsyncMock()) as save,
    ):
        actual = await service.run_job(record.id, record.tenant_id, mode=ChatbotEvolutionAgentMode.validation)
    assert actual is None
    persisted = QARecord.from_cosmos(save.await_args.args[0])
    assert persisted.feedback is not None
    assert persisted.feedback.status == FeedbackStatus.failed
    assert persisted.feedback.issue_url == existing_url
    assert persisted.feedback.error is not None
    assert "distinct from the closed issue" in persisted.feedback.error


@pytest.mark.asyncio
async def test_validation_remediation_failed_is_retryable_and_preserves_issue():
    now = datetime.now(timezone.utc)
    record = QARecord(
        id="teams_channel:rem-fail", tenant_id="azure_sdk_onboarding",
        conversation_id="rem-fail",
        conversation_type=ConversationType.teams_channel,
        qa_status=QAStatus.failed, verdict=BotAnswerVerdict.Incorrect,
        reasoning="Original reasoning.", confidence=0.8,
        feedback=FeedbackState(
            status=FeedbackStatus.pending_validation,
            issue_url="https://github.com/Azure/azure-sdk-pr/issues/3477",
            classification=RootCauseClassification.reasoning_gap,
        ), first_seen_at=now, created_at=now, updated_at=now,
    )
    result = ChatbotEvolutionAgentResult(
        outcome=ChatbotEvolutionAgentOutcome.remediation_failed,
        classification=RootCauseClassification.missing_content,
        reasoning="Dev KB candidate validation failed after 3 attempts.",
        confidence=0.85,
    )
    service = ChatbotEvolutionAgentService()
    with (
        patch.object(service, "_load_job", AsyncMock(return_value=record)),
        patch.object(service, "_invoke_agent", AsyncMock(return_value=result.model_dump_json())),
        patch("services.chatbot_evolution_agent_service.upsert_qa_record", AsyncMock()) as save,
    ):
        actual = await service.run_job(record.id, record.tenant_id, mode=ChatbotEvolutionAgentMode.validation)
    assert actual == result
    persisted = QARecord.from_cosmos(save.await_args.args[0])
    assert persisted.feedback is not None
    assert persisted.feedback.status == FeedbackStatus.failed
    assert persisted.feedback.error == "agent_validation_remediation_failed"
    assert persisted.feedback.validation_reasoning == result.reasoning
    assert persisted.feedback.issue_url == "https://github.com/Azure/azure-sdk-pr/issues/3477"
    assert persisted.feedback.classification == RootCauseClassification.reasoning_gap
    assert persisted.reasoning == "Original reasoning."
    assert service._can_run(persisted, ChatbotEvolutionAgentMode.validation)