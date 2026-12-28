"""Create and connect to a versioned Foundry Toolbox."""

import os
from urllib.parse import quote

from agent_framework import FunctionInvocationContext
from agent_framework_foundry import FoundryToolbox
from azure.ai.projects import AIProjectClient
from azure.ai.projects.models import (
    RaiConfig,
    ToolboxPolicies,
    ToolboxTool,
    ToolboxVersionObject,
)
from azure.core.exceptions import ResourceNotFoundError
from copilot.tools import Tool, ToolInvocation, ToolResult

from config.app_config import get as cfg
from utils.azure_credential import get_credential

TOOLBOX_NAME_ENV = "AI_FOUNDRY_TOOLBOX_NAME"
TOOLBOX_VERSION_ENV = "AI_FOUNDRY_TOOLBOX_VERSION"
_DEFAULT_TOOLBOX_NAME = "azure-sdk-qa-bot-tools"


def get_toolbox_name() -> str:
    """Return the configured Toolbox resource name or the shared default."""
    return (cfg(TOOLBOX_NAME_ENV, "") or "").strip() or _DEFAULT_TOOLBOX_NAME


def create_toolbox(
    project: AIProjectClient,
    toolbox_name: str,
    tools: list[ToolboxTool],
    policy_id: str,
) -> str:
    """Return a verified version, creating one when the required config is absent."""
    policies = ToolboxPolicies(
        rai_config=RaiConfig(rai_policy_name=policy_id),
    )
    try:
        for config in project.toolboxes.list_versions(toolbox_name, order="desc"):
            if _matches_toolbox_config(config, toolbox_name, tools, policies):
                return str(int(config.version))
    except ResourceNotFoundError:
        pass

    config = project.toolboxes.create_version(
        name=toolbox_name,
        tools=tools,
        policies=policies,
        retry_total=0,
    )
    if not _matches_toolbox_config(config, toolbox_name, tools, policies):
        raise RuntimeError("Foundry Toolbox does not match the required configuration.")
    return str(int(config.version))


def connect_toolbox() -> FoundryToolbox:
    """Connect to the Toolbox version bound to this hosted agent deployment."""
    project_endpoint = cfg("AI_FOUNDRY_PROJECT_ENDPOINT")
    if not project_endpoint:
        raise RuntimeError("AI_FOUNDRY_PROJECT_ENDPOINT is required.")
    toolbox_name = (os.environ.get(TOOLBOX_NAME_ENV) or "").strip()
    toolbox_version = (os.environ.get(TOOLBOX_VERSION_ENV) or "").strip()
    if not toolbox_name or not toolbox_version:
        raise RuntimeError(
            f"{TOOLBOX_NAME_ENV} and {TOOLBOX_VERSION_ENV} are required "
            "in the hosted agent environment."
        )
    project_endpoint = project_endpoint.rstrip("/")
    url = (
        f"{project_endpoint}/toolboxes/{quote(toolbox_name, safe='')}"
        f"/versions/{quote(toolbox_version, safe='')}/mcp?api-version=v1"
    )

    return FoundryToolbox(
        get_credential(),
        name="foundry-toolbox",
        url=url,
        approval_mode="never_require",
        tool_result_content="both",
    )


def web_search_tool(toolbox: FoundryToolbox) -> Tool:
    """Expose only web_search from the deployment's bound Toolbox."""
    from middleware.tool_input_security import ToolInputSecurityMiddleware
    from middleware.tool_output_security import spotlight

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


def _matches_toolbox_config(
    config: ToolboxVersionObject,
    toolbox_name: str,
    tools: list[ToolboxTool],
    policies: ToolboxPolicies,
) -> bool:
    return (
        config.name == toolbox_name
        and config.tools == tools
        and not config.skills
        and config.policies == policies
    )
