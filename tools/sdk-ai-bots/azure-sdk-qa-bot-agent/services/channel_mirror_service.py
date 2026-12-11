"""Data access for Teams channel mirroring."""

import asyncio
import json
from datetime import datetime, timezone
from time import monotonic
from typing import Annotated

from azure.cosmos.exceptions import CosmosResourceNotFoundError
from pydantic import BaseModel, StringConstraints, TypeAdapter

from utils.azure_cosmosdb import get_mirror_mapping_container
from utils.azure_storage import download_blob

TeamsId = Annotated[str, StringConstraints(min_length=1)]


class MirrorTarget(BaseModel):
    groupId: TeamsId
    channelId: TeamsId


class MirrorChannelConfig(BaseModel):
    shadow: list[MirrorTarget]


class ThreadMappingKey(BaseModel):
    sourceChannelId: TeamsId
    sourceMessageId: TeamsId
    targetChannelId: TeamsId
    isFirstTarget: bool

    def document_id(self) -> str:
        # Existing records for the first target have no channel suffix.
        if self.isFirstTarget:
            return self.sourceMessageId
        return f"{self.sourceMessageId}__{self.targetChannelId}"


class SaveThreadMapping(ThreadMappingKey):
    targetMessageId: TeamsId
    targetGroupId: TeamsId


class MirrorThreadMapping(BaseModel):
    targetChannelId: TeamsId
    targetMessageId: TeamsId
    targetGroupId: TeamsId | None = None


_shadow_config = TypeAdapter(dict[str, MirrorChannelConfig])
_CACHE_TTL_SECONDS = 300.0


class _MirrorConfigCache:
    def __init__(self) -> None:
        self._config: dict[str, MirrorChannelConfig] | None = None
        self._expires_at = 0.0
        self._lock = asyncio.Lock()

    async def get(self) -> dict[str, MirrorChannelConfig]:
        if self._config is not None and monotonic() < self._expires_at:
            return self._config

        async with self._lock:
            if self._config is not None and monotonic() < self._expires_at:
                return self._config

            data = await download_blob("bot-configs", "shadow_channel.json")
            if data is None:
                raise RuntimeError("Mirror configuration is missing or empty")
            self._config = _shadow_config.validate_python(json.loads(data))
            self._expires_at = monotonic() + _CACHE_TTL_SECONDS
            return self._config


_config_cache = _MirrorConfigCache()


async def get_mirror_targets(source_channel_id: str) -> list[MirrorTarget]:
    config = await _config_cache.get()
    channel = config.get(source_channel_id)
    return channel.shadow if channel is not None else []


async def save_thread_mapping(mapping: SaveThreadMapping) -> None:
    container = await get_mirror_mapping_container()
    await container.upsert_item(
        {
            **mapping.model_dump(exclude={"isFirstTarget"}),
            "id": mapping.document_id(),
            "createdAt": datetime.now(timezone.utc).isoformat(),
            "ttl": 30 * 24 * 60 * 60,
        }
    )


async def get_thread_mapping(key: ThreadMappingKey) -> MirrorThreadMapping | None:
    container = await get_mirror_mapping_container()
    try:
        document = await container.read_item(
            item=key.document_id(), partition_key=key.sourceChannelId
        )
    except CosmosResourceNotFoundError:
        return None
    mapping = MirrorThreadMapping.model_validate(document)
    # Legacy first-target IDs do not identify the destination.
    return mapping if mapping.targetChannelId == key.targetChannelId else None
