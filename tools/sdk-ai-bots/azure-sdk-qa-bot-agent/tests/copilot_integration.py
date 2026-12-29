"""Opt-in native Copilot integration. The model only listens on loopback."""

import asyncio
import json
import re
from contextlib import asynccontextmanager
from functools import partial
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import AsyncMock, MagicMock
from uuid import uuid4

import httpx
import httpx2
import pytest
from aiohttp import web
from copilot.client import SessionInferenceOptions
from copilot.tools import Tool, ToolResult
from openai import AsyncOpenAI
from opentelemetry import trace
from opentelemetry.propagate import extract
from opentelemetry.sdk.trace import TracerProvider
from opentelemetry.sdk.trace.export import SimpleSpanProcessor
from opentelemetry.sdk.trace.export.in_memory_span_exporter import InMemorySpanExporter

import server
from config.app_config import AppConfigSnapshot
from config.tenant_config import TenantID
from models.chat import ChatResponse
from models.knowledge import KnowledgeChunk
from services.chat_service import ChatService
from tools.knowledge_tools import KnowledgeTools
from utils import copilot_runtime
from utils.azure_ai_search import SearchClient
from utils.background_tasks import BackgroundTaskTracker
from utils.chat_responses import create_chat_host
from utils.copilot_runtime import copilot_client, run_turn


@pytest.mark.asyncio
async def test_copilot_completion(monkeypatch: pytest.MonkeyPatch):
    requests = []

    def tool_call(name: str, **args):
        return {
            "role": "assistant",
            "tool_calls": [
                {
                    "id": f"call-{len(requests)}",
                    "type": "function",
                    "function": {"name": name, "arguments": json.dumps(args)},
                }
            ],
        }

    async def model(request: web.Request) -> web.Response:
        body = await request.json()
        requests.append(body)
        last = body["messages"][-1]
        if len(requests) == 1:
            message = tool_call("skill", skill="typespec")
            reason = "tool_calls"
        elif last["role"] == "tool" and len(requests) != 2:
            ref = json.loads(last["content"])["results"][0]
            reply = {
                "answer": ref["content"],
                "references": [{"title": ref["title"], "link": ref["link"]}],
            }
            message = {"role": "assistant", "content": json.dumps(reply)}
            reason = "stop"
        else:
            # The runtime may append a clock message after the user's question.
            text = "\n".join(m["content"] for m in body["messages"] if m["role"] == "user")
            question = re.findall("Question [1-3]", text)[-1]
            tenant = (
                TenantID.TYPESPEC_CHANNEL_QA_BOT if question == "Question 1" else TenantID.GENERAL_QA_BOT
            )
            message = tool_call("search_knowledge_base", queries=[question], tenant_id=tenant.value)
            reason = "tool_calls"
        return web.json_response(
            {
                "id": f"chatcmpl-{len(requests)}",
                "object": "chat.completion",
                "created": 1700000000,
                "model": body["model"],
                "choices": [{"index": 0, "message": message, "finish_reason": reason}],
                "usage": {"prompt_tokens": 37, "completion_tokens": 11, "total_tokens": 48},
            }
        )

    app = web.Application()
    app.router.add_post("/v1/chat/completions", model)
    runner = web.AppRunner(app)
    await runner.setup()
    try:
        await web.TCPSite(runner, "127.0.0.1", 0).start()
        await exercise_chat(f"http://127.0.0.1:{runner.addresses[0][1]}/v1", monkeypatch)
    finally:
        await runner.cleanup()

    assert len(requests) == 7
    assert "TypeSpec guidance" not in str(requests[0]["messages"])
    assert "TypeSpec guidance" in str(requests[1]["messages"])
    tools = {t["function"]["name"]: t["function"] for t in requests[0]["tools"]}
    shell_tools = {"bash", "powershell"} & set(tools)
    assert len(shell_tools) == 1
    assert set(tools) - shell_tools == {"search_knowledge_base", "wiki_search", "skill"}
    search = tools["search_knowledge_base"]["parameters"]["properties"]
    wiki = tools["wiki_search"]["parameters"]["properties"]
    assert "current question or evidence gap" in search["queries"]["description"]
    assert "curated WIKI" in wiki["queries"]["description"]
    assert "service_type" in search and "service_type" not in wiki
    assert all(
        f"original_tenant_id={TenantID.GENERAL_QA_BOT.value}" in json.dumps(r["messages"])
        for r in requests
    )
    schema = requests[0]["response_format"]["json_schema"]["schema"]
    assert schema["additionalProperties"] is False
    assert all(m["additionalProperties"] is False for m in schema["$defs"].values())
    follow_up = requests[3]["messages"]
    assert sum("Question 1" in m["content"] for m in follow_up if m["role"] == "user") == 1
    assert any(m["role"] == "tool" and "Evidence 1" in m["content"] for m in follow_up)
    assert any(m["role"] == "assistant" and "Evidence 1" in (m["content"] or "") for m in follow_up)
    independent = json.dumps(requests[5]["messages"])
    assert "Evidence 1" not in independent and "Question 2" not in independent


@pytest.mark.asyncio
async def test_large_tool_output_is_readable_from_shell(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    requests = []
    output_path: Path | None = None

    async def model(request: web.Request) -> web.Response:
        nonlocal output_path
        body = await request.json()
        requests.append(body)
        last = body["messages"][-1]
        if len(requests) == 1:
            message = {
                "role": "assistant",
                "tool_calls": [
                    {
                        "id": "large-output",
                        "type": "function",
                        "function": {"name": "large_result", "arguments": "{}"},
                    }
                ],
            }
            reason = "tool_calls"
        elif len(requests) == 2:
            assert last["role"] == "tool"
            assert "Output too large to read at once" in last["content"]
            assert "END-MARKER" not in last["content"]
            match = re.search(r"Saved to: (.+)\n", last["content"])
            assert match is not None
            output_path = Path(match.group(1))
            shell_name = next(
                name
                for name in ("bash", "powershell")
                if any(tool["function"]["name"] == name for tool in body["tools"])
            )
            if shell_name == "powershell":
                path = str(output_path).replace("'", "''")
                command = (
                    f"(Get-Content -Raw -LiteralPath '{path}').EndsWith('END-MARKER')"
                )
            else:
                path = json.dumps(str(output_path))
                command = (
                    'python -c "from pathlib import Path; '
                    f"print(Path({path}).read_text().endswith('END-MARKER'))\""
                )
            message = {
                "role": "assistant",
                "tool_calls": [
                    {
                        "id": "read-output",
                        "type": "function",
                        "function": {
                            "name": shell_name,
                            "arguments": json.dumps(
                                {
                                    "command": command,
                                    "description": "Verify spilled tool output",
                                }
                            ),
                        },
                    }
                ],
            }
            reason = "tool_calls"
        else:
            assert last["role"] == "tool"
            assert "true" in last["content"].lower()
            message = {
                "role": "assistant",
                "content": json.dumps({"answer": "verified", "references": []}),
            }
            reason = "stop"
        return web.json_response(
            {
                "id": f"chatcmpl-{len(requests)}",
                "object": "chat.completion",
                "created": 1700000000,
                "model": body["model"],
                "choices": [
                    {
                        "index": 0,
                        "message": message,
                        "finish_reason": reason,
                    }
                ],
                "usage": {
                    "prompt_tokens": 37,
                    "completion_tokens": 11,
                    "total_tokens": 48,
                },
            }
        )

    async def large_result(_):
        return ToolResult(
            text_result_for_llm="START-MARKER" + ("x" * 25000) + "END-MARKER",
        )

    app = web.Application()
    app.router.add_post("/v1/chat/completions", model)
    runner = web.AppRunner(app)
    await runner.setup()
    await web.TCPSite(runner, "127.0.0.1", 0).start()
    try:
        url = f"http://127.0.0.1:{runner.addresses[0][1]}/v1"
        inference: SessionInferenceOptions = {
            "providers": [
                {
                    "type": "openai",
                    "name": "local",
                    "wire_api": "completions",
                    "base_url": url,
                    "api_key": "synthetic",
                }
            ],
            "models": [
                {
                    "id": "test",
                    "provider": "local",
                    "wire_model": "gpt-4o",
                    "max_prompt_tokens": 32000,
                }
            ],
        }
        monkeypatch.setattr(
            copilot_runtime,
            "get_copilot_token",
            AsyncMock(return_value=None),
        )
        async with copilot_client() as client:
            monkeypatch.setattr(
                client,
                "create_session",
                partial(
                    client.create_session,
                    inference=inference,
                    github={"capi": {"enabled": False}},
                ),
            )
            result = await run_turn(
                client,
                "Inspect the full tool output.",
                instructions="Use the shell to inspect spilled tool output.",
                tools=[
                    Tool(
                        "large_result",
                        "Return a large result.",
                        large_result,
                        parameters={
                            "type": "object",
                            "properties": {},
                            "additionalProperties": False,
                        },
                    )
                ],
                skills=None,
                model="local/test",
            )
            assert result.answer == "verified"
            assert output_path is not None and not output_path.exists()
    finally:
        await runner.cleanup()

    assert output_path is not None


async def exercise_chat(url: str, monkeypatch: pytest.MonkeyPatch) -> None:
    tenant = TenantID.GENERAL_QA_BOT
    search = MagicMock(spec=SearchClient)
    search.top_k = 1
    search.deduplicate_chunks = SearchClient.deduplicate_chunks
    search.expand_by_hierarchy = AsyncMock(side_effect=lambda chunk: chunk)
    search.fused_search = AsyncMock(
        side_effect=[
            [
                KnowledgeChunk(
                    chunk_id=str(n),
                    source="typespec_docs",
                    title=f"Guide {n}",
                    link=f"https://example.test/{n}",
                    content=f"Evidence {n}",
                )
            ]
            for n in (1, 2, 3)
        ]
    )
    knowledge = KnowledgeTools(search_client=search)

    exporter = InMemorySpanExporter()
    monkeypatch.delenv("OTEL_SDK_DISABLED", raising=False)
    provider = TracerProvider()
    monkeypatch.setenv("OTEL_SDK_DISABLED", "true")
    provider.add_span_processor(SimpleSpanProcessor(exporter))
    tracer = provider.get_tracer("integration")
    monkeypatch.setattr(copilot_runtime, "tracer", tracer)
    monkeypatch.setattr(copilot_runtime, "get_copilot_token", AsyncMock(return_value=None))

    @asynccontextmanager
    async def client_factory():
        # Foundry sends the parent over HTTP; the container does not own the root span.
        with tracer.start_as_current_span("host") as root:
            ctx = root.get_span_context()
            carrier = {"traceparent": f"00-{ctx.trace_id:032x}-{ctx.span_id:016x}-01"}
            remote = trace.get_current_span(extract(carrier))
        assert remote.get_span_context().is_remote and not remote.is_recording()
        with trace.use_span(remote):
            async with copilot_client() as client:
                monkeypatch.setattr(
                    client,
                    "create_session",
                    partial(
                        client.create_session, inference=inference, github={"capi": {"enabled": False}}
                    ),
                )
                yield client

    inference: SessionInferenceOptions = {
        "providers": [
            {
                "type": "openai",
                "name": "local",
                "wire_api": "completions",
                "base_url": url,
                "api_key": "synthetic",
            }
        ],
        "models": [
            {"id": "test", "provider": "local", "wire_model": "gpt-4o", "max_prompt_tokens": 32000}
        ],
    }
    host = create_chat_host(
        client_factory,
        knowledge,
        model="local/test",
        instructions="Use the knowledge base.",
        agent_name="azure-sdk-chat-agent",
        skills={"typespec": ("TypeSpec questions", "TypeSpec guidance")},
        tools=[],
        memory=AsyncMock(recall=AsyncMock(return_value=None)),
    )
    project = MagicMock()
    project.agents.get_version = AsyncMock(
        return_value=SimpleNamespace(name="azure-sdk-chat-agent", version="1", status="active")
    )
    tasks = []
    monkeypatch.setattr(BackgroundTaskTracker.instance(), "track", tasks.append)
    async with (
        AsyncOpenAI(
            api_key="offline",
            base_url="http://host.test",
            max_retries=0,
            http_client=httpx2.AsyncClient(transport=httpx2.ASGITransport(app=host)),
        ) as client,
        httpx.AsyncClient(
            transport=httpx.ASGITransport(app=server.app), base_url="http://bot.test"
        ) as bot,
    ):
        settings = AppConfigSnapshot(
            endpoint="https://test.azconfig.io", settings={"AI_FOUNDRY_AGENT_VERSION": "1"}
        )
        service = ChatService(project_client=project, openai_client=client, settings=settings.get)
        monkeypatch.setattr(server, "_chat_service", service)
        conversation_id = f"conv_test_{uuid4().hex}"
        monkeypatch.setattr(
            service,
            "_resolve_conversation",
            AsyncMock(side_effect=[(conversation_id, True), (conversation_id, False)]),
        )
        save = AsyncMock()
        monkeypatch.setattr(service, "_conversation_service", AsyncMock(save_conversation=save))
        for n in (1, 2, 3):
            response = await bot.post(
                "/completion",
                json={
                    "tenant_id": tenant.value,
                    "conversation_id": "thread" if n < 3 else None,
                    "conversation_type": "teams_channel",
                    "with_full_context": True,
                    "message": {"role": "user", "content": f"Question {n}"},
                },
            )
            response.raise_for_status()
            result = ChatResponse.model_validate(response.json())
            assert result.answer == f"Evidence {n}"
            assert result.references and result.references[0].content == result.answer
            assert result.references[0].link == f"https://example.test/{n}"
            assert (
                result.full_context
                and json.loads(result.full_context)[0]["document_content"] == result.answer
            )
        await asyncio.gather(*tasks)
        assert [call.args[0].content for call in save.await_args_list] == ["Evidence 1", "Evidence 2"]
        assert [call.args[0] for call in search.fused_search.await_args_list] == [
            [f"Question {n}"] for n in (1, 2, 3)
        ]

    spans = exporter.get_finished_spans()
    assert len([s for s in spans if s.name == "host"]) == 3
    for index, root in enumerate(s for s in spans if s.name == "host"):
        assert root.context
        trace_id = root.context.trace_id
        children = [s for s in spans if s.context and s.context.trace_id == trace_id and s.parent]
        agent = next(s for s in children if s.name == "invoke_agent azure-sdk-chat-agent")
        assert agent.parent and agent.parent.span_id == root.context.span_id
        assert agent.context
        assert all(
            s.parent and s.parent.span_id == agent.context.span_id for s in children if s != agent
        )
        assert len([s for s in children if s.name.startswith("chat ")]) == (3 if index == 0 else 2)
        expected = ["execute_tool skill"] if index == 0 else []
        assert [s.name for s in children if s.name.startswith("execute_tool ")] == [
            *expected,
            "execute_tool search_knowledge_base",
        ]
        assert any((s.attributes or {}).get("gen_ai.usage.input_tokens") == 37 for s in children)
        assert not any(
            "Evidence" in str(s.attributes) or "Question" in str(s.attributes) for s in children
        )
