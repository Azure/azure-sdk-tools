from unittest.mock import AsyncMock

import httpx
import pytest
from fastapi import FastAPI

from channel_mirror_routes import router
from services import channel_mirror_service as mirror


_MAPPING = {
    "sourceChannelId": "source",
    "sourceMessageId": "root",
    "targetChannelId": "target",
    "targetMessageId": "message",
    "targetGroupId": "group",
    "isFirstTarget": True,
}


@pytest.mark.asyncio
async def test_mapping_write_uses_listener_auth_pattern(monkeypatch):
    container = AsyncMock()
    get_container = AsyncMock(return_value=container)
    monkeypatch.setattr(mirror, "get_mirror_mapping_container", get_container)
    app = FastAPI()
    app.include_router(router)
    async with httpx.AsyncClient(transport=httpx.ASGITransport(app=app), base_url="http://test") as client:
        response = await client.put("/channel-mirror/thread-mapping", json=_MAPPING)

    assert response.status_code == 204
    get_container.assert_awaited_once()
    container.upsert_item.assert_awaited_once()
