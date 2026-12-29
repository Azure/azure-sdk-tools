"""Evolution Agent invocation tool for the Chatbot Super Agent."""

from __future__ import annotations

import asyncio
import hashlib
import json
import logging
import re
from dataclasses import dataclass
from datetime import datetime, timezone
from typing import Any

from azure.ai.agentserver.core.tasks import TaskContext
from azure.core.exceptions import AzureError
from openai import AsyncOpenAI, OpenAIError

logger = logging.getLogger(__name__)

TOOL_NAME = "analyze_chatbot_case"
POLL_SECONDS = 5
TIMEOUT_SECONDS = 600
MAX_REASONING_CHARS = 2000
QA_RECORD_PREFIX = "teams_channel:"
ERROR_MESSAGE = "I couldn't complete the chatbot-quality investigation. Please verify the QA record and try again."
ANALYSIS_OUTCOMES = {
    "conversation_ongoing",
    "no_issue",
    "issue_created",
    "issue_reused",
    "remediation_failed",
    "processing_failed",
}
APPROVED_ISSUE_URL = re.compile(
    r"https://(?:github\.com/Azure/azure-sdk-pr/issues/[1-9]\d*|"
    r"dev\.azure\.com/azure-sdk/(?:internal|[0-9a-f-]{36})/_workitems/edit/[1-9]\d*)",
    re.IGNORECASE,
)

TOOL_DEFINITION = {
    "type": "function",
    "name": TOOL_NAME,
    "description": (
        "Investigate a reported Azure SDK QA Bot answer with the Evolution Agent. "
        "Use only when the message says a chatbot answer may be wrong and includes "
        "an exact QA record ID beginning with teams_channel:."
    ),
    "parameters": {
        "type": "object",
        "properties": {
            "record_id": {
                "type": "string",
                "description": "The exact QA record ID copied from the user's message.",
            }
        },
        "required": ["record_id"],
        "additionalProperties": False,
    },
}


@dataclass(frozen=True)
class EvolutionAgentTool:
    """Invoke the unchanged Evolution Agent through a model-selected tool."""

    client: AsyncOpenAI
    agent_reference: dict[str, str]

    @property
    def definition(self) -> dict[str, object]:
        return TOOL_DEFINITION

    def selected_record_id(self, response: Any, source_text: str) -> str | None:
        """Return the validated record ID from this tool's function call."""
        for item in getattr(response, "output", ()):
            if (
                getattr(item, "type", None) != "function_call"
                or getattr(item, "name", None) != TOOL_NAME
            ):
                continue
            try:
                arguments = json.loads(getattr(item, "arguments", ""))
            except (TypeError, json.JSONDecodeError):
                return None
            record_id = arguments.get("record_id")
            if (
                not isinstance(record_id, str)
                or not record_id.startswith(QA_RECORD_PREFIX)
                or len(record_id) > 512
                or any(ord(character) < 32 for character in record_id)
                or record_id not in source_text
            ):
                return None
            return record_id
        return None

    async def analyze_chatbot_case(
        self,
        ctx: TaskContext[Any],
        record_id: str,
    ) -> str:
        """Run one Evolution analysis and return a bounded Teams-safe summary."""
        conversation_id = record_id.removeprefix(QA_RECORD_PREFIX)
        payload = {
            "conversation_id": conversation_id,
            "conversation_type": "teams_channel",
            "evaluation_time": datetime.now(timezone.utc).isoformat(),
            "mode": "analysis",
            "issue_url": None,
        }
        record_hash = hashlib.sha256(record_id.encode("utf-8")).hexdigest()[:12]
        response_id: str | None = None
        try:
            response = await self.client.responses.create(
                input=[
                    {
                        "type": "message",
                        "role": "user",
                        "content": [
                            {
                                "type": "input_text",
                                "text": json.dumps(payload, separators=(",", ":")),
                            }
                        ],
                    }
                ],
                store=True,
                background=True,
                extra_body={"agent_reference": self.agent_reference},
            )
            response_id = response.id
            async with asyncio.timeout(TIMEOUT_SECONDS):
                while response.status in {"queued", "in_progress"}:
                    if ctx.shutdown.is_set():
                        await self._cancel_response(response_id, record_hash)
                        return await ctx.exit_for_recovery()
                    await asyncio.sleep(POLL_SECONDS)
                    response = await self.client.responses.retrieve(response_id)
        except (OpenAIError, AzureError, TimeoutError) as error:
            if response_id is not None:
                # Do not leave a write-capable background response running after its owner fails.
                await self._cancel_response(response_id, record_hash)
            logger.warning(
                "Evolution analysis failed for record %s: %s",
                record_hash,
                type(error).__name__,
            )
            return ERROR_MESSAGE

        if response.status != "completed" or not response.output_text:
            logger.warning(
                "Evolution analysis ended without a result for record %s: %s",
                record_hash,
                response.status,
            )
            return ERROR_MESSAGE

        try:
            return self._format_result(response.output_text)
        except ValueError:
            logger.warning(
                "Evolution analysis returned an invalid result for record %s",
                record_hash,
            )
            return ERROR_MESSAGE

    async def _cancel_response(self, response_id: str, record_hash: str) -> None:
        try:
            await self.client.responses.cancel(response_id)
        except (OpenAIError, AzureError) as error:
            logger.warning(
                "Evolution response cancellation failed for record %s: %s",
                record_hash,
                type(error).__name__,
            )

    @staticmethod
    def _format_result(output_text: str) -> str:
        try:
            result = json.loads(output_text)
        except json.JSONDecodeError as error:
            raise ValueError("Evolution Agent returned invalid JSON.") from error

        outcome = result.get("outcome")
        reasoning = result.get("reasoning")
        if (
            not isinstance(outcome, str)
            or outcome not in ANALYSIS_OUTCOMES
            or not isinstance(reasoning, str)
            or not reasoning.strip()
        ):
            raise ValueError("Evolution Agent result is missing required fields.")

        sanitized_reasoning = "".join(
            character
            for character in reasoning.strip()
            if ord(character) >= 32 or character in "\n\t"
        )[:MAX_REASONING_CHARS]
        sanitized_reasoning = re.sub(
            r"https?://[^\s)>\]]+",
            "[link omitted]",
            sanitized_reasoning,
            flags=re.IGNORECASE,
        )
        lines = [
            "Evolution analysis completed.",
            f"Outcome: {outcome}",
            f"Reason: {sanitized_reasoning}",
        ]
        issue_url = result.get("issue_url")
        if isinstance(issue_url, str) and APPROVED_ISSUE_URL.fullmatch(issue_url):
            lines.append(f"Issue: {issue_url}")
        return "\n\n".join(lines)
