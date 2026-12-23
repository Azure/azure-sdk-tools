"""User identity helpers."""

from __future__ import annotations

import hashlib


def hash_user_id(user_id: str) -> str:
    """Derive a stable participant ID for persistent storage."""
    return "sha256:" + hashlib.sha256(user_id.strip().encode("utf-8")).hexdigest()


def mask_display_name(name: str) -> str:
    """Keep only initials with a fixed mask, including on repeated reads."""
    return " ".join(
        f"{part[0]}**" if len(part) > 1 and part[0].isalpha() else "**"
        for part in name.split()
    )
