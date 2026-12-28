"""Tool registry for the Azure SDK QA Bot hosted agent.

Each tool method is registered automatically when decorated with ``@tool``.
The response model is inferred from the method's return type annotation.
"""

from __future__ import annotations

import importlib
import logging
import pkgutil
import sys
from collections.abc import Callable
from contextlib import AsyncExitStack
from pathlib import Path
from typing import get_type_hints

from copilot.tools import Tool, ToolInvocation, ToolResult
from mcp import Client, StdioServerParameters
from mcp.types import CallToolResult

logger = logging.getLogger(__name__)

TOOL_REGISTRY: dict[str, type] = {}

# Maximum characters for a single MCP tool output text content item.
_MCP_MAX_OUTPUT_CHARS = 8000


def tool(fn):
    """Mark a method as a hosted-agent tool and register it.

    The response model is inferred from the method's return type annotation.
    """
    module = sys.modules.get(fn.__module__, None)
    globalns = getattr(module, "__dict__", None)
    try:
        hints = get_type_hints(fn, globalns=globalns)
    except Exception:
        hints = {}
    response_model = hints.get("return")
    if response_model is not None:
        TOOL_REGISTRY[fn.__name__] = response_model
    return fn


def truncating_mcp_parser(result):
    """Parse MCP text and embedded text resources, truncating oversized content.

    Returns a ``str`` so the agent framework treats it as a single text
    result. Resource URIs are retained alongside their text, and each item
    is bounded to keep MCP tool outputs from inflating the context window.
    """
    from mcp import types as mcp_types

    parts: list[str] = []
    for item in result.content:
        content = item.resource if isinstance(item, mcp_types.EmbeddedResource) else item
        if isinstance(content, (mcp_types.TextContent, mcp_types.TextResourceContents)):
            text = content.text or ""
            if isinstance(content, mcp_types.TextResourceContents):
                text = f"Resource URI: {content.uri}\n{text}"
            if len(text) > _MCP_MAX_OUTPUT_CHARS:
                logger.info(
                    "Truncating MCP text content from %d to %d chars",
                    len(text),
                    _MCP_MAX_OUTPUT_CHARS,
                )
                text = text[:_MCP_MAX_OUTPUT_CHARS] + "\n... [truncated]"
            parts.append(text)
    return "\n".join(parts) if parts else "null"


async def readonly_mcp_tools(
    session: Client,
    allowed: tuple[str, ...],
    parse: Callable[[CallToolResult], str] = truncating_mcp_parser,
) -> list[Tool]:
    """Expose allowlisted MCP tools to Copilot without passing it the client credentials."""
    from middleware.tool_output_security import spotlight

    catalog = await session.list_tools()

    async def invoke(call: ToolInvocation) -> ToolResult:
        if call.tool_name not in allowed:
            raise ValueError("Tool is not enabled for chat")
        result = await session.call_tool(call.tool_name, call.arguments, read_timeout_seconds=60)
        return ToolResult(
            text_result_for_llm=spotlight(parse(result)),
            result_type="failure" if result.is_error else "success",
        )

    return [
        Tool(
            t.name,
            t.description or t.name,
            handler=invoke,
            parameters=t.input_schema,
            skip_permission=True,
        )
        for t in catalog.tools
        if t.name in allowed
    ]


async def readonly_stdio_tools(
    stack: AsyncExitStack, params: StdioServerParameters, allowed: tuple[str, ...]
) -> list[Tool]:
    """Keep chat available when an optional local MCP server cannot start."""
    try:
        session = await stack.enter_async_context(Client(params))
        return await readonly_mcp_tools(session, allowed)
    except (OSError, RuntimeError, ValueError) as exc:
        logger.error("%s MCP initialization failed: %s", params.command, type(exc).__name__)
        return []


# Auto-import all *_tools modules to trigger @tool registration.
_package_dir = str(Path(__file__).parent)
for _info in pkgutil.iter_modules([_package_dir]):
    if _info.name.endswith("_tools"):
        importlib.import_module(f"tools.{_info.name}")
