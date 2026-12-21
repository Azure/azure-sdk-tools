"""Isolated drafts and conservative commits to an existing hosted conversation."""

from __future__ import annotations

from collections.abc import Sequence
from typing import cast

from azure.core.exceptions import AzureError
from openai import AsyncOpenAI
from openai.types.responses import Response
from openai.types.responses.response_input_item_param import ResponseInputItemParam

from models.conversation import ConversationMappingItem
from services.conversation_service import ConversationService


class HostedHistoryService:
    """Keep draft responses outside named history until the application accepts them.

    Callers hold the thread turn lease. Mark history response-only before append:
    an unknown or partial write must never trigger a blind append retry or reuse
    of possibly contaminated named history.
    """

    def __init__(self, conversations: ConversationService, client: AsyncOpenAI) -> None:
        self._conversations = conversations
        self._client = client

    async def anchor(self, mapping: ConversationMappingItem) -> ConversationMappingItem:
        """Resolve legacy mappings lazily without replacing their conversation."""
        if mapping.response_only:
            if mapping.last_response_id and mapping.agent_session_id:
                return mapping
            raise RuntimeError("Isolated history has no usable response anchor")
        async for item in self._client.conversations.items.list(
            mapping.agent_conversation_id, order="desc",
        ):
            raw = item.model_dump(mode="json")
            response_id = raw.get("response_id")
            if raw.get("role") != "assistant":
                continue
            # Appended branch messages have no response_id. Their original
            # response is retained in the mapping; native turns supply a newer ID.
            if not isinstance(response_id, str):
                if mapping.last_response_id and mapping.agent_session_id:
                    return mapping
                raise RuntimeError("Last conversation turn has no stored response anchor")
            response = await self._client.responses.retrieve(response_id)
            session = (response.model_extra or {}).get("agent_session_id")
            if not isinstance(session, str) or not session:
                raise RuntimeError("Stored response has no hosted session ID")
            return mapping.model_copy(update={
                "last_response_id": response_id, "agent_session_id": session,
            })
        raise RuntimeError("Named conversation has no stored response to branch from")

    async def save(
        self, mapping: ConversationMappingItem, response_id: str, session_id: str, *,
        response_only: bool,
    ) -> None:
        """Persist the continuation mode without changing the existing conversation ID."""
        await self._conversations.save_agent_conversation_mapping(
            mapping.customer_conversation_id,
            mapping.conversation_type,
            mapping.agent_conversation_id,
            last_response_id=response_id,
            agent_session_id=session_id,
            response_only=response_only,
        )

    async def accept(
        self, mapping: ConversationMappingItem, response: Response,
        inputs: Sequence[ResponseInputItemParam],
    ) -> None:
        """Append once, or continue safely on the response chain if append is uncertain."""
        session = (response.model_extra or {}).get("agent_session_id") or mapping.agent_session_id
        if not isinstance(session, str) or not session or not mapping.last_response_id:
            raise RuntimeError("Draft has no usable continuation metadata")
        if mapping.response_only:
            await self.save(mapping, response.id, session, response_only=True)
            return

        items = list(inputs)
        for item in response.output:
            raw = item.model_dump(mode="json", exclude_none=True)
            if item.type == "reasoning":
                if raw.get("encrypted_content") or any(
                    part.get("text") for part in raw.get("summary", [])
                ):
                    raise RuntimeError("Cannot losslessly append substantive reasoning items")
                continue
            if item.type not in ("message", "function_call", "function_call_output"):
                raise RuntimeError(f"Unsupported branch output type: {item.type}")
            items.append(cast(ResponseInputItemParam, raw))

        # An uncertain append must retain the pre-append anchor rather than
        # reuse named history that might contain the unpublished draft.
        await self.save(
            mapping, mapping.last_response_id, mapping.agent_session_id or session, response_only=True,
        )
        await self._client.with_options(max_retries=0).conversations.items.create(
            conversation_id=mapping.agent_conversation_id, items=items,
        )
        try:
            await self.save(mapping, response.id, session, response_only=False)
        except (AzureError, TimeoutError):
            # A bookkeeping timeout can occur after Cosmos applied the write.
            # Read back instead of duplicating an already confirmed append.
            confirmed = await self._conversations.get_agent_conversation_mapping(
                mapping.customer_conversation_id, mapping.conversation_type,
            )
            if (
                confirmed is None or confirmed.response_only
                or confirmed.last_response_id != response.id
                or confirmed.agent_conversation_id != mapping.agent_conversation_id
            ):
                raise
