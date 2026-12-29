"""Regression tests for optional stdio MCP startup failures."""

from __future__ import annotations

import sys
from contextlib import AsyncExitStack
from pathlib import Path

import pytest
from mcp import StdioServerParameters
from mcp.shared.exceptions import MCPError

_PROJECT_ROOT = str(Path(__file__).resolve().parent.parent)
if _PROJECT_ROOT not in sys.path:
    sys.path.insert(0, _PROJECT_ROOT)

from tools import readonly_stdio_tools


class _FailingClient:
    def __init__(self, error: BaseException) -> None:
        self._error = error

    async def __aenter__(self):
        raise self._error

    async def __aexit__(self, _exc_type, _exc, _traceback) -> None:
        return None


class _DiscoveryFailingClient:
    def __init__(self) -> None:
        self.closed = False

    async def __aenter__(self):
        return self

    async def __aexit__(self, _exc_type, _exc, _traceback) -> None:
        self.closed = True

    async def list_tools(self):
        raise MCPError(-32000, "Connection closed")


@pytest.mark.asyncio
async def test_optional_mcp_connection_closed_does_not_block_startup(monkeypatch) -> None:
    error = ExceptionGroup(
        "transport failed",
        [ExceptionGroup("task group failed", [MCPError(-32000, "Connection closed")])],
    )
    monkeypatch.setattr("tools.Client", lambda _params: _FailingClient(error))

    async with AsyncExitStack() as stack:
        tools = await readonly_stdio_tools(
            stack,
            StdioServerParameters(command="azsdk", args=["mcp"]),
            ("azsdk_get_pipeline_status",),
        )

    assert tools == []


@pytest.mark.asyncio
async def test_failed_tool_discovery_closes_mcp_client(monkeypatch) -> None:
    client = _DiscoveryFailingClient()
    monkeypatch.setattr("tools.Client", lambda _params: client)

    async with AsyncExitStack() as stack:
        tools = await readonly_stdio_tools(
            stack,
            StdioServerParameters(command="azsdk", args=["mcp"]),
            ("azsdk_get_pipeline_status",),
        )

    assert tools == []
    assert client.closed


@pytest.mark.asyncio
async def test_unexpected_exception_group_is_not_suppressed(monkeypatch) -> None:
    error = ExceptionGroup("unexpected failure", [AssertionError("programming error")])
    monkeypatch.setattr("tools.Client", lambda _params: _FailingClient(error))

    async with AsyncExitStack() as stack:
        with pytest.raises(ExceptionGroup, match="unexpected failure"):
            await readonly_stdio_tools(
                stack,
                StdioServerParameters(command="azsdk", args=["mcp"]),
                ("azsdk_get_pipeline_status",),
            )
