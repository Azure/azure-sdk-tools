"""Copilot execution for a single chat turn, independent of the hosting framework."""

import asyncio
import os
from collections.abc import AsyncIterator
from contextlib import asynccontextmanager
from pathlib import Path
from tempfile import TemporaryDirectory

from copilot import CopilotClient, rpc
from copilot.client import RuntimeConnection, SessionInferenceOptions
from copilot.session import PermissionNoResult
from copilot.tools import Tool
from pydantic import BaseModel

from models.chat import ChatAgentReference
from utils.copilot_tracing import export_runtime_spans


# Strict structured output requires closed objects at every level.
class CopilotReference(ChatAgentReference, extra="forbid"):
    pass


class CopilotOutput(BaseModel, extra="forbid"):
    answer: str
    references: list[CopilotReference]


@asynccontextmanager
async def copilot_client(token: str | None) -> AsyncIterator[CopilotClient]:
    """Isolate credentials, session files and native telemetry for this invocation."""
    with TemporaryDirectory() as home:
        path = Path(home) / "spans.jsonl"
        env = {key: os.environ[key] for key in ("PATH", "SYSTEMROOT") if key in os.environ}
        env.update(HOME=home, USERPROFILE=home, TEMP=home, TMP=home, COPILOT_DISABLE_TELEMETRY="1")
        runtime = RuntimeConnection.for_spawned_stdio(
            path=os.getenv("COPILOT_CLI_PATH"),
            env=env,
            base_directory=home,
            working_directory=home,
        )
        try:
            async with CopilotClient(
                mode="empty",
                runtime=runtime,
                github={"token": token, "use_logged_in_user": False},
                observability={
                    "telemetry": {"file_path": str(path), "exporter_type": "file", "capture_content": False}
                },
            ) as client:
                yield client
        finally:
            # The native exporter flushes when the client stops.
            await asyncio.to_thread(export_runtime_spans, path)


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
        return await session.send_and_wait_typed(question, CopilotOutput, timeout=75, max_tool_turns=3)
    except (TimeoutError, asyncio.CancelledError):
        await session.abort()
        raise
    finally:
        await session.disconnect()
        await client.delete_session(session.session_id)
