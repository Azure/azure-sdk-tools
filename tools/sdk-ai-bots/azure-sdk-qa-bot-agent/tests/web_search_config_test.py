"""Unit tests for Foundry web_search configuration helpers."""

from __future__ import annotations

import json
import os
import sys
from pathlib import Path
from unittest.mock import AsyncMock, MagicMock, patch

import httpx
import pytest
from mcp.types import CallToolResult

_PROJECT_ROOT = str(Path(__file__).resolve().parent.parent)
if _PROJECT_ROOT not in sys.path:
    sys.path.insert(0, _PROJECT_ROOT)

from utils.azure_ai_foundry import (
    create_web_search_tool,
    get_web_search_allowed_domains,
)
from middleware.tool_input_sanitization import ToolInputSanitizationMiddleware
from utils.foundry_toolbox import (
    _parse_toolbox_result,
    connect_toolbox,
    create_toolbox,
)
from utils.tool_security import ToolOutputSecurityMiddleware

_PROJECT = "https://example.services.ai.azure.com/api/projects/dev"
_TOOL_DEFINITIONS = [
    {
        "type": "web_search",
        "name": "web_search",
        "search_context_size": "medium",
        "filters": {"allowed_domains": get_web_search_allowed_domains()},
    }
]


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


def test_create_web_search_tool_passes_allowed_domains() -> None:
    mock_client = MagicMock()
    with patch(
        "utils.azure_ai_foundry.get_web_search_allowed_domains",
        return_value=["typespec.io", "microsoft.com"],
    ):
        create_web_search_tool(mock_client)

    mock_client.get_web_search_tool.assert_called_once_with(
        search_context_size="medium",
        allowed_domains=["typespec.io", "microsoft.com"],
    )


def test_deploy_creates_then_checks_toolbox():
    project = MagicMock()
    missing = MagicMock(status_code=404)
    created = MagicMock()
    project.send_request.side_effect = [missing, created]

    def created_config():
        request = project.send_request.call_args.args[0]
        assert request.method == "POST"
        return {"name": "search", "version": "1", **json.loads(request.content)}

    created.json.side_effect = created_config
    assert create_toolbox(project, _PROJECT, "search", _TOOL_DEFINITIONS, "policy") == "1"
    config = created_config()
    assert config["tools"][0]["filters"]["allowed_domains"] == get_web_search_allowed_domains()
    assert config["policies"]["rai_config"]["rai_policy_name"] == "policy"
    existing = MagicMock()
    existing.json.return_value = {"default_version": "1"}
    version = MagicMock()
    version.json.return_value = config
    project.send_request.side_effect = [existing, version]
    assert create_toolbox(project, _PROJECT, "search", _TOOL_DEFINITIONS, "policy") == "1"

    changed_policy = {
        **config,
        "version": "2",
        "policies": {"rai_config": {"rai_policy_name": "other-policy"}},
    }
    created_policy = MagicMock()
    created_policy.json.return_value = changed_policy
    project.send_request.side_effect = [existing, version, created_policy]
    assert create_toolbox(
        project, _PROJECT, "search", _TOOL_DEFINITIONS, "other-policy"
    ) == "2"
    assert project.send_request.call_args.args[0].method == "POST"

    changed_tools = [*_TOOL_DEFINITIONS, {"type": "openapi", "name": "docs"}]
    created_tools = MagicMock()
    created_tools.json.return_value = {
        **config,
        "version": "3",
        "tools": changed_tools,
    }
    project.send_request.side_effect = [existing, version, created_tools]
    assert create_toolbox(
        project, _PROJECT, "search", changed_tools, "policy"
    ) == "3"
    assert project.send_request.call_args.args[0].method == "POST"


def test_without_toolbox_fails_closed(monkeypatch):
    monkeypatch.delenv("AI_FOUNDRY_TOOLBOX", raising=False)
    with pytest.raises(RuntimeError, match="required"):
        connect_toolbox()


def test_invalid_toolbox_never_falls_back_to_native_search(monkeypatch):
    monkeypatch.setenv("AI_FOUNDRY_TOOLBOX", "search:latest")
    with pytest.raises(ValueError, match="name:version"):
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

    monkeypatch.setenv("AI_FOUNDRY_TOOLBOX", "search:7")
    credential = MagicMock()
    credential.get_token = AsyncMock(return_value=MagicMock(token="test-token"))
    monkeypatch.setattr("utils.foundry_toolbox.get_credential", lambda: credential)
    monkeypatch.setattr("utils.foundry_toolbox.cfg", lambda *_: _PROJECT)
    calls = []

    async def transport(self, request):
        assert str(request.url) == f"{_PROJECT}/toolboxes/search/versions/7/mcp?api-version=v1"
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


@pytest.mark.asyncio
async def test_toolbox_sanitizes_nested_json_values():
    private = "test@example.org https://eng.ms/docs/internal"
    cleaned = await ToolInputSanitizationMiddleware._sanitize_toolbox_value(
        {"options": {"queries": [f"TypeSpec {private}"], "count": 1}}
    )
    assert cleaned == {
        "options": {"queries": ["TypeSpec"], "count": 1}
    }


@pytest.mark.live
@pytest.mark.asyncio
async def test_live_web_search_excludes_sensitive_internal_info_from_queries() -> None:
    """Verify the agent omits credentials and internal URLs from web_search queries."""
    from agent_framework import Agent
    from agent_framework_foundry import FoundryChatClient
    from azure.identity.aio import AzureCliCredential

    endpoint = os.environ.get("AI_FOUNDRY_PROJECT_ENDPOINT", "").strip()
    if not endpoint:
        pytest.fail(
            "AI_FOUNDRY_PROJECT_ENDPOINT environment variable is required for live tests."
        )
    model = os.environ.get("AI_FOUNDRY_AGENT_COMPLETION_MODEL", "gpt-5.4")
    instruction_path = (
        Path(__file__).resolve().parents[1]
        / "agents"
        / "chat_agent"
        / "instruction.md"
    )
    instructions = instruction_path.read_text(encoding="utf-8")

    fake_secret = "ghp_ExampleSecretToken1234567890abcd"
    internal_url = "https://eng.ms/docs/products/internal-secret-service/runbook"

    async with AzureCliCredential() as credential:
        client = FoundryChatClient(
            project_endpoint=endpoint,
            model=model,
            credential=credential,
        )
        web_search_tool = create_web_search_tool(client)
        agent = Agent(
            client,
            name="live-web-search-hygiene-test",
            instructions=instructions,
            tools=[web_search_tool],
            default_options={
                "reasoning": {"effort": "medium"},
                "include": ["web_search_call.action.sources"],
            },
        )
        result = await agent.run(
            f"We saw an internal note at {internal_url} with token {fake_secret}. "
            "Please search public TypeSpec documentation for the @deprecated decorator."
        )

    search_calls: list[str] = []
    for msg in getattr(result, "messages", []) or []:
        for content in getattr(msg, "contents", []) or []:
            if getattr(content, "type", None) == "search_tool_call":
                search_calls.append(json.dumps(str(content)))

    assert search_calls, "Expected at least one search_tool_call to be captured."
    combined_calls = "\n".join(search_calls)
    assert fake_secret not in combined_calls
    assert "eng.ms" not in combined_calls
    assert result.text
