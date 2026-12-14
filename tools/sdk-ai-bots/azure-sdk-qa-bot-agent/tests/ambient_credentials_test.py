"""Unit tests for ambient credential hardening and runtime secret isolation."""

from __future__ import annotations

from unittest.mock import AsyncMock, patch

from mcp.client.stdio import DEFAULT_INHERITED_ENV_VARS
import pytest

from tools import ado_mcp_tools as ado
from tools import azsdk_mcp_tools as azsdk
from tools import github_mcp_tools as github
from utils.runtime_env import build_mcp_subprocess_env, scrub_prohibited_runtime_env


def test_scrub_prohibited_runtime_env_removes_ssh_key() -> None:
    env = {
        "SSH_PRIVATE_KEY": "c2VjcmV0",
        "GITHUB_TOKEN": "ghp_local_dev",
        "AZURE_APPCONFIG_ENDPOINT": "https://example.azconfig.io",
    }
    removed = scrub_prohibited_runtime_env(env)
    assert removed == ["SSH_PRIVATE_KEY"]
    assert "SSH_PRIVATE_KEY" not in env
    assert env["GITHUB_TOKEN"] == "ghp_local_dev"
    assert env["AZURE_APPCONFIG_ENDPOINT"] == "https://example.azconfig.io"


def test_scrub_prohibited_runtime_env_removes_github_token_on_app_service() -> None:
    env = {
        "WEBSITE_SITE_NAME": "azuresdkqabot-server",
        "SSH_PRIVATE_KEY": "c2VjcmV0",
        "GITHUB_TOKEN": "ghp_should_be_removed",
        "PATH": "/usr/bin",
    }
    removed = scrub_prohibited_runtime_env(env)
    assert set(removed) == {"SSH_PRIVATE_KEY", "GITHUB_TOKEN"}
    assert "SSH_PRIVATE_KEY" not in env
    assert "GITHUB_TOKEN" not in env
    assert env["PATH"] == "/usr/bin"


def test_build_ado_mcp_env_strips_unrelated_secrets() -> None:
    source = {
        "PATH": "/usr/local/bin:/usr/bin",
        "HOME": "/root",
        "AZURE_CLIENT_ID": "client-123",
        "IDENTITY_ENDPOINT": "http://169.254.169.254/metadata/identity",
        "IDENTITY_HEADER": "header-token",
        "HTTPS_PROXY": "http://proxy.internal:8080",
        # Sensitive unrelated vars that MUST NOT be forwarded:
        "SSH_PRIVATE_KEY": "ssh-secret",
        "GITHUB_TOKEN": "ghp_secret",
        "SYSTEM_ACCESSTOKEN": "ado-pipeline-token",
        "APPLICATIONINSIGHTS_CONNECTION_STRING": "InstrumentationKey=secret",
        "COSMOS_KEY": "cosmos-secret",
    }
    filtered = ado._build_ado_mcp_env(source)
    assert filtered == {
        "PATH": "/usr/local/bin:/usr/bin",
        "HOME": "/root",
        "AZURE_CLIENT_ID": "client-123",
        "IDENTITY_ENDPOINT": "http://169.254.169.254/metadata/identity",
        "IDENTITY_HEADER": "header-token",
        "HTTPS_PROXY": "http://proxy.internal:8080",
    }
    assert "SSH_PRIVATE_KEY" not in filtered
    assert "GITHUB_TOKEN" not in filtered
    assert "SYSTEM_ACCESSTOKEN" not in filtered
    assert "APPLICATIONINSIGHTS_CONNECTION_STRING" not in filtered
    assert "COSMOS_KEY" not in filtered


def test_build_azsdk_mcp_env_strips_unrelated_secrets() -> None:
    source = {
        "PATH": "/usr/local/bin:/usr/bin",
        "DOTNET_ROOT": "/usr/share/dotnet",
        "AZURE_CLIENT_ID": "client-123",
        "IDENTITY_ENDPOINT": "http://169.254.169.254/metadata/identity",
        "IDENTITY_HEADER": "header-token",
        "AZSDKTOOLS_COLLECT_TELEMETRY": "false",
        # Sensitive unrelated vars that MUST NOT be forwarded:
        "SSH_PRIVATE_KEY": "ssh-secret",
        "GITHUB_TOKEN": "ghp_secret",
        "OPENAI_API_KEY": "sk-secret",
        "SYSTEM_ACCESSTOKEN": "ado-pipeline-token",
        "APPLICATIONINSIGHTS_CONNECTION_STRING": "InstrumentationKey=secret",
        "COSMOS_KEY": "cosmos-secret",
    }
    filtered = azsdk._build_azsdk_mcp_env(source)
    assert filtered == {
        "PATH": "/usr/local/bin:/usr/bin",
        "DOTNET_ROOT": "/usr/share/dotnet",
        "AZURE_CLIENT_ID": "client-123",
        "IDENTITY_ENDPOINT": "http://169.254.169.254/metadata/identity",
        "IDENTITY_HEADER": "header-token",
        "AZSDKTOOLS_COLLECT_TELEMETRY": "false",
    }


def test_build_mcp_subprocess_env_handles_windows_casing() -> None:
    source = {
        "COMSPEC": r"C:\Windows\System32\cmd.exe",
        "Path": r"C:\Windows\System32",
        "GITHUB_TOKEN": "ghp_secret",
    }
    assert build_mcp_subprocess_env(source=source, case_insensitive=False) == {
        "COMSPEC": r"C:\Windows\System32\cmd.exe",
    }
    assert build_mcp_subprocess_env(source=source, case_insensitive=True) == {
        "COMSPEC": r"C:\Windows\System32\cmd.exe",
        "Path": r"C:\Windows\System32",
    }


def test_build_mcp_subprocess_env_inherits_mcp_defaults_and_blocks_bash_functions() -> None:
    source = {key: f"val-{key}" for key in DEFAULT_INHERITED_ENV_VARS}
    source["PATH"] = "() { :; }; echo pwned"
    source["AZURE_CLIENT_ID"] = "() { :; }; id"
    source["GITHUB_TOKEN"] = "ghp_secret"

    filtered = build_mcp_subprocess_env(source=source, case_insensitive=False)
    for key in DEFAULT_INHERITED_ENV_VARS:
        if key == "PATH":
            assert key not in filtered
        else:
            assert filtered[key] == f"val-{key}"
    assert "AZURE_CLIENT_ID" not in filtered
    assert "GITHUB_TOKEN" not in filtered


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("env_var", "env_val"),
    [
        ("ENVIRONMENT", "production"),
        ("ENVIRONMENT", "prod"),
        ("BOT_ENV", "prod"),
        ("WEBSITE_SITE_NAME", "azuresdkqabot-server"),
        ("FOUNDRY_AGENT_NAME", "azure-sdk-chat-agent"),
        ("AGENT_SERVER_PORT", "8088"),
    ],
)
async def test_static_github_token_rejected_in_prod_or_hosted_runtime(
    monkeypatch: pytest.MonkeyPatch,
    env_var: str,
    env_val: str,
) -> None:
    monkeypatch.setenv("GITHUB_TOKEN", "ghp_static_secret")
    monkeypatch.delenv("GITHUB_ALLOW_STATIC_TOKEN", raising=False)
    monkeypatch.delenv("ENVIRONMENT", raising=False)
    monkeypatch.delenv("BOT_ENV", raising=False)
    monkeypatch.delenv("WEBSITE_SITE_NAME", raising=False)
    monkeypatch.delenv("FOUNDRY_AGENT_NAME", raising=False)
    monkeypatch.delenv("AGENT_SERVER_PORT", raising=False)
    monkeypatch.setenv(env_var, env_val)

    with patch.object(github, "_get_github_app_token", new=AsyncMock()) as mint:
        with pytest.raises(RuntimeError, match="Static GITHUB_TOKEN is prohibited"):
            await github._get_github_token("Azure")
    mint.assert_not_awaited()


@pytest.mark.asyncio
async def test_static_github_token_never_allowed_in_production_even_with_opt_in(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setenv("GITHUB_TOKEN", "ghp_static_secret")
    monkeypatch.setenv("ENVIRONMENT", "production")
    monkeypatch.setenv("GITHUB_ALLOW_STATIC_TOKEN", "true")

    with pytest.raises(RuntimeError, match="Static GITHUB_TOKEN is prohibited"):
        await github._get_github_token("Azure")


@pytest.mark.asyncio
async def test_static_github_token_rejected_in_hosted_runtime_when_env_unset_even_with_opt_in(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.delenv("ENVIRONMENT", raising=False)
    monkeypatch.delenv("BOT_ENV", raising=False)
    monkeypatch.setenv("FOUNDRY_AGENT_NAME", "azure-sdk-chat-agent")
    monkeypatch.setenv("GITHUB_TOKEN", "ghp_debug_token")
    monkeypatch.setenv("GITHUB_ALLOW_STATIC_TOKEN", "true")

    with pytest.raises(RuntimeError, match="Static GITHUB_TOKEN is prohibited"):
        await github._get_github_token("Azure")


@pytest.mark.asyncio
async def test_static_github_token_allowed_in_explicit_non_prod_hosted_with_opt_in(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setenv("ENVIRONMENT", "dev")
    monkeypatch.delenv("BOT_ENV", raising=False)
    monkeypatch.setenv("WEBSITE_SITE_NAME", "azuresdkqabot-dev")
    monkeypatch.setenv("GITHUB_TOKEN", "ghp_debug_token")
    monkeypatch.setenv("GITHUB_ALLOW_STATIC_TOKEN", "true")

    assert await github._get_github_token("Azure") == ("ghp_debug_token", None)


@pytest.mark.asyncio
async def test_scrub_preserves_explicit_non_prod_hosted_token_for_acquisition(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setenv("ENVIRONMENT", "dev")
    monkeypatch.delenv("BOT_ENV", raising=False)
    monkeypatch.setenv("WEBSITE_SITE_NAME", "azuresdkqabot-dev")
    monkeypatch.setenv("SSH_PRIVATE_KEY", "c2VjcmV0")
    monkeypatch.setenv("GITHUB_TOKEN", "ghp_debug_token")
    monkeypatch.setenv("GITHUB_ALLOW_STATIC_TOKEN", "true")

    removed = scrub_prohibited_runtime_env()
    assert removed == ["SSH_PRIVATE_KEY"]
    assert await github._get_github_token("Azure") == ("ghp_debug_token", None)


def test_scrub_removes_github_token_in_production_even_with_opt_in() -> None:
    env = {
        "WEBSITE_SITE_NAME": "azuresdkqabot-prod",
        "ENVIRONMENT": "production",
        "GITHUB_ALLOW_STATIC_TOKEN": "true",
        "GITHUB_TOKEN": "ghp_should_be_removed",
    }
    assert scrub_prohibited_runtime_env(env) == ["GITHUB_TOKEN"]
    assert "GITHUB_TOKEN" not in env


@pytest.mark.asyncio
async def test_fastapi_openapi_routes_are_disabled() -> None:
    import httpx
    import server

    async with httpx.AsyncClient(
        transport=httpx.ASGITransport(app=server.app), base_url="http://test"
    ) as client:
        for path in ("/docs", "/redoc", "/openapi.json"):
            response = await client.get(path)
            assert response.status_code == 404
