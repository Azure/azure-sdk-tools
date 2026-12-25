"""Read-only chat tools. MCP credentials and result filtering stay in the host."""

import logging
from collections.abc import AsyncIterator, Callable
from contextlib import AsyncExitStack, asynccontextmanager
from datetime import timedelta

from copilot import define_tool
from copilot.tools import Tool, ToolInvocation, ToolResult
from mcp import ClientSession, StdioServerParameters, stdio_client
from mcp.client.streamable_http import streamable_http_client
from mcp.types import CallToolResult
from openai import AsyncOpenAI
from pydantic import BaseModel

from config.app_config import get as cfg
from tools import ado_mcp_tools as ado
from tools import azsdk_mcp_tools as azsdk
from tools import github_mcp_tools as github
from tools import truncating_mcp_parser
from utils.azure_ai_foundry import get_web_search_allowed_domains
from utils.tool_security import spotlight

logger = logging.getLogger(__name__)


async def _read_tools(
    session: ClientSession, allowed: tuple[str, ...], parse: Callable[[CallToolResult], str]
) -> list[Tool]:
    await session.initialize()
    catalog = await session.list_tools()

    async def invoke(call: ToolInvocation) -> ToolResult:
        if call.tool_name not in allowed:
            raise ValueError("Tool is not enabled for chat")
        result = await session.call_tool(
            call.tool_name, call.arguments, read_timeout_seconds=timedelta(seconds=60)
        )
        return ToolResult(
            text_result_for_llm=spotlight(parse(result)),
            result_type="failure" if result.isError else "success",
        )

    return [
        Tool(
            t.name,
            t.description or t.name,
            handler=invoke,
            parameters=t.inputSchema,
            skip_permission=True,
        )
        for t in catalog.tools
        if t.name in allowed
    ]


@asynccontextmanager
async def chat_mcp_tools() -> AsyncIterator[list[Tool]]:
    """Keep each MCP transport in its owning task for the server lifetime."""
    servers = {
        "azsdk": (
            StdioServerParameters(command="azsdk", args=["mcp"], env=azsdk._build_azsdk_mcp_env()),
            azsdk.AZSDK_READONLY_TOOLS,
        ),
        "ado": (
            StdioServerParameters(
                command="npx",
                args=[
                    "-y",
                    ado._ADO_MCP_PACKAGE,
                    cfg("ADO_ORG", ado._DEFAULT_ADO_ORG),
                    "-d",
                    "core",
                    "pipelines",
                    "-a",
                    "env",
                ],
                env=ado._build_ado_mcp_env(),
            ),
            ado._ADO_ALLOWED_TOOLS,
        ),
    }
    tools: list[Tool] = []
    async with AsyncExitStack() as stack:
        for name, (params, allowed) in servers.items():
            try:
                read, write = await stack.enter_async_context(stdio_client(params))
                session = await stack.enter_async_context(ClientSession(read, write))
                tools.extend(await _read_tools(session, allowed, truncating_mcp_parser))
            except (OSError, RuntimeError, ValueError) as exc:
                logger.error("%s MCP initialization failed: %s", name, type(exc).__name__)
        client = await stack.enter_async_context(await github.readonly_github_client())
        read, write, _ = await stack.enter_async_context(
            streamable_http_client(github._GITHUB_MCP_URL, http_client=client)
        )
        session = await stack.enter_async_context(ClientSession(read, write))
        tools.extend(
            await _read_tools(session, github._GITHUB_READONLY_TOOLS, github._github_mcp_parser)
        )
        yield tools


class WebQuery(BaseModel, extra="forbid"):
    query: str


def web_search_tool(client: AsyncOpenAI) -> Tool:
    domains = get_web_search_allowed_domains()
    model = cfg("AI_FOUNDRY_AGENT_COMPLETION_MODEL")
    if not model:
        raise RuntimeError("AI_FOUNDRY_AGENT_COMPLETION_MODEL is required for hosted web search")

    @define_tool(
        name="web_search",
        description="Search approved public documentation domains.",
        skip_permission=True,
    )
    async def search(args: WebQuery) -> str:
        # Only the public search query goes to the hosted web tool, not the conversation.
        result = await client.responses.create(
            model=model,
            input=args.query,
            tools=[{"type": "web_search", "filters": {"allowed_domains": domains}}],
            tool_choice="required",
            include=["web_search_call.action.sources"],
            store=False,
        )
        sources = [
            source.url
            for item in result.output
            if item.type == "web_search_call" and item.action.type == "search"
            for source in item.action.sources or []
        ]
        return spotlight("\n".join([result.output_text, *sources]))

    return search
