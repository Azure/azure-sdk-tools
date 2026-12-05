"""Runtime environment hygiene and static GitHub token policy.

Provides defense-in-depth scrubbing of retired or disallowed ambient secrets
(such as any legacy ``SSH_PRIVATE_KEY`` App Service setting or disallowed
static ``GITHUB_TOKEN``) from backend server and WebJob process environments,
and defines the single source of truth for static ``GITHUB_TOKEN`` eligibility.
"""

from __future__ import annotations

from collections.abc import Mapping, MutableMapping
import logging
import os

_logger = logging.getLogger(__name__)

# Secrets that must never remain in backend/WebJob process environments
# (defense in depth alongside removal of SSH_PRIVATE_KEY provisioning).
_PROHIBITED_SERVER_ENV_VARS: tuple[str, ...] = ("SSH_PRIVATE_KEY",)

_GITHUB_TOKEN_ENV = "GITHUB_TOKEN"
_GITHUB_ALLOW_STATIC_TOKEN_ENV = "GITHUB_ALLOW_STATIC_TOKEN"
_RUNTIME_ENV_KEYS: tuple[str, ...] = ("ENVIRONMENT", "BOT_ENV")
_PRODUCTION_ENV_NAMES = frozenset({"prod", "production"})
_EXPLICIT_NON_PROD_ENV_NAMES = frozenset({"dev", "development", "local", "test"})
_TRUTHY_VALUES = frozenset({"1", "true", "yes", "on"})
_HOSTED_RUNTIME_ENV_VARS: tuple[str, ...] = (
    "WEBSITE_SITE_NAME",
    "FOUNDRY_AGENT_NAME",
    "AGENT_SERVER_PORT",
)


def _runtime_env_values(env: Mapping[str, str]) -> list[str]:
    return [
        value
        for key in _RUNTIME_ENV_KEYS
        if (value := (env.get(key) or "").strip().lower())
    ]


def is_static_github_token_allowed(env: Mapping[str, str] | None = None) -> bool:
    """Return True only when static ``GITHUB_TOKEN`` fallback is permitted.

    Static ``GITHUB_TOKEN`` is never allowed in production environments. In
    hosted App Service or Foundry runtimes it is rejected unless
    ``GITHUB_ALLOW_STATIC_TOKEN`` is explicitly opted in AND an explicit
    non-production ``ENVIRONMENT`` / ``BOT_ENV`` is set (so hosted production
    containers with an unset environment never honor the debug opt-in). Local
    development retains ``GITHUB_TOKEN`` support.
    """
    source = os.environ if env is None else env
    env_values = _runtime_env_values(source)
    if any(value in _PRODUCTION_ENV_NAMES for value in env_values):
        return False
    if any((source.get(var) or "").strip() for var in _HOSTED_RUNTIME_ENV_VARS):
        opt_in = (source.get(_GITHUB_ALLOW_STATIC_TOKEN_ENV) or "").strip().lower()
        explicit_non_prod = bool(env_values) and all(
            value in _EXPLICIT_NON_PROD_ENV_NAMES for value in env_values
        )
        return opt_in in _TRUTHY_VALUES and explicit_non_prod
    return True


def scrub_prohibited_runtime_env(
    env: MutableMapping[str, str] | None = None,
) -> list[str]:
    """Remove prohibited ambient secret variables from *env* (default ``os.environ``).

    Preserves ``GITHUB_TOKEN`` when explicitly permitted by
    :func:`is_static_github_token_allowed`. Returns the list of removed
    variable names.
    """
    target = os.environ if env is None else env
    removed: list[str] = []

    keys_to_scrub = list(_PROHIBITED_SERVER_ENV_VARS)
    if not is_static_github_token_allowed(target):
        keys_to_scrub.append(_GITHUB_TOKEN_ENV)

    for key in keys_to_scrub:
        if key in target:
            target.pop(key, None)
            removed.append(key)

    if removed:
        _logger.info(
            "Scrubbed prohibited ambient secret(s) from server environment: %s",
            ", ".join(removed),
        )
    return removed
