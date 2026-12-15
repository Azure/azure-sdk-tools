"""Unit tests for deployed Chat Agent validation tools."""

from __future__ import annotations

from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest

from models.chat import ChatResponse
from models.conversation import ConversationType
from models.identity import TeamsMention, TeamsUser
from tools.chatagent_tools import ChatAgentTools


@pytest.mark.asyncio
async def test_chat_returns_answer_and_trace_id() -> None:
    chat_service = SimpleNamespace(
        chat=AsyncMock(
            return_value=ChatResponse(
                id="response-1",
                answer="Use the corrected guidance.",
                has_result=True,
                trace_id="trace-1",
            )
        )
    )
    prod_chat_service = SimpleNamespace(chat=AsyncMock())
    result = await ChatAgentTools(
        chat_service, prod_chat_service
    ).chat(
        tenant_id="azure_typespec_authoring",
        question="What should I do?",
    )

    assert result.answer == "Use the corrected guidance."
    assert result.trace_id == "trace-1"
    assert result.mentions is None
    assert result.model_dump() == {
        "answer": "Use the corrected guidance.",
        "trace_id": "trace-1",
        "mentions": None,
    }
    request = chat_service.chat.await_args.args[0]
    assert request.conversation_id is None
    assert request.conversation_type is None
    assert request.with_full_context is False
    assert request.message.content == "What should I do?"


@pytest.mark.asyncio
async def test_chat_forwards_conversation_type_and_returns_mentions() -> None:
    mention = TeamsMention(
        text="<at>owner@microsoft.com</at>",
        mentioned=TeamsUser(
            id="11111111-2222-3333-4444-555555555555",
            name="Owner Name",
        ),
    )
    candidate = SimpleNamespace(chat=AsyncMock())
    prod = SimpleNamespace(
        chat=AsyncMock(
            return_value=ChatResponse(
                id="prod",
                answer="<at>owner@microsoft.com</at>, please review.",
                has_result=True,
                trace_id="trace-prod",
                mentions=[mention],
            )
        )
    )
    tools = ChatAgentTools(candidate, prod)

    result = await tools.chat(
        tenant_id="python_channel_qa_bot",
        question="Who can review my PR?",
        target="prod",
        conversation_type="teams_channel",
    )

    assert result.answer == "<at>owner@microsoft.com</at>, please review."
    assert result.trace_id == "trace-prod"
    assert result.mentions == [mention]
    request = prod.chat.await_args.args[0]
    assert request.conversation_id is None
    assert request.conversation_type == ConversationType.teams_channel
    candidate.chat.assert_not_awaited()


@pytest.mark.asyncio
async def test_chat_rejects_unknown_conversation_type() -> None:
    chat_service = SimpleNamespace(chat=AsyncMock())
    prod_chat_service = SimpleNamespace(chat=AsyncMock())

    with pytest.raises(ValueError, match="Unknown conversation_type"):
        await ChatAgentTools(chat_service, prod_chat_service).chat(
            tenant_id="azure_typespec_authoring",
            question="Question",
            conversation_type="invalid_channel",
        )

    chat_service.chat.assert_not_awaited()
    prod_chat_service.chat.assert_not_awaited()


@pytest.mark.asyncio
async def test_chat_routes_to_selected_environment() -> None:
    candidate = SimpleNamespace(
        chat=AsyncMock(
            return_value=ChatResponse(
                id="candidate", answer="candidate", has_result=True
            )
        )
    )
    prod = SimpleNamespace(
        chat=AsyncMock(return_value=ChatResponse(id="prod", answer="prod", has_result=True))
    )
    tools = ChatAgentTools(candidate, prod)

    result = await tools.chat(
        tenant_id="azure_typespec_authoring",
        question="What should I do?",
        target="prod",
    )

    assert result.answer == "prod"
    candidate.chat.assert_not_awaited()
    prod.chat.assert_awaited_once()


@pytest.mark.asyncio
async def test_chat_rejects_unknown_tenant() -> None:
    chat_service = SimpleNamespace(chat=AsyncMock())
    prod_chat_service = SimpleNamespace(chat=AsyncMock())

    with pytest.raises(ValueError, match="Unknown tenant_id"):
        await ChatAgentTools(chat_service, prod_chat_service).chat(
            tenant_id="unknown",
            question="Question",
        )

    chat_service.chat.assert_not_awaited()
    prod_chat_service.chat.assert_not_awaited()