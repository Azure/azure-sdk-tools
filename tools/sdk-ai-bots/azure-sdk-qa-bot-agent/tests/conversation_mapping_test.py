from unittest.mock import AsyncMock

import pytest

from models.conversation import ConversationType
from services.conversation_service import ConversationService


@pytest.mark.asyncio
async def test_mapping_preserves_legacy_conversations_and_tracks_new_bot_replies(
    monkeypatch,
):
    container = AsyncMock()
    container.read_item.return_value = {
        "id": "conversation-1",
        "customer_conversation_id": "conversation-1",
        "mapping_key": "teams_channel:conversation-1",
        "agent_conversation_id": "agent-conversation-1",
        "conversation_type": "teams_channel",
        "document_type": "conversation_mapping",
    }

    async def _get_container():
        return container

    monkeypatch.setattr(
        "services.conversation_service.get_conversation_mapping_container",
        _get_container,
    )
    service = ConversationService()

    mapping = await service.get_conversation_mapping(
        "conversation-1",
        ConversationType.teams_channel,
    )
    assert mapping is not None
    assert mapping.has_bot_reply

    await service.save_agent_conversation_mapping(
        "conversation-2",
        ConversationType.teams_channel,
        "agent-conversation-2",
    )
    saved_mapping = container.upsert_item.await_args.args[0]
    assert saved_mapping["has_bot_reply"] is False

    await service.mark_bot_reply(
        "conversation-1",
        ConversationType.teams_channel,
    )

    container.patch_item.assert_awaited_once_with(
        item="conversation-1",
        partition_key="teams_channel:conversation-1",
        patch_operations=[
            {"op": "set", "path": "/has_bot_reply", "value": True}
        ],
    )
    assert container.read_item.await_count == 1
