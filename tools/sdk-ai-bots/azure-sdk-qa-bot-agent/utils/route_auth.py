"""Route-level caller authorization for the backend FastAPI server.

Azure App Service EasyAuth validates Entra ID bearer tokens and browser
sessions before forwarding requests to ``server.py``, populating the
``x-ms-client-principal`` header with the base64-encoded JSON principal.

This module enforces application-level caller separation per route:
- Service routes (``/agent/*``, ``/completion``, ``/feedback``,
  ``/conversation/save``, ``/message/intention``, ``/activity/convert``,
  ``/knowledge/retrieve``, ``/config/channel``) accept only allowlisted
  non-interactive service identities (Teams Bot Frontend UAMI, Mirroring
  Logic App UAMI, evaluation/feedback service principals).
- Read-only dashboard routes (``/dashboard/*``, ``/api/dashboard/*``) accept
  authenticated Microsoft users (or allowlisted dashboard roles/groups) and
  never grant access to backend service routes.
"""

from __future__ import annotations

import base64
import binascii
import json
import logging
import os
from dataclasses import dataclass

from fastapi import HTTPException, Request

import config.app_config as app_config

logger = logging.getLogger(__name__)

_APP_ID_CLAIM_TYPES = ("appid", "azp")
_OBJECT_ID_CLAIM_TYPES = (
    "oid",
    "http://schemas.microsoft.com/identity/claims/objectidentifier",
)
_ROLE_CLAIM_TYPES = (
    "roles",
    "http://schemas.microsoft.com/ws/2008/06/identity/claims/role",
)
_GROUP_CLAIM_TYPES = ("groups",)
_SCOPE_CLAIM_TYPES = (
    "scp",
    "http://schemas.microsoft.com/identity/claims/scope",
)
_USER_IDENTITY_CLAIM_TYPES = (
    "upn",
    "preferred_username",
    "name",
    "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/upn",
    "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name",
    "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress",
)

_TRUTHY_VALUES = frozenset({"1", "true", "yes", "on"})

_AUTH_ENFORCE_ROUTE_AUTH_KEY = "AUTH_ENFORCE_ROUTE_AUTH"
_ALLOWED_SERVICE_CALLER_APP_IDS_KEY = "ALLOWED_SERVICE_CALLER_APP_IDS"
_ALLOWED_SERVICE_CALLER_OBJECT_IDS_KEY = "ALLOWED_SERVICE_CALLER_OBJECT_IDS"
_ALLOWED_SERVICE_CALLER_ROLES_KEY = "ALLOWED_SERVICE_CALLER_ROLES"
_ALLOWED_DASHBOARD_ROLES_KEY = "ALLOWED_DASHBOARD_ROLES"
_ALLOWED_DASHBOARD_GROUPS_KEY = "ALLOWED_DASHBOARD_GROUPS"
_ALL_AUTH_ALLOWLIST_KEYS = (
    _ALLOWED_SERVICE_CALLER_APP_IDS_KEY,
    _ALLOWED_SERVICE_CALLER_OBJECT_IDS_KEY,
    _ALLOWED_SERVICE_CALLER_ROLES_KEY,
    _ALLOWED_DASHBOARD_ROLES_KEY,
    _ALLOWED_DASHBOARD_GROUPS_KEY,
)


@dataclass(frozen=True)
class CallerPrincipal:
    """Parsed EasyAuth caller claims relevant to authorization decisions."""

    app_id: str | None
    object_id: str | None
    roles: frozenset[str]
    groups: frozenset[str]
    id_type: str | None
    is_app_only: bool
    is_user: bool


def _read_setting(key: str) -> str:
    """Read a setting from App Configuration with environment fallback."""
    value = app_config.get(key, "")
    if value:
        return value.strip()
    return os.environ.get(key, "").strip()


def _parse_csv_set(raw: str, *, case_sensitive: bool = False) -> frozenset[str]:
    items = [item.strip() for item in raw.split(",") if item.strip()]
    if not case_sensitive:
        return frozenset(item.lower() for item in items)
    return frozenset(items)


def _is_hosted_app_service() -> bool:
    return bool(os.environ.get("WEBSITE_SITE_NAME", "").strip())


def _is_enforcement_active(has_principal_header: bool) -> bool:
    """Return True when route authorization must be enforced for this request.

    Enforcement is always active when:
    - Running on Azure App Service (``WEBSITE_SITE_NAME`` is set), OR
    - ``AUTH_ENFORCE_ROUTE_AUTH`` is enabled, OR
    - Any service caller allowlist is configured, OR
    - The request includes an EasyAuth ``x-ms-client-principal`` header.

    Local development without EasyAuth and without configured allowlists
    continues to work without breaking local runs or unit tests.
    """
    if _is_hosted_app_service():
        return True
    if _read_setting(_AUTH_ENFORCE_ROUTE_AUTH_KEY).lower() in _TRUTHY_VALUES:
        return True
    if has_principal_header:
        return True
    return any(_read_setting(key) for key in _ALL_AUTH_ALLOWLIST_KEYS)


def parse_easyauth_principal(client_principal: str | None) -> CallerPrincipal | None:
    """Decode and parse Azure App Service EasyAuth ``x-ms-client-principal``.

    Returns ``None`` when the header is absent, empty, or malformed.
    """
    if not client_principal:
        return None

    try:
        padding = "=" * (-len(client_principal) % 4)
        payload = json.loads(
            base64.b64decode(client_principal + padding, validate=True)
        )
        if not isinstance(payload, dict):
            return None
        claims = payload.get("claims", [])
        if not isinstance(claims, list):
            return None
    except (binascii.Error, json.JSONDecodeError, UnicodeDecodeError, ValueError):
        return None

    claims_by_type: dict[str, list[str]] = {}
    for entry in claims:
        if not isinstance(entry, dict):
            continue
        claim_type = entry.get("typ")
        claim_value = entry.get("val")
        if isinstance(claim_type, str) and isinstance(claim_value, str):
            val = claim_value.strip()
            if val:
                claims_by_type.setdefault(claim_type, []).append(val)

    def _first(claim_types: tuple[str, ...]) -> str | None:
        for claim_type in claim_types:
            values = claims_by_type.get(claim_type)
            if values:
                return values[0]
        return None

    def _all(claim_types: tuple[str, ...]) -> frozenset[str]:
        collected: set[str] = set()
        for claim_type in claim_types:
            collected.update(claims_by_type.get(claim_type, ()))
        return frozenset(collected)

    id_type_raw = _first(("idtyp",))
    id_type = id_type_raw.lower() if id_type_raw else None
    has_scope = bool(_all(_SCOPE_CLAIM_TYPES))
    has_user_claim = bool(_all(_USER_IDENTITY_CLAIM_TYPES))

    # Require affirmative app-only evidence (idtyp=app with no delegated scope
    # or user identity claims) so browser ID tokens missing optional claims can
    # never be misclassified as service callers.
    is_app_only = id_type == "app" and not has_scope and not has_user_claim
    is_user = id_type != "app" and (
        id_type == "user" or has_scope or has_user_claim
    )

    return CallerPrincipal(
        app_id=_first(_APP_ID_CLAIM_TYPES),
        object_id=_first(_OBJECT_ID_CLAIM_TYPES),
        roles=_all(_ROLE_CLAIM_TYPES),
        groups=_all(_GROUP_CLAIM_TYPES),
        id_type=id_type,
        is_app_only=is_app_only,
        is_user=is_user,
    )


def _is_authorized_service_caller(principal: CallerPrincipal) -> bool:
    """Return True if *principal* is an allowlisted app-only service caller."""
    allowed_app_ids = _parse_csv_set(_read_setting(_ALLOWED_SERVICE_CALLER_APP_IDS_KEY))
    allowed_object_ids = _parse_csv_set(
        _read_setting(_ALLOWED_SERVICE_CALLER_OBJECT_IDS_KEY)
    )
    allowed_roles = _parse_csv_set(
        _read_setting(_ALLOWED_SERVICE_CALLER_ROLES_KEY), case_sensitive=True
    )

    if not (allowed_app_ids or allowed_object_ids or allowed_roles):
        logger.error(
            "Service route authorization denied: no service caller allowlist is "
            "configured (set ALLOWED_SERVICE_CALLER_APP_IDS, "
            "ALLOWED_SERVICE_CALLER_OBJECT_IDS, or ALLOWED_SERVICE_CALLER_ROLES)."
        )
        return False

    if not principal.is_app_only:
        return False

    if principal.roles and allowed_roles and (principal.roles & allowed_roles):
        return True
    if principal.object_id and principal.object_id.lower() in allowed_object_ids:
        return True
    if principal.app_id and principal.app_id.lower() in allowed_app_ids:
        return True
    return False


async def require_service_caller(request: Request) -> CallerPrincipal | None:
    """FastAPI dependency restricting backend service routes to allowlisted services."""
    raw_header = request.headers.get("x-ms-client-principal")
    if not _is_enforcement_active(has_principal_header=raw_header is not None):
        return None

    if not raw_header:
        logger.warning(
            "Unauthorized request to service route %s %s: missing EasyAuth principal",
            request.method,
            request.url.path,
        )
        raise HTTPException(
            status_code=401,
            detail="Authentication required for backend service endpoint.",
        )

    principal = parse_easyauth_principal(raw_header)
    if principal is None:
        logger.warning(
            "Forbidden request to service route %s %s: invalid EasyAuth principal",
            request.method,
            request.url.path,
        )
        raise HTTPException(
            status_code=403,
            detail="Caller identity could not be verified.",
        )

    if not _is_authorized_service_caller(principal):
        logger.warning(
            "Forbidden request to service route %s %s: app_id=%s oid=%s "
            "id_type=%s is_app_only=%s",
            request.method,
            request.url.path,
            principal.app_id,
            principal.object_id,
            principal.id_type,
            principal.is_app_only,
        )
        raise HTTPException(
            status_code=403,
            detail="Caller is not authorized to invoke this backend service endpoint.",
        )

    return principal


async def require_dashboard_caller(request: Request) -> CallerPrincipal | None:
    """FastAPI dependency governing read-only dashboard routes."""
    raw_header = request.headers.get("x-ms-client-principal")
    enforce_dashboard = (
        _is_hosted_app_service()
        or _read_setting(_AUTH_ENFORCE_ROUTE_AUTH_KEY).lower() in _TRUTHY_VALUES
        or bool(_read_setting(_ALLOWED_DASHBOARD_ROLES_KEY))
        or bool(_read_setting(_ALLOWED_DASHBOARD_GROUPS_KEY))
    )
    if not enforce_dashboard and raw_header is None:
        return None

    if not raw_header:
        raise HTTPException(
            status_code=401,
            detail="Authentication required for dashboard endpoint.",
        )

    principal = parse_easyauth_principal(raw_header)
    if principal is None:
        raise HTTPException(
            status_code=403,
            detail="Caller identity could not be verified.",
        )

    if not principal.is_user:
        logger.warning(
            "Forbidden request to dashboard route %s %s: non-user principal "
            "app_id=%s oid=%s id_type=%s",
            request.method,
            request.url.path,
            principal.app_id,
            principal.object_id,
            principal.id_type,
        )
        raise HTTPException(
            status_code=403,
            detail="Dashboard access requires a verified user identity.",
        )

    allowed_roles = _parse_csv_set(
        _read_setting(_ALLOWED_DASHBOARD_ROLES_KEY), case_sensitive=True
    )
    allowed_groups = _parse_csv_set(_read_setting(_ALLOWED_DASHBOARD_GROUPS_KEY))
    if allowed_roles or allowed_groups:
        role_ok = bool(allowed_roles and (principal.roles & allowed_roles))
        group_ok = bool(
            allowed_groups
            and any(group.lower() in allowed_groups for group in principal.groups)
        )
        if not (role_ok or group_ok):
            logger.warning(
                "Forbidden request to dashboard route %s %s: oid=%s",
                request.method,
                request.url.path,
                principal.object_id,
            )
            raise HTTPException(
                status_code=403,
                detail="Caller is not authorized to view the dashboard.",
            )

    return principal
