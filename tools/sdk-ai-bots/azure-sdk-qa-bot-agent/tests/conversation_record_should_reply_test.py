"""Unit tests for conversation persistence and participant comparisons.

Hermetic: the Cosmos container is stubbed, so no real Cosmos DB is required.
"""

from __future__ import annotations

import sys
from datetime import datetime, timezone
from pathlib import Path
from unittest.mock import AsyncMock

import pytest

_PROJECT_ROOT = str(Path(__file__).resolve().parent.parent)
if _PROJECT_ROOT not in sys.path:
    sys.path.insert(0, _PROJECT_ROOT)

import services.conversation_service as conversation_service_module
from models.conversation import (
    ConversationMessage,
    ConversationMessageItem,
    ConversationType,
    Role,
)
from services.conversation_service import ConversationService
from services.intention_service import IntentionService
from utils.user_identity import hash_user_id


def _make_message_item(should_reply: bool | None = None) -> ConversationMessageItem:
    return ConversationMessageItem(
        id="msg-1",
        sender_role=Role.User,
        sender_id="user-1",
        sender_name="Mira Harper",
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
async def test_save_and_update_preserve_pseudonym(monkeypatch: pytest.MonkeyPatch) -> None:
    container = _ContainerStub(None)
    monkeypatch.setattr(
        conversation_service_module, "get_conversation_message_container",
        AsyncMock(return_value=container),
    )
    service = ConversationService()
    message = ConversationMessage.model_validate(_make_message_item().model_dump())
    saved = await service.save_conversation(message)
    assert container.upserted is not None
    assert saved.sender_id == container.upserted["sender_id"] == hash_user_id("user-1")
    assert saved.sender_id != message.sender_id
    assert saved.sender_name == container.upserted["sender_name"] == "M** H**"
    assert message.sender_name == "Mira Harper"
    container._item = container.upserted
    await service.record_should_reply("msg-1", "conv-1", ConversationType.teams_channel, True)
    assert container.upserted["sender_id"] == saved.sender_id
    assert container.upserted["sender_name"] == "M** H**"


@pytest.mark.asyncio
@pytest.mark.parametrize("role", [Role.Assistant, Role.System])
async def test_save_preserves_bot_identity(
    monkeypatch: pytest.MonkeyPatch, role: Role,
) -> None:
    container = _ContainerStub(None)
    monkeypatch.setattr(
        conversation_service_module, "get_conversation_message_container",
        AsyncMock(return_value=container),
    )
    message = ConversationMessage.model_validate(
        _make_message_item().model_dump()
    ).model_copy(update={"sender_role": role, "sender_id": "bot-id", "sender_name": "SDK Bot"})

    await ConversationService().save_conversation(message)

    assert container.upserted is not None
    assert container.upserted["sender_id"] == "bot-id"
    assert container.upserted["sender_name"] == "SDK Bot"


@pytest.mark.asyncio
@pytest.mark.parametrize("other_sender", [False, True])
async def test_hashed_thread_detects_only_other_senders(
    monkeypatch: pytest.MonkeyPatch, other_sender: bool,
) -> None:
    message = _make_message_item()

    class Container:
        async def query_items(self, *, parameters, **kwargs):
            excluded = next(p["value"] for p in parameters if p["name"] == "@user_id")
            assert excluded == hash_user_id(message.sender_id)
            if other_sender:
                yield {"sender_id": hash_user_id("user-2"), "sender_role": "user"}

    monkeypatch.setattr(
        conversation_service_module, "get_conversation_message_container",
        AsyncMock(return_value=Container()),
    )
    assert await ConversationService().has_expert_reply(
        "conv-1", ConversationType.teams_channel, message.sender_id
    ) is other_sender
    history = [message.model_copy(update={"sender_id": hash_user_id(message.sender_id)})]
    if other_sender:
        history.append(message.model_copy(update={"sender_id": hash_user_id("user-2")}))
    assert IntentionService()._has_expert_reply(history, message.sender_id) is other_sender


@pytest.mark.asyncio
async def test_record_should_reply_updates_existing_message(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    """The flag is written onto the existing saved message and upserted."""
    item = _make_message_item()
    item.sender_id = hash_user_id(item.sender_id)
    container = _ContainerStub(item.model_dump(mode="json"))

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
    assert container.upserted["sender_id"] == hash_user_id("user-1")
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
