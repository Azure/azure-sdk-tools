"""Knowledge retrieval service for the Azure SDK QA Bot."""

from __future__ import annotations

import logging
from models.knowledge_retrieve import KnowledgeRetrieveResponse, KnowledgeRetrieveRequest
from tools.knowledge_tools import KnowledgeTools
from utils.logging_metadata import safe_exception_metadata

logger = logging.getLogger(__name__)


class KnowledgeService:
    """Service for retrieving knowledge via the search_knowledge_base tool."""

    def __init__(self) -> None:
        """Initialize the knowledge service with the KnowledgeTools instance."""
        self._knowledge_tools = KnowledgeTools()

    async def retrieve(self, req: KnowledgeRetrieveRequest) -> KnowledgeRetrieveResponse:
        """Retrieve knowledge for a chat request.
        
        Calls search_knowledge_base with queries derived from the user message
        and returns structured knowledge.
        
        Args:
            req: KnowledgeRetrieveRequest containing the user message and tenant context
            
        Returns:
            KnowledgeRetrieveResponse with search results and references
        """
        # Extract search query from the user message
        user_message = req.query.strip()
        
        # Build primary queries for search
        # First query: use the full message as problem-phrased query
        queries = [user_message]
        
        logger.info(
            "Calling search_knowledge_base: tenant=%s",
            req.tenant_id.value
        )
        
        operation = "search_knowledge_base"
        try:
            # Call the search_knowledge_base tool
            search_result = await self._knowledge_tools.search_knowledge_base(
                queries=queries,
                tenant_id=req.tenant_id.value,
                sources=req.sources,  # Use default tenant-configured sources
                service_type=req.service_type,  # No explicit service type filtering
                search_mode=req.search_mode or "quick",  # Default to quick search
            )
            
            logger.info(
                "search_knowledge_base returned %d results",
                len(search_result.results) if search_result.results else 0,
            )

            if req.with_wiki_search:
                operation = "wiki_search"
                wiki_search_result = await self._knowledge_tools.wiki_search(
                    queries=queries,
                    tenant_id=req.tenant_id.value,
                    sources=req.sources,
                    search_mode=req.search_mode or "quick",
                )
                if wiki_search_result.results:
                    search_result.results.extend(wiki_search_result.results)

            has_result = True if len(search_result.results) else False
            return KnowledgeRetrieveResponse(has_result=has_result, knowledge_list=search_result.results)
            
        except Exception as e:
            metadata = safe_exception_metadata(e)
            logger.error(
                "Knowledge retrieval failed: operation=%s, tenant=%s, "
                "error_type=%s, status_code=%s, error_code=%s",
                operation,
                req.tenant_id.value,
                metadata["error_type"],
                metadata["status_code"],
                metadata["error_code"],
            )
            raise
