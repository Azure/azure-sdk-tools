"""Expose Copilot chat over the Foundry Responses protocol."""

import json
import logging
import os
import re
from collections.abc import AsyncIterator, Callable, Mapping, Sequence
from contextlib import AbstractAsyncContextManager
from typing import Any

import httpx
from agent_framework import Message
from agent_framework_foundry_hosting import FoundryRequestScope
from agent_framework_foundry_hosting_responses import ResponsesRequest
from azure.ai.agentserver.core import get_request_context
from azure.ai.agentserver.responses import (
    CreateResponse,
    ResponseContext,
    ResponseEventStream,
    ResponsesAgentServerHost,
)
from azure.ai.agentserver.responses.models import (
    ResponseStreamEvent,  # pyright: ignore[reportPrivateImportUsage] -- public generated re-export
)
from azure.core.exceptions import AzureError
from copilot import CopilotClient, JsonRpcError
from copilot.session import Attachment
from copilot.tools import Tool, ToolInvocation

from config.tenant_config import TenantID, get_tenant_config
from skills.tenant_skills import ChatSkills
from tools.knowledge_tools import KnowledgeTools, RetrievalInput
from utils import copilot_runtime
from utils.hosted_agent_input import chat_service_messages
from utils.memory_context_provider import ChatMemory

logger = logging.getLogger(__name__)


def _text(item: Mapping[str, Any]) -> str:
    return "\n".join(part["text"] for part in item.get("content", []) if part.get("text"))


def _attachments(items: list[Message]) -> list[Attachment]:
    images: list[Attachment] = []
    for item in items:
        for part in item.contents:
            if part.type == "data":
                match = re.fullmatch(
                    r"data:(image/[\w.+-]+);base64,([a-zA-Z0-9+/=]+)", part.uri or ""
                )
                if not match:
                    raise ValueError("Expected inline image data")
                images.append({"type": "blob", "mimeType": match[1], "data": match[2]})
    return images


def _history(items: Sequence[Mapping[str, Any]], retrieval_names: set[str]) -> list[dict]:
    """Import completed turns without dispatching historical calls again."""
    events = []
    calls = set()
    for index, data in enumerate(items):
        if data["type"] == "function_call" and data["name"] in retrieval_names:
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
    reasoning_effort: str | None = None,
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
        stream = ResponseEventStream(response_id=context.response_id, request=request)
        yield stream.emit_created()
        yield stream.emit_in_progress()
        evidence: list[tuple[str, str, str, str]] = []

        def record(call: ToolInvocation, payload: str) -> None:
            evidence.append((call.tool_name, call.tool_call_id, json.dumps(call.arguments), payload))

        try:
            caller = FoundryRequestScope.from_context(
                host.config, get_request_context(), local_session_id=context.response_id
            )
            items = chat_service_messages(await ResponsesRequest.from_context(request, context, caller))
            users = [item for item in items if item.role == "user"]
            question = "\n\n".join(item.text for item in users).strip()
            if not question:
                yield stream.emit_failed(message="Expected a user question.")
                return
            history = await context.get_history()
            systems = [item.text for item in items if item.role == "system"]
            # Only the current request can select a user's memory in a shared thread.
            scope = next(
                (
                    m[1]
                    for s in systems
                    if (m := re.fullmatch(r"\[memory_scope\] value=(v2_user_[0-9a-f]{64})", s))
                ),
                "",
            )
            systems.extend(_text(item) for item in history if item.get("role") == "system")
            tenant_context = next(
                (s for s in systems if s.startswith("[tenant_context] original_tenant_id=")), ""
            )
            tenant = (
                TenantID(tenant_context.split("=", 1)[1].split()[0])
                if tenant_context
                else TenantID.GENERAL_QA_BOT
            )
            provider = ChatSkills(tenant, skills)

            def authorize(args: RetrievalInput) -> None:
                config = get_tenant_config(args.tenant_id)
                if args.tenant_id not in provider.active or not config or config.agent.name != agent_name:
                    raise ValueError("Load the tenant skill before searching")
                if args.sources and not set(args.sources).issubset(s.name for s in config.sources):
                    raise ValueError("Unknown source for tenant")

            retrieval = knowledge.copilot_tools(authorize, record)
            tenant_context = tenant_context or f"[tenant_context] original_tenant_id={tenant.value}"
            memories = await memory.recall(question, scope, tenant.value, context.response_id)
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
                    answer = await copilot_runtime.run_turn(
                        client,
                        f"{memories}\n\n{question}" if memories else question,
                        model=model,
                        reasoning_effort=reasoning_effort,
                        instructions=f"{instructions}\n\n{tenant_context}",
                        tools=[*retrieval, *tools],
                        skills=provider if provider.catalog else None,
                        attachments=_attachments(users),
                        history=_history(history, {tool.name for tool in retrieval}),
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
