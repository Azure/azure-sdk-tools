"""User identity helpers."""

from __future__ import annotations

import hashlib


def hash_user_id(user_id: str) -> str:
    """Derive a stable participant ID for persistent storage."""
    return "sha256:" + hashlib.sha256(user_id.strip().encode("utf-8")).hexdigest()
