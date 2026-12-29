from types import SimpleNamespace
from unittest.mock import AsyncMock, MagicMock

import pytest

from utils.copilot_runtime import _apply_model_allowlist


@pytest.mark.asyncio
async def test_model_allowlist_is_optional() -> None:
    session = MagicMock()
    session.rpc.model.set_allowed_models = AsyncMock()

    await _apply_model_allowlist(session, "auto", None)

    session.rpc.model.set_allowed_models.assert_not_awaited()


@pytest.mark.asyncio
async def test_model_allowlist_preserves_auto_selection() -> None:
    session = MagicMock()
    session.rpc.model.set_allowed_models = AsyncMock(
        return_value=SimpleNamespace(
            effective_allowed_models=["auto", "gpt-6.2-sol", "gpt-6.1-sol"],
            model_id="auto",
        )
    )

    await _apply_model_allowlist(
        session, "auto", ["gpt-6.2-sol", "gpt-6.1-sol", "gpt-6.2-sol"]
    )

    call = session.rpc.model.set_allowed_models.await_args
    assert call is not None
    request = call.args[0]
    assert request.allowed_models == ["auto", "gpt-6.2-sol", "gpt-6.1-sol"]


@pytest.mark.asyncio
async def test_model_allowlist_rejects_runtime_fallback() -> None:
    session = MagicMock()
    session.rpc.model.set_allowed_models = AsyncMock(
        return_value=SimpleNamespace(
            effective_allowed_models=["gpt-6.2-sol", "gpt-6.1-sol"],
            model_id="gpt-6.2-sol",
        )
    )

    with pytest.raises(RuntimeError, match="did not apply"):
        await _apply_model_allowlist(
            session, "auto", ["gpt-6.2-sol", "gpt-6.1-sol"]
        )


@pytest.mark.asyncio
async def test_model_allowlist_rejects_changed_selection() -> None:
    session = MagicMock()
    session.rpc.model.set_allowed_models = AsyncMock(
        return_value=SimpleNamespace(
            effective_allowed_models=["auto", "gpt-6.2-sol", "gpt-6.1-sol"],
            model_id="gpt-6.2-sol",
        )
    )

    with pytest.raises(RuntimeError, match="changed the configured model"):
        await _apply_model_allowlist(
            session, "auto", ["gpt-6.2-sol", "gpt-6.1-sol"]
        )
