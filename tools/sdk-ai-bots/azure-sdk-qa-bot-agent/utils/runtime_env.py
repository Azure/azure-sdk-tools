"""Runtime environment hygiene for the backend server process.

Removes secrets that belong exclusively to sibling jobs (such as the
Knowledge Sync WebJob's ``SSH_PRIVATE_KEY``) from the backend web server's
process environment so neither ``server.py`` nor any child process it spawns
can read them.
"""

from __future__ import annotations

import logging
import os

_logger = logging.getLogger(__name__)

# Secrets that must never remain in server.py's process environment.
_PROHIBITED_SERVER_ENV_VARS: tuple[str, ...] = ("SSH_PRIVATE_KEY",)

# Secrets additionally scrubbed when running on Azure App Service.
_PROHIBITED_HOSTED_SERVER_ENV_VARS: tuple[str, ...] = ("GITHUB_TOKEN",)


def scrub_prohibited_runtime_env(env: dict[str, str] | None = None) -> list[str]:
    """Remove prohibited ambient secret variables from *env* (default ``os.environ``).

    Returns the list of removed variable names.
    """
    target = os.environ if env is None else env
    removed: list[str] = []

    keys_to_scrub = list(_PROHIBITED_SERVER_ENV_VARS)
    if (target.get("WEBSITE_SITE_NAME") or "").strip():
        keys_to_scrub.extend(_PROHIBITED_HOSTED_SERVER_ENV_VARS)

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
