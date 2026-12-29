"""Azure SDK MCP tools for the Azure SDK QA Bot Agent.

Provides an MCP-based tool that connects to the Azure SDK MCP server
via stdio (``azsdk mcp``).
"""

from __future__ import annotations

import logging
from contextlib import AsyncExitStack

from agent_framework import MCPStdioTool
from copilot.tools import Tool
from mcp import StdioServerParameters

from tools import bounded_mcp_text_parser, readonly_stdio_tools
from utils.runtime_env import build_mcp_subprocess_env

logger = logging.getLogger(__name__)

_DEFAULT_AZSDK_ORG = "azure-sdk"
AZSDK_READONLY_TOOLS = (
    "azsdk_analyze_pipeline",
    "azsdk_get_pipeline_status",
    "azsdk_get_pipeline_llm_artifacts",
    "azsdk_get_release_plan",
)

# Additional .NET / azsdk CLI runtime variables forwarded alongside the shared
# base MCP subprocess allowlist in ``utils.runtime_env``.
_AZSDK_MCP_EXTRA_ENV_VARS: frozenset[str] = frozenset({
    "DOTNET_ROOT",
    "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT",
    "DOTNET_CLI_TELEMETRY_OPTOUT",
    "DOTNET_EnableWriteXorExecute",
    "AZSDKTOOLS_COLLECT_TELEMETRY",
    "NO_COLOR",
})


def _build_azsdk_mcp_env(source: dict[str, str] | None = None) -> dict[str, str]:
    """Return a minimal environment dict containing only allowlisted keys."""
    return build_mcp_subprocess_env(_AZSDK_MCP_EXTRA_ENV_VARS, source)


def _azsdk_mcp_parameters() -> StdioServerParameters:
    return StdioServerParameters(command="azsdk", args=["mcp"], env=_build_azsdk_mcp_env())


async def create_azsdk_mcp_tools(stack: AsyncExitStack) -> list[Tool]:
    return await readonly_stdio_tools(stack, _azsdk_mcp_parameters(), AZSDK_READONLY_TOOLS)


async def create_azsdk_mcp_tool() -> MCPStdioTool:
    """Create an MCPStdioTool that launches the Azure SDK MCP server.

    The AZSDK org value is retained for prompt context and compatibility.
    Only exposes read-only pipeline analysis and release plan tools.
    """
    org = _DEFAULT_AZSDK_ORG
    params = _azsdk_mcp_parameters()

    logger.info("Azure SDK MCP tool configured (org=%s)", org)

    return MCPStdioTool(
        name="azsdk-mcp-tools",
        command=params.command,
        args=params.args,
        env=params.env,
        load_prompts=False,
        allowed_tools=list(AZSDK_READONLY_TOOLS),
        parse_tool_results=bounded_mcp_text_parser,
        description=(
            "Read-only Azure SDK MCP server tools. Use to analyze Azure Pipelines "
            "failures, get pipeline status and LLM artifacts, and look up "
            "release plans (by work item ID, release plan ID, or spec PR URL)"
        ),
    )
