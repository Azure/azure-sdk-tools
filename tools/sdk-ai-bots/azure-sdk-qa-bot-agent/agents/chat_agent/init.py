"""Run the Azure SDK chat agent on the Foundry Responses endpoint."""

import asyncio
import logging
import os
import sys
from contextlib import AsyncExitStack
from pathlib import Path

import yaml
from dotenv import load_dotenv

if __package__ in (None, "") and Path(__file__).parent.name == "chat_agent":
    sys.path.insert(0, str(Path(__file__).resolve().parents[2]))

load_dotenv(override=False)
os.environ["ENABLE_SENSITIVE_DATA"] = "false"

from config import app_config
from skills.tenant_skills import chat_skills
from tools.ado_mcp_tools import create_ado_mcp_tools
from tools.azsdk_mcp_tools import create_azsdk_mcp_tools
from tools.github_mcp_tools import create_github_mcp_tools
from tools.knowledge_tools import KnowledgeTools
from utils.azure_ai_foundry import get_project_client
from utils.azure_memory_store import ensure_user_memory_store
from utils.chat_responses import create_chat_host
from utils.content_sanitization import install_log_sanitization
from utils.copilot_runtime import copilot_client
from utils.foundry_toolbox import connect_toolbox, web_search_tool
from utils.memory_context_provider import ChatMemory


async def main() -> None:
    await app_config.init()
    root = Path(__file__).parent
    name = yaml.safe_load((root / "agent.yaml").read_text(encoding="utf-8"))["name"]
    allowed_models = [
        model.strip()
        for model in app_config.get("COPILOT_ALLOWED_MODELS", "").split(",")
        if model.strip()
    ]
    project = get_project_client()
    await ensure_user_memory_store(project)
    # MCP transports must close in the same task that opened them.
    async with AsyncExitStack() as stack:
        tools = await create_azsdk_mcp_tools(stack)
        tools.extend(await create_ado_mcp_tools(stack))
        tools.extend(await create_github_mcp_tools(stack))
        toolbox = await stack.enter_async_context(connect_toolbox())
        host = create_chat_host(
            copilot_client,
            KnowledgeTools(),
            model=app_config.get("COPILOT_MODEL", "auto"),
            allowed_models=allowed_models,
            instructions=(root / "instruction.md").read_text(encoding="utf-8"),
            skills=chat_skills(name),
            tools=[*tools, web_search_tool(toolbox)],
            memory=ChatMemory(project),
            agent_name=name,
        )
        await host.run_async(port=8088)


if __name__ == "__main__":
    logging.basicConfig(level=logging.INFO, stream=sys.stdout)
    for noisy in (
        "azure.core.pipeline.policies.http_logging_policy",
        "azure.cosmos",
        "uvicorn.access",
        "httpx",
    ):
        logging.getLogger(noisy).setLevel(logging.WARNING)
    install_log_sanitization()
    asyncio.run(main())
