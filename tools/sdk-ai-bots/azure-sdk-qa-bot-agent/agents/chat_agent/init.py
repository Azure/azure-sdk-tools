"""Run the Azure SDK chat agent on the Foundry Responses endpoint."""

import asyncio
import logging
import os
import sys
from contextlib import asynccontextmanager
from pathlib import Path

import yaml
from dotenv import load_dotenv

if __package__ in (None, "") and Path(__file__).parent.name == "chat_agent":
    sys.path.insert(0, str(Path(__file__).resolve().parents[2]))

load_dotenv(override=False)
os.environ["ENABLE_SENSITIVE_DATA"] = "false"

from config import app_config
from services.copilot_chat import create_chat_host
from services.copilot_tools import chat_mcp_tools, web_search_tool
from skills.tenant_skills import chat_skills
from tools.github_mcp_tools import get_copilot_token
from tools.knowledge_tools import KnowledgeTools
from utils.azure_ai_foundry import get_project_client
from utils.azure_memory_store import ensure_user_memory_store
from utils.content_sanitization import install_log_sanitization
from utils.copilot_runtime import copilot_client
from utils.memory_context_provider import ChatMemory


@asynccontextmanager
async def chat_client():
    async with copilot_client(await get_copilot_token()) as client:
        yield client


async def main() -> None:
    await app_config.init()
    root = Path(__file__).parent
    name = yaml.safe_load((root / "agent.yaml").read_text(encoding="utf-8"))["name"]
    project = get_project_client()
    await ensure_user_memory_store(project)
    async with chat_mcp_tools() as tools, project.get_openai_client() as web:
        host = create_chat_host(
            chat_client,
            KnowledgeTools(),
            model=app_config.get("COPILOT_MODEL", "auto"),
            instructions=(root / "instruction.md").read_text(encoding="utf-8"),
            skills=chat_skills(name),
            tools=[*tools, web_search_tool(web)],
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
