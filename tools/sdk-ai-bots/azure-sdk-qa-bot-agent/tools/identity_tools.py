"""Read-only account lookup using the Microsoft Open Source portal API."""

from __future__ import annotations

import asyncio
import logging
from html import escape
from typing import Annotated
from urllib.parse import quote
from uuid import UUID

import httpx
from azure.core.exceptions import ClientAuthenticationError

from models.identity import (
    MicrosoftIdentifierKind,
    ResolvedGitHubUser,
    ResolvedMicrosoftUser,
    ResolveGitHubUsersResult,
    ResolveMicrosoftUsersResult,
    TeamsUser,
    normalize_github_username,
    normalize_microsoft_identifier,
)
from tools import tool
from utils.azure_credential import get_credential

logger = logging.getLogger(__name__)

_PORTAL_SCOPE = "api://2efaf292-00a0-426c-ba7d-f5d2b214b8fc/.default"
_PORTAL_TIMEOUT_SECONDS = 8
_LINKS_BASE_URL = "https://repos.opensource.microsoft.com/api/people/links"
_LINKS_URL = f"{_LINKS_BASE_URL}/github"
_AAD_LINKS_URL = f"{_LINKS_BASE_URL}/aad"
_PORTAL_AUTH_ERROR = "Unable to authenticate to the Microsoft Open Source portal."
_PORTAL_UNREACHABLE_ERROR = (
    "Microsoft account lookup failed because the portal could not be reached."
)
_PORTAL_INVALID_MAPPING_ERROR = (
    "The portal returned an invalid Microsoft account mapping."
)


def _portal_headers(token: str) -> dict[str, str]:
    return {
        "Authorization": f"Bearer {token}",
        "Accept": "application/json",
        "api-version": "2019-10-01",
    }


def _http_status_error_message(exc: httpx.HTTPStatusError) -> str:
    status = exc.response.status_code
    error = f"Microsoft account lookup failed (HTTP {status})."
    if status in {401, 403}:
        error += " The calling Entra identity needs portal access with the links scope."
    return error


class IdentityTools:
    async def resolve_github_users(
        self,
        *,
        usernames: list[str],
    ) -> ResolveGitHubUsersResult:
        """Resolve verified Microsoft account details for backend answer rendering."""
        if not 1 <= len(usernames) <= 10:
            raise ValueError("Provide between one and ten GitHub usernames.")
        logins = list(dict.fromkeys(normalize_github_username(name) for name in usernames))

        try:
            token = await get_credential().get_token(_PORTAL_SCOPE)
        except ClientAuthenticationError:
            logger.warning("Microsoft account lookup could not acquire a portal token")
            return ResolveGitHubUsersResult(errors={
                login: _PORTAL_AUTH_ERROR
                for login in logins
            })

        async with httpx.AsyncClient(
            timeout=_PORTAL_TIMEOUT_SECONDS,
            follow_redirects=False,
            headers=_portal_headers(token.token),
        ) as client:
            results = await asyncio.gather(*(
                self._lookup(client, login) for login in logins
            ))
        resolved = ResolveGitHubUsersResult()
        for login, result in zip(logins, results):
            if isinstance(result, str):
                resolved.errors[login] = result
            else:
                resolved.users[login] = result
        return resolved

    @tool
    async def resolve_microsoft_users(
        self,
        *,
        identifiers: Annotated[
            list[str],
            "1 to 10 Microsoft identifiers: Entra AAD object IDs, UPN/email addresses "
            "(including <at>upn</at> from bot replies), or Microsoft aliases. "
            "For Teams transcripts, use only explicit UPNs or Microsoft aliases from the "
            "message body. Do not use the sender_id or sender_name fields returned by "
            "fetch_conversation, or display-name mentions such as <at id=\"...\">Display Name</at>. "
            "Any invalid identifier fails the batch.",
        ],
    ) -> ResolveMicrosoftUsersResult:
        """Resolve verified GitHub usernames linked to Microsoft accounts."""
        if not 1 <= len(identifiers) <= 10:
            raise ValueError("Provide between one and ten Microsoft identifiers.")
        normalized = list(
            dict.fromkeys(normalize_microsoft_identifier(item) for item in identifiers)
        )

        try:
            token = await get_credential().get_token(_PORTAL_SCOPE)
        except ClientAuthenticationError:
            logger.warning("Microsoft account lookup could not acquire a portal token")
            return ResolveMicrosoftUsersResult(errors={
                value: _PORTAL_AUTH_ERROR
                for _, value in normalized
            })

        async with httpx.AsyncClient(
            timeout=_PORTAL_TIMEOUT_SECONDS,
            follow_redirects=False,
            headers=_portal_headers(token.token),
        ) as client:
            results = await asyncio.gather(*(
                self._lookup_microsoft(client, kind, value)
                for kind, value in normalized
            ))
        resolved = ResolveMicrosoftUsersResult()
        for (_, value), result in zip(normalized, results):
            if isinstance(result, str):
                resolved.errors[value] = result
            else:
                resolved.users[value] = result
        return resolved

    @staticmethod
    async def _lookup(
        client: httpx.AsyncClient, login: str
    ) -> ResolvedGitHubUser | str:
        try:
            response = await client.get(
                f"{_LINKS_URL}/{login}", params={"showOrganizations": "false"}
            )
            if response.status_code == 404:
                return "No linked Microsoft account was found."
            response.raise_for_status()
            payload = response.json()
            if not isinstance(payload, dict):
                raise ValueError("Expected a link object.")
            github = payload.get("github")
            if not isinstance(github, dict) or str(github.get("login", "")).lower() != login:
                raise ValueError("The returned GitHub account does not match the request.")
            if payload.get("isServiceAccount") is True:
                return "This GitHub account is a service account, not a person."
            aad = payload.get("aad")
            if not isinstance(aad, dict):
                raise ValueError("No linked Microsoft identity.")
            user = TeamsUser.model_validate({
                "name": aad.get("preferredName"),
                "id": aad.get("id"),
            })
            user.id = str(UUID(user.id.strip()))
            user.name = user.name.strip()
            if not user.name:
                raise ValueError("No Microsoft display name.")
            upn = aad.get("userPrincipalName")
            if not isinstance(upn, str) or not upn.strip():
                raise ValueError("No Microsoft user principal name.")
            return ResolvedGitHubUser(
                text=f"<at>{escape(upn.strip(), quote=False)}</at>",
                mentioned=user,
                plain_text=f"{user.name} ({upn.strip()})",
            )
        except httpx.HTTPStatusError as exc:
            error = _http_status_error_message(exc)
        except httpx.RequestError:
            error = _PORTAL_UNREACHABLE_ERROR
        except ValueError:
            error = _PORTAL_INVALID_MAPPING_ERROR

        logger.warning("%s", error)
        return error

    @staticmethod
    async def _fetch_aad_links(
        client: httpx.AsyncClient,
        kind: MicrosoftIdentifierKind,
        value: str,
    ) -> list[dict] | None:
        encoded = quote(value, safe="")
        if kind == "aad_id":
            urls = [f"{_AAD_LINKS_URL}/{encoded}"]
        elif kind == "upn":
            urls = [
                f"{_AAD_LINKS_URL}/userPrincipalName/{encoded}",
                f"{_AAD_LINKS_URL}/mail/{encoded}",
            ]
        else:
            urls = [f"{_AAD_LINKS_URL}/mailNickname/{encoded}"]

        for url in urls:
            response = await client.get(url, params={"showOrganizations": "false"})
            if response.status_code == 404:
                continue
            response.raise_for_status()
            payload = response.json()
            if not isinstance(payload, list):
                raise ValueError("Expected a list of link objects.")
            if payload:
                return payload
        return None

    @classmethod
    async def _lookup_microsoft(
        cls,
        client: httpx.AsyncClient,
        kind: MicrosoftIdentifierKind,
        value: str,
    ) -> ResolvedMicrosoftUser | str:
        try:
            entries = await cls._fetch_aad_links(client, kind, value)
            if not entries:
                return "No linked GitHub account was found."

            seen_service_account = False
            github_usernames: list[str] = []
            seen_logins: set[str] = set()
            aad_id: str | None = None
            name: str | None = None
            upn: str | None = None
            alias: str | None = None

            for entry in entries:
                if not isinstance(entry, dict):
                    raise ValueError("Expected each link item to be an object.")
                if entry.get("isServiceAccount") is True:
                    seen_service_account = True
                    continue
                github = entry.get("github")
                if not isinstance(github, dict):
                    raise ValueError("Missing GitHub link details.")
                raw_login = github.get("login")
                if not isinstance(raw_login, str):
                    raise ValueError("Missing GitHub login.")
                normalized_login = normalize_github_username(raw_login)
                aad = entry.get("aad")
                if not isinstance(aad, dict):
                    raise ValueError("Missing Microsoft identity details.")
                raw_aad_id = aad.get("id")
                if not isinstance(raw_aad_id, str):
                    raise ValueError("Missing Microsoft AAD id.")
                entry_aad_id = str(UUID(raw_aad_id.strip()))
                if kind == "aad_id" and entry_aad_id != value:
                    raise ValueError("Returned AAD id does not match request.")
                if aad_id is not None and entry_aad_id != aad_id:
                    raise ValueError("Returned links refer to different AAD accounts.")
                raw_name = aad.get("preferredName")
                if not isinstance(raw_name, str) or not raw_name.strip():
                    raise ValueError("No Microsoft display name.")
                raw_upn = aad.get("userPrincipalName")
                if not isinstance(raw_upn, str) or not raw_upn.strip():
                    raise ValueError("No Microsoft user principal name.")
                raw_alias = aad.get("alias")
                entry_alias = (
                    raw_alias.strip()
                    if isinstance(raw_alias, str) and raw_alias.strip()
                    else None
                )

                aad_id = entry_aad_id
                name = raw_name.strip()
                upn = raw_upn.strip()
                alias = alias or entry_alias
                if normalized_login not in seen_logins:
                    seen_logins.add(normalized_login)
                    github_usernames.append(raw_login.strip())

            if not github_usernames:
                if seen_service_account:
                    return "This Microsoft account is linked only to a service account, not a person."
                return "No linked GitHub account was found."

            assert aad_id is not None and name is not None and upn is not None
            return ResolvedMicrosoftUser(
                github_usernames=github_usernames,
                aad_id=aad_id,
                name=name,
                upn=upn,
                alias=alias,
            )
        except httpx.HTTPStatusError as exc:
            error = _http_status_error_message(exc)
        except httpx.RequestError:
            error = _PORTAL_UNREACHABLE_ERROR
        except ValueError:
            error = _PORTAL_INVALID_MAPPING_ERROR

        logger.warning("%s", error)
        return error
