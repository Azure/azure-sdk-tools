"""Failure-isolated cleanup for process-owned async clients."""

import logging
from collections.abc import Awaitable, Callable

logger = logging.getLogger(__name__)

AsyncCloser = Callable[[], Awaitable[None]]


async def close_resources(*closers: AsyncCloser) -> None:
    """Attempt every closer, logging failures without masking the original exit."""
    for closer in closers:
        try:
            await closer()
        except Exception:
            logger.exception(
                "Shutdown cleanup failed: %s",
                getattr(closer, "__qualname__", type(closer).__name__),
            )


async def shutdown_clients(*owned_closers: AsyncCloser) -> None:
    """Drain tasks, close owned and shared clients, then close credentials."""
    from tools.github_mcp_tools import close_github_mcp_clients
    from utils.azure_ai_foundry import close_clients
    from utils.azure_ai_search import close_search_client
    from utils.azure_cosmosdb import close_cosmos_client
    from utils.azure_credential import close_credential
    from utils.azure_keyvault import close_keyvault_client
    from utils.azure_monitor import close_logs_client
    from utils.azure_storage import close_storage_client
    from utils.background_tasks import BackgroundTaskTracker
    from utils.teams_image import close_bot_credential

    await close_resources(
        BackgroundTaskTracker.instance().shutdown,
        *owned_closers,
        close_github_mcp_clients,
        close_clients,
        close_cosmos_client,
        close_storage_client,
        close_search_client,
        close_keyvault_client,
        close_logs_client,
        close_bot_credential,
        close_credential,
    )
