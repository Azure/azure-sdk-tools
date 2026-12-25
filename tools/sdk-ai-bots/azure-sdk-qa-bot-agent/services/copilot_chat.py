"""Expose Copilot chat over the native Foundry Responses protocol."""

import inspect
import json
import logging
import os
import re
from collections.abc import AsyncIterator, Callable, Sequence
from contextlib import AbstractAsyncContextManager
from dataclasses import replace
from typing import Literal

import httpx
from azure.ai.agentserver.responses import (
    CreateResponse,
    ResponseContext,
    ResponseEventStream,
    ResponsesAgentServerHost,
)
from azure.ai.agentserver.responses.models import (
    OutputItem,  # pyright: ignore[reportPrivateImportUsage] -- generated public re-export
    ResponseStreamEvent,  # pyright: ignore[reportPrivateImportUsage] -- generated public re-export
)
from azure.core.exceptions import AzureError
from copilot import CopilotClient, JsonRpcError, define_tool
from copilot.session import Attachment
from copilot.tools import Tool, ToolInvocation, ToolResult
from opentelemetry import context as otel_context
from pydantic import BaseModel, Field

from config.tenant_config import TenantID, get_tenant_config
from skills.tenant_skills import get_skill_to_tenant_map
from tools.knowledge_tools import KnowledgeTools
from utils import copilot_runtime
from utils.memory_context_provider import ChatMemory

logger = logging.getLogger(__name__)
SEARCH = "search_knowledge_base"
WIKI = "wiki_search"
MAX_TOOL_CALLS = 10


class WikiInput(BaseModel, extra="forbid"):
    queries: list[str] = Field(min_length=1, max_length=3)
    tenant_id: TenantID
    sources: list[str] | None = None
    search_mode: Literal["quick", "deep"] = "quick"


class SearchInput(WikiInput):
    service_type: Literal["management-plane", "data-plane"] | None = None


class SkillInput(BaseModel, extra="forbid"):
    name: str


def _text(item: dict) -> str:
    return "\n".join(part["text"] for part in item.get("content", []) if part.get("text"))


def _attachments(items: list[dict]) -> list[Attachment]:
    images: list[Attachment] = []
    for item in items:
        for part in item.get("content", []):
            if part.get("type") == "input_image":
                match = re.fullmatch(
                    r"data:(image/[\w.+-]+);base64,([a-zA-Z0-9+/=]+)", part["image_url"]
                )
                if not match:
                    raise ValueError("Expected inline image data")
                images.append({"type": "blob", "mimeType": match[1], "data": match[2]})
    return images


def _history(items: Sequence[OutputItem]) -> list[dict]:
    """Import completed turns without dispatching historical calls again."""
    events = []
    calls = set()
    for index, item in enumerate(items):
        data = item.as_dict()
        if data["type"] == "function_call" and data["name"] in (SEARCH, WIKI):
            calls.add(data["call_id"])
            call = {"toolCallId": data["call_id"], "arguments": json.loads(data["arguments"])}
            events.append(
                {
                    "type": "assistant.message",
                    "data": {
                        "messageId": f"call-{index}",
                        "content": "",
                        "toolRequests": [{"name": data["name"], **call}],
                    },
                }
            )
            events.append({"type": "tool.execution_start", "data": {"toolName": data["name"], **call}})
        elif data["type"] == "function_call_output" and data["call_id"] in calls:
            events.append(
                {
                    "type": "tool.execution_complete",
                    "data": {
                        "toolCallId": data["call_id"],
                        "success": True,
                        "result": {"content": data["output"]},
                    },
                }
            )
        elif data["type"] == "message" and data["role"] in ("user", "assistant"):
            text = _text(data)
            # Native history requires messageId for assistant messages only.
            payload = {"content": text}
            if data["role"] == "assistant":
                payload["messageId"] = f"text-{index}"
            events.append({"type": f"{data['role']}.message", "data": payload})
    return events


def create_chat_host(
    client_factory: Callable[[], AbstractAsyncContextManager[CopilotClient]],
    knowledge: KnowledgeTools,
    *,
    model: str,
    instructions: str,
    agent_name: str,
    skills: dict[str, tuple[str, str]],
    tools: list[Tool],
    memory: ChatMemory,
) -> ResponsesAgentServerHost:
    host = ResponsesAgentServerHost()

    @host.response_handler
    async def respond(
        request: CreateResponse, context: ResponseContext, cancellation_signal: object
    ) -> AsyncIterator[ResponseStreamEvent]:
        stream = ResponseEventStream(response_id=context.response_id, model=request.model)
        yield stream.emit_created()
        yield stream.emit_in_progress()
        evidence: list[tuple[str, str, str, str]] = []
        count = 0

        @define_tool(
            name=SEARCH, description="Search source documents for 1-3 questions.", skip_permission=True
        )
        async def retrieve(args: SearchInput) -> str:
            validate_scope(args)
            return (
                await knowledge.search_knowledge_base(**args.model_dump(mode="json"))
            ).model_dump_json()

        @define_tool(
            name=WIKI,
            description="Search wiki overviews and their source documents.",
            skip_permission=True,
        )
        async def wiki(args: WikiInput) -> str:
            validate_scope(args)
            return (await knowledge.wiki_search(**args.model_dump(mode="json"))).model_dump_json()

        def validate_scope(args: WikiInput) -> None:
            config = get_tenant_config(args.tenant_id)
            if args.tenant_id not in active or not config or config.agent.name != agent_name:
                raise ValueError("Load the tenant skill before searching")
            if args.sources and not set(args.sources).issubset(s.name for s in config.sources):
                raise ValueError("Unknown source for tenant")

        @define_tool(
            name="load_skill",
            description="Load a named skill with its references.",
            skip_permission=True,
        )
        async def load_skill(args: SkillInput) -> str:
            content = skills[args.name][1]
            if target := get_skill_to_tenant_map().get(args.name):
                active.add(target)
            return content

        async def invoke(invocation: ToolInvocation) -> ToolResult:
            nonlocal count
            count += 1
            if count > MAX_TOOL_CALLS:
                return ToolResult(result_type="failure", text_result_for_llm="Tool call limit reached.")
            name = invocation.tool_name
            handler = registered[name].handler
            if not handler:
                raise RuntimeError("Missing tool handler")
            with copilot_runtime.tracer.start_as_current_span(
                f"execute_tool {name}",
                context=parent,
                attributes={"gen_ai.operation.name": "execute_tool", "gen_ai.tool.name": name},
                record_exception=False,
            ):
                result = handler(invocation)
                if inspect.isawaitable(result):
                    result = await result
            if name in (SEARCH, WIKI) and result.result_type == "success":
                evidence.append(
                    (
                        name,
                        invocation.tool_call_id,
                        json.dumps(invocation.arguments),
                        result.text_result_for_llm,
                    )
                )
            return result

        try:
            items = [item.as_dict() for item in await context.get_input_items()]
            users = [item for item in items if item.get("role") == "user"]
            question = "\n\n".join(_text(item) for item in users).strip()
            if not question:
                yield stream.emit_failed(message="Expected a user question.")
                return
            history = await context.get_history()
            systems = [_text(item) for item in items if item.get("role") == "system"]
            # Only the current request can select a user's memory in a shared thread.
            scope = next(
                (
                    m[1]
                    for s in systems
                    if (m := re.fullmatch(r"\[memory_scope\] value=(v2_user_[0-9a-f]{64})", s))
                ),
                "",
            )
            systems.extend(_text(d) for h in history if (d := h.as_dict()).get("role") == "system")
            tenant_context = next(
                (s for s in systems if s.startswith("[tenant_context] original_tenant_id=")), ""
            )
            tenant = (
                TenantID(tenant_context.split("=", 1)[1].split()[0])
                if tenant_context
                else TenantID.GENERAL_QA_BOT
            )
            active = {tenant}
            prompt = [
                instructions,
                tenant_context or f"[tenant_context] original_tenant_id={tenant.value}",
            ]
            registered = {tool.name: tool for tool in (retrieve, wiki, *tools)}
            if tenant != TenantID.AZURE_TYPESPEC_AUTHORING:
                registered[load_skill.name] = load_skill
                prompt.append(
                    "Available skills:\n" + "\n".join(f"{k}: {v[0]}" for k, v in skills.items())
                )
            if memories := await memory.recall(question, scope, tenant.value, context.response_id):
                question_with_memory = f"{memories}\n\n{question}"
            else:
                question_with_memory = question
            previous = _history(history)
            async with client_factory() as client:
                with copilot_runtime.tracer.start_as_current_span(
                    f"invoke_agent {agent_name}",
                    attributes={
                        "gen_ai.operation.name": "invoke_agent",
                        "gen_ai.agent.name": agent_name,
                        "gen_ai.agent.version": os.getenv("APP_VERSION", ""),
                    },
                    record_exception=False,
                ):
                    parent = otel_context.get_current()
                    answer = await copilot_runtime.run_turn(
                        client,
                        question_with_memory,
                        model=model,
                        instructions="\n\n".join(prompt),
                        tools=[replace(t, handler=invoke) for t in registered.values()],
                        attachments=_attachments(users),
                        history=previous,
                    )
            await memory.remember(question, answer.answer, scope)
        except (AzureError, httpx.HTTPError, JsonRpcError, OSError, RuntimeError, ValueError) as exc:
            logger.error("Copilot turn failed: %s", type(exc).__name__)
            yield stream.emit_failed(message="Copilot turn failed.")
            return
        for name, call_id, arguments, output in evidence:
            for event in stream.output_item_function_call(name, call_id, arguments):
                yield event
            for event in stream.output_item_function_call_output(call_id, output):
                yield event
        for event in stream.output_item_message(answer.model_dump_json()):
            yield event
        yield stream.emit_completed()

    return host
