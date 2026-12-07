from unittest.mock import AsyncMock

import pytest
from azure.cosmos.exceptions import CosmosHttpResponseError, CosmosResourceNotFoundError

from services import channel_mirror_service as mirror


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("is_first_target", "legacy_id"),
    [(True, "root"), (False, "root__target")],
)
async def test_lookup_existing_mapping(monkeypatch, is_first_target, legacy_id):
    container = AsyncMock()
    container.read_item.return_value = {
        "id": legacy_id,
        "targetChannelId": "target",
        "targetMessageId": "mirrored-root",
    }
    monkeypatch.setattr(mirror, "get_mirror_mapping_container", AsyncMock(return_value=container))

    mapping = await mirror.get_thread_mapping(
        mirror.ThreadMappingKey(
            sourceChannelId="source",
            sourceMessageId="root",
            targetChannelId="target",
            isFirstTarget=is_first_target,
        )
    )

    container.read_item.assert_awaited_once_with(item=legacy_id, partition_key="source")
    assert mapping is not None
    assert mapping.targetMessageId == "mirrored-root"
    assert mapping.targetGroupId is None


@pytest.mark.asyncio
async def test_lookup_distinguishes_absent_mapping_from_cosmos_failure(monkeypatch):
    container = AsyncMock()
    monkeypatch.setattr(mirror, "get_mirror_mapping_container", AsyncMock(return_value=container))
    key = mirror.ThreadMappingKey(
        sourceChannelId="source",
        sourceMessageId="root",
        targetChannelId="target",
        isFirstTarget=True,
    )
    container.read_item.side_effect = CosmosResourceNotFoundError(status_code=404)
    assert await mirror.get_thread_mapping(key) is None

    container.read_item.side_effect = CosmosHttpResponseError(status_code=503)
    with pytest.raises(CosmosHttpResponseError):
        await mirror.get_thread_mapping(key)


@pytest.mark.asyncio
async def test_target_lookup_preserves_blob_order(monkeypatch):
    download = AsyncMock(
        return_value=b'{"source":{"shadow":[{"groupId":"g","channelId":"z"},'
        b'{"groupId":"g","channelId":"a"}]}}'
    )
    monkeypatch.setattr(mirror, "download_blob", download)
    monkeypatch.setattr(mirror, "_config_cache", mirror._MirrorConfigCache())

    targets = await mirror.get_mirror_targets("source")

    download.assert_awaited_once_with("bot-configs", "shadow_channel.json")
    assert [target.channelId for target in targets] == ["z", "a"]


@pytest.mark.asyncio
async def test_target_lookup_reuses_config_until_cache_expires(monkeypatch):
    now = 100.0
    download = AsyncMock(
        side_effect=[
            b'{"source":{"shadow":[{"groupId":"g","channelId":"old"}]}}',
            b'{"source":{"shadow":[{"groupId":"g","channelId":"new"}]}}',
        ]
    )
    monkeypatch.setattr(mirror, "download_blob", download)
    monkeypatch.setattr(mirror, "monotonic", lambda: now)
    monkeypatch.setattr(mirror, "_config_cache", mirror._MirrorConfigCache())

    assert [target.channelId for target in await mirror.get_mirror_targets("source")] == ["old"]
    now = 399.0
    assert await mirror.get_mirror_targets("unknown") == []
    assert [target.channelId for target in await mirror.get_mirror_targets("source")] == ["old"]
    download.assert_awaited_once_with("bot-configs", "shadow_channel.json")

    now = 400.0
    assert [target.channelId for target in await mirror.get_mirror_targets("source")] == ["new"]
    assert download.await_count == 2
