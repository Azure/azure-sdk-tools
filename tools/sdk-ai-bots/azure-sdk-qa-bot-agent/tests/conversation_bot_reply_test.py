import pytest

from models.conversation import ConversationType
from services.conversation_service import ConversationService


class _MessageContainer:
    def __init__(self, rows: list[int]) -> None:
        self.rows = rows
        self.query: str | None = None
        self.parameters: list[dict[str, object]] | None = None
        self.partition_key: str | None = None

    def query_items(self, *, query, parameters, partition_key, max_item_count):
        self.query = query
        self.parameters = parameters
        self.partition_key = partition_key

        async def _rows():
            for row in self.rows:
                yield row

        return _rows()


@pytest.mark.asyncio
@pytest.mark.parametrize(("rows", "expected"), [([], False), ([1], True)])
async def test_has_bot_reply_queries_persisted_messages(
    monkeypatch,
    rows,
    expected,
):
    container = _MessageContainer(rows)

    async def _get_container():
        return container

    monkeypatch.setattr(
        "services.conversation_service.get_conversation_message_container",
        _get_container,
    )

    result = await ConversationService().has_bot_reply(
        "conversation-1",
        ConversationType.teams_channel,
    )

    assert result is expected
    assert container.partition_key == "teams_channel:conversation-1"
    assert "c.document_type = @dtype" in (container.query or "")
    assert "ARRAY_CONTAINS(@bot_roles, c.sender_role)" in (container.query or "")
