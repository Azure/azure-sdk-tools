"""Read-only chat tools. MCP credentials and result filtering stay in the host."""

import logging
from collections.abc import AsyncIterator, Callable
from contextlib import AsyncExitStack, asynccontextmanager

from agent_framework import FunctionInvocationContext
from agent_framework_foundry import FoundryToolbox
from copilot.tools import Tool, ToolInvocation, ToolResult
from mcp import Client, StdioServerParameters
from mcp.client.streamable_http import streamable_http_client
from mcp.types import CallToolResult

from middleware.tool_input_security import ToolInputSecurityMiddleware
from middleware.tool_output_security import spotlight
from tools import ado_mcp_tools as ado
from tools import azsdk_mcp_tools as azsdk
from tools import github_mcp_tools as github
from tools import truncating_mcp_parser

logger = logging.getLogger(__name__)


async def _read_tools(
    session: Client,
    allowed: tuple[str, ...],
    parse: Callable[[CallToolResult], str] = truncating_mcp_parser,
) -> list[Tool]:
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


@asynccontextmanager
async def chat_mcp_tools() -> AsyncIterator[list[Tool]]:
    """Keep each MCP transport in its owning task for the server lifetime."""
    cli = StdioServerParameters(command="azsdk", args=["mcp"], env=azsdk._build_azsdk_mcp_env())
    tools: list[Tool] = []
    async with AsyncExitStack() as stack:
        for params, allowed in (
            (cli, azsdk.AZSDK_READONLY_TOOLS),
            (ado.ado_mcp_parameters(), ado._ADO_ALLOWED_TOOLS),
        ):
            try:
                session = await stack.enter_async_context(Client(params))
                tools.extend(await _read_tools(session, allowed))
            except (OSError, RuntimeError, ValueError) as exc:
                logger.error("%s MCP initialization failed: %s", params.command, type(exc).__name__)
        client = await stack.enter_async_context(await github.readonly_github_client())
        transport = streamable_http_client(github._GITHUB_MCP_URL, http_client=client)
        session = await stack.enter_async_context(Client(transport))
        tools.extend(
            await _read_tools(session, github._GITHUB_READONLY_TOOLS, github._github_mcp_parser)
        )
        yield tools


def web_search_tool(toolbox: FoundryToolbox) -> Tool:
    """Expose only web_search from the deployment's bound Toolbox."""
    search = next((fn for fn in toolbox.functions if fn.name == "web_search"), None)
    if search is None:
        raise RuntimeError("The configured Foundry Toolbox does not provide web_search.")

    async def invoke(call: ToolInvocation) -> ToolResult:
        context = FunctionInvocationContext(search, call.arguments)
        if not await ToolInputSecurityMiddleware.prepare_toolbox_call(context):
            return ToolResult(result_type="failure", text_result_for_llm=context.result)
        result = await search.invoke(arguments=context.arguments)
        text = "\n".join(item.text for item in result if item.type == "text" and item.text)
        return ToolResult(text_result_for_llm=spotlight(text))

    return Tool(
        search.name,
        search.description or "Search approved public documentation domains.",
        handler=invoke,
        parameters=search.parameters(),
        skip_permission=True,
    )
