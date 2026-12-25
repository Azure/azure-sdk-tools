"""Memory context provider for hosted agent runs.

Uses direct Azure AI Foundry Memory Store APIs to retrieve relevant memories
before model invocation and submit memory updates after the response.

Supports:
- **User store**: personal preferences, SDK/language, individual context.
  Scope derived from ``[memory_scope] value=…`` marker.
- **Episode store** (Cosmos DB): expert experience episodes retrieved via
  vector similarity search and injected as an ``## Expert experience`` section.
  Tenant scope derived from ``[tenant_context] original_tenant_id=…`` marker.

Key behaviors aligned with FoundryMemoryProvider best practices:
- Static (user profile) memories fetched once per session on first before_run
- Contextual memories searched every before_run using all input messages
- Incremental search/update tracking via previous_search_id / previous_update_id
- Dynamic scope resolution per request via marker messages
- Expert episodes from Cosmos DB vector search (per turn)
"""

from __future__ import annotations

import logging
import os
import re
from typing import Any

from agent_framework import Message
from agent_framework._sessions import ContextProvider
from azure.ai.projects.aio import AIProjectClient
from azure.ai.projects.models import MemorySearchOptions

from config.app_config import get as cfg
from utils.azure_cosmosdb import search_episodes_by_vector
from utils.azure_ai_foundry import get_embedding_client
from utils.azure_memory_store import (
    get_memory_update_delay,
    get_user_store_name,
    sanitize_scope,
)
from utils.content_sanitization import SanitizationPolicy, sanitize_text

logger = logging.getLogger(__name__)

_MAX_MEMORIES_PER_SEARCH = 10

_MEMORY_CONTEXT_OPEN = "<memory_context>"
_MEMORY_CONTEXT_CLOSE = "</memory_context>"
_MEMORY_CONTEXT_TAG_RE = re.compile(r"</?memory_context>", re.IGNORECASE)

_SCOPE_MARKER_RE = re.compile(r"^\[memory_scope\]\s*value=(.+)$", re.IGNORECASE)
_TENANT_CONTEXT_RE = re.compile(
    r"^\[tenant_context\]\s*original_tenant_id=(\S+)", re.IGNORECASE
)


class ChatMemory:
    """Shared Foundry user memory and tenant episode operations."""

    def __init__(
        self,
        project_client: AIProjectClient,
    ) -> None:
        self._project_client = project_client

        # User store (None if not configured — memory features disabled)
        self._user_store_name = get_user_store_name()
        if not self._user_store_name:
            logger.warning(
                "MEMORY_USER_STORE_NAME not set — user memory search/update disabled"
            )

        self._update_delay = get_memory_update_delay()

        # User memory search/update toggle (default: enabled)
        self._enable_user_memory_search = (
            cfg("ENABLE_USER_MEMORY_SEARCH", "true").lower() == "true"
        )

        # Tenant memory search toggle (default: enabled)
        self._enable_tenant_memory_search = (
            cfg("ENABLE_TENANT_MEMORY_SEARCH", "true").lower() == "true"
        )

        # Episode search config
        self._episode_top_k = int(cfg("MEMORY_EPISODE_SEARCH_TOP_K", "2"))
        self._episode_similarity_threshold = float(
            cfg("MEMORY_EPISODE_SIMILARITY_THRESHOLD", "0.8")
        )
        self._episode_embedding_model = cfg(
            "MEMORY_STORE_EMBEDDING_MODEL", "text-embedding-3-small"
        )

        logger.info(
            "MemoryContextProvider initialized: user_store=%s, "
            "enable_user_memory_search=%s, enable_tenant_memory_search=%s, "
            "update_delay=%d, episode_top_k=%d, similarity_threshold=%.2f",
            self._user_store_name,
            self._enable_user_memory_search,
            self._enable_tenant_memory_search,
            self._update_delay,
            self._episode_top_k,
            self._episode_similarity_threshold,
        )

    async def recall(self, question: str, scope: str, tenant: str, request_id: str) -> str | None:
        memories = []
        if scope and self._user_store_name and self._enable_user_memory_search:
            memories = list(await self._fetch_static_from_store(self._user_store_name, scope, request_id))
            memories.extend(await self._search_contextual(
                self._user_store_name, scope, [{"type": "message", "role": "user", "content": question}],
                {}, "previous_search_id",
            ))
        episodes = await self._find_episodes(question, tenant) if tenant and self._enable_tenant_memory_search else []
        return self._format_all_memories(memories, episodes)

    async def remember(self, question: str, answer: str, scope: str) -> None:
        if scope and self._user_store_name and self._enable_user_memory_search:
            items = [
                {"type": "message", "role": role, "content": sanitize_text(text, policy=SanitizationPolicy.INTERNAL)}
                for role, text in (("user", question), ("assistant", answer))
            ]
            await self._update_store(self._user_store_name, scope, items, {}, "previous_update_id")

    async def before_run(
        self, *, agent, session, context, state: dict[str, Any]
    ) -> None:
        user_memory_enabled = bool(
            self._user_store_name and self._enable_user_memory_search
        )
        if not user_memory_enabled and not self._enable_tenant_memory_search:
            logger.info("before_run skipped: user and tenant memory search disabled")
            return

        user_scope = (
            self._resolve_user_scope(context) if user_memory_enabled else None
        )
        tenant_scope = (
            self._resolve_tenant_scope(context)
            if self._enable_tenant_memory_search
            else None
        )
        state["user_scope"] = user_scope
        state["tenant_scope"] = tenant_scope
        logger.info(
            "before_run: session=%s, user_scope=%s, tenant_scope=%s, input_messages=%d",
            session.session_id,
            user_scope,
            tenant_scope,
            len(list(context.input_messages or [])),
        )

        if not user_scope and not tenant_scope:
            logger.info("before_run skipped: no scope resolved from input messages")
            return

        user_state = (
            self._get_user_state(state, user_scope) if user_scope else None
        )

        # Fetch static (user profile) memories once per (session, user_scope)
        if user_scope and user_state is not None and not user_state.get("initialized"):
            await self._fetch_static_memories(session, user_scope, user_state)
            user_state["initialized"] = True

        # Build search items from non-empty input messages (excluding markers & memory blocks)
        items = self._build_search_items(context.input_messages)
        logger.info("before_run: %d search items built from input messages", len(items))

        if not items:
            memory_text = self._format_all_memories(
                user_state.get("user_static_memories", []) if user_state else [],
            )
            if memory_text:
                context.extend_messages(self, [Message("user", [memory_text])])
            return

        # --- User contextual search ---
        user_ctx_mems: list = []
        if (
            self._user_store_name
            and self._enable_user_memory_search
            and user_scope
            and user_state is not None
        ):
            user_ctx_mems = await self._search_contextual(
                self._user_store_name,
                user_scope,
                items,
                user_state,
                "previous_search_id",
            )

        # Combine user memories for this user_scope only
        all_user = (
            list(user_state.get("user_static_memories", [])) if user_state else []
        ) + user_ctx_mems

        # --- Episode search (Cosmos DB vector similarity) ---
        episodes: list[dict] = []
        if tenant_scope and self._enable_tenant_memory_search:
            episodes = await self._search_episodes(context, tenant_scope)
        elif tenant_scope and not self._enable_tenant_memory_search:
            logger.info("Tenant memory search disabled by config")

        memory_text = self._format_all_memories(all_user, episodes)

        if memory_text:
            context.extend_messages(self, [Message("user", [memory_text])])
            logger.info(
                "Injected memory context for session=%s user_scope=%s tenant_scope=%s",
                session.session_id,
                user_scope,
                tenant_scope,
            )
        else:
            logger.info(
                "No memory context found for session=%s user_scope=%s tenant_scope=%s",
                session.session_id,
                user_scope,
                tenant_scope,
            )

    async def _search_contextual(
        self,
        store_name: str,
        scope: str,
        items: list[dict],
        state: dict[str, Any],
        prev_id_key: str,
    ) -> list:
        """Run a contextual memory search against a single store."""
        search_kwargs: dict[str, Any] = {
            "name": store_name,
            "scope": scope,
            "options": MemorySearchOptions(max_memories=_MAX_MEMORIES_PER_SEARCH),
            "items": items,
        }
        prev_search_id = state.get(prev_id_key)
        if prev_search_id:
            search_kwargs["previous_search_id"] = prev_search_id

        logger.info(
            "Contextual search: store=%s, scope=%s, items=%d, prev_search_id=%s",
            store_name,
            scope,
            len(items),
            prev_search_id,
        )

        try:
            result = await self._project_client.beta.memory_stores.search_memories(
                **search_kwargs
            )
            if hasattr(result, "search_id") and result.search_id:
                state[prev_id_key] = result.search_id
            mems = list(result.memories or [])
            logger.info(
                "Contextual search result: store=%s, scope=%s, %d memories returned",
                store_name,
                scope,
                len(mems),
            )
            return mems
        except Exception:
            logger.warning(
                "Memory search failed for store=%s scope=%s",
                store_name,
                scope,
                exc_info=True,
            )
            return []

    # ------------------------------------------------------------------
    # Episode search (Cosmos DB vector similarity)
    # ------------------------------------------------------------------

    async def _search_episodes(self, context, tenant_id: str) -> list[dict]:
        """Search Cosmos DB for expert episodes similar to the user's question."""
        # Extract the latest user message for embedding
        user_text = self._get_latest_user_text(context.input_messages)
        return await self._find_episodes(user_text, tenant_id)

    async def _find_episodes(self, user_text: str | None, tenant_id: str) -> list[dict]:
        if not user_text:
            return []

        try:
            embedding = await self._generate_query_embedding(user_text)
        except Exception:
            logger.warning(
                "Episode search skipped: embedding generation failed", exc_info=True
            )
            return []

        try:
            results = await search_episodes_by_vector(
                tenant_id,
                embedding,
                top_k=self._episode_top_k,
            )
        except Exception:
            logger.warning(
                "Episode search failed for tenant=%s",
                tenant_id,
                exc_info=True,
            )
            return []

        # Filter by similarity threshold
        filtered = [
            ep
            for ep in results
            if ep.get("similarity_score", 0) >= self._episode_similarity_threshold
        ]
        for ep in filtered:
            logger.info(
                "Episode matched: id=%s similarity=%.3f",
                ep.get("id", "?"),
                ep.get("similarity_score", 0),
            )
        return filtered

    async def _generate_query_embedding(self, text: str) -> list[float]:
        """Generate a vector embedding for the user's query."""
        client = get_embedding_client()
        response = await client.embeddings.create(
            model=self._episode_embedding_model,
            input=text,
        )
        return response.data[0].embedding

    @staticmethod
    def _get_latest_user_text(messages) -> str | None:
        """Extract the latest user message text from input messages."""
        for msg in reversed(list(messages or [])):
            if getattr(msg, "role", None) != "user":
                continue
            text = (getattr(msg, "text", "") or "").strip()
            if text and not MemoryContextProvider._is_memory_context_text(text):
                return text
        return None

    # ------------------------------------------------------------------
    # after_run — update user store
    # ------------------------------------------------------------------

    async def after_run(
        self, *, agent, session, context, state: dict[str, Any]
    ) -> None:
        if not self._user_store_name or not self._enable_user_memory_search:
            logger.info("after_run skipped: user memory store disabled or unconfigured")
            return

        user_scope = state.get("user_scope")
        if not user_scope:
            logger.info(
                "after_run skipped: no user_scope in state for session=%s",
                session.session_id,
            )
            return

        items = self._build_update_items(context)
        if not items:
            logger.info(
                "after_run skipped: no user/assistant messages to update for session=%s",
                session.session_id,
            )
            return

        logger.info(
            "after_run: session=%s, user_scope=%s, %d items to update",
            session.session_id,
            user_scope,
            len(items),
        )

        user_state = self._get_user_state(state, user_scope)

        # Update user store only
        await self._update_store(
            self._user_store_name,
            user_scope,
            items,
            user_state,
            "previous_update_id",
        )

    async def _update_store(
        self,
        store_name: str,
        scope: str,
        items: list[dict],
        state: dict[str, Any],
        prev_id_key: str,
    ) -> None:
        """Submit a memory update to a single store."""
        logger.info(
            "after_run: submitting %d items to store=%s scope=%s delay=%d",
            len(items),
            store_name,
            scope,
            self._update_delay,
        )

        update_kwargs: dict[str, Any] = {
            "name": store_name,
            "scope": scope,
            "items": items,
            "update_delay": self._update_delay,
        }
        prev_update_id = state.get(prev_id_key)
        if prev_update_id:
            update_kwargs["previous_update_id"] = prev_update_id

        try:
            poller = (
                await self._project_client.beta.memory_stores.begin_update_memories(
                    **update_kwargs
                )
            )
            if hasattr(poller, "update_id") and poller.update_id:
                state[prev_id_key] = poller.update_id
            logger.info(
                "Memory update submitted for store=%s scope=%s (update_id=%s)",
                store_name,
                scope,
                getattr(poller, "update_id", None),
            )
        except Exception:
            logger.warning(
                "Memory update failed for store=%s scope=%s",
                store_name,
                scope,
                exc_info=True,
            )

    # ------------------------------------------------------------------
    # Static memory fetch (once per session)
    # ------------------------------------------------------------------

    async def _fetch_static_memories(
        self, session, user_scope: str | None, state: dict[str, Any]
    ) -> None:
        """Fetch user-profile memories (no items/query) from the user store."""
        if self._user_store_name and user_scope:
            state["user_static_memories"] = await self._fetch_static_from_store(
                self._user_store_name,
                user_scope,
                session.session_id,
            )
        else:
            state["user_static_memories"] = []

    async def _fetch_static_from_store(
        self,
        store_name: str,
        scope: str,
        request_id: str,
    ) -> list:
        """Fetch static memories from a single store."""
        try:
            result = await self._project_client.beta.memory_stores.search_memories(
                name=store_name,
                scope=scope,
                options=MemorySearchOptions(max_memories=_MAX_MEMORIES_PER_SEARCH),
            )
            mems = result.memories or []
            logger.info(
                "Retrieved %d static memories from store=%s scope=%s session=%s",
                len(mems),
                store_name,
                scope,
                request_id,
            )
            return list(mems)
        except Exception:
            logger.warning(
                "Static memory retrieval failed for store=%s scope=%s session=%s",
                store_name,
                scope,
                request_id,
                exc_info=True,
            )
            return []

    # ------------------------------------------------------------------
    # Scope resolution
    # ------------------------------------------------------------------

    def _resolve_user_scope(self, context) -> str | None:
        """Extract user scope from ``[memory_scope] value=…`` marker."""
        for msg in reversed(list(context.input_messages or [])):
            if getattr(msg, "role", None) != "system":
                continue
            text = getattr(msg, "text", "") or ""
            match = _SCOPE_MARKER_RE.match(text.strip())
            if match:
                candidate = match.group(1).strip()
                if candidate:
                    scope = sanitize_scope(candidate)
                    logger.info("User scope resolved from marker: %s", scope)
                    return scope
        logger.info(
            "User scope not found in %d input messages",
            len(list(context.input_messages or [])),
        )
        return None

    def _resolve_tenant_scope(self, context) -> str | None:
        """Extract tenant scope from ``[tenant_context] original_tenant_id=…``.

        Returns the sanitized tenant_id, or ``None`` if not found.
        """
        for msg in reversed(list(context.input_messages or [])):
            if getattr(msg, "role", None) != "system":
                continue
            text = getattr(msg, "text", "") or ""
            match = _TENANT_CONTEXT_RE.match(text.strip())
            if match:
                raw_tenant = match.group(1).strip()
                if raw_tenant:
                    scope = sanitize_scope(raw_tenant)
                    logger.info("Tenant scope resolved from marker: %s", scope)
                    return scope
        logger.info("Tenant scope not found in input messages")
        return None

    # ------------------------------------------------------------------
    # Helpers
    # ------------------------------------------------------------------

    @staticmethod
    def _get_user_state(state: dict[str, Any], user_scope: str) -> dict[str, Any]:
        """Return isolated per-user-scope cache/cursor state within session state."""
        by_scope = state.setdefault("user_memory_by_scope", {})
        return by_scope.setdefault(user_scope, {})

    @staticmethod
    def _is_memory_context_text(text: str) -> bool:
        """Return True when *text* is an injected ``<memory_context>`` block."""
        return text.lstrip().startswith(_MEMORY_CONTEXT_OPEN)

    @staticmethod
    def _build_search_items(messages) -> list[dict]:
        """Convert non-empty input messages to search items, excluding markers and memory blocks."""
        items = []
        for msg in messages or []:
            role = getattr(msg, "role", None)
            if role not in ("user", "assistant", "system"):
                continue
            text = (getattr(msg, "text", "") or "").strip()
            if not text:
                continue
            if MemoryContextProvider._is_memory_context_text(text):
                continue
            if role == "system" and (
                _SCOPE_MARKER_RE.match(text) or _TENANT_CONTEXT_RE.match(text)
            ):
                continue
            items.append({"type": "message", "role": role, "content": text})
        return items

    @staticmethod
    def _build_update_items(context) -> list[dict]:
        """Collect only the current turn's sanitized user messages and assistant reply."""
        messages = list(context.input_messages or [])
        turn_start = 0
        for idx, msg in enumerate(messages):
            role = getattr(msg, "role", None)
            text = (getattr(msg, "text", "") or "").strip()
            if role == "assistant" or (
                role == "system" and _SCOPE_MARKER_RE.match(text)
            ):
                turn_start = idx + 1

        items = []
        for msg in messages[turn_start:]:
            role = getattr(msg, "role", None)
            if role != "user":
                continue
            text = (getattr(msg, "text", "") or "").strip()
            if not text or MemoryContextProvider._is_memory_context_text(text):
                continue
            sanitized_user = sanitize_text(
                text, policy=SanitizationPolicy.INTERNAL
            )
            items.append({"type": "message", "role": "user", "content": sanitized_user})
        if context.response:
            for msg in context.response.messages or []:
                role = getattr(msg, "role", None)
                text = (getattr(msg, "text", "") or "").strip()
                if not text or role != "assistant":
                    continue
                sanitized_assistant = sanitize_text(
                    text, policy=SanitizationPolicy.INTERNAL
                )
                items.append(
                    {"type": "message", "role": role, "content": sanitized_assistant}
                )
        return items

    @staticmethod
    def _format_all_memories(
        user_memories,
        episodes: list[dict] | None = None,
    ) -> str | None:
        """Format user memories + expert episodes into a ``<memory_context>`` block."""
        user_text = MemoryContextProvider._format_section(
            user_memories,
            "## User memories",
            "Use these personal memories when they are relevant to the current question.",
        )
        episode_text = MemoryContextProvider._format_episodes(episodes or [])

        parts = [p for p in (user_text, episode_text) if p]
        if not parts:
            return None
        body = _MEMORY_CONTEXT_TAG_RE.sub(
            lambda m: m.group(0).replace("<", "&lt;").replace(">", "&gt;"),
            "\n\n".join(parts),
        )
        return f"{_MEMORY_CONTEXT_OPEN}\n{body}\n{_MEMORY_CONTEXT_CLOSE}"

    @staticmethod
    def _format_section(memories, header: str, description: str) -> str | None:
        """Deduplicate and format a single memory section."""
        seen: set[str] = set()
        unique: list[str] = []
        for mem in memories or []:
            mid = mem.memory_item.memory_id
            if mid in seen:
                continue
            seen.add(mid)
            unique.append(mem.memory_item.content)

        if not unique:
            return None
        return f"{header}\n{description}\n" + "\n".join(
            f"- {content}" for content in unique
        )

    @staticmethod
    def _format_episodes(episodes: list[dict]) -> str | None:
        """Format expert episodes into an injectable context section."""
        if not episodes:
            return None

        lines = [
            "## Expert experience",
            "The following are relevant expert-resolved episodes from past conversations. "
            "Use the reasoning chain and resolution to guide your answer when applicable.",
        ]

        for i, ep in enumerate(episodes, 1):
            lines.append(f"\n### Episode {i}")
            lines.append(f"**Trigger:** {ep.get('trigger', 'N/A')}")

            # Include reasoning chain as a condensed single line to preserve
            # diagnostic value without excessive token cost
            chain = ep.get("reasoning_chain", [])
            if chain:
                lines.append(f"**Reasoning:** {' → '.join(chain)}")

            lines.append(f"**Resolution:** {ep.get('resolution', 'N/A')}")
            lines.append(f"**Key insight:** {ep.get('key_insight', 'N/A')}")

        return "\n".join(lines)


class MemoryContextProvider(ChatMemory, ContextProvider):
    """Bind shared memory operations to Agent Framework sessions."""

    def __init__(self, project_client: AIProjectClient) -> None:
        ContextProvider.__init__(self, source_id="memory_store")
        ChatMemory.__init__(self, project_client)
