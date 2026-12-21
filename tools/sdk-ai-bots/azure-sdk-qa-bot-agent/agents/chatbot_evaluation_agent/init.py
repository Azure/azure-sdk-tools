"""Foundry Responses host for read-only, single-case evaluation."""

import asyncio
import logging
from collections.abc import AsyncIterator, Awaitable
from functools import partial
from pathlib import Path
from typing import Literal, overload

import httpx
from agent_framework import (
    AgentResponse, AgentResponseUpdate, AgentRunInputs, BaseAgent, Content, Message,
    ResponseStream,
)
from agent_framework_foundry_hosting import ResponsesHostServer
from openai import AsyncOpenAI

from agents.chatbot_evaluation_agent.adjudication import (
    Complete, History, Retrieve, adjudicate, check_github_history,
)
from models.evaluation import AGENT_NAME, EvaluationCase


class ChatbotEvaluationAgent(BaseAgent):
    """Execute the fixed adjudication flow without model-controlled tools."""

    def __init__(self, retrieve: Retrieve, complete: Complete, history: History) -> None:
        super().__init__(name=AGENT_NAME)
        self._retrieve = retrieve
        self._complete = complete
        self._history = history

    async def _evaluate(self, messages: AgentRunInputs | None) -> str:
        if (
            not isinstance(messages, (tuple, list)) or len(messages) != 1
            or not isinstance(messages[0], Message) or messages[0].role != "user"
            or len(messages[0].contents) != 1 or messages[0].contents[0].type != "text"
        ):
            raise ValueError("Provide exactly one user message containing one failed case")
        case = EvaluationCase.model_validate_json(messages[0].text)
        async with asyncio.timeout(210):
            result = await adjudicate(case, self._retrieve, self._complete, self._history)
        return result.model_dump_json()

    @overload
    def run(
        self, messages: AgentRunInputs | None = None, *,
        stream: Literal[False] = False, **kwargs: object,
    ) -> Awaitable[AgentResponse]: ...

    @overload
    def run(
        self, messages: AgentRunInputs | None = None, *,
        stream: Literal[True], **kwargs: object,
    ) -> ResponseStream[AgentResponseUpdate, AgentResponse]: ...

    def run(
        self, messages: AgentRunInputs | None = None, *, stream: bool = False, **kwargs: object
    ) -> Awaitable[AgentResponse] | ResponseStream[AgentResponseUpdate, AgentResponse]:
        """Return the validated JSON unchanged in either Responses mode."""
        async def response() -> AgentResponse:
            text = await self._evaluate(messages)
            return AgentResponse(messages=[Message("assistant", [Content.from_text(text)])])

        async def updates() -> AsyncIterator[AgentResponseUpdate]:
            yield AgentResponseUpdate(
                role="assistant", contents=[Content.from_text(await self._evaluate(messages))]
            )

        return (
            ResponseStream(updates(), finalizer=AgentResponse.from_updates)
            if stream else response()
        )


def create_judge(client: AsyncOpenAI, model: str, instruction: str) -> Complete:
    """Create a stateless judge that receives only one answer at a time."""
    async def complete(payload: str) -> str:
        response = await client.chat.completions.create(
            model=model,
            messages=[
                {"role": "system", "content": instruction},
                {"role": "user", "content": payload},
            ],
            response_format={"type": "json_object"},
            timeout=60.0,
        )
        if (
            not response.choices or response.choices[0].finish_reason != "stop"
            or not response.choices[0].message.content
        ):
            raise ValueError("The judge did not return a complete assessment")
        return response.choices[0].message.content

    return complete


async def main() -> None:
    from config import app_config
    from services.knowledge_service import KnowledgeService
    from utils.azure_ai_foundry import close_clients, get_project_client
    from utils.azure_ai_search import get_search_client
    from utils.azure_credential import close_credential

    search_client = None
    try:
        await app_config.init()
        model = (
            app_config.get("AZURE_EVALUATION_MODEL_NAME")
            or app_config.get("AI_FOUNDRY_AGENT_COMPLETION_MODEL")
        )
        if not model:
            raise ValueError("Configure AZURE_EVALUATION_MODEL_NAME or AI_FOUNDRY_AGENT_COMPLETION_MODEL")
        instruction = Path(__file__).with_name("instruction.md").read_text(encoding="utf-8")
        search_client = get_search_client()
        async with (
            httpx.AsyncClient(timeout=5.0) as github,
            get_project_client().get_openai_client() as judge_client,
        ):
            agent = ChatbotEvaluationAgent(
                KnowledgeService().retrieve, create_judge(judge_client, model, instruction),
                partial(check_github_history, github),
            )
            await ResponsesHostServer(agent).run_async()
    finally:
        if search_client is not None:
            await search_client.close()
        await close_clients()
        await close_credential()


if __name__ == "__main__":
    from utils.content_sanitization import install_log_sanitization

    logging.basicConfig(level=logging.INFO)
    logging.getLogger("httpx").setLevel(logging.WARNING)
    logging.getLogger("azure.core.pipeline.policies.http_logging_policy").setLevel(logging.WARNING)
    install_log_sanitization()
    asyncio.run(main())
