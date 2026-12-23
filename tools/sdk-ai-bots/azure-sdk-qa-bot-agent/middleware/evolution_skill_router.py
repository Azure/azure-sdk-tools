"""Dispatch validated Evolution Agent requests to the appropriate skill."""

import json
from collections.abc import AsyncIterator, Awaitable, Callable

from agent_framework import (
    AgentContext,
    AgentMiddleware,
    AgentResponse,
    AgentResponseUpdate,
    Content,
    Message,
    ResponseStream,
)

from models.evaluation import (
    EVALUATION_ANALYSIS_MODE,
    EvaluationAnalysisRequest,
    EvaluationCase,
    EvaluationResult,
)
from models.feedback import ChatbotEvolutionAgentInput


class EvolutionSkillRouter(AgentMiddleware):
    """Dispatch evaluation cases without entering the conversation skill."""

    def __init__(
        self, evaluate: Callable[[EvaluationCase], Awaitable[EvaluationResult]],
    ) -> None:
        self._evaluate = evaluate

    async def process(
        self, context: AgentContext, call_next: Callable[[], Awaitable[None]],
    ) -> None:
        messages = context.messages
        if (
            len(messages) != 1
            or messages[0].role != "user"
            or len(messages[0].contents) != 1
            or messages[0].contents[0].type != "text"
        ):
            raise ValueError("Provide one JSON user message without conversation history")

        payload = json.loads(messages[0].text)
        if not isinstance(payload, dict) or payload.get("mode") != EVALUATION_ANALYSIS_MODE:
            ChatbotEvolutionAgentInput.model_validate(payload)
            await call_next()
            return

        case = EvaluationAnalysisRequest.model_validate(payload)

        async def content() -> Content:
            result = await self._evaluate(case)
            return Content.from_text(result.model_dump_json())

        if context.stream:
            async def updates() -> AsyncIterator[AgentResponseUpdate]:
                yield AgentResponseUpdate(role="assistant", contents=[await content()])

            context.result = ResponseStream(updates(), finalizer=AgentResponse.from_updates)
        else:
            context.result = AgentResponse(messages=[Message("assistant", [await content()])])
