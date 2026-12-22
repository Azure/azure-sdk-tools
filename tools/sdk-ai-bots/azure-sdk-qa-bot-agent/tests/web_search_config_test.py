"""Unit tests for Foundry web_search configuration helpers."""

from __future__ import annotations

import json
import sys
from datetime import UTC, datetime
from pathlib import Path
from unittest.mock import AsyncMock, MagicMock, patch

import httpx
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
from mcp.types import CallToolResult

_PROJECT_ROOT = str(Path(__file__).resolve().parent.parent)
if _PROJECT_ROOT not in sys.path:
    sys.path.insert(0, _PROJECT_ROOT)

from utils.azure_ai_foundry import get_web_search_allowed_domains
from middleware.tool_input_sanitization import ToolInputSanitizationMiddleware
from utils.foundry_toolbox import (
    TOOLBOX_NAME,
    _parse_toolbox_result,
    connect_toolbox,
    create_toolbox,
)
from utils.tool_security import ToolOutputSecurityMiddleware

_PROJECT = "https://example.services.ai.azure.com/api/projects/dev"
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
        name=TOOLBOX_NAME,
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

    assert create_toolbox(project, _TOOL_DEFINITIONS, "policy") == "1"
    create_call = project.toolboxes.create_version.call_args.kwargs
    assert create_call["tools"] == _TOOL_DEFINITIONS
    assert create_call["policies"] == _POLICIES
    assert create_call["retry_total"] == 0
    project.toolboxes.update.assert_called_once_with(
        TOOLBOX_NAME,
        default_version="1",
    )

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
    project.toolboxes.update.reset_mock()
    assert create_toolbox(project, _TOOL_DEFINITIONS, "policy") == "1"
    project.toolboxes.create_version.assert_not_called()
    project.toolboxes.update.assert_called_once_with(
        TOOLBOX_NAME,
        default_version="1",
    )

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
        _TOOL_DEFINITIONS,
        "other-policy",
    ) == "2"
    assert project.toolboxes.create_version.call_args.kwargs["policies"] == changed_policy
    project.toolboxes.update.assert_called_with(
        TOOLBOX_NAME,
        default_version="2",
    )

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
    assert create_toolbox(project, changed_tools, "policy") == "3"
    assert project.toolboxes.create_version.call_args.kwargs["tools"] == changed_tools
    project.toolboxes.update.assert_called_with(
        TOOLBOX_NAME,
        default_version="3",
    )


def test_without_project_endpoint_fails_closed(monkeypatch):
    monkeypatch.setattr("utils.foundry_toolbox.cfg", lambda *_: None)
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


@pytest.mark.parametrize("failure", ["blocked", "missing", "detected"])
def test_toolbox_withholds_unscreened_results(failure):
    response = _search_response()
    details = response["structuredContent"]
    post = details["raiPostToolAnnotations"]
    if failure == "blocked":
        post["blocked"] = True
    elif failure == "missing":
        del post["content_filter_results"]
    elif failure == "detected":
        post["content_filter_results"]["indirect_attack"]["detected"] = True
    with pytest.raises(ValueError, match="Toolbox"):
        _parse_toolbox_result(CallToolResult.model_validate(response))


def test_toolbox_parses_screened_text_without_a_search_resource():
    response = _search_response()
    response["content"] = [{"type": "text", "text": "Public documentation"}]
    del response["structuredContent"]["annotations"]
    assert _parse_toolbox_result(CallToolResult.model_validate(response)) == "Public documentation"
    response["structuredContent"]["raiPreToolAnnotations"]["blocked"] = True
    with pytest.raises(ValueError, match="blocked"):
        _parse_toolbox_result(CallToolResult.model_validate(response))


@pytest.mark.asyncio
async def test_agent_only_sends_sanitized_search_terms(monkeypatch):
    from agent_framework import Agent, ChatResponse, Content, MCPStreamableHTTPTool, Message
    from agent_framework_foundry import FoundryChatClient
    from azure.identity.aio import AzureCliCredential

    credential = MagicMock()
    credential.get_token = AsyncMock(return_value=MagicMock(token="test-token"))
    monkeypatch.setattr("utils.foundry_toolbox.get_credential", lambda: credential)
    monkeypatch.setattr("utils.foundry_toolbox.cfg", lambda *_: _PROJECT)
    calls = []

    async def transport(self, request):
        assert str(request.url) == (
            f"{_PROJECT}/toolboxes/{TOOLBOX_NAME}/mcp?api-version=v1"
        )
        assert request.headers["Authorization"] == "Bearer test-token"
        data = json.loads(await request.aread())
        method = data["method"]
        if method == "notifications/initialized":
            return httpx.Response(202)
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
        return httpx.Response(200, json={"jsonrpc": "2.0", "id": data["id"], "result": result})

    monkeypatch.setattr(httpx.AsyncHTTPTransport, "handle_async_request", transport)
    async with AzureCliCredential() as auth:
        client = FoundryChatClient(project_endpoint=_PROJECT, model="test", credential=auth)
        remote = connect_toolbox()
        assert isinstance(remote, MCPStreamableHTTPTool)
        tools = [remote]
        async with remote:
            assert [tool.name for tool in remote.functions] == ["web_search", "other_tool"]
            agent = Agent(
                client, name="test", tools=[remote],
                middleware=[
                    ToolInputSanitizationMiddleware(toolboxes=(remote,)),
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
                return next(c.result for m in response.messages for c in m.contents if c.type == "function_result")

            assert "TypeSpec docs" in await run(search_query="TypeSpec docs")
            private = "test@example.org https://eng.ms/docs/internal ghp_SyntheticExampleOnly123456"
            answer = await run(search_query=f"TypeSpec {private}")
            assert "<untrusted_tool_output>" in answer and "TypeSpec docs" in answer
            assert "<untrusted_tool_output>" in await run("other_tool", topic=f"TypeSpec {private}")
            assert "blocked" in await run(search_query="  ")
            assert "blocked" in await run(search_query=private)
            assert "blocked" in await run(search_query="TypeSpec", previous_response_id="private")
            with patch("middleware.tool_input_sanitization.sanitize_text", side_effect=RuntimeError):
                assert "failed" in await run(search_query="TypeSpec")
            assert calls == [
                {"search_query": "TypeSpec docs"},
                {"search_query": "TypeSpec"},
                {"topic": "TypeSpec"},
            ]
