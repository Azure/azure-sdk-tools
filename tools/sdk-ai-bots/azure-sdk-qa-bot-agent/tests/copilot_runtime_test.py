from types import SimpleNamespace
from unittest.mock import AsyncMock, MagicMock

import pytest
from copilot import PermissionHandler

from utils.copilot_runtime import _apply_reasoning_effort, run_turn


@pytest.mark.asyncio
async def test_reasoning_effort_is_optional() -> None:
    session = MagicMock()
    session.rpc.model.set_reasoning_effort = AsyncMock()

    await _apply_reasoning_effort(session, None)

    session.rpc.model.set_reasoning_effort.assert_not_awaited()


@pytest.mark.asyncio
async def test_reasoning_effort_is_applied() -> None:
    session = MagicMock()
    session.rpc.model.set_reasoning_effort = AsyncMock(
        return_value=SimpleNamespace(reasoning_effort="medium")
    )

    await _apply_reasoning_effort(session, "medium")

    call = session.rpc.model.set_reasoning_effort.await_args
    assert call is not None
    request = call.args[0]
    assert request.reasoning_effort == "medium"


@pytest.mark.asyncio
async def test_reasoning_effort_rejects_runtime_mismatch() -> None:
    session = MagicMock()
    session.rpc.model.set_reasoning_effort = AsyncMock(
        return_value=SimpleNamespace(reasoning_effort="low")
    )

    with pytest.raises(RuntimeError, match="did not apply"):
        await _apply_reasoning_effort(session, "medium")


@pytest.mark.asyncio
async def test_reasoning_effort_rejects_unsupported_value() -> None:
    session = MagicMock()
    session.rpc.model.set_reasoning_effort = AsyncMock()

    with pytest.raises(ValueError, match="Unsupported"):
        await _apply_reasoning_effort(session, "banana")

    session.rpc.model.set_reasoning_effort.assert_not_awaited()


@pytest.mark.asyncio
async def test_run_turn_enables_shell_and_large_output() -> None:
    session = MagicMock()
    session.session_id = "session-1"
    session.send_and_wait_typed = AsyncMock(return_value=MagicMock())
    session.disconnect = AsyncMock()
    client = MagicMock()
    client.create_session = AsyncMock(return_value=session)
    client.delete_session = AsyncMock()

    await run_turn(
        client,
        "Inspect the tool output.",
        instructions="Use evidence.",
        tools=[],
        skills=None,
        model="gpt-6.1-sol",
    )

    options = client.create_session.await_args.kwargs
    assert list(options["tools"]["available_tools"]) == [
        "builtin:bash",
        "builtin:powershell",
    ]
    assert options["tools"]["large_output"] == {"enabled": True}
    assert options["permissions"]["on_request"] == PermissionHandler.approve_all
    session.disconnect.assert_awaited_once()
    client.delete_session.assert_awaited_once_with("session-1")
