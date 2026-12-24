"""Azure SDK MCP tools for the Azure SDK QA Bot Agent.

Provides an MCP-based tool that connects to the Azure SDK MCP server
via stdio (``azsdk mcp``).
"""

from __future__ import annotations

import logging

from agent_framework import MCPStdioTool

from config.app_config import get as cfg
from tools import truncating_mcp_parser
from utils.runtime_env import build_mcp_subprocess_env

logger = logging.getLogger(__name__)

_DEFAULT_AZSDK_ORG = "azure-sdk"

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


async def create_azsdk_mcp_tool() -> MCPStdioTool:
    """Create an MCPStdioTool that launches the Azure SDK MCP server.

    The AZSDK org value is retained for prompt context and compatibility.
    Only exposes read-only pipeline analysis and release plan tools.
    """
    org = _DEFAULT_AZSDK_ORG
    env = _build_azsdk_mcp_env()

    logger.info("Azure SDK MCP tool configured (org=%s)", org)

    allowed_tools = [
        "azsdk_analyze_pipeline",
        "azsdk_get_failed_test_case_data",
        "azsdk_get_failed_test_run_data",
        "azsdk_get_pipeline_status",
        "azsdk_get_pipeline_llm_artifacts",
        "azsdk_get_release_plan",
    ]

    return MCPStdioTool(
        name="azsdk-mcp-tools",
        command="azsdk",
        args=["mcp"],
        env=env,
        load_prompts=False,
        allowed_tools=allowed_tools,
        parse_tool_results=truncating_mcp_parser,
        description=(
            "Read-only Azure SDK MCP server tools. Use to analyze Azure Pipelines "
            "failures, get pipeline status and LLM artifacts, and look up "
            "release plans (by work item ID, release plan ID, or spec PR URL)"
        ),
    )
