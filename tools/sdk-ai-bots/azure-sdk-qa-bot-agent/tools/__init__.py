"""Tool registry for the Azure SDK QA Bot hosted agent.

Each tool method is registered automatically when decorated with ``@tool``.
The response model is inferred from the method's return type annotation.
"""

from __future__ import annotations

import importlib
import json
import logging
import pkgutil
import sys
from collections.abc import Callable
from contextlib import AsyncExitStack
from pathlib import Path
from typing import get_type_hints

from copilot.tools import Tool, ToolInvocation, ToolResult
from mcp import Client, StdioServerParameters
from mcp.shared.exceptions import MCPError
from mcp.types import CallToolResult

logger = logging.getLogger(__name__)

TOOL_REGISTRY: dict[str, type] = {}
_AGENT_FRAMEWORK_MAX_OUTPUT_CHARS = 8000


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


def mcp_text_parser(result):
    """Parse complete MCP text and embedded text resources.

    Returns a ``str`` so the agent framework treats it as a single text
    result. Resource URIs are retained alongside their text. Copilot SDK
    handles oversized model-facing results through its large-output files.
    """
    from mcp import types as mcp_types

    parts: list[str] = []
    for item in result.content:
        content = item.resource if isinstance(item, mcp_types.EmbeddedResource) else item
        if isinstance(content, (mcp_types.TextContent, mcp_types.TextResourceContents)):
            text = content.text or ""
            if isinstance(content, mcp_types.TextResourceContents):
                text = f"Resource URI: {content.uri}\n{text}"
            parts.append(text)
    return "\n".join(parts) if parts else "null"


def bound_agent_framework_output(text: str) -> str:
    """Bound MCP text for Agent Framework agents that lack SDK large-output files."""
    if len(text) <= _AGENT_FRAMEWORK_MAX_OUTPUT_CHARS:
        return text
    logger.info(
        "Truncating Agent Framework MCP output from %d to %d chars",
        len(text),
        _AGENT_FRAMEWORK_MAX_OUTPUT_CHARS,
    )
    return text[:_AGENT_FRAMEWORK_MAX_OUTPUT_CHARS] + "\n... [truncated]"


def bound_agent_framework_json_output(text: str) -> str:
    """Bound JSON as a valid overflow envelope for Agent Framework agents."""
    if len(text) <= _AGENT_FRAMEWORK_MAX_OUTPUT_CHARS:
        return text
    response = {
        "status": "overflow",
        "complete": False,
        "output_characters": len(text),
        "content_excerpt": "",
    }
    lower = 0
    upper = min(len(text), _AGENT_FRAMEWORK_MAX_OUTPUT_CHARS)
    while lower < upper:
        midpoint = (lower + upper + 1) // 2
        response["content_excerpt"] = text[:midpoint]
        if len(json.dumps(response)) <= _AGENT_FRAMEWORK_MAX_OUTPUT_CHARS:
            lower = midpoint
        else:
            upper = midpoint - 1
    response["content_excerpt"] = text[:lower]
    return json.dumps(response)


def bounded_mcp_text_parser(result):
    """Parse MCP text with the Agent Framework output safeguard."""
    return bound_agent_framework_output(mcp_text_parser(result))


async def readonly_mcp_tools(
    session: Client,
    allowed: tuple[str, ...],
    parse: Callable[[CallToolResult], str] = mcp_text_parser,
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
        async with AsyncExitStack() as startup_stack:
            session = await startup_stack.enter_async_context(Client(params))
            tools = await readonly_mcp_tools(session, allowed)
            await stack.enter_async_context(startup_stack.pop_all())
            return tools
    except (OSError, RuntimeError, ValueError, MCPError) as exc:
        logger.error("%s MCP initialization failed: %s", params.command, type(exc).__name__)
        return []
    except ExceptionGroup as exc:
        if not _contains_only_mcp_startup_errors(exc):
            raise
        logger.error("%s MCP initialization failed: ExceptionGroup", params.command)
        return []


def _contains_only_mcp_startup_errors(exc: BaseException) -> bool:
    """Return whether an exception group contains only expected MCP startup failures."""
    if isinstance(exc, BaseExceptionGroup):
        return all(_contains_only_mcp_startup_errors(child) for child in exc.exceptions)
    return isinstance(exc, (OSError, RuntimeError, ValueError, MCPError))


# Auto-import all *_tools modules to trigger @tool registration.
_package_dir = str(Path(__file__).parent)
for _info in pkgutil.iter_modules([_package_dir]):
    if _info.name.endswith("_tools"):
        importlib.import_module(f"tools.{_info.name}")
