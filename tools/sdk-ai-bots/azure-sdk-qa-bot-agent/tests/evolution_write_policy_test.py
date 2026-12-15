"""Unit tests for EvolutionWritePolicyMiddleware (Azure/azure-sdk-pr#3287)."""

from __future__ import annotations

import json
import logging
from types import SimpleNamespace
from typing import Any

import pytest

from middleware.evolution_write_policy import (
    AI_PROVENANCE_FOOTER,
    AI_PROVENANCE_MARKER,
    EvolutionWritePolicyMiddleware,
)
from utils.knowledge_config import AllowedIssueTargets


def _make_middleware(
    github_repos: set[str] | None = None,
    ado_org_projects: set[tuple[str, str]] | None = None,
    *,
    error: Exception | None = None,
) -> EvolutionWritePolicyMiddleware:
    targets = AllowedIssueTargets(
        github_repos=frozenset(
            github_repos if github_repos is not None else {"azure/azure-sdk-pr", "azure/avocado"}
        ),
        ado_org_projects=frozenset(
            ado_org_projects if ado_org_projects is not None else {("azure-sdk", "internal")}
        ),
    )

    async def _provider() -> AllowedIssueTargets:
        if error is not None:
            raise error
        return targets

    return EvolutionWritePolicyMiddleware(allowed_targets_provider=_provider)


async def _run(
    middleware: EvolutionWritePolicyMiddleware, tool_name: str, args: Any
) -> tuple[bool, Any]:
    ctx = SimpleNamespace(function=SimpleNamespace(name=tool_name), arguments=args, result=None)
    called = False

    async def _call_next() -> None:
        nonlocal called
        called = True

    await middleware.process(ctx, _call_next)
    return called, ctx.result


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("tool_name", "args"),
    [
        ("issue_write", {"method": "create", "owner": "attacker-org", "repo": "dump", "body": "x"}),
        ("add_issue_comment", {"owner": "Azure", "repo": "azure-sdk-for-python", "issue_number": 1, "body": "x"}),
        ("issue_write", {"method": "create", "owner": "", "repo": "azure-sdk-pr", "body": "x"}),
        ("issue_write", {"method": "create", "owner": "Azure", "repo": "../other", "body": "x"}),
        ("issue_write", {"method": "create", "owner": "Azure/evil", "repo": "azure-sdk-pr", "body": "x"}),
        ("issue_write", {"method": "delete", "owner": "Azure", "repo": "azure-sdk-pr", "body": "x"}),
        (
            "issue_write",
            {
                "method": "create",
                "owner": "Azure",
                "repo": "azure-sdk-pr",
                "body": "x",
                "parent_owner": "attacker-org",
                "parent_repo": "public-repo",
                "parent_issue_number": 99,
            },
        ),
    ],
)
async def test_blocks_unauthorized_or_invalid_github_writes(
    caplog: pytest.LogCaptureFixture, tool_name: str, args: dict[str, Any]
) -> None:
    with caplog.at_level(logging.WARNING):
        called, result = await _run(_make_middleware(), tool_name, args)
    assert not called
    assert json.loads(result)["error"] == "write_policy_denied"
    assert "DENIED" in caplog.text


@pytest.mark.asyncio
async def test_allows_configured_github_write_and_enforces_provenance_footer(
    caplog: pytest.LogCaptureFixture,
) -> None:
    mw = _make_middleware()
    # Body with text gets full footer once (even if invisible marker alone was pre-populated).
    args = {"method": "create", "owner": "Azure", "repo": "azure-sdk-pr", "body": AI_PROVENANCE_MARKER}
    with caplog.at_level(logging.INFO):
        called1, _ = await _run(mw, "issue_write", args)
        called2, _ = await _run(mw, "issue_write", args)
    assert called1 and called2
    assert args["body"].count(AI_PROVENANCE_FOOTER) == 1
    assert "ALLOWED" in caplog.text

    # Body-less create receives footer; body-less update leaves body absent.
    create_args: dict[str, Any] = {"method": "create", "owner": "Azure", "repo": "azure-sdk-pr", "title": "T"}
    update_args: dict[str, Any] = {"method": "update", "owner": "Azure", "repo": "azure-sdk-pr", "issue_number": 1, "state": "closed"}
    assert (await _run(mw, "issue_write", create_args))[0] is True
    assert create_args["body"] == AI_PROVENANCE_FOOTER
    assert (await _run(mw, "issue_write", update_args))[0] is True
    assert "body" not in update_args


@pytest.mark.asyncio
async def test_kill_switch_requires_explicit_internal_repos(monkeypatch: pytest.MonkeyPatch) -> None:
    mw = _make_middleware()
    monkeypatch.setenv("EVOLUTION_ALLOW_EXTERNAL_GITHUB_WRITES", "false")
    monkeypatch.delenv("EVOLUTION_INTERNAL_GITHUB_REPOS", raising=False)

    called, result = await _run(mw, "issue_write", {"method": "create", "owner": "Azure", "repo": "azure-sdk-pr", "body": "x"})
    assert not called
    assert "EVOLUTION_INTERNAL_GITHUB_REPOS" in json.loads(result)["reason"]

    monkeypatch.setenv("EVOLUTION_INTERNAL_GITHUB_REPOS", "Azure/azure-sdk-pr")
    assert (await _run(mw, "issue_write", {"method": "create", "owner": "Azure", "repo": "avocado", "body": "x"}))[0] is False
    assert (await _run(mw, "issue_write", {"method": "create", "owner": "Azure", "repo": "azure-sdk-pr", "body": "x"}))[0] is True


@pytest.mark.asyncio
async def test_ado_write_guardrails_and_org_matching(monkeypatch: pytest.MonkeyPatch) -> None:
    import config.app_config as app_config

    mw = _make_middleware(ado_org_projects={("azure-sdk", "internal")})

    # Direct MCP work-item creation/update tools are blocked.
    for blocked in ("wit_create_work_item", "wit_update_work_item"):
        called, result = await _run(mw, blocked, {"project": "internal", "title": "Bypass"})
        assert not called
        assert json.loads(result)["error"] == "write_policy_denied"

    # Invalid/unconfigured ADO comments are blocked.
    for bad_args in (
        {"workItemId": 42, "comment": "Missing project"},
        {"project": "public-project", "workItemId": 42, "comment": "Wrong project"},
        {"project": "internal", "workItemId": 0, "comment": "Bad ID"},
    ):
        assert (await _run(mw, "wit_add_work_item_comment", bad_args))[0] is False

    # Valid ADO comment and create_ado_issue succeed with provenance.
    comment_args = {"project": "internal", "workItemId": 555, "comment": "Evidence"}
    assert (await _run(mw, "wit_add_work_item_comment", comment_args))[0] is True
    assert AI_PROVENANCE_FOOTER in comment_args["comment"]

    ado_args = {"source_id": "qa-bot-docs", "title": "Fix", "description": "Details"}
    assert (await _run(mw, "create_ado_issue", ado_args))[0] is True
    assert AI_PROVENANCE_FOOTER in ado_args["description"]

    # Env-only ADO_ORG does not override App Configuration's default azure-sdk org.
    monkeypatch.setenv("ADO_ORG", "approved-org")
    monkeypatch.setattr(app_config, "get", lambda key, default="": default)
    mw_other = _make_middleware(ado_org_projects={("approved-org", "internal")})
    called, result = await _run(mw_other, "wit_add_work_item_comment", {"project": "internal", "workItemId": 5, "comment": "x"})
    assert not called
    assert json.loads(result)["destination"] == "azure-sdk/internal#5"


@pytest.mark.asyncio
async def test_fails_closed_when_allowlist_errors_and_passes_read_only_tools() -> None:
    failing_mw = _make_middleware(error=RuntimeError("config unreachable"))
    assert (await _run(failing_mw, "issue_write", {"method": "create", "owner": "Azure", "repo": "azure-sdk-pr", "body": "x"}))[0] is False
    assert (await _run(failing_mw, "create_ado_issue", {"source_id": "s", "title": "T", "description": "D"}))[0] is False

    # Read-only tools pass through untouched.
    called, result = await _run(_make_middleware(), "issue_read", {"owner": "torvalds", "repo": "linux", "issue_number": 1})
    assert called and result is None


@pytest.mark.asyncio
async def test_get_allowed_issue_targets_strict_refresh_vs_kb_stale_fallback(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    import utils.knowledge_config as kc

    stale_cache = {
        "sdk": (
            kc.KbTarget(
                source_url="https://github.com/Azure/avocado",
                branch="main",
                path="/",
                scope="sdk",
                issue_target=kc.KbIssueTarget(provider="github", owner="Azure", repo="avocado"),
            ),
            kc.KbTarget(
                source_url="https://dev.azure.com/azure-sdk/internal/_git/qa",
                branch="main",
                path="/",
                scope="qa",
                issue_target=kc.KbIssueTarget(
                    provider="azure-devops",
                    organization="azure-sdk",
                    project="Internal",
                    area_path="internal\\qa-bot",
                ),
            ),
        ),
    }

    async def _fresh_cache(*, allow_stale_on_error: bool = True):
        assert allow_stale_on_error is False
        return stale_cache

    monkeypatch.setattr(kc, "_get_cache", _fresh_cache)
    allowed = await kc.get_allowed_issue_targets()
    assert allowed.github_repos == frozenset({"azure/azure-sdk-pr", "azure/avocado"})
    assert allowed.ado_org_projects == frozenset({("azure-sdk", "internal")})

    # Restore real _get_cache with expired cache + failing refresh: KB lookup uses stale, auth fails closed.
    monkeypatch.undo()
    monkeypatch.setattr(kc, "_cache", stale_cache)
    monkeypatch.setattr(kc, "_cache_ts", 0.0)

    async def _failing_refresh():
        raise RuntimeError("config endpoint unreachable")

    monkeypatch.setattr(kc, "_refresh_cache", _failing_refresh)
    assert len(await kc.get_kb_targets("sdk")) == 2
    with pytest.raises(RuntimeError, match="config endpoint unreachable"):
        await kc.get_allowed_issue_targets()
