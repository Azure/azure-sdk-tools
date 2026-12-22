"""Unit tests for ConversationService.record_should_reply.

Hermetic: the Cosmos container is stubbed, so no real Cosmos DB is required.
"""

from __future__ import annotations

import sys
from datetime import datetime, timezone
from pathlib import Path

import pytest

_PROJECT_ROOT = str(Path(__file__).resolve().parent.parent)
if _PROJECT_ROOT not in sys.path:
    sys.path.insert(0, _PROJECT_ROOT)

import services.conversation_service as conversation_service_module
from models.conversation import (
    ConversationMessageItem,
    ConversationType,
    Role,
)
from services.conversation_service import ConversationService


def _make_message_item(should_reply: bool | None = None) -> ConversationMessageItem:
    return ConversationMessageItem(
        id="msg-1",
        sender_role=Role.User,
        sender_id="user-1",
        sender_name="Asker",
        content="Why does my TypeSpec build fail?",
        created_at=datetime.now(timezone.utc),
        conversation_id="conv-1",
        conversation_type=ConversationType.teams_channel,
        conversation_partition="teams_channel:conv-1",
        should_reply=should_reply,
    )


class _ContainerStub:
    def __init__(self, item: dict | None) -> None:
        self._item = item
        self.upserted: dict | None = None

    async def read_item(self, item: str, partition_key: str):
        if self._item is None:
            raise _NotFound()
        return self._item

    async def upsert_item(self, body: dict):
        self.upserted = body
        return body


class _NotFound(Exception):
    status_code = 404


@pytest.mark.asyncio
async def test_conversation_mapping_persists_response_chain_state(monkeypatch: pytest.MonkeyPatch) -> None:
    """Persist hybrid anchors and default absent fields for existing named conversations."""
    container = _ContainerStub(None)

    async def fake_container():
        return container

    monkeypatch.setattr(conversation_service_module, "get_conversation_mapping_container", fake_container)
    service = ConversationService()
    assert await service.get_agent_conversation_mapping("thread", ConversationType.teams_channel) is None
    for response_id in ("parent", "accepted"):
        await service.save_agent_conversation_mapping(
            "thread", ConversationType.teams_channel, "conv-existing",
            last_response_id=response_id, agent_session_id="session",
        )
        container._item = container.upserted
        mapping = await ConversationService().get_agent_conversation_mapping(
            "thread", ConversationType.teams_channel,
        )
        assert mapping is not None
        assert mapping.agent_conversation_id == "conv-existing"
        assert mapping.last_response_id == response_id
        assert mapping.agent_session_id == "session"
    assert container._item is not None
    for key in ("last_response_id", "agent_session_id"):
        del container._item[key]
    legacy = await service.get_agent_conversation_mapping("thread", ConversationType.teams_channel)
    assert legacy is not None
    assert legacy.agent_conversation_id == "conv-existing"
    assert legacy.last_response_id is None and legacy.agent_session_id is None


@pytest.mark.asyncio
async def test_record_should_reply_updates_existing_message(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    """The flag is written onto the existing saved message and upserted."""
    container = _ContainerStub(_make_message_item().model_dump(mode="json"))

    async def fake_container():
        return container

    monkeypatch.setattr(
        conversation_service_module,
        "get_conversation_message_container",
        fake_container,
    )

    await ConversationService().record_should_reply(
        "msg-1",
        "conv-1",
        ConversationType.teams_channel,
        True,
    )

    assert container.upserted is not None
    assert container.upserted["should_reply"] is True
    assert container.upserted["id"] == "msg-1"


@pytest.mark.asyncio
async def test_record_should_reply_missing_message_is_noop(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    """A 404 (message not found) does not raise and performs no upsert."""
    container = _ContainerStub(None)

    async def fake_container():
        return container

    monkeypatch.setattr(
        conversation_service_module,
        "get_conversation_message_container",
        fake_container,
    )

    await ConversationService().record_should_reply(
        "missing",
        "conv-1",
        ConversationType.teams_channel,
        False,
    )

    assert container.upserted is None
