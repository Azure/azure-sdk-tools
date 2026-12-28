"""Tests for GitHub App installation selection and token refresh."""

from datetime import datetime, timedelta, timezone
from unittest.mock import AsyncMock, patch

import httpx
import pytest

from tools import github_mcp_tools as github


@pytest.mark.asyncio
async def test_copilot_token_does_not_inherit_mcp_permissions(monkeypatch) -> None:
    monkeypatch.setenv("GITHUB_TOKEN", "not-for-inference")
    monkeypatch.setattr(github, "cfg", lambda key, default=None: default or "configured")
    monkeypatch.setattr(github, "_create_app_jwt", AsyncMock(return_value="jwt"))
    client = AsyncMock()
    client.__aenter__.return_value = client
    client.get.return_value = httpx.Response(
        200, request=httpx.Request("GET", github._GITHUB_API), json=[{"account": {"login": "Azure"}, "id": 1}]
    )
    client.post.return_value = httpx.Response(
        201, request=httpx.Request("POST", github._GITHUB_API), json={"token": "scoped"}
    )
    with patch.object(httpx, "AsyncClient", return_value=client):
        assert await github.get_copilot_token() == "scoped"
    assert client.post.call_args.kwargs["json"] == {
        "repositories": ["azure-sdk-tools"],
        "permissions": {"organization_copilot_requests": "read", "metadata": "read"},
    }


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("owner", "configured_owner", "expected_owner"),
    [
        (None, "Azure", "Azure"),
        (None, None, "Azure"),
        (None, "CustomOrg", "CustomOrg"),
        ("Microsoft", "Azure", "Microsoft"),
    ],
)
async def test_acquire_token_selects_installation(
    owner: str | None, configured_owner: str | None, expected_owner: str, monkeypatch
) -> None:
    settings = {
        "GITHUB_APP_ID": "app-id",
        "GITHUB_APP_KEY_NAME": "key-name",
        "GITHUB_APP_KEYVAULT_URL": "https://test.vault.azure.net",
    }
    if configured_owner is not None:
        settings["GITHUB_APP_INSTALLATION_OWNER"] = configured_owner
    monkeypatch.setattr(github, "cfg", settings.get)
    expires = datetime.now(timezone.utc) + timedelta(hours=1)
    with (
        patch.object(github, "_create_app_jwt", new=AsyncMock(return_value="jwt")),
        patch.object(
            github,
            "_get_installation_token",
            new=AsyncMock(return_value=("token", expires)),
        ) as mint,
    ):
        assert await github._acquire_github_app_token(owner) == ("token", expires)
    mint.assert_awaited_once_with("jwt", expected_owner)


@pytest.mark.asyncio
async def test_static_token_retains_precedence(monkeypatch) -> None:
    for hosted_var in (
        "ENVIRONMENT",
        "BOT_ENV",
        "WEBSITE_SITE_NAME",
        "FOUNDRY_AGENT_NAME",
        "AGENT_SERVER_PORT",
    ):
        monkeypatch.delenv(hosted_var, raising=False)
    monkeypatch.setenv("GITHUB_TOKEN", "static-token")
    with patch.object(github, "_get_github_app_token", new=AsyncMock()) as mint:
        assert await github._get_github_token("Microsoft") == ("static-token", None)
    mint.assert_not_awaited()


@pytest.mark.asyncio
async def test_static_token_does_not_refresh() -> None:
    manager = github._GitHubTokenManager("static-token", None, {}, "Microsoft")
    with patch.object(github, "_acquire_github_app_token", new=AsyncMock()) as mint:
        headers = await manager.get_headers()
    assert headers["Authorization"] == "Bearer static-token"
    mint.assert_not_awaited()


@pytest.mark.asyncio
async def test_get_token_forwards_installation(monkeypatch) -> None:
    monkeypatch.delenv("GITHUB_TOKEN", raising=False)
    expires = datetime.now(timezone.utc) + timedelta(hours=1)
    with (
        patch.object(github, "_create_app_jwt", new=AsyncMock(return_value="jwt")),
        patch.object(
            github,
            "_get_installation_token",
            new=AsyncMock(return_value=("token", expires)),
        ) as mint,
        patch.object(
            github,
            "cfg",
            side_effect=lambda key, default=None: {
                "GITHUB_APP_ID": "app-id",
                "GITHUB_APP_KEY_NAME": "key-name",
                "GITHUB_APP_KEYVAULT_URL": "https://test.vault.azure.net",
            }.get(key, default),
        ),
    ):
        assert await github._get_github_token("Microsoft") == ("token", expires)
    mint.assert_awaited_once_with("jwt", "Microsoft")


@pytest.mark.asyncio
@pytest.mark.parametrize("owner", ["Azure", "Microsoft"])
async def test_tool_preserves_installation_on_refresh(owner: str, monkeypatch) -> None:
    monkeypatch.setattr(github, "cfg", lambda key, default=None: "Azure")
    expired = datetime.now(timezone.utc) - timedelta(minutes=1)
    refreshed = datetime.now(timezone.utc) + timedelta(hours=1)
    with (
        patch.object(
            github, "_get_github_token", new=AsyncMock(return_value=("old", expired))
        ) as initial,
        patch.object(
            github, "_validate_mcp_endpoint", new=AsyncMock(return_value=True)
        ),
        patch.object(github.httpx2, "AsyncClient") as client_factory,
        patch.object(github, "MCPStreamableHTTPTool") as tool_factory,
        patch.object(
            github,
            "_acquire_github_app_token",
            new=AsyncMock(return_value=("new", refreshed)),
        ) as refresh,
    ):
        if owner == "Azure":
            await github.create_github_mcp_tool()
        else:
            await github.create_github_mcp_tool(installation_owner=owner)
        auth = client_factory.call_args.kwargs["auth"]

        async def authenticate(url: str):
            flow = auth.async_auth_flow(github.httpx2.Request("POST", url))
            try:
                return await anext(flow)
            finally:
                await flow.aclose()

        for _ in range(2):
            request = await authenticate(github._GITHUB_MCP_URL)
            assert request.headers["Authorization"] == "Bearer new"
            assert request.headers["X-MCP-Readonly"] == "true"
            assert request.headers["X-MCP-Toolsets"] == github._GITHUB_TOOLSETS
        with pytest.raises(ValueError, match="Unexpected GitHub MCP destination"):
            await authenticate("https://example.test/mcp")

        assert tool_factory.call_args.kwargs["http_client"] is client_factory.return_value
        initial.assert_awaited_once_with(owner)
        refresh.assert_awaited_once_with(owner)
