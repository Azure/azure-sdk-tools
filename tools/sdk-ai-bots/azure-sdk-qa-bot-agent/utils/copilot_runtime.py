"""Copilot execution for a single chat turn, independent of the hosting framework."""

import asyncio
import logging
import os
from collections.abc import AsyncIterator
from contextlib import asynccontextmanager
from tempfile import TemporaryDirectory

from copilot import (
    CopilotClient,
    PermissionHandler,
    PreToolUseHookInput,
    PreToolUseHookOutput,
    SessionEvent,
    SkillProvider,
    ToolSet,
    rpc,
)
from copilot.client import RuntimeConnection
from copilot.session import Attachment, CopilotSession
from copilot.session_events import (
    AssistantUsageData,
    ToolExecutionCompleteData,
    ToolExecutionStartData,
)
from copilot.tools import Tool
from opentelemetry import context, trace

from models.chat import ChatAgentOutput
from tools.github_mcp_tools import get_copilot_token

tracer = trace.get_tracer(__name__)
logger = logging.getLogger(__name__)
MAX_TOOL_CALLS = 10
SUPPORTED_REASONING_EFFORTS = frozenset({"medium", "high"})


@asynccontextmanager
async def copilot_client() -> AsyncIterator[CopilotClient]:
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
            mode="empty",
            runtime=runtime,
            github={"token": await get_copilot_token(), "use_logged_in_user": False},
        ) as client:
            yield client


async def _apply_reasoning_effort(
    session: CopilotSession, reasoning_effort: str | None
) -> None:
    if not reasoning_effort:
        return
    if reasoning_effort not in SUPPORTED_REASONING_EFFORTS:
        raise ValueError(
            f"Unsupported Copilot reasoning effort: {reasoning_effort}"
        )

    result = await session.rpc.model.set_reasoning_effort(
        rpc.ModelSetReasoningEffortRequest(reasoning_effort)  # pyright: ignore[reportCallIssue] -- generated request accepts this field at runtime
    )
    if result.reasoning_effort != reasoning_effort:
        raise RuntimeError("Copilot did not apply the requested reasoning effort.")

    logger.info(
        "Applied Copilot reasoning effort: %s",
        reasoning_effort,
    )


async def run_turn(
    client: CopilotClient,
    question: str,
    *,
    instructions: str,
    tools: list[Tool],
    skills: SkillProvider | None,
    model: str,
    reasoning_effort: str | None = None,
    history: list[dict] | None = None,
    attachments: list[Attachment] | None = None,
) -> ChatAgentOutput:
    calls = 0

    def limit_calls(_: PreToolUseHookInput, __: dict[str, str]) -> PreToolUseHookOutput | None:
        nonlocal calls
        calls += 1
        if calls > MAX_TOOL_CALLS:
            return {"permissionDecision": "deny", "permissionDecisionReason": "Tool call limit reached."}
        return None

    # The hosted Linux runtime exposes bash; local Windows validation exposes PowerShell.
    available = ToolSet().add_builtin(("bash", "powershell"))
    for tool in tools:
        available.add_custom(tool.name)
    if skills:
        available.add_builtin("skill")
    session = await client.create_session(
        model=model,
        enable_config_discovery=False,
        system_message={"mode": "replace", "content": instructions},
        tools={"available_tools": available, "definitions": tools, "large_output": {"enabled": True}},
        skills={"enabled": skills is not None, "provider": skills, "included_builtin_skills": []},
        permissions={"on_request": PermissionHandler.approve_all},
        hooks={"handlers": {"on_pre_tool_use": limit_calls}},
        state={"infinite_sessions": {"enabled": True}},
    )
    try:
        await _apply_reasoning_effort(session, reasoning_effort)
        if history:
            await session.rpc.history.import_conversation(
                rpc.SessionHistoryImportConversationRequest.from_dict({"events": history})  # pyright: ignore[reportPrivateImportUsage] -- public rpc re-export
            )
        # SDK callbacks run outside the request task. Keep the Foundry parent, not the callback context.
        parent = context.get_current()

        pending: dict[str, tuple[str, int]] = {}

        def record_event(event: SessionEvent) -> None:
            usage = event.data
            end = int(event.timestamp.timestamp() * 1e9)
            if isinstance(usage, ToolExecutionStartData):
                pending[usage.tool_call_id] = (usage.tool_name, end)
            elif isinstance(usage, ToolExecutionCompleteData) and usage.tool_call_id in pending:
                name, start = pending.pop(usage.tool_call_id)
                tracer.start_span(
                    f"execute_tool {name}",
                    context=parent,
                    start_time=start,
                    attributes={"gen_ai.operation.name": "execute_tool", "gen_ai.tool.name": name},
                ).end(end_time=end)
            if not isinstance(usage, AssistantUsageData):
                return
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

        session.on(record_event)
        return await session.send_and_wait_typed(
            question, ChatAgentOutput, attachments=attachments, timeout=240, max_tool_turns=8
        )
    except (TimeoutError, asyncio.CancelledError):
        await session.abort()
        raise
    finally:
        await session.disconnect()
        await client.delete_session(session.session_id)
