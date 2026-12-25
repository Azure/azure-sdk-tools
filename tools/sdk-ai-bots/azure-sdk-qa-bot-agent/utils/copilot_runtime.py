"""Copilot execution for a single chat turn, independent of the hosting framework."""

import asyncio
import os
from collections.abc import AsyncIterator
from contextlib import asynccontextmanager
from tempfile import TemporaryDirectory

from copilot import CopilotClient, SessionEvent, rpc
from copilot.client import RuntimeConnection, SessionInferenceOptions
from copilot.session import PermissionNoResult
from copilot.session_events import AssistantUsageData
from copilot.tools import Tool
from opentelemetry import context, trace
from pydantic import BaseModel

from models.chat import ChatAgentReference

tracer = trace.get_tracer(__name__)


# Strict structured output requires closed objects at every level.
class CopilotReference(ChatAgentReference, extra="forbid"):
    pass


class CopilotOutput(BaseModel, extra="forbid"):
    answer: str
    references: list[CopilotReference]


@asynccontextmanager
async def copilot_client(token: str | None) -> AsyncIterator[CopilotClient]:
    """Isolate credentials and session files for this invocation."""
    with TemporaryDirectory() as home:
        env = {key: os.environ[key] for key in ("PATH", "SYSTEMROOT") if key in os.environ}
        env.update(HOME=home, USERPROFILE=home, TEMP=home, TMP=home, COPILOT_DISABLE_TELEMETRY="1")
        runtime = RuntimeConnection.for_spawned_stdio(
            path=os.getenv("COPILOT_CLI_PATH"),
            env=env,
            base_directory=home,
            working_directory=home,
        )
        async with CopilotClient(
            mode="empty", runtime=runtime, github={"token": token, "use_logged_in_user": False}
        ) as client:
            yield client


async def run_turn(
    client: CopilotClient,
    question: str,
    *,
    instructions: str,
    tools: list[Tool],
    model: str,
    history: list[dict] | None = None,
    inference: SessionInferenceOptions | None = None,
) -> CopilotOutput:
    session = await client.create_session(
        model=model,
        enable_config_discovery=False,
        system_message={"mode": "replace", "content": instructions},
        github={"capi": {"enabled": False}} if inference and inference.get("providers") else None,
        permissions={"on_request": lambda *_: PermissionNoResult()},
        tools={"available_tools": [tool.name for tool in tools], "definitions": tools},
        inference=inference,
    )
    try:
        if history:
            await session.rpc.history.import_conversation(
                rpc.SessionHistoryImportConversationRequest.from_dict({"events": history})  # pyright: ignore[reportPrivateImportUsage] -- public rpc re-export
            )
        # SDK callbacks run outside the request task. Keep the Foundry parent, not the callback context.
        parent = context.get_current()

        def record_usage(event: SessionEvent) -> None:
            usage = event.data
            if not isinstance(usage, AssistantUsageData):
                return
            end = int(event.timestamp.timestamp() * 1e9)
            duration = int(usage.duration.total_seconds() * 1e9) if usage.duration else 0
            span = tracer.start_span(
                f"chat {usage.model}",
                context=parent,
                kind=trace.SpanKind.CLIENT,
                start_time=end - duration,
                attributes={"gen_ai.operation.name": "chat", "gen_ai.response.model": usage.model},
            )
            if usage.input_tokens is not None:
                span.set_attribute("gen_ai.usage.input_tokens", usage.input_tokens)
            if usage.output_tokens is not None:
                span.set_attribute("gen_ai.usage.output_tokens", usage.output_tokens)
            span.end(end_time=end)

        unsubscribe = session.on(record_usage)
        try:
            return await session.send_and_wait_typed(question, CopilotOutput, timeout=75, max_tool_turns=3)
        finally:
            unsubscribe()
    except (TimeoutError, asyncio.CancelledError):
        await session.abort()
        raise
    finally:
        await session.disconnect()
        await client.delete_session(session.session_id)
