"""Unit tests for recording the should_reply flag during intention classification.

These tests are hermetic: they stub the conversation service so no Cosmos DB
or LLM access is required.
"""

from __future__ import annotations

import sys
from pathlib import Path

import pytest

_PROJECT_ROOT = str(Path(__file__).resolve().parent.parent)
if _PROJECT_ROOT not in sys.path:
    sys.path.insert(0, _PROJECT_ROOT)

from models.chat import Message
from models.conversation import ConversationType, Role
from models.intention import IntentionRequest, IntentionResponse
from services.intention_service import IntentionService


def _make_service() -> IntentionService:
    """Build an IntentionService without loading the classify prompt from disk."""
    service = IntentionService.__new__(IntentionService)
    return service


@pytest.mark.asyncio
async def test_record_should_reply_persists_decision() -> None:
    """When message id and conversation metadata are present, should_reply is recorded."""
    service = _make_service()
    recorded: dict[str, object] = {}

    class _ConversationServiceStub:
        async def record_should_reply(
            self,
            message_id: str,
            conversation_id: str,
            conversation_type: ConversationType,
            should_reply: bool,
        ) -> None:
            recorded.update(
                message_id=message_id,
                conversation_id=conversation_id,
                conversation_type=conversation_type,
                should_reply=should_reply,
            )

    service._conversation_service = _ConversationServiceStub()

    req = IntentionRequest(
        message=Message(id="msg-1", role=Role.User, content="Why does my build fail?"),
        conversation_id="conv-1",
        conversation_type=ConversationType.teams_channel,
    )
    response = IntentionResponse(should_respond=True, reason="in_scope")

    await service._record_should_reply(req, response)

    assert recorded == {
        "message_id": "msg-1",
        "conversation_id": "conv-1",
        "conversation_type": ConversationType.teams_channel,
        "should_reply": True,
    }


@pytest.mark.asyncio
async def test_record_should_reply_skipped_without_message_id() -> None:
    """Without a message id the recording is skipped (no record call)."""
    service = _make_service()
    called = False

    class _ConversationServiceStub:
        async def record_should_reply(self, *args, **kwargs) -> None:
            nonlocal called
            called = True

    service._conversation_service = _ConversationServiceStub()

    req = IntentionRequest(
        message=Message(role=Role.User, content="Hello"),
        conversation_id="conv-1",
        conversation_type=ConversationType.teams_channel,
    )
    response = IntentionResponse(should_respond=False, reason="casual")

    await service._record_should_reply(req, response)

    assert called is False


@pytest.mark.asyncio
async def test_record_should_reply_swallows_errors() -> None:
    """Recording failures must not propagate and break the intention response."""
    service = _make_service()

    class _ConversationServiceStub:
        async def record_should_reply(self, *args, **kwargs) -> None:
            raise RuntimeError("cosmos unavailable")

    service._conversation_service = _ConversationServiceStub()

    req = IntentionRequest(
        message=Message(id="msg-1", role=Role.User, content="Question?"),
        conversation_id="conv-1",
        conversation_type=ConversationType.teams_channel,
    )
    response = IntentionResponse(should_respond=True, reason="in_scope")

    # Should not raise.
    await service._record_should_reply(req, response)


@pytest.mark.asyncio
async def test_classify_allows_llm_classification_after_humans_join() -> None:
    """Human replies in thread history must not hard-block follow-up classification."""
    from datetime import datetime, timezone
    from unittest.mock import AsyncMock

    from models.conversation import ConversationMessageItem

    service = _make_service()
    history = [
        ConversationMessageItem(
            id="root-1",
            tenant_id="api_spec_review_bot",
            sender_role=Role.User,
            sender_id="author-1",
            sender_name="Author",
            content="Initial question",
            created_at=datetime.now(timezone.utc),
            conversation_id="19:chan@thread.tacv2;messageid=root-1",
            conversation_type=ConversationType.teams_channel,
            conversation_partition="teams_channel:19:chan@thread.tacv2;messageid=root-1",
        ),
        ConversationMessageItem(
            id="reply-2",
            tenant_id="api_spec_review_bot",
            sender_role=Role.User,
            sender_id="expert-1",
            sender_name="Expert",
            content="Try checking the pipeline.",
            created_at=datetime.now(timezone.utc),
            conversation_id="19:chan@thread.tacv2;messageid=root-1",
            conversation_type=ConversationType.teams_channel,
            conversation_partition="teams_channel:19:chan@thread.tacv2;messageid=root-1",
        ),
    ]

    class _ConversationServiceStub:
        async def get_messages_by_conversation_id(self, *_args, **_kwargs):
            return history

    service._conversation_service = _ConversationServiceStub()
    service._classify_with_llm = AsyncMock(
        return_value=IntentionResponse(should_respond=True, reason="new_technical_question")
    )

    req = IntentionRequest(
        message=Message(
            id="reply-3",
            role=Role.User,
            content="How do I configure TypeSpec suppression for this rule?",
            user_id="author-1",
            user_name="Author",
        ),
        conversation_id="19:chan@thread.tacv2;messageid=root-1",
        conversation_type=ConversationType.teams_channel,
    )

    resp = await service._classify(req)

    assert resp.should_respond is True
    assert resp.reason == "new_technical_question"
    service._classify_with_llm.assert_awaited_once_with(req, history)


@pytest.mark.asyncio
async def test_classify_still_skips_mid_thread_reply_without_prior_history() -> None:
    """Mid-thread replies with no saved root history remain blocked."""
    service = _make_service()

    class _ConversationServiceStub:
        async def get_messages_by_conversation_id(self, *_args, **_kwargs):
            return []

    service._conversation_service = _ConversationServiceStub()
    req = IntentionRequest(
        message=Message(id="reply-2", role=Role.User, content="Any update?", user_id="author-1"),
        conversation_id="19:chan@thread.tacv2;messageid=root-1",
        conversation_type=ConversationType.teams_channel,
    )

    resp = await service._classify(req)

    assert resp.should_respond is False
    assert resp.reason == "no_history_and_not_root_message"
