from types import SimpleNamespace
from unittest.mock import AsyncMock, MagicMock

import pytest

from utils.copilot_runtime import _apply_reasoning_effort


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
