"""Unit tests for Foundry web_search configuration helpers."""

from __future__ import annotations

import json
import sys
from datetime import UTC, datetime
from pathlib import Path
from unittest.mock import AsyncMock, MagicMock, patch

import httpx2
import pytest
from azure.ai.projects.models import (
    RaiConfig,
    ToolboxPolicies,
    ToolboxTool,
    ToolboxVersionObject,
    WebSearchToolFilters,
    WebSearchToolboxTool,
)
from azure.core.exceptions import ResourceNotFoundError

_PROJECT_ROOT = str(Path(__file__).resolve().parent.parent)
if _PROJECT_ROOT not in sys.path:
    sys.path.insert(0, _PROJECT_ROOT)

from utils.azure_ai_foundry import get_web_search_allowed_domains
from middleware.tool_input_security import ToolInputSecurityMiddleware
from middleware.tool_output_security import ToolOutputSecurityMiddleware
from utils.foundry_toolbox import (
    TOOLBOX_NAME_ENV,
    TOOLBOX_VERSION_ENV,
    connect_toolbox,
    create_toolbox,
    get_toolbox_name,
)

_PROJECT = "https://example.services.ai.azure.com/api/projects/dev"
_TOOLBOX_NAME = "test-toolbox"
_TOOL_DEFINITIONS: list[ToolboxTool] = [
    WebSearchToolboxTool(
        name="web_search",
        search_context_size="medium",
        filters=WebSearchToolFilters(
            allowed_domains=get_web_search_allowed_domains(),
        ),
    )
]
_POLICIES = ToolboxPolicies(rai_config=RaiConfig(rai_policy_name="policy"))


def _toolbox_version(
    version: str = "1",
    *,
    tools: list[ToolboxTool] | None = None,
    policies: ToolboxPolicies | None = None,
) -> ToolboxVersionObject:
    return ToolboxVersionObject(
        metadata={},
        id=f"toolbox_search_{version}",
        name=_TOOLBOX_NAME,
        version=version,
        created_at=datetime.now(UTC),
        tools=tools or _TOOL_DEFINITIONS,
        policies=policies or _POLICIES,
    )


def test_get_web_search_allowed_domains_reads_repo_yaml() -> None:
    domains = get_web_search_allowed_domains()
    assert "typespec.io" in domains
    assert "microsoft.com" in domains
    assert "pypi.org" in domains


def test_get_web_search_allowed_domains_raises_when_file_missing(tmp_path: Path) -> None:
    with patch("utils.azure_ai_foundry._WEB_SEARCH_DOMAINS_PATH", tmp_path / "missing.yaml"):
        with pytest.raises(FileNotFoundError, match="Web search allowlist config not found"):
            get_web_search_allowed_domains()


def test_get_web_search_allowed_domains_raises_when_empty(tmp_path: Path) -> None:
    cfg_file = tmp_path / "web-search-domains.yaml"
    cfg_file.write_text("allowed_domains: []\n", encoding="utf-8")
    with patch("utils.azure_ai_foundry._WEB_SEARCH_DOMAINS_PATH", cfg_file):
        with pytest.raises(ValueError, match="non-empty 'allowed_domains' list"):
            get_web_search_allowed_domains()


def test_get_web_search_allowed_domains_normalizes_and_deduplicates(tmp_path: Path) -> None:
    cfg_file = tmp_path / "web-search-domains.yaml"
    cfg_file.write_text(
        "allowed_domains:\n  - '  TypeSpec.io '\n  - microsoft.com\n  - typespec.io\n",
        encoding="utf-8",
    )
    with patch("utils.azure_ai_foundry._WEB_SEARCH_DOMAINS_PATH", cfg_file):
        assert get_web_search_allowed_domains() == ["typespec.io", "microsoft.com"]


@pytest.mark.parametrize(
    "raw_yaml",
    [
        "allowed_domains:\n  - 123\n",
        "allowed_domains:\n  - '   '\n",
        "allowed_domains:\n  - https://typespec.io\n",
        "allowed_domains:\n  - github.com/Azure\n",
        "allowed_domains:\n  - '*.microsoft.com'\n",
        "allowed_domains:\n  - localhost\n",
    ],
)
def test_get_web_search_allowed_domains_rejects_invalid_entries(
    tmp_path: Path, raw_yaml: str
) -> None:
    cfg_file = tmp_path / "web-search-domains.yaml"
    cfg_file.write_text(raw_yaml, encoding="utf-8")
    with patch("utils.azure_ai_foundry._WEB_SEARCH_DOMAINS_PATH", cfg_file):
        with pytest.raises(ValueError):
            get_web_search_allowed_domains()


def test_get_web_search_allowed_domains_rejects_over_100_entries(tmp_path: Path) -> None:
    cfg_file = tmp_path / "web-search-domains.yaml"
    entries = "\n".join(f"  - d{i}.example.com" for i in range(101))
    cfg_file.write_text(f"allowed_domains:\n{entries}\n", encoding="utf-8")
    with patch("utils.azure_ai_foundry._WEB_SEARCH_DOMAINS_PATH", cfg_file):
        with pytest.raises(ValueError, match="100-domain limit"):
            get_web_search_allowed_domains()


def test_deploy_creates_then_checks_toolbox():
    project = MagicMock()
    project.toolboxes.list_versions.side_effect = ResourceNotFoundError("missing")
    project.toolboxes.create_version.return_value = _toolbox_version()

    assert create_toolbox(project, _TOOLBOX_NAME, _TOOL_DEFINITIONS, "policy") == "1"
    create_call = project.toolboxes.create_version.call_args.kwargs
    assert create_call["name"] == _TOOLBOX_NAME
    assert create_call["tools"] == _TOOL_DEFINITIONS
    assert create_call["policies"] == _POLICIES
    assert create_call["retry_total"] == 0
    project.toolboxes.update.assert_not_called()

    project.toolboxes.list_versions.side_effect = None
    project.toolboxes.list_versions.return_value = [
        _toolbox_version(
            "2",
            policies=ToolboxPolicies(
                rai_config=RaiConfig(rai_policy_name="other-policy"),
            ),
        ),
        _toolbox_version(),
    ]
    project.toolboxes.create_version.reset_mock()
    assert create_toolbox(
        project, _TOOLBOX_NAME, _TOOL_DEFINITIONS, "policy"
    ) == "1"
    project.toolboxes.create_version.assert_not_called()
    project.toolboxes.update.assert_not_called()

    changed_policy = ToolboxPolicies(
        rai_config=RaiConfig(rai_policy_name="other-policy"),
    )
    project.toolboxes.create_version.return_value = _toolbox_version(
        "2",
        policies=changed_policy,
    )
    project.toolboxes.list_versions.return_value = [_toolbox_version()]
    assert create_toolbox(
        project,
        _TOOLBOX_NAME,
        _TOOL_DEFINITIONS,
        "other-policy",
    ) == "2"
    assert project.toolboxes.create_version.call_args.kwargs["policies"] == changed_policy
    project.toolboxes.update.assert_not_called()

    changed_tools: list[ToolboxTool] = [
        WebSearchToolboxTool(
            name="web_search",
            search_context_size="high",
            filters=WebSearchToolFilters(
                allowed_domains=get_web_search_allowed_domains(),
            ),
        )
    ]
    project.toolboxes.create_version.return_value = _toolbox_version(
        "3",
        tools=changed_tools,
    )
    project.toolboxes.list_versions.return_value = [_toolbox_version()]
    assert create_toolbox(project, _TOOLBOX_NAME, changed_tools, "policy") == "3"
    assert project.toolboxes.create_version.call_args.kwargs["tools"] == changed_tools
    project.toolboxes.update.assert_not_called()


@pytest.mark.parametrize(
    ("configured_name", "expected_name"),
    [
        (None, "azure-sdk-qa-bot-tools"),
        ("  ", "azure-sdk-qa-bot-tools"),
        ("custom-toolbox", "custom-toolbox"),
        (" custom-toolbox ", "custom-toolbox"),
    ],
)
def test_toolbox_name_uses_configured_value_or_default(
    monkeypatch, configured_name, expected_name
):
    monkeypatch.setattr(
        "utils.foundry_toolbox.cfg",
        lambda _key, default=None: (
            configured_name if configured_name is not None else default
        ),
    )
    assert get_toolbox_name() == expected_name


def test_without_project_endpoint_fails_closed(monkeypatch):
    monkeypatch.setattr("utils.foundry_toolbox.cfg", lambda *_: None)
    monkeypatch.setenv(TOOLBOX_NAME_ENV, _TOOLBOX_NAME)
    monkeypatch.setenv(TOOLBOX_VERSION_ENV, "1")
    with pytest.raises(RuntimeError, match="AI_FOUNDRY_PROJECT_ENDPOINT"):
        connect_toolbox()


@pytest.mark.parametrize("missing", [TOOLBOX_NAME_ENV, TOOLBOX_VERSION_ENV])
def test_without_toolbox_binding_fails_closed(monkeypatch, missing):
    monkeypatch.setattr("utils.foundry_toolbox.cfg", lambda *_: _PROJECT)
    monkeypatch.setenv(TOOLBOX_NAME_ENV, _TOOLBOX_NAME)
    monkeypatch.setenv(TOOLBOX_VERSION_ENV, "1")
    monkeypatch.delenv(missing)
    with pytest.raises(RuntimeError, match="required"):
        connect_toolbox()


def _search_response():
    return {
        "content": [{
            "type": "resource",
            "resource": {"uri": "about:web-search-answer", "text": "TypeSpec docs"},
        }],
        "structuredContent": {
            "annotations": [{"type": "url_citation", "url": "https://typespec.io/docs/"}],
            "raiPreToolAnnotations": {"blocked": False},
            "raiPostToolAnnotations": {
                "blocked": False,
                "content_filter_results": {"indirect_attack": {"detected": False, "filtered": False}},
            },
        },
    }


@pytest.mark.asyncio
@pytest.mark.parametrize("runtime", ["agent_framework", "copilot"])
async def test_agent_only_sends_sanitized_search_terms(monkeypatch, runtime):
    from agent_framework import Agent, ChatResponse, Content, Message
    from agent_framework_foundry import FoundryChatClient, FoundryToolbox
    from azure.identity.aio import AzureCliCredential
    from copilot.tools import ToolInvocation

    from utils.foundry_toolbox import web_search_tool

    credential = MagicMock()
    credential.get_token = AsyncMock(return_value=MagicMock(token="test-token"))
    monkeypatch.setattr("utils.foundry_toolbox.get_credential", lambda: credential)
    monkeypatch.setattr("utils.foundry_toolbox.cfg", lambda *_: _PROJECT)
    monkeypatch.setenv(TOOLBOX_NAME_ENV, _TOOLBOX_NAME)
    monkeypatch.setenv(TOOLBOX_VERSION_ENV, "1")
    calls = []

    async def transport(self, request):
        assert str(request.url) == (
            f"{_PROJECT}/toolboxes/{_TOOLBOX_NAME}/versions/1/mcp?api-version=v1"
        )
        assert request.headers["Authorization"] == "Bearer test-token"
        assert request.headers["Foundry-Features"] == "Toolboxes=V1Preview"
        data = json.loads(await request.aread())
        method = data["method"]
        if method == "server/discover":
            return httpx2.Response(200, json={
                "jsonrpc": "2.0",
                "id": data["id"],
                "error": {"code": -32601, "message": "Method not found"},
            })
        if method == "notifications/initialized":
            return httpx2.Response(202)
        if method == "initialize":
            result = {
                "protocolVersion": "2025-11-25",
                "serverInfo": {"name": "Toolbox", "version": "1"},
                "capabilities": {"tools": {}},
            }
        elif method == "tools/list":
            result = {"tools": [{
                "name": "web_search",
                "inputSchema": {
                    "type": "object", "required": ["search_query"],
                    "properties": {"search_query": {"type": "string"}},
                },
            }, {
                "name": "other_tool",
                "inputSchema": {
                    "type": "object", "required": ["topic"],
                    "properties": {"topic": {"type": "string"}},
                },
            }]}
        elif method == "ping":
            result = {}
        else:
            assert method == "tools/call"
            calls.append(data["params"]["arguments"])
            result = _search_response()
        return httpx2.Response(200, json={"jsonrpc": "2.0", "id": data["id"], "result": result})

    monkeypatch.setattr(httpx2.AsyncHTTPTransport, "handle_async_request", transport)
    async with AzureCliCredential() as auth:
        client = FoundryChatClient(project_endpoint=_PROJECT, model="test", credential=auth)
        remote = connect_toolbox()
        assert isinstance(remote, FoundryToolbox)
        async with remote:
            assert [tool.name for tool in remote.functions] == ["web_search", "other_tool"]
            if runtime == "copilot":
                search = web_search_tool(remote)
                assert search.name == "web_search"
                assert search.parameters and "search_query" in search.parameters["properties"]

                async def run_copilot(**args):
                    assert search.handler
                    result = await search.handler(ToolInvocation(tool_name=search.name, arguments=args))
                    return result.text_result_for_llm

                private = "test@example.org https://eng.ms/docs/internal ghp_SyntheticExampleOnly123456"
                answer = await run_copilot(search_query=f"TypeSpec {private}")
                assert "<untrusted_tool_output>" in answer and "TypeSpec docs" in answer
                assert "typespec.io" in answer and "raiPostToolAnnotations" in answer
                assert "blocked" in await run_copilot(search_query="  ")
                assert "blocked" in await run_copilot(search_query=private)
                assert "blocked" in await run_copilot(search_query="TypeSpec", previous_response_id="private")
                with patch("middleware.tool_input_security.sanitize_text", side_effect=RuntimeError):
                    assert "failed" in await run_copilot(search_query="TypeSpec")
                assert calls == [{"search_query": "TypeSpec"}]
                return

            agent = Agent(
                client, name="test", tools=[remote],
                middleware=[
                    ToolInputSecurityMiddleware(toolboxes=(remote,)),
                    ToolOutputSecurityMiddleware(),
                ],
            )

            async def run(tool_name="web_search", **args):
                call = Content.from_function_call("call", tool_name, arguments=json.dumps(args))
                responses = [
                    ChatResponse(messages=[Message(role="assistant", contents=[item])])
                    for item in (call, Content.from_text("done"))
                ]
                with patch.object(client, "_inner_get_response", new=AsyncMock(side_effect=responses)):
                    response = await agent.run(
                        "Private conversation",
                        function_invocation_kwargs={"private_context": "not for search"},
                    )
                result = next(
                    c.result
                    for m in response.messages
                    for c in m.contents
                    if c.type == "function_result"
                )
                if isinstance(result, list):
                    return "\n".join(
                        item.text
                        for item in result
                        if isinstance(item, Content) and item.type == "text" and item.text
                    )
                return str(result)

            answer = await run(search_query="TypeSpec docs")
            assert "TypeSpec docs" in answer
            assert "typespec.io" in answer
            private = "test@example.org https://eng.ms/docs/internal ghp_SyntheticExampleOnly123456"
            answer = await run(search_query=f"TypeSpec {private}")
            assert "<untrusted_tool_output>" in answer and "TypeSpec docs" in answer
            assert "<untrusted_tool_output>" in await run("other_tool", topic=f"TypeSpec {private}")
            await run(search_query="Compare Response<T> and Pageable<T>")
            assert "blocked" in await run(search_query="  ")
            assert "blocked" in await run(search_query=private)
            assert "blocked" in await run(search_query="TypeSpec", previous_response_id="private")
            with patch("middleware.tool_input_security.sanitize_text", side_effect=RuntimeError):
                assert "failed" in await run(search_query="TypeSpec")
            assert calls == [
                {"search_query": "TypeSpec docs"},
                {"search_query": "TypeSpec"},
                {"topic": "TypeSpec"},
                {"search_query": "Compare Response<T> and Pageable<T>"},
            ]
