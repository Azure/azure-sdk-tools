"""Verified GitHub-to-Microsoft account mappings."""

from __future__ import annotations

import html
import re
from typing import Annotated, Literal
from uuid import UUID

from pydantic import AfterValidator, BaseModel, ConfigDict, Field

_LOGIN_RE = re.compile(r"[A-Za-z0-9]+(?:-[A-Za-z0-9]+)*")
_AT_TAG_RE = re.compile(r"^<at>(.*)</at>$", re.IGNORECASE | re.DOTALL)
_UPN_RE = re.compile(r"^[A-Za-z0-9._%+'&-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}$")
_ALIAS_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")

MicrosoftIdentifierKind = Literal["aad_id", "upn", "alias"]


def normalize_github_username(value: str) -> str:
    login = value.strip().removeprefix("@").lower()
    if len(login) > 39 or not _LOGIN_RE.fullmatch(login):
        raise ValueError("Each username must be a valid individual GitHub login.")
    return login


def normalize_microsoft_identifier(
    value: str,
) -> tuple[MicrosoftIdentifierKind, str]:
    """Normalize a Teams/Entra identifier into ``(kind, normalized_value)``.

    Accepts Entra AAD object IDs (GUIDs), Microsoft UPN/email addresses
    (including ``<at>upn</at>`` mention markup), or Microsoft aliases.
    """
    cleaned = value.strip()
    match = _AT_TAG_RE.fullmatch(cleaned)
    if match:
        cleaned = html.unescape(match.group(1)).strip()
    cleaned = cleaned.removeprefix("@").strip()
    if not cleaned:
        raise ValueError(
            "Each identifier must be an Entra AAD object ID, UPN/email, or Microsoft alias."
        )

    try:
        return "aad_id", str(UUID(cleaned))
    except ValueError:
        pass

    if "@" in cleaned:
        if len(cleaned) <= 254 and ".." not in cleaned and _UPN_RE.fullmatch(cleaned):
            return "upn", cleaned.lower()
        raise ValueError(
            "Each identifier must be an Entra AAD object ID, UPN/email, or Microsoft alias."
        )

    if ".." not in cleaned and _ALIAS_RE.fullmatch(cleaned):
        return "alias", cleaned.lower()

    raise ValueError(
        "Each identifier must be an Entra AAD object ID, UPN/email, or Microsoft alias."
    )


GitHubUsername = Annotated[str, AfterValidator(normalize_github_username)]


class TeamsUser(BaseModel):
    id: str
    name: str


class TeamsMention(BaseModel):
    text: str
    mentioned: TeamsUser


class ResolvedGitHubUser(TeamsMention):
    plain_text: str


class ResolveGitHubUsersResult(BaseModel):
    model_config = ConfigDict(extra="forbid")

    users: dict[str, ResolvedGitHubUser] = Field(default_factory=dict)
    errors: dict[str, str] = Field(default_factory=dict)


class ResolvedMicrosoftUser(BaseModel):
    model_config = ConfigDict(extra="forbid")

    github_usernames: list[str]
    aad_id: str
    name: str
    upn: str
    alias: str | None = None


class ResolveMicrosoftUsersResult(BaseModel):
    model_config = ConfigDict(extra="forbid")

    users: dict[str, ResolvedMicrosoftUser] = Field(default_factory=dict)
    errors: dict[str, str] = Field(default_factory=dict)
