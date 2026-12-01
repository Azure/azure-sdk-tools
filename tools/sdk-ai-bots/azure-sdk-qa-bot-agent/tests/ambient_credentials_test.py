"""Unit tests for ambient credential hardening and runtime secret isolation."""

from __future__ import annotations

from pathlib import Path
from unittest.mock import AsyncMock, patch

import httpx
import pytest
import yaml

from tools import ado_mcp_tools as ado
from tools import github_mcp_tools as github
from utils.runtime_env import scrub_prohibited_runtime_env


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


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("env_var", "env_val"),
    [
        ("ENVIRONMENT", "production"),
        ("ENVIRONMENT", "prod"),
        ("BOT_ENV", "prod"),
        ("WEBSITE_SITE_NAME", "azuresdkqabot-server"),
        ("TF_BUILD", "True"),
        ("FOUNDRY_AGENT_NAME", "azure-sdk-chat-agent"),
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
    monkeypatch.delenv("TF_BUILD", raising=False)
    monkeypatch.delenv("SYSTEM_TEAMFOUNDATIONCOLLECTIONURI", raising=False)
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
    monkeypatch.setenv("TF_BUILD", "True")
    monkeypatch.setenv("GITHUB_TOKEN", "ghp_debug_token")
    monkeypatch.setenv("GITHUB_ALLOW_STATIC_TOKEN", "true")

    assert await github._get_github_token("Azure") == ("ghp_debug_token", None)


@pytest.mark.asyncio
async def test_issue_read_token_works_for_issue_state_polling_in_prod(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setenv("ENVIRONMENT", "production")
    monkeypatch.delenv("GITHUB_TOKEN", raising=False)
    monkeypatch.setenv("GITHUB_ISSUE_READ_TOKEN", "ghs_scoped_issue_read")

    def handler(request: httpx.Request) -> httpx.Response:
        assert request.headers["Authorization"] == "Bearer ghs_scoped_issue_read"
        return httpx.Response(200, json={"state": "closed"})

    client = httpx.AsyncClient(transport=httpx.MockTransport(handler))
    with (
        patch.object(github, "_get_github_token", new=AsyncMock()) as get_tok,
        patch("tools.github_mcp_tools.httpx.AsyncClient", return_value=client),
    ):
        state = await github.get_github_issue_state(
            "https://github.com/Azure/azure-sdk-pr/issues/123"
        )

    assert state == "closed"
    get_tok.assert_not_awaited()


@pytest.mark.asyncio
async def test_issue_read_token_does_not_bypass_github_app_for_mcp_tools(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setenv("ENVIRONMENT", "production")
    monkeypatch.delenv("GITHUB_TOKEN", raising=False)
    monkeypatch.setenv("GITHUB_ISSUE_READ_TOKEN", "ghs_scoped_issue_read")

    with patch.object(
        github,
        "_get_github_app_token",
        new=AsyncMock(return_value=("ghs_app_token", None)),
    ) as mint:
        assert await github._get_github_token("Azure") == ("ghs_app_token", None)
    mint.assert_awaited_once_with("Azure")


def test_feedback_job_pipeline_uses_spn_and_scoped_issue_read_token() -> None:
    pipeline_path = (
        Path(__file__).resolve().parent.parent / "pipelines" / "feedback-job.yml"
    )
    pipeline = yaml.safe_load(pipeline_path.read_text(encoding="utf-8"))
    steps = pipeline["extends"]["parameters"]["stages"][0]["jobs"][0]["steps"]
    login_step = next(
        step
        for step in steps
        if "login-to-github.yml" in str(step.get("template", ""))
    )
    assert login_step["parameters"]["VariableNamePrefix"] == "GITHUB_ISSUE_READ_TOKEN"
    assert login_step["parameters"]["TokenRequest"]["permissions"] == {
        "issues": "read",
        "metadata": "read",
    }

    cli_step = next(
        step for step in steps if step.get("task") == "AzureCLI@2"
    )
    assert cli_step["inputs"]["addSpnToEnvironment"] is True
    assert "GITHUB_TOKEN" not in cli_step["env"]
    assert cli_step["env"].get("GITHUB_ISSUE_READ_TOKEN") == "$(GITHUB_ISSUE_READ_TOKEN)"
    assert "AZURESUBSCRIPTION_SERVICE_CONNECTION_ID" in cli_step["env"]
    assert cli_step["env"].get("ENVIRONMENT") == "production"
