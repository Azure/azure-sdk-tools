"""Unit tests for route-level caller authorization in server.py."""

from __future__ import annotations

import base64
import json
from unittest.mock import AsyncMock, patch

import httpx
import pytest

from models.bot_config import ChannelConfigResponse
from models.qa_dashboard import QARecordPage


def _principal_header(*claims: tuple[str, str]) -> str:
    payload = {"claims": [{"typ": typ, "val": val} for typ, val in claims]}
    return base64.b64encode(json.dumps(payload).encode("utf-8")).decode("ascii")


_BROWSER_USER_PRINCIPAL = _principal_header(
    ("name", "Ada Lovelace"),
    ("preferred_username", "ada@microsoft.com"),
    ("appid", "frontend-app-id"),
    ("oid", "user-oid-1"),
    ("scp", "user_impersonation"),
)

_AUTHORIZED_APP_PRINCIPAL = _principal_header(
    ("appid", "frontend-app-id"),
    ("oid", "uami-oid-1"),
    ("idtyp", "app"),
)

_AUTHORIZED_OID_PRINCIPAL = _principal_header(
    ("azp", "logicapp-app-id"),
    ("oid", "logicapp-oid-1"),
    ("idtyp", "app"),
)

_AUTHORIZED_ROLE_PRINCIPAL = _principal_header(
    ("appid", "eval-spn-id"),
    ("oid", "eval-oid-1"),
    ("roles", "Backend.Service"),
    ("idtyp", "app"),
)

_UNAUTHORIZED_APP_PRINCIPAL = _principal_header(
    ("appid", "unknown-app-id"),
    ("oid", "unknown-oid-1"),
    ("idtyp", "app"),
)


_SERVICE_ROUTES = [
    ("POST", "/agent/chat", {"tenant_id": "typespec_channel_qa_bot", "message": {"role": "user", "content": "hi"}}),
    ("POST", "/completion", {"tenant_id": "typespec_channel_qa_bot", "message": {"role": "user", "content": "hi"}}),
    ("POST", "/agent/feedback", {"tenant_id": "typespec_channel_qa_bot", "messages": [], "reaction": "good"}),
    ("POST", "/feedback", {"tenant_id": "typespec_channel_qa_bot", "messages": [], "reaction": "good"}),
    (
        "POST",
        "/conversation/save",
        {
            "id": "m1",
            "tenant_id": "typespec_channel_qa_bot",
            "conversation_id": "c1",
            "content": "hello",
            "role": "user",
            "created_at": "2026-08-01T00:00:00Z",
        },
    ),
    (
        "POST",
        "/message/intention",
        {
            "tenant_id": "typespec_channel_qa_bot",
            "conversation_id": "c1",
            "message": {"role": "user", "content": "hello"},
        },
    ),
    ("POST", "/activity/convert", {"id": "msg-1"}),
    ("POST", "/knowledge/retrieve", {"tenant_id": "typespec_channel_qa_bot", "query": "sdk"}),
    ("GET", "/config/channel?channel_id=19:chan@thread.tacv2", None),
    ("GET", "/channel-mirror/targets?source_channel_id=19:chan@thread.tacv2", None),
    (
        "PUT",
        "/channel-mirror/thread-mapping",
        {
            "sourceChannelId": "c1",
            "sourceMessageId": "m1",
            "targetChannelId": "c2",
            "targetGroupId": "g2",
            "targetMessageId": "m2",
            "isFirstTarget": True,
        },
    ),
    (
        "POST",
        "/channel-mirror/thread-mapping/lookup",
        {
            "sourceChannelId": "c1",
            "sourceMessageId": "m1",
            "targetChannelId": "c2",
            "isFirstTarget": True,
        },
    ),
]


@pytest.mark.asyncio
@pytest.mark.parametrize(("method", "path", "body"), _SERVICE_ROUTES)
async def test_browser_user_receives_403_on_all_service_routes(
    monkeypatch: pytest.MonkeyPatch,
    method: str,
    path: str,
    body: dict | None,
) -> None:
    """Interactive browser users must be rejected on every service route even if appid matches."""
    import server

    monkeypatch.setenv("WEBSITE_SITE_NAME", "azuresdkqabot-server")
    monkeypatch.setenv("ALLOWED_SERVICE_CALLER_APP_IDS", "frontend-app-id")
    monkeypatch.setenv("ALLOWED_SERVICE_CALLER_OBJECT_IDS", "logicapp-oid-1")
    monkeypatch.setenv("ALLOWED_SERVICE_CALLER_ROLES", "Backend.Service")

    transport = httpx.ASGITransport(app=server.app)
    async with httpx.AsyncClient(transport=transport, base_url="http://test") as client:
        response = await client.request(
            method,
            path,
            json=body,
            headers={"x-ms-client-principal": _BROWSER_USER_PRINCIPAL},
        )

    assert response.status_code == 403


@pytest.mark.asyncio
@pytest.mark.parametrize(("method", "path", "body"), _SERVICE_ROUTES)
async def test_unauthorized_service_app_receives_403(
    monkeypatch: pytest.MonkeyPatch,
    method: str,
    path: str,
    body: dict | None,
) -> None:
    import server

    monkeypatch.setenv("WEBSITE_SITE_NAME", "azuresdkqabot-server")
    monkeypatch.setenv("ALLOWED_SERVICE_CALLER_APP_IDS", "frontend-app-id")

    transport = httpx.ASGITransport(app=server.app)
    async with httpx.AsyncClient(transport=transport, base_url="http://test") as client:
        response = await client.request(
            method,
            path,
            json=body,
            headers={"x-ms-client-principal": _UNAUTHORIZED_APP_PRINCIPAL},
        )

    assert response.status_code == 403


@pytest.mark.asyncio
async def test_missing_principal_on_app_service_returns_401(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    import server

    monkeypatch.setenv("WEBSITE_SITE_NAME", "azuresdkqabot-server")
    monkeypatch.setenv("ALLOWED_SERVICE_CALLER_APP_IDS", "frontend-app-id")

    transport = httpx.ASGITransport(app=server.app)
    async with httpx.AsyncClient(transport=transport, base_url="http://test") as client:
        service_resp = await client.get("/config/channel?channel_id=c1")
        dashboard_resp = await client.get("/api/dashboard/me")
        ping_resp = await client.get("/ping")

    assert service_resp.status_code == 401
    assert dashboard_resp.status_code == 401
    assert ping_resp.status_code == 200


@pytest.mark.asyncio
async def test_hosted_app_service_fails_closed_when_allowlist_unconfigured(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    import server

    monkeypatch.setenv("WEBSITE_SITE_NAME", "azuresdkqabot-server")
    monkeypatch.delenv("ALLOWED_SERVICE_CALLER_APP_IDS", raising=False)
    monkeypatch.delenv("ALLOWED_SERVICE_CALLER_OBJECT_IDS", raising=False)
    monkeypatch.delenv("ALLOWED_SERVICE_CALLER_ROLES", raising=False)

    transport = httpx.ASGITransport(app=server.app)
    async with httpx.AsyncClient(transport=transport, base_url="http://test") as client:
        response = await client.get(
            "/config/channel?channel_id=c1",
            headers={"x-ms-client-principal": _AUTHORIZED_APP_PRINCIPAL},
        )

    assert response.status_code == 403


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "principal",
    [
        _AUTHORIZED_APP_PRINCIPAL,
        _AUTHORIZED_OID_PRINCIPAL,
        _AUTHORIZED_ROLE_PRINCIPAL,
    ],
)
async def test_allowlisted_service_identities_succeed(
    monkeypatch: pytest.MonkeyPatch,
    principal: str,
) -> None:
    import server

    monkeypatch.setenv("WEBSITE_SITE_NAME", "azuresdkqabot-server")
    monkeypatch.setenv("ALLOWED_SERVICE_CALLER_APP_IDS", "frontend-app-id")
    monkeypatch.setenv("ALLOWED_SERVICE_CALLER_OBJECT_IDS", "logicapp-oid-1")
    monkeypatch.setenv("ALLOWED_SERVICE_CALLER_ROLES", "Backend.Service")

    bot_config_service = AsyncMock()
    bot_config_service.get_channel_config.return_value = ChannelConfigResponse(
        channel_id="c1",
        tenant_id="typespec_channel_qa_bot",
    )

    with patch.object(server, "_bot_config_service", bot_config_service):
        transport = httpx.ASGITransport(app=server.app)
        async with httpx.AsyncClient(transport=transport, base_url="http://test") as client:
            response = await client.get(
                "/config/channel?channel_id=c1",
                headers={"x-ms-client-principal": principal},
            )

    assert response.status_code == 200
    bot_config_service.get_channel_config.assert_awaited_once_with("c1")


@pytest.mark.asyncio
async def test_browser_user_can_read_dashboard_but_not_write_conversations(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    import server

    monkeypatch.setenv("WEBSITE_SITE_NAME", "azuresdkqabot-server")
    monkeypatch.setenv("ALLOWED_SERVICE_CALLER_APP_IDS", "frontend-app-id")

    dashboard_service = AsyncMock()
    dashboard_service.list_records.return_value = QARecordPage(
        items=[],
        total=0,
        page=1,
        page_size=50,
        channels=[],
    )

    with patch.object(server, "_qa_dashboard_service", dashboard_service):
        transport = httpx.ASGITransport(app=server.app)
        async with httpx.AsyncClient(transport=transport, base_url="http://test") as client:
            dashboard_resp = await client.get(
                "/api/dashboard/qa-records",
                headers={"x-ms-client-principal": _BROWSER_USER_PRINCIPAL},
            )
            me_resp = await client.get(
                "/api/dashboard/me",
                headers={"x-ms-client-principal": _BROWSER_USER_PRINCIPAL},
            )
            save_resp = await client.post(
                "/conversation/save",
                json={
                    "id": "m1",
                    "tenant_id": "typespec_channel_qa_bot",
                    "conversation_id": "c1",
                    "content": "injected",
                    "role": "user",
                    "created_at": "2026-08-01T00:00:00Z",
                },
                headers={"x-ms-client-principal": _BROWSER_USER_PRINCIPAL},
            )

    assert dashboard_resp.status_code == 200
    assert me_resp.status_code == 200
    assert me_resp.json() == {"authenticated": True, "display_name": "Ada Lovelace"}
    assert save_resp.status_code == 403


@pytest.mark.asyncio
async def test_dashboard_role_allowlist_blocks_unauthorized_user(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    import server

    monkeypatch.setenv("WEBSITE_SITE_NAME", "azuresdkqabot-server")
    monkeypatch.setenv("ALLOWED_DASHBOARD_ROLES", "Dashboard.Reader")

    authorized_reader = _principal_header(
        ("name", "Grace Hopper"),
        ("preferred_username", "grace@microsoft.com"),
        ("roles", "Dashboard.Reader"),
        ("scp", "user_impersonation"),
    )

    transport = httpx.ASGITransport(app=server.app)
    async with httpx.AsyncClient(transport=transport, base_url="http://test") as client:
        denied = await client.get(
            "/api/dashboard/me",
            headers={"x-ms-client-principal": _BROWSER_USER_PRINCIPAL},
        )
        allowed = await client.get(
            "/api/dashboard/me",
            headers={"x-ms-client-principal": authorized_reader},
        )

    assert denied.status_code == 403
    assert allowed.status_code == 200
    assert allowed.json()["display_name"] == "Grace Hopper"


@pytest.mark.asyncio
async def test_browser_id_token_without_optional_user_claims_receives_403_on_service_routes(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    """A browser ID token missing scp/idtyp/username/email claims must not pass service auth."""
    import server

    monkeypatch.setenv("WEBSITE_SITE_NAME", "azuresdkqabot-server")
    monkeypatch.setenv("ALLOWED_SERVICE_CALLER_ROLES", "Backend.Service")

    minimal_browser_principal = _principal_header(
        ("oid", "user-oid-2"),
        ("roles", "Backend.Service"),
    )

    transport = httpx.ASGITransport(app=server.app)
    async with httpx.AsyncClient(transport=transport, base_url="http://test") as client:
        response = await client.get(
            "/config/channel?channel_id=c1",
            headers={"x-ms-client-principal": minimal_browser_principal},
        )

    assert response.status_code == 403


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "app_principal",
    [_UNAUTHORIZED_APP_PRINCIPAL, _AUTHORIZED_APP_PRINCIPAL],
)
async def test_app_only_caller_receives_403_on_dashboard_with_default_config(
    monkeypatch: pytest.MonkeyPatch,
    app_principal: str,
) -> None:
    """App-only principals must be rejected on dashboard routes even when role/group allowlists are unset."""
    import server

    monkeypatch.setenv("WEBSITE_SITE_NAME", "azuresdkqabot-server")
    monkeypatch.delenv("ALLOWED_DASHBOARD_ROLES", raising=False)
    monkeypatch.delenv("ALLOWED_DASHBOARD_GROUPS", raising=False)

    transport = httpx.ASGITransport(app=server.app)
    async with httpx.AsyncClient(transport=transport, base_url="http://test") as client:
        records_resp = await client.get(
            "/api/dashboard/qa-records",
            headers={"x-ms-client-principal": app_principal},
        )
        me_resp = await client.get(
            "/api/dashboard/me",
            headers={"x-ms-client-principal": app_principal},
        )

    assert records_resp.status_code == 403
    assert me_resp.status_code == 403


@pytest.mark.asyncio
async def test_local_run_without_easyauth_bypasses_auth_even_with_shared_allowlists(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    """Local runs (evaluation.yml, local dev) using shared dev App Config must not 401 without EasyAuth."""
    import server

    monkeypatch.delenv("WEBSITE_SITE_NAME", raising=False)
    monkeypatch.delenv("AUTH_ENFORCE_ROUTE_AUTH", raising=False)
    monkeypatch.setenv("ALLOWED_SERVICE_CALLER_APP_IDS", "frontend-app-id")
    monkeypatch.setenv("ALLOWED_SERVICE_CALLER_OBJECT_IDS", "logicapp-oid-1")
    monkeypatch.setenv("ALLOWED_DASHBOARD_ROLES", "Dashboard.Reader")

    bot_config_service = AsyncMock()
    bot_config_service.get_channel_config.return_value = ChannelConfigResponse(
        channel_id="c1",
        tenant_id="typespec_channel_qa_bot",
    )

    with patch.object(server, "_bot_config_service", bot_config_service):
        transport = httpx.ASGITransport(app=server.app)
        async with httpx.AsyncClient(transport=transport, base_url="http://test") as client:
            service_resp = await client.get("/config/channel?channel_id=c1")
            dashboard_resp = await client.get("/api/dashboard/me")
            # Sending an EasyAuth header locally still enforces route authorization.
            rejected_resp = await client.get(
                "/config/channel?channel_id=c1",
                headers={"x-ms-client-principal": _BROWSER_USER_PRINCIPAL},
            )

    assert service_resp.status_code == 200
    assert dashboard_resp.status_code == 200
    assert rejected_resp.status_code == 403


@pytest.mark.asyncio
async def test_local_run_enforces_auth_when_explicitly_enabled(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    import server

    monkeypatch.delenv("WEBSITE_SITE_NAME", raising=False)
    monkeypatch.setenv("AUTH_ENFORCE_ROUTE_AUTH", "true")

    transport = httpx.ASGITransport(app=server.app)
    async with httpx.AsyncClient(transport=transport, base_url="http://test") as client:
        service_resp = await client.get("/config/channel?channel_id=c1")
        dashboard_resp = await client.get("/api/dashboard/me")

    assert service_resp.status_code == 401
    assert dashboard_resp.status_code == 401


@pytest.mark.asyncio
async def test_malformed_principal_header_returns_403(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    import server

    monkeypatch.setenv("WEBSITE_SITE_NAME", "azuresdkqabot-server")
    monkeypatch.setenv("ALLOWED_SERVICE_CALLER_APP_IDS", "frontend-app-id")

    transport = httpx.ASGITransport(app=server.app)
    async with httpx.AsyncClient(transport=transport, base_url="http://test") as client:
        service_resp = await client.get(
            "/config/channel?channel_id=c1",
            headers={"x-ms-client-principal": "not-valid-base64!!!"},
        )
        dashboard_resp = await client.get(
            "/api/dashboard/me",
            headers={"x-ms-client-principal": "not-valid-base64!!!"},
        )

    assert service_resp.status_code == 403
    assert dashboard_resp.status_code == 403


@pytest.mark.asyncio
async def test_allowlisted_service_caller_succeeds_on_channel_mirror_routes(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    import server
    from services import channel_mirror_service as mirror

    monkeypatch.setenv("WEBSITE_SITE_NAME", "azuresdkqabot-server")
    monkeypatch.setenv("ALLOWED_SERVICE_CALLER_OBJECT_IDS", "logicapp-oid-1")

    get_targets = AsyncMock(return_value=[])
    monkeypatch.setattr(mirror, "get_mirror_targets", get_targets)

    transport = httpx.ASGITransport(app=server.app)
    async with httpx.AsyncClient(transport=transport, base_url="http://test") as client:
        unauth_resp = await client.get("/channel-mirror/targets?source_channel_id=c1")
        allowed_resp = await client.get(
            "/channel-mirror/targets?source_channel_id=c1",
            headers={"x-ms-client-principal": _AUTHORIZED_OID_PRINCIPAL},
        )

    assert unauth_resp.status_code == 401
    assert allowed_resp.status_code == 200
    assert allowed_resp.json() == []
    get_targets.assert_awaited_once_with("c1")

