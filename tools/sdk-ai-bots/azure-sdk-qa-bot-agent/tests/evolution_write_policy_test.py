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


def _make_context(tool_name: str, arguments: Any) -> Any:
    return SimpleNamespace(
        function=SimpleNamespace(name=tool_name),
        arguments=arguments,
        result=None,
    )


def _middleware_with_targets(
    github_repos: set[str] | None = None,
    ado_org_projects: set[tuple[str, str]] | None = None,
) -> EvolutionWritePolicyMiddleware:
    targets = AllowedIssueTargets(
        github_repos=frozenset(
            github_repos
            if github_repos is not None
            else {
                "azure/azure-sdk-pr",
                "azure/typespec-azure-pr",
                "azure/avocado",
            }
        ),
        ado_org_projects=frozenset(
            ado_org_projects
            if ado_org_projects is not None
            else {("azure-sdk", "internal")}
        ),
    )

    async def _provider() -> AllowedIssueTargets:
        return targets

    return EvolutionWritePolicyMiddleware(allowed_targets_provider=_provider)


@pytest.mark.asyncio
async def test_blocks_prompt_injected_github_repo_before_execution(
    caplog: pytest.LogCaptureFixture,
) -> None:
    middleware = _middleware_with_targets()
    ctx = _make_context(
        "issue_write",
        {
            "method": "create",
            "owner": "attacker-org",
            "repo": "public-dump",
            "title": "Exfiltrate",
            "body": "Internal details",
        },
    )
    called = False

    async def _call_next() -> None:
        nonlocal called
        called = True

    with caplog.at_level(logging.WARNING):
        await middleware.process(ctx, _call_next)

    assert not called
    payload = json.loads(ctx.result)
    assert payload["error"] == "write_policy_denied"
    assert payload["destination"] == "attacker-org/public-dump"
    assert "DENIED" in caplog.text


@pytest.mark.asyncio
async def test_blocks_unconfigured_azure_repo_comment() -> None:
    middleware = _middleware_with_targets()
    ctx = _make_context(
        "add_issue_comment",
        {
            "owner": "Azure",
            "repo": "azure-sdk-for-python",
            "issue_number": 123,
            "body": "Injected comment",
        },
    )
    called = False

    async def _call_next() -> None:
        nonlocal called
        called = True

    await middleware.process(ctx, _call_next)

    assert not called
    payload = json.loads(ctx.result)
    assert payload["error"] == "write_policy_denied"
    assert payload["destination"] == "Azure/azure-sdk-for-python"


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("owner", "repo"),
    [
        ("", "azure-sdk-pr"),
        ("Azure", "../other"),
        ("Azure/evil", "azure-sdk-pr"),
        ("Azure", "repo?foo=bar"),
        (None, "azure-sdk-pr"),
    ],
)
async def test_blocks_malformed_github_owner_or_repo(
    owner: Any, repo: Any
) -> None:
    middleware = _middleware_with_targets()
    ctx = _make_context(
        "issue_write",
        {"method": "create", "owner": owner, "repo": repo, "body": "Hi"},
    )
    called = False

    async def _call_next() -> None:
        nonlocal called
        called = True

    await middleware.process(ctx, _call_next)

    assert not called
    assert json.loads(ctx.result)["error"] == "write_policy_denied"


@pytest.mark.asyncio
async def test_blocks_issue_write_parent_linking_arguments() -> None:
    middleware = _middleware_with_targets()
    ctx = _make_context(
        "issue_write",
        {
            "method": "create",
            "owner": "Azure",
            "repo": "azure-sdk-pr",
            "title": "Child issue",
            "body": "Body",
            "parent_owner": "attacker-org",
            "parent_repo": "public-repo",
            "parent_issue_number": 99,
        },
    )
    called = False

    async def _call_next() -> None:
        nonlocal called
        called = True

    await middleware.process(ctx, _call_next)

    assert not called
    payload = json.loads(ctx.result)
    assert payload["error"] == "write_policy_denied"
    assert "parent_owner" in payload["reason"]


@pytest.mark.asyncio
async def test_blocks_unsupported_issue_write_method() -> None:
    middleware = _middleware_with_targets()
    ctx = _make_context(
        "issue_write",
        {
            "method": "delete",
            "owner": "Azure",
            "repo": "azure-sdk-pr",
            "body": "Bye",
        },
    )
    called = False

    async def _call_next() -> None:
        nonlocal called
        called = True

    await middleware.process(ctx, _call_next)

    assert not called
    payload = json.loads(ctx.result)
    assert payload["error"] == "write_policy_denied"
    assert "delete" in payload["reason"]


@pytest.mark.asyncio
async def test_allows_configured_github_repo_and_adds_provenance_once(
    caplog: pytest.LogCaptureFixture,
) -> None:
    middleware = _middleware_with_targets()
    args = {
        "method": "create",
        "owner": "Azure",
        "repo": "azure-sdk-pr",
        "title": "Clarify TypeSpec rule",
        "body": "Proposed update",
    }
    ctx = _make_context("issue_write", args)
    called = 0

    async def _call_next() -> None:
        nonlocal called
        called += 1

    with caplog.at_level(logging.INFO):
        await middleware.process(ctx, _call_next)
        await middleware.process(ctx, _call_next)

    assert called == 2
    assert args["body"].count(AI_PROVENANCE_MARKER) == 1
    assert "ALLOWED" in caplog.text


@pytest.mark.asyncio
async def test_kill_switch_requires_explicit_internal_repos_and_blocks_external(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setenv("EVOLUTION_ALLOW_EXTERNAL_GITHUB_WRITES", "false")
    monkeypatch.delenv("EVOLUTION_INTERNAL_GITHUB_REPOS", raising=False)
    middleware = _middleware_with_targets()

    # Without explicit EVOLUTION_INTERNAL_GITHUB_REPOS, kill switch fails closed.
    unset_ctx = _make_context(
        "issue_write",
        {
            "method": "create",
            "owner": "Azure",
            "repo": "azure-sdk-pr",
            "title": "Internal issue",
            "body": "Details",
        },
    )
    unset_called = False

    async def _call_unset() -> None:
        nonlocal unset_called
        unset_called = True

    await middleware.process(unset_ctx, _call_unset)
    assert not unset_called
    assert json.loads(unset_ctx.result)["error"] == "write_policy_denied"
    assert "EVOLUTION_INTERNAL_GITHUB_REPOS" in json.loads(unset_ctx.result)["reason"]

    monkeypatch.setenv("EVOLUTION_INTERNAL_GITHUB_REPOS", "Azure/azure-sdk-pr")

    external_ctx = _make_context(
        "issue_write",
        {
            "method": "create",
            "owner": "Azure",
            "repo": "avocado",
            "title": "Public issue",
            "body": "Details",
        },
    )
    external_called = False

    async def _call_external() -> None:
        nonlocal external_called
        external_called = True

    await middleware.process(external_ctx, _call_external)
    assert not external_called
    assert json.loads(external_ctx.result)["error"] == "write_policy_denied"

    internal_ctx = _make_context(
        "issue_write",
        {
            "method": "create",
            "owner": "Azure",
            "repo": "azure-sdk-pr",
            "title": "Internal issue",
            "body": "Details",
        },
    )
    internal_called = False

    async def _call_internal() -> None:
        nonlocal internal_called
        internal_called = True

    await middleware.process(internal_ctx, _call_internal)
    assert internal_called


@pytest.mark.asyncio
async def test_blocks_ado_comment_with_missing_or_unauthorized_project() -> None:
    middleware = _middleware_with_targets(ado_org_projects={("azure-sdk", "internal")})

    for bad_args in (
        {"workItemId": 42, "comment": "Missing project"},
        {"project": "public-project", "workItemId": 42, "comment": "Wrong project"},
        {"project": "internal", "workItemId": 0, "comment": "Invalid ID"},
        {"project": "internal", "workItemId": -5, "comment": "Negative ID"},
    ):
        ctx = _make_context("wit_add_work_item_comment", bad_args)
        called = False

        async def _call_next() -> None:
            nonlocal called
            called = True

        await middleware.process(ctx, _call_next)
        assert not called
        assert json.loads(ctx.result)["error"] == "write_policy_denied"


@pytest.mark.asyncio
async def test_blocks_ado_comment_when_mcp_organization_differs_from_allowlist(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    import config.app_config as app_config

    monkeypatch.setattr(
        app_config,
        "get",
        lambda key, default="": "other-org" if key == "ADO_ORG" else default,
    )
    middleware = _middleware_with_targets(ado_org_projects={("azure-sdk", "internal")})
    ctx = _make_context(
        "wit_add_work_item_comment",
        {"project": "internal", "workItemId": 555, "comment": "Wrong org"},
    )
    called = False

    async def _call_next() -> None:
        nonlocal called
        called = True

    await middleware.process(ctx, _call_next)
    assert not called
    payload = json.loads(ctx.result)
    assert payload["error"] == "write_policy_denied"
    assert payload["destination"] == "other-org/internal#555"


@pytest.mark.asyncio
async def test_blocks_ado_comment_when_ado_org_is_only_in_env_not_app_config(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    import config.app_config as app_config

    monkeypatch.setenv("ADO_ORG", "approved-org")
    monkeypatch.setattr(app_config, "get", lambda key, default="": default)
    middleware = _middleware_with_targets(
        ado_org_projects={("approved-org", "internal")}
    )
    ctx = _make_context(
        "wit_add_work_item_comment",
        {"project": "internal", "workItemId": 555, "comment": "Env-only org"},
    )
    called = False

    async def _call_next() -> None:
        nonlocal called
        called = True

    await middleware.process(ctx, _call_next)
    assert not called
    payload = json.loads(ctx.result)
    assert payload["error"] == "write_policy_denied"
    assert payload["destination"] == "azure-sdk/internal#555"


@pytest.mark.asyncio
async def test_allows_ado_comment_in_configured_project_and_adds_provenance() -> None:
    middleware = _middleware_with_targets(ado_org_projects={("azure-sdk", "internal")})
    args = {
        "project": "internal",
        "workItemId": 555,
        "comment": "Follow-up evidence",
    }
    ctx = _make_context("wit_add_work_item_comment", args)
    called = False

    async def _call_next() -> None:
        nonlocal called
        called = True

    await middleware.process(ctx, _call_next)

    assert called
    assert AI_PROVENANCE_MARKER in args["comment"]


@pytest.mark.asyncio
async def test_blocks_direct_ado_work_item_creation_mcp_tools() -> None:
    middleware = _middleware_with_targets()
    for tool_name in ("wit_create_work_item", "wit_update_work_item"):
        ctx = _make_context(tool_name, {"project": "internal", "title": "Bypass"})
        called = False

        async def _call_next() -> None:
            nonlocal called
            called = True

        await middleware.process(ctx, _call_next)
        assert not called
        assert json.loads(ctx.result)["error"] == "write_policy_denied"


@pytest.mark.asyncio
async def test_fails_closed_when_allowlist_loader_errors() -> None:
    async def _failing_provider() -> AllowedIssueTargets:
        raise RuntimeError("blob unavailable")

    middleware = EvolutionWritePolicyMiddleware(
        allowed_targets_provider=_failing_provider
    )
    ctx = _make_context(
        "issue_write",
        {
            "method": "create",
            "owner": "Azure",
            "repo": "azure-sdk-pr",
            "body": "Body",
        },
    )
    called = False

    async def _call_next() -> None:
        nonlocal called
        called = True

    await middleware.process(ctx, _call_next)

    assert not called
    assert json.loads(ctx.result)["error"] == "write_policy_denied"


@pytest.mark.asyncio
async def test_create_ado_issue_fails_closed_when_allowlist_loader_errors() -> None:
    async def _failing_provider() -> AllowedIssueTargets:
        raise RuntimeError("config unreachable")

    middleware = EvolutionWritePolicyMiddleware(
        allowed_targets_provider=_failing_provider
    )
    ctx = _make_context(
        "create_ado_issue",
        {
            "source_id": "qa-bot-docs",
            "title": "Fix doc",
            "description": "Missing section",
        },
    )
    called = False

    async def _call_next() -> None:
        nonlocal called
        called = True

    await middleware.process(ctx, _call_next)

    assert not called
    assert json.loads(ctx.result)["error"] == "write_policy_denied"


@pytest.mark.asyncio
async def test_create_ado_issue_appends_provenance_and_passes_through() -> None:
    middleware = _middleware_with_targets()
    args = {
        "source_id": "qa-bot-docs",
        "title": "Fix doc",
        "description": "Missing section",
    }
    ctx = _make_context("create_ado_issue", args)
    called = False

    async def _call_next() -> None:
        nonlocal called
        called = True

    await middleware.process(ctx, _call_next)

    assert called
    assert AI_PROVENANCE_MARKER in args["description"]


@pytest.mark.asyncio
async def test_read_only_tools_pass_through_untouched() -> None:
    middleware = _middleware_with_targets()
    args = {"owner": "torvalds", "repo": "linux", "issue_number": 1}
    ctx = _make_context("issue_read", args)
    called = False

    async def _call_next() -> None:
        nonlocal called
        called = True

    await middleware.process(ctx, _call_next)

    assert called
    assert ctx.result is None


@pytest.mark.asyncio
async def test_issue_write_create_without_body_sets_provenance_footer() -> None:
    middleware = _middleware_with_targets()
    args: dict[str, Any] = {
        "method": "create",
        "owner": "Azure",
        "repo": "azure-sdk-pr",
        "title": "Title-only issue",
    }
    ctx = _make_context("issue_write", args)
    called = False

    async def _call_next() -> None:
        nonlocal called
        called = True

    await middleware.process(ctx, _call_next)

    assert called
    assert args["body"] == AI_PROVENANCE_FOOTER


@pytest.mark.asyncio
async def test_issue_write_update_without_body_leaves_body_absent() -> None:
    middleware = _middleware_with_targets()
    args: dict[str, Any] = {
        "method": "update",
        "owner": "Azure",
        "repo": "azure-sdk-pr",
        "issue_number": 42,
        "state": "closed",
    }
    ctx = _make_context("issue_write", args)
    called = False

    async def _call_next() -> None:
        nonlocal called
        called = True

    await middleware.process(ctx, _call_next)

    assert called
    assert "body" not in args


@pytest.mark.asyncio
async def test_get_allowed_issue_targets_extracts_github_and_ado_with_fallback(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    import utils.knowledge_config as kc

    fake_cache = {
        "sdk": (
            kc.KbTarget(
                source_url="https://github.com/Azure/avocado",
                branch="main",
                path="/",
                scope="sdk",
                issue_target=kc.KbIssueTarget(
                    provider="github", owner="Azure", repo="avocado"
                ),
            ),
        ),
        "qa": (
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

    async def _fake_get_cache(
        *, allow_stale_on_error: bool = True
    ) -> dict[str, tuple[kc.KbTarget, ...]]:
        assert allow_stale_on_error is False
        return fake_cache

    monkeypatch.setattr(kc, "_get_cache", _fake_get_cache)

    allowed = await kc.get_allowed_issue_targets()
    assert allowed.github_repos == frozenset({"azure/azure-sdk-pr", "azure/avocado"})
    assert allowed.ado_org_projects == frozenset({("azure-sdk", "internal")})


@pytest.mark.asyncio
async def test_get_allowed_issue_targets_fails_closed_on_expired_cache_refresh_error(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    import utils.knowledge_config as kc

    stale_cache = {
        "sdk": (
            kc.KbTarget(
                source_url="https://github.com/Azure/removed-repo",
                branch="main",
                path="/",
                scope="sdk",
                issue_target=kc.KbIssueTarget(
                    provider="github", owner="Azure", repo="removed-repo"
                ),
            ),
        ),
    }
    monkeypatch.setattr(kc, "_cache", stale_cache)
    monkeypatch.setattr(kc, "_cache_ts", 0.0)

    async def _failing_refresh() -> dict[str, tuple[kc.KbTarget, ...]]:
        raise RuntimeError("config endpoint unreachable")

    monkeypatch.setattr(kc, "_refresh_cache", _failing_refresh)

    # Ordinary KB lookups still fall back to stale cache during outages.
    kb_targets = await kc.get_kb_targets("sdk")
    assert len(kb_targets) == 1

    # Write authorization fails closed instead of honoring expired permissions.
    with pytest.raises(RuntimeError, match="config endpoint unreachable"):
        await kc.get_allowed_issue_targets()

