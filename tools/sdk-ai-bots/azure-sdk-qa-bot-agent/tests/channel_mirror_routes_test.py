import base64
import json
from unittest.mock import AsyncMock

import httpx
import pytest
from fastapi import FastAPI

from channel_mirror_routes import router
from config import app_config
from services import channel_mirror_service as mirror


_WRITER_ID = "11111111-1111-4111-8111-111111111111"
_OTHER_ID = "22222222-2222-4222-8222-222222222222"
_OBJECT_ID_CLAIM = "http://schemas.microsoft.com/identity/claims/objectidentifier"
_MAPPING = {
    "sourceChannelId": "source",
    "sourceMessageId": "root",
    "targetChannelId": "target",
    "targetMessageId": "message",
    "targetGroupId": "group",
    "isFirstTarget": True,
}


def _principal(*claims: tuple[str, str], provider: str = "aad") -> str:
    data = {"auth_typ": provider, "claims": [{"typ": typ, "val": val} for typ, val in claims]}
    return base64.b64encode(json.dumps(data).encode()).decode()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("allowed", "principal", "expected"),
    [
        (_WRITER_ID, _principal(("oid", _WRITER_ID)), 204),
        (f"{_OTHER_ID}, {_WRITER_ID}", _principal((_OBJECT_ID_CLAIM, _WRITER_ID)), 204),
        (_WRITER_ID, _principal(("oid", _OTHER_ID)), 403),
        (_WRITER_ID, None, 403),
        (_WRITER_ID, "not base64", 403),
        (_WRITER_ID, _principal(("appid", _WRITER_ID)), 403),
        (_WRITER_ID, base64.b64encode(b'{"auth_typ":"aad","claims":[{"typ":"oid","val":123}]}').decode(), 403),
        (_WRITER_ID, _principal(("oid", _WRITER_ID), provider="other"), 403),
        (_WRITER_ID, _principal(("oid", _WRITER_ID), (_OBJECT_ID_CLAIM, _OTHER_ID)), 403),
        ("", _principal(("oid", _WRITER_ID)), 403),
        ("not-a-uuid", _principal(("oid", _WRITER_ID)), 403),
    ],
)
async def test_mapping_write_authorization(monkeypatch, allowed, principal, expected):
    monkeypatch.setattr(app_config, "_settings", {"MIRROR_MAPPING_WRITER_OBJECT_IDS": allowed})
    container = AsyncMock()
    get_container = AsyncMock(return_value=container)
    monkeypatch.setattr(mirror, "get_mirror_mapping_container", get_container)
    app = FastAPI()
    app.include_router(router)
    headers = {"x-ms-client-principal": principal} if principal else {}
    async with httpx.AsyncClient(transport=httpx.ASGITransport(app=app), base_url="http://test") as client:
        response = await client.put("/channel-mirror/thread-mapping", json=_MAPPING, headers=headers)

    assert response.status_code == expected
    if expected == 204:
        get_container.assert_awaited_once()
        container.upsert_item.assert_awaited_once()
    else:
        get_container.assert_not_awaited()
        container.upsert_item.assert_not_awaited()


@pytest.mark.asyncio
async def test_mapping_write_denied_when_configuration_is_missing(monkeypatch):
    monkeypatch.setattr(app_config, "_settings", {})
    get_container = AsyncMock()
    monkeypatch.setattr(mirror, "get_mirror_mapping_container", get_container)
    app = FastAPI()
    app.include_router(router)
    async with httpx.AsyncClient(transport=httpx.ASGITransport(app=app), base_url="http://test") as client:
        response = await client.put(
            "/channel-mirror/thread-mapping",
            json=_MAPPING,
            headers={"x-ms-client-principal": _principal(("oid", _WRITER_ID))},
        )

    assert response.status_code == 403
    get_container.assert_not_awaited()
