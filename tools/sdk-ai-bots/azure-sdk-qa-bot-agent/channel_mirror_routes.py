"""Internal endpoints called by the Teams channel mirror workflows."""

import base64
import binascii
import json
from uuid import UUID

from fastapi import APIRouter, HTTPException, Request, Response

from config import app_config
from services import channel_mirror_service as mirror


router = APIRouter(prefix="/channel-mirror")


def _can_write_mapping(client_principal: str | None) -> bool:
    allowed = app_config.get("MIRROR_MAPPING_WRITER_OBJECT_IDS", "")
    if not allowed or not client_principal:
        return False
    try:
        allowed_ids = {UUID(value.strip()) for value in allowed.split(",") if value.strip()}
        principal = json.loads(base64.b64decode(client_principal, validate=True))
        if not isinstance(principal, dict) or principal.get("auth_typ") != "aad":
            return False
        claims = principal.get("claims")
        if not isinstance(claims, list):
            return False
        id_claims = [
            claim
            for claim in claims
            if isinstance(claim, dict)
            and claim.get("typ") in ("oid", "http://schemas.microsoft.com/identity/claims/objectidentifier")
        ]
        if any(not isinstance(claim.get("val"), str) for claim in id_claims):
            return False
        object_ids = {
            UUID(claim["val"])
            for claim in id_claims
        }
        return len(object_ids) == 1 and object_ids.issubset(allowed_ids)
    except (binascii.Error, ValueError, TypeError, KeyError, UnicodeDecodeError):
        return False


@router.get("/targets")
async def get_targets(source_channel_id: mirror.TeamsId) -> list[mirror.MirrorTarget]:
    return await mirror.get_mirror_targets(source_channel_id)


@router.put("/thread-mapping", status_code=204)
async def put_thread_mapping(mapping: mirror.SaveThreadMapping, request: Request) -> Response:
    if not _can_write_mapping(request.headers.get("x-ms-client-principal")):
        raise HTTPException(status_code=403, detail="Not authorized to write thread mappings")
    await mirror.save_thread_mapping(mapping)
    return Response(status_code=204)


@router.post("/thread-mapping/lookup")
async def lookup_thread_mapping(key: mirror.ThreadMappingKey) -> mirror.MirrorThreadMapping:
    mapping = await mirror.get_thread_mapping(key)
    if mapping is None:
        raise HTTPException(status_code=404, detail="Thread mapping not found")
    return mapping
