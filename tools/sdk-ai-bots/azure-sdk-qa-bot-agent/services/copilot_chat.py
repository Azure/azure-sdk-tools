"""Expose a text-only Copilot chat turn over the native Foundry Responses protocol."""

import json
import logging
from collections.abc import AsyncIterator, Awaitable, Callable, Sequence
from contextlib import AbstractAsyncContextManager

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
from copilot.client import SessionInferenceOptions
from copilot.tools import ToolInvocation, ToolResult
from opentelemetry import context as otel_context
from pydantic import BaseModel

from models.knowledge import SearchKnowledgeBaseResult
from utils import copilot_runtime

logger = logging.getLogger(__name__)
SEARCH = "search_knowledge_base"


class SearchInput(BaseModel, extra="forbid"):
    query: str


def _history(items: Sequence[OutputItem]) -> list[dict]:
    """Import completed turns without dispatching historical calls again."""
    events = []
    for index, item in enumerate(items):
        data = item.as_dict()
        if data["type"] == "function_call" and data["name"] == SEARCH:
            call = {"toolCallId": data["call_id"], "arguments": json.loads(data["arguments"])}
            events.append(
                {
                    "type": "assistant.message",
                    "data": {
                        "messageId": f"call-{index}",
                        "content": "",
                        "toolRequests": [{"name": SEARCH, **call}],
                    },
                }
            )
            events.append({"type": "tool.execution_start", "data": {"toolName": SEARCH, **call}})
        elif data["type"] == "function_call_output":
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
            text = "".join(part.get("text", "") for part in data["content"])
            # Native history requires messageId for assistant messages only.
            payload = {"content": text}
            if data["role"] == "assistant":
                payload["messageId"] = f"text-{index}"
            events.append({"type": f"{data['role']}.message", "data": payload})
    return events


def create_chat_host(
    client_factory: Callable[[], AbstractAsyncContextManager[CopilotClient]],
    search: Callable[[str], Awaitable[SearchKnowledgeBaseResult]],
    *,
    model: str,
    instructions: str,
    allowed_questions: frozenset[str],
    allow_history: bool = False,
    inference: SessionInferenceOptions | None = None,
) -> ResponsesAgentServerHost:
    host = ResponsesAgentServerHost()

    @host.response_handler
    async def respond(
        request: CreateResponse, context: ResponseContext, cancellation_signal: object
    ) -> AsyncIterator[ResponseStreamEvent]:
        stream = ResponseEventStream(response_id=context.response_id, model=request.model)
        yield stream.emit_created()
        yield stream.emit_in_progress()
        evidence = []

        @define_tool(name=SEARCH, description="Search the knowledge base.", skip_permission=True)
        async def retrieve(args: SearchInput, invocation: ToolInvocation) -> ToolResult:
            with copilot_runtime.tracer.start_as_current_span(
                f"execute_tool {SEARCH}",
                context=parent,
                attributes={"gen_ai.operation.name": "execute_tool", "gen_ai.tool.name": SEARCH},
                record_exception=False,
                set_status_on_exception=False,
            ):
                docs = await search(args.query)
            payload = docs.model_dump_json()
            evidence.append((invocation.tool_call_id, args.model_dump_json(), payload))
            return ToolResult(text_result_for_llm=payload)

        try:
            items = await context.get_input_items()
            current = items[-1].as_dict() if items else {}
            parts = current.get("content", [])
            if current.get("role") != "user" or len(parts) != 1 or parts[0].get("type") != "input_text":
                yield stream.emit_failed(message="Expected one text question.")
                return
            history = await context.get_history()
            if parts[0]["text"] not in allowed_questions or (history and not allow_history):
                yield stream.emit_failed(message="Only isolated validation requests are supported.")
                return
            previous = _history(history)
            async with client_factory() as client:
                with copilot_runtime.tracer.start_as_current_span(
                    "invoke_agent copilot",
                    attributes={"gen_ai.operation.name": "invoke_agent", "gen_ai.agent.name": "copilot"},
                    record_exception=False,
                    set_status_on_exception=False,
                ):
                    parent = otel_context.get_current()
                    answer = await copilot_runtime.run_turn(
                        client,
                        parts[0]["text"],
                        model=model,
                        instructions=instructions,
                        tools=[retrieve],
                        history=previous,
                        inference=inference,
                    )
        except (AzureError, httpx.HTTPError, JsonRpcError, OSError, RuntimeError, ValueError) as exc:
            logger.error("Copilot turn failed: %s", type(exc).__name__)
            yield stream.emit_failed(message="Copilot turn failed.")
            return
        for call_id, arguments, output in evidence:
            for event in stream.output_item_function_call(SEARCH, call_id, arguments):
                yield event
            for event in stream.output_item_function_call_output(call_id, output):
                yield event
        for event in stream.output_item_message(answer.model_dump_json()):
            yield event
        yield stream.emit_completed()

    return host
