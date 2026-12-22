"""Conversation persistence, hosted history, and per-thread coordination."""

from __future__ import annotations

import logging
import asyncio
from contextlib import asynccontextmanager
from collections.abc import AsyncIterator, Sequence
from datetime import datetime, timezone
from time import time
from typing import cast
from uuid import uuid4

from azure.core import MatchConditions
from azure.core.exceptions import AzureError
from azure.cosmos.aio import ContainerProxy
from azure.cosmos.exceptions import CosmosHttpResponseError
from openai import AsyncOpenAI
from openai.types.responses import Response
from openai.types.responses.response_input_item_param import ResponseInputItemParam

from models.conversation import (
    ConversationDocumentType,
    ConversationMappingItem,
    ConversationMessage,
    ConversationMessageItem,
    ConversationTurnState,
    ConversationType,
    Role,
)
from utils.azure_cosmosdb import (
    get_conversation_mapping_container,
    get_conversation_message_container,
)

logger = logging.getLogger(__name__)


class ConversationService:
    """Manage saved messages, hosted conversation history, and turn coordination."""

    @staticmethod
    def _to_conversation_type_value(
        conversation_type: ConversationType | None,
    ) -> str | None:
        return conversation_type.value if conversation_type else None

    def _build_mapping_key(
        self,
        customer_conversation_id: str,
        conversation_type: ConversationType | None,
    ) -> str:
        conversation_type_value = self._to_conversation_type_value(conversation_type)
        if conversation_type_value:
            return f"{conversation_type_value}:{customer_conversation_id}"
        return customer_conversation_id

    def _build_message_partition_key(self, message: ConversationMessage) -> str:
        conversation_type_value = self._to_conversation_type_value(
            message.conversation_type
        )
        return f"{conversation_type_value}:{message.conversation_id}"

    async def get_agent_conversation_mapping(
        self,
        customer_conversation_id: str | None,
        conversation_type: ConversationType | None = None,
    ) -> ConversationMappingItem | None:
        """Get a hosted conversation mapping and its response-chain state.

        Args:
            customer_conversation_id: The source conversation identifier
                (e.g. Teams conversation ID).
            conversation_type: The source conversation type
                (e.g. teams_channel).

        Returns:
            The stored mapping if found, otherwise ``None``.
        """
        if not customer_conversation_id:
            return None

        container = await get_conversation_mapping_container()
        mapping_key = self._build_mapping_key(
            customer_conversation_id,
            conversation_type,
        )

        try:
            raw = await container.read_item(
                item=customer_conversation_id,
                partition_key=mapping_key,
            )
        except Exception as exc:
            if getattr(exc, "status_code", None) == 404:
                return None
            raise

        return ConversationMappingItem.model_validate(raw)

    async def save_agent_conversation_mapping(
        self,
        customer_conversation_id: str | None,
        conversation_type: ConversationType | None,
        agent_conversation_id: str,
        *,
        last_response_id: str | None = None,
        agent_session_id: str | None = None,
    ) -> str | None:
        """Save the mapping relationship in the local store.

        Args:
            customer_conversation_id: The source conversation identifier
                (e.g. Teams conversation ID).
            conversation_type: The source conversation type
                (e.g. teams_channel).
            agent_conversation_id: The AI Foundry conversation ID to persist.
            last_response_id: Last confirmed history anchor for isolated drafts.
            agent_session_id: Hosted sandbox associated with the history anchor.

        Returns:
            The saved AI Foundry conversation ID, or ``None`` if input is invalid.
        """
        if not customer_conversation_id:
            return None

        container = await get_conversation_mapping_container()
        conversation_type_value = self._to_conversation_type_value(conversation_type)
        mapping_key = self._build_mapping_key(
            customer_conversation_id,
            conversation_type,
        )

        mapping_item = ConversationMappingItem(
            id=customer_conversation_id,
            customer_conversation_id=customer_conversation_id,
            conversation_type=conversation_type,
            mapping_key=mapping_key,
            agent_conversation_id=agent_conversation_id,
            last_response_id=last_response_id,
            agent_session_id=agent_session_id,
        )

        await container.upsert_item(mapping_item.model_dump(mode="json"))

        logger.info(
            "Saved conversation mapping: %s -> %s",
            customer_conversation_id,
            agent_conversation_id,
        )
        return agent_conversation_id

    async def resolve_response_anchor(
        self, client: AsyncOpenAI, mapping: ConversationMappingItem,
    ) -> ConversationMappingItem:
        """Resolve the latest response/session without replacing named history."""
        async for item in client.conversations.items.list(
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
            response = await client.responses.retrieve(response_id)
            session = (response.model_extra or {}).get("agent_session_id")
            if not isinstance(session, str) or not session:
                raise RuntimeError("Stored response has no hosted session ID")
            return mapping.model_copy(update={
                "last_response_id": response_id, "agent_session_id": session,
            })
        raise RuntimeError("Named conversation has no stored response to branch from")

    async def append_accepted_turn(
        self, client: AsyncOpenAI, mapping: ConversationMappingItem,
        response: Response, inputs: Sequence[ResponseInputItemParam],
    ) -> None:
        """Commit a draft while holding the thread lease; never retry uncertain appends."""
        session = (response.model_extra or {}).get("agent_session_id") or mapping.agent_session_id
        if not isinstance(session, str) or not session or not mapping.last_response_id:
            raise RuntimeError("Draft has no usable continuation metadata")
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

        await client.with_options(max_retries=0).conversations.items.create(
            conversation_id=mapping.agent_conversation_id, items=items,
        )
        await self.save_agent_conversation_mapping(
            mapping.customer_conversation_id,
            mapping.conversation_type,
            mapping.agent_conversation_id,
            last_response_id=response.id,
            agent_session_id=session,
        )

    @asynccontextmanager
    async def hold_conversation_turn(
        self, conversation_id: str, conversation_type: ConversationType | None,
        *, serialize: bool = True,
    ) -> AsyncIterator[None]:
        """Allow normal concurrency until a thread needs isolated-draft history.

        Switching to serialization closes admission before draining active turns.
        Expiring registrations coordinate workers without blocking unrelated threads.
        """
        container = await get_conversation_mapping_container()
        partition = self._build_mapping_key(conversation_id, conversation_type)
        lock_id = f"{conversation_id}:turn-lease"
        owner = uuid4().hex
        while True:
            state = await self._read_turn_state(container, lock_id, partition)
            closing_admission = serialize and not state.serialize_turns
            state.serialize_turns = state.serialize_turns or serialize
            if state.serialize_turns and state.active_turns:
                if closing_admission and not await self._write_turn_state(container, state):
                    continue
                await asyncio.sleep(1)
                continue
            state.active_turns[owner] = time() + 660
            if await self._write_turn_state(container, state):
                break
        try:
            async with asyncio.timeout(600):
                yield
        finally:
            try:
                while True:
                    state = await self._read_turn_state(container, lock_id, partition)
                    if owner not in state.active_turns:
                        break
                    del state.active_turns[owner]
                    if await self._write_turn_state(container, state):
                        break
            except AzureError:
                logger.warning("Failed to release thread turn registration; it will expire", exc_info=True)

    async def _read_turn_state(
        self, container: ContainerProxy, lock_id: str, partition: str,
    ) -> ConversationTurnState:
        try:
            raw = await container.read_item(lock_id, partition_key=partition)
        except CosmosHttpResponseError as exc:
            if exc.status_code != 404:
                raise
            return ConversationTurnState(id=lock_id, mapping_key=partition)
        now = time()
        if "active_turns" not in raw and "owner" in raw:
            raw["active_turns"] = {raw["owner"]: raw["expires_at"]}
            raw["serialize_turns"] = raw["expires_at"] > now
            raw["document_type"] = ConversationDocumentType.turn_state.value
        state = ConversationTurnState.model_validate(raw)
        state.active_turns = {
            owner: expiry for owner, expiry in state.active_turns.items() if expiry > now
        }
        return state

    async def _write_turn_state(
        self, container: ContainerProxy, state: ConversationTurnState,
    ) -> bool:
        try:
            if state.etag is None:
                await container.create_item(state.model_dump(mode="json"))
            else:
                await container.replace_item(
                    state.id, state.model_dump(mode="json"), etag=state.etag,
                    match_condition=MatchConditions.IfNotModified,
                )
        except CosmosHttpResponseError as exc:
            if (
                state.etag is None and exc.status_code == 409
                or state.etag is not None and exc.status_code in (404, 412)
            ):
                return False
            raise
        return True

    async def save_conversation(self, message: ConversationMessage) -> None:
        """Save a conversation message to the backing store."""
        if not message.conversation_id or not message.conversation_type:
            raise ValueError("conversation_id and conversation_type are required")
        logger.info(
            "Saving conversation message: id=%s, conversation_id=%s, type=%s, sender_role=%s",
            message.id,
            message.conversation_id,
            message.conversation_type,
            message.sender_role,
        )
        container = await get_conversation_message_container()
        message_item = ConversationMessageItem(
            **message.model_dump(mode="json"),
            conversation_partition=self._build_message_partition_key(message),
        )
        result = await container.upsert_item(message_item.model_dump(mode="json"))
        logger.info("Saved conversation message: %s", result["id"])
        return

    async def record_should_reply(
        self,
        message_id: str,
        conversation_id: str,
        conversation_type: ConversationType,
        should_reply: bool,
    ) -> None:
        """Record the ``should_reply`` flag on a previously saved message.

        Marks whether a message passed intention recognition (i.e. was a
        question within the bot's scope). This enables computing the bot
        answering rate: (replied messages) / (questions in scope).
        """
        container = await get_conversation_message_container()
        partition_key = f"{conversation_type.value}:{conversation_id}"

        try:
            raw = await container.read_item(
                item=message_id,
                partition_key=partition_key,
            )
        except Exception as exc:
            if getattr(exc, "status_code", None) == 404:
                logger.warning(
                    "Cannot record should_reply: message %s not found in %s",
                    message_id,
                    partition_key,
                )
                return
            raise

        message_item = ConversationMessageItem.model_validate(raw)
        message_item.should_reply = should_reply
        await container.upsert_item(message_item.model_dump(mode="json"))
        logger.info(
            "Recorded should_reply=%s for message %s",
            should_reply,
            message_id,
        )

    async def has_other_user_reply(
        self,
        conversation_id: str,
        conversation_type: ConversationType,
        user_id: str,
    ) -> bool:
        """Check whether another human user has replied in a conversation thread.

        Queries saved messages for the given conversation and returns ``True``
        if any user-role message was sent by a user other than ``user_id``.
        """
        container = await get_conversation_message_container()
        partition_key = f"{conversation_type.value}:{conversation_id}"

        query = (
            "SELECT c.sender_id, c.sender_role FROM c "
            "WHERE c.conversation_partition = @partition "
            "AND c.sender_role = 'user' "
            "AND c.sender_id != @user_id"
        )
        parameters: list[dict[str, object]] = [
            {"name": "@partition", "value": partition_key},
            {"name": "@user_id", "value": user_id},
        ]

        async for _ in container.query_items(
            query=query,
            parameters=parameters,
            partition_key=partition_key,
            max_item_count=1,
        ):
            return True

        return False

    async def get_thread_messages(
        self, message: ConversationMessage
    ) -> list[ConversationMessageItem]:
        """Retrieve all messages in a thread, ordered by created_at.

        Uses the same partition key logic as ``save_conversation`` to
        locate messages belonging to the same thread/channel.
        """
        container = await get_conversation_message_container()
        partition_key = self._build_message_partition_key(message)

        query = (
            "SELECT * FROM c "
            "WHERE c.conversation_partition = @pk "
            "AND c.document_type = @dtype "
            "ORDER BY c.created_at ASC"
        )
        parameters: list[dict[str, object]] = [
            {"name": "@pk", "value": partition_key},
            {"name": "@dtype", "value": ConversationDocumentType.message.value},
        ]

        items: list[ConversationMessageItem] = []
        async for raw in container.query_items(
            query=query,
            parameters=parameters,
            partition_key=partition_key,
        ):
            items.append(ConversationMessageItem.model_validate(raw))

        logger.info(
            "Retrieved %d thread messages for partition=%s",
            len(items),
            partition_key,
        )
        return items

    async def get_message_by_trace_id(
        self,
        trace_id: str,
    ) -> ConversationMessageItem | None:
        """Look up a bot message by its OTel trace id (cross-partition).

        Enables resolving a conversation from a user-supplied trace id when
        neither the conversation id nor the bot response id is known. The
        returned message carries ``conversation_id``/``conversation_type`` and
        an id shaped ``bot-{response_id}``.
        """
        if not trace_id:
            return None

        container = await get_conversation_message_container()

        query = (
            "SELECT * FROM c "
            "WHERE c.trace_id = @trace_id "
            "AND c.document_type = @dtype "
            "ORDER BY c.created_at DESC"
        )
        parameters: list[dict[str, object]] = [
            {"name": "@trace_id", "value": trace_id},
            {"name": "@dtype", "value": ConversationDocumentType.message.value},
        ]

        async for raw in container.query_items(
            query=query,
            parameters=parameters,
            max_item_count=1,
        ):
            return ConversationMessageItem.model_validate(raw)

        logger.info("No conversation message found for trace_id=%s", trace_id)
        return None

    async def get_messages_by_conversation_id(
        self,
        conversation_id: str,
        conversation_type: ConversationType,
    ) -> list[ConversationMessageItem]:
        """Retrieve all messages for a conversation, ordered by created_at."""
        container = await get_conversation_message_container()
        partition_key = f"{conversation_type.value}:{conversation_id}"

        query = (
            "SELECT * FROM c "
            "WHERE c.conversation_partition = @pk "
            "AND c.document_type = @dtype "
            "ORDER BY c.created_at ASC"
        )
        parameters: list[dict[str, object]] = [
            {"name": "@pk", "value": partition_key},
            {"name": "@dtype", "value": ConversationDocumentType.message.value},
        ]

        items: list[ConversationMessageItem] = []
        async for raw in container.query_items(
            query=query,
            parameters=parameters,
            partition_key=partition_key,
        ):
            items.append(ConversationMessageItem.model_validate(raw))

        return items


    async def get_messages_in_period(
        self,
        start: datetime,
        end: datetime,
    ) -> list[ConversationMessageItem]:
        """Retrieve all messages of conversations *active* in the window.

        The lower bound is normalized to the **start of the day** (00:00:00) of
        ``start``. A conversation qualifies when it has at least one *bot*
        message (system/assistant) whose ``created_at`` falls within
        ``[start_of_day, end)`` — regardless of when the conversation started.
        When it qualifies, **all** of its messages are returned — including
        earlier messages before ``start`` and later replies after ``end`` — so
        the full thread can be evaluated.

        Runs cross-partition queries over the message container. Intended for
        offline/batch jobs (e.g. answer-quality evaluation), not the hot path.

        Args:
            start: Lower bound; normalized to the start of its day (UTC).
            end: Exclusive upper bound on message activity.

        Returns:
            Messages of qualifying conversations, ordered by ``created_at``.
        """
        # Normalize aware datetimes to UTC before flooring/comparison. Stored
        # ``created_at`` values are UTC ISO strings, so a non-UTC bound would
        # otherwise select the wrong window. Naive datetimes are assumed UTC.
        if start.tzinfo is not None:
            start = start.astimezone(timezone.utc)
        if end.tzinfo is not None:
            end = end.astimezone(timezone.utc)
        start = start.replace(hour=0, minute=0, second=0, microsecond=0)
        container = await get_conversation_message_container()

        start_iso = start.isoformat()
        end_iso = end.isoformat()

        # Cosmos' gateway cannot serve GROUP BY / aggregate cross-partition
        # queries, so the qualifying conversations are derived client-side
        # using simple projection queries.
        #
        # A conversation is "active" in the window when it has at least one
        # *bot* message (system/assistant) in [start, end). Its full thread is
        # then fetched.

        # Step 1: partitions that have a bot message inside the window.
        bot_roles = [Role.System.value, Role.Assistant.value]
        window_query = (
            "SELECT c.conversation_partition AS partition FROM c "
            "WHERE c.document_type = @dtype "
            "AND ARRAY_CONTAINS(@bot_roles, c.sender_role) "
            "AND c.created_at >= @start AND c.created_at < @end"
        )
        window_params: list[dict[str, object]] = [
            {"name": "@dtype", "value": ConversationDocumentType.message.value},
            {"name": "@bot_roles", "value": bot_roles},
            {"name": "@start", "value": start_iso},
            {"name": "@end", "value": end_iso},
        ]

        candidate_partitions: set[str] = set()
        async for row in container.query_items(
            query=window_query,
            parameters=window_params,
        ):
            partition = row.get("partition")
            if partition:
                candidate_partitions.add(partition)

        if not candidate_partitions:
            logger.info(
                "No conversations had a bot message in period [%s, %s)",
                start_iso,
                end_iso,
            )
            return []

        partitions = sorted(candidate_partitions)

        # Step 2: fetch all messages for the qualifying conversations.
        messages_query = (
            "SELECT * FROM c "
            "WHERE c.document_type = @dtype "
            "AND ARRAY_CONTAINS(@partitions, c.conversation_partition)"
        )
        messages_params: list[dict[str, object]] = [
            {"name": "@dtype", "value": ConversationDocumentType.message.value},
            {"name": "@partitions", "value": partitions},
        ]

        items: list[ConversationMessageItem] = []
        async for raw in container.query_items(
            query=messages_query,
            parameters=messages_params,
        ):
            items.append(ConversationMessageItem.model_validate(raw))

        items.sort(key=lambda m: m.created_at)

        logger.info(
            "Retrieved %d messages from %d conversations active in [%s, %s)",
            len(items),
            len(partitions),
            start_iso,
            end_iso,
        )
        return items
