"""Internal endpoints called by the Teams channel mirror workflows."""

from fastapi import APIRouter, Depends, HTTPException, Response

from services import channel_mirror_service as mirror
from utils.route_auth import require_service_caller


router = APIRouter(
    prefix="/channel-mirror",
    dependencies=[Depends(require_service_caller)],
)


@router.get("/targets")
async def get_targets(source_channel_id: mirror.TeamsId) -> list[mirror.MirrorTarget]:
    return await mirror.get_mirror_targets(source_channel_id)


@router.put("/thread-mapping", status_code=204)
async def put_thread_mapping(mapping: mirror.SaveThreadMapping) -> Response:
    await mirror.save_thread_mapping(mapping)
    return Response(status_code=204)


@router.post("/thread-mapping/lookup")
async def lookup_thread_mapping(key: mirror.ThreadMappingKey) -> mirror.MirrorThreadMapping:
    mapping = await mirror.get_thread_mapping(key)
    if mapping is None:
        raise HTTPException(status_code=404, detail="Thread mapping not found")
    return mapping
