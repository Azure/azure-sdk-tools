"""Unit tests for knowledge retrieval tools."""

from __future__ import annotations

import os
import sys
from pathlib import Path
from types import SimpleNamespace
from typing import get_args, get_type_hints
from unittest.mock import AsyncMock

from azure.search.documents.indexes.models import IndexerExecutionStatus
import config.app_config as app_config
from config.tenant_config import (
    SRC_AZURE_REST_API_SPECS_DOCS,
    SRC_AZURE_SDK_FOR_NET_DOCS,
    SRC_STATIC_ARM_DOCS,
    SRC_TYPESPEC_AZURE_DOCS,
    SRC_TYPESPEC_CSHARP_EMITTER_DOCS,
    TenantID,
)
import pytest

# Ensure the project root is on sys.path so ``config``, ``tools``, etc. resolve.
_PROJECT_ROOT = str(Path(__file__).resolve().parent.parent)
if _PROJECT_ROOT not in sys.path:
    sys.path.insert(0, _PROJECT_ROOT)

import tools.knowledge_tools as knowledge_tools_module
from models.knowledge import KnowledgeChunk
from tools.knowledge_tools import KnowledgeTools
import utils.azure_ai_search as azure_ai_search_module
from utils.azure_ai_search import SearchClient, _raw_chunk_filter
from utils.azure_storage import BlobContent
from utils.knowledge_config import KbIssueTarget, KbTarget, _build_targets


def test_search_query_guidance_targets_current_evidence_gaps() -> None:
    annotation = get_type_hints(
        KnowledgeTools.search_knowledge_base, include_extras=True
    )["queries"]
    description = get_args(annotation)[1]

    assert "current question or evidence gap" in description
    assert "conversation and retrieved context" in description
    assert "preserving the user's goal" in description
    assert "Do not keep repeating the original request" in description
    assert "Preserve relevant wording and concrete identifiers" in description
    assert "alone as one query and search the description separately" in description
    assert "At least 1, at most 3 queries" in description


def test_raw_chunk_filter_excludes_wiki_pages() -> None:
    source_filter = "context_id eq 'static_arm_docs'"

    result = _raw_chunk_filter(source_filter)

    assert result == (
        "(context_id eq 'static_arm_docs') and "
        "(page_type eq null or page_type eq '')"
    )


def test_knowledge_chunk_accepts_null_page_type() -> None:
    chunk = KnowledgeChunk.model_validate({"page_type": None})

    assert chunk.page_type == ""


@pytest.mark.asyncio
async def test_list_knowledge_sources_includes_static_sources() -> None:
    result = await KnowledgeTools().list_knowledge_sources(
        tenant_id=TenantID.API_SPEC_REVIEW_BOT.value
    )
    source_names = {source.name for source in result.sources}

    assert SRC_AZURE_REST_API_SPECS_DOCS in source_names
    assert "azure_rest_api_specs_wiki" not in source_names
    assert SRC_STATIC_ARM_DOCS in source_names


@pytest.mark.asyncio
async def test_resolve_kb_source_allows_registered_static_source(monkeypatch) -> None:
    get_kb_targets = AsyncMock(return_value=())
    monkeypatch.setattr(knowledge_tools_module, "get_kb_targets", get_kb_targets)

    result = await KnowledgeTools().resolve_kb_source(folder=SRC_STATIC_ARM_DOCS)

    assert result.resolved is True
    assert result.owner is None
    assert result.repo is None
    assert result.path == SRC_STATIC_ARM_DOCS
    assert result.scope == SRC_STATIC_ARM_DOCS


@pytest.mark.asyncio
async def test_resolve_kb_source_rejects_unknown_source(monkeypatch) -> None:
    get_kb_targets = AsyncMock(return_value=())
    monkeypatch.setattr(knowledge_tools_module, "get_kb_targets", get_kb_targets)

    result = await KnowledgeTools().resolve_kb_source(folder="static_unknown")

    assert result.resolved is False
    assert result.reason == "folder_unmapped"


@pytest.mark.asyncio
async def test_resolve_kb_source_reports_configuration_failure(monkeypatch) -> None:
    monkeypatch.setattr(
        knowledge_tools_module,
        "get_kb_targets",
        AsyncMock(side_effect=ValueError("invalid issue tracker")),
    )

    result = await KnowledgeTools().resolve_kb_source(folder="typespec_docs")

    assert result.resolved is False
    assert result.reason == "configuration_unavailable"


@pytest.mark.asyncio
async def test_resolve_kb_source_allows_registered_static_qa_source(monkeypatch) -> None:
    get_kb_targets = AsyncMock(return_value=())
    monkeypatch.setattr(knowledge_tools_module, "get_kb_targets", get_kb_targets)

    result = await KnowledgeTools().resolve_kb_source(
        folder="static_api_spec_view_qa"
    )

    assert result.resolved is True
    assert result.path == "static_api_spec_view_qa"
    assert result.scope == "static_api_spec_view_qa"


def test_build_targets_preserves_duplicate_folder_paths() -> None:
    targets = _build_targets(
        {
            "sources": [
                {
                    "repository": {
                        "url": "https://github.com/Azure/azure-sdk-for-net.git",
                        "branch": "main",
                        "issueTracker": {
                            "provider": "github",
                            "repository": "Azure/azure-sdk-for-net",
                        },
                    },
                    "paths": [
                        {
                            "folder": "azure_sdk_for_net_docs",
                            "path": "/doc",
                            "relativeByRepoPath": True,
                        },
                        {
                            "folder": "azure_sdk_for_net_docs",
                            "path": "/sdk/resourcemanager/Azure.ResourceManager/docs",
                            "relativeByRepoPath": True,
                        },
                    ],
                }
            ]
        }
    )

    assert [target.path for target in targets["azure_sdk_for_net_docs"]] == [
        "/doc",
        "/sdk/resourcemanager/Azure.ResourceManager/docs",
    ]
    assert all(
        target.relative_by_repo_path
        for target in targets["azure_sdk_for_net_docs"]
    )
    assert all(
        target.issue_target
        == KbIssueTarget(
            provider="github",
            owner="Azure",
            repo="azure-sdk-for-net",
        )
        for target in targets["azure_sdk_for_net_docs"]
    )


def test_build_targets_maps_github_wiki_to_parent_issue_repo() -> None:
    targets = _build_targets(
        {
            "sources": [
                {
                    "repository": {
                        "url": "https://github.com/Azure/example.wiki.git",
                        "branch": "master",
                        "issueTracker": {
                            "provider": "github",
                            "repository": "Azure/example",
                        },
                    },
                    "paths": [{"folder": "example_wiki"}],
                }
            ]
        }
    )

    target = targets["example_wiki"][0]
    assert target.repo == "example.wiki"
    assert target.issue_target == KbIssueTarget(
        provider="github",
        owner="Azure",
        repo="example",
    )


def test_build_targets_maps_ado_source_and_issue_project() -> None:
    targets = _build_targets(
        {
            "sources": [
                {
                    "repository": {
                        "url": (
                            "https://azure-sdk@dev.azure.com/"
                            "azure-sdk/internal/_git/internal.wiki"
                        ),
                        "branch": "wikiMaster",
                        "issueTracker": {
                            "provider": "azure-devops",
                            "organization": "azure-sdk",
                            "project": "internal",
                            "areaPath": "internal\\qa-bot",
                        },
                    },
                    "paths": [{"folder": "internal_wiki"}],
                }
            ]
        }
    )

    target = targets["internal_wiki"][0]
    assert target.organization == "azure-sdk"
    assert target.project == "internal"
    assert target.ado_repository == "internal.wiki"
    assert target.issue_target == KbIssueTarget(
        provider="azure-devops",
        organization="azure-sdk",
        project="internal",
        area_path="internal\\qa-bot",
    )


def test_build_targets_rejects_ado_issue_tracker_without_area_path() -> None:
    with pytest.raises(ValueError, match="areaPath"):
        _build_targets(
            {
                "sources": [
                    {
                        "repository": {
                            "url": (
                                "https://dev.azure.com/"
                                "azure-sdk/internal/_git/internal.wiki"
                            ),
                            "issueTracker": {
                                "provider": "azure-devops",
                                "organization": "azure-sdk",
                                "project": "internal",
                            },
                        },
                        "paths": [{"folder": "internal_wiki"}],
                    }
                ]
            }
        )


@pytest.mark.asyncio
async def test_resolve_kb_source_uses_blob_path_for_duplicate_folder(
    monkeypatch,
) -> None:
    targets = (
        KbTarget(
            source_url="https://github.com/Azure/azure-sdk-for-net.git",
            owner="Azure",
            repo="azure-sdk-for-net",
            branch="main",
            path="/doc",
            scope="azure_sdk_for_net_docs",
            relative_by_repo_path=True,
        ),
        KbTarget(
            source_url="https://github.com/Azure/azure-sdk-for-net.git",
            owner="Azure",
            repo="azure-sdk-for-net",
            branch="main",
            path="/sdk/resourcemanager/Azure.ResourceManager/docs",
            scope="azure_sdk_for_net_docs",
            relative_by_repo_path=True,
        ),
    )
    get_kb_targets = AsyncMock(return_value=targets)
    monkeypatch.setattr(
        knowledge_tools_module,
        "get_kb_targets",
        get_kb_targets,
    )

    result = await KnowledgeTools().resolve_kb_source(
        folder="azure_sdk_for_net_docs",
        blob_path=(
            "azure_sdk_for_net_docs/"
            "doc#DataPlaneCodeGeneration#DeveloperDrivenEvolution.md"
        ),
    )

    assert result.resolved is True
    assert result.path == "/doc"

    arm_result = await KnowledgeTools().resolve_kb_source(
        folder="azure_sdk_for_net_docs",
        blob_path=(
            "azure_sdk_for_net_docs/"
            "sdk#resourcemanager#Azure.ResourceManager#docs#overview.md"
        ),
    )

    assert arm_result.resolved is True
    assert arm_result.path == "/sdk/resourcemanager/Azure.ResourceManager/docs"


@pytest.mark.asyncio
async def test_resolve_kb_source_without_blob_uses_shared_repository(
    monkeypatch,
) -> None:
    targets = (
        KbTarget(
            source_url="https://github.com/Azure/azure-sdk-for-net.git",
            owner="Azure",
            repo="azure-sdk-for-net",
            branch="main",
            path="/doc",
            scope="azure_sdk_for_net_docs",
            relative_by_repo_path=True,
        ),
        KbTarget(
            source_url="https://github.com/Azure/azure-sdk-for-net.git",
            owner="Azure",
            repo="azure-sdk-for-net",
            branch="main",
            path="/sdk/resourcemanager/Azure.ResourceManager/docs",
            scope="azure_sdk_for_net_docs",
            relative_by_repo_path=True,
        ),
    )
    get_kb_targets = AsyncMock(return_value=targets)
    monkeypatch.setattr(
        knowledge_tools_module,
        "get_kb_targets",
        get_kb_targets,
    )

    result = await KnowledgeTools().resolve_kb_source(
        folder="azure_sdk_for_net_docs",
    )

    assert result.resolved is True
    assert result.source_url == "https://github.com/Azure/azure-sdk-for-net.git"
    assert result.path is None


@pytest.mark.parametrize(
    "issue_target",
    [
        None,
        KbIssueTarget(provider="github", owner="Azure", repo="typespec-azure"),
        KbIssueTarget(
            provider="azure-devops",
            organization="azure-sdk",
            project="internal",
        ),
    ],
)
@pytest.mark.asyncio
async def test_resolve_kb_source_returns_ownership_and_issue_target(
    monkeypatch,
    issue_target: KbIssueTarget | None,
) -> None:
    monkeypatch.setattr(
        knowledge_tools_module,
        "get_kb_targets",
        AsyncMock(
            return_value=(
                KbTarget(
                    source_url="https://github.com/Azure/typespec-azure.git",
                    owner="Azure",
                    repo="typespec-azure",
                    branch="main",
                    path="./website/src/content/docs/docs",
                    scope=SRC_TYPESPEC_AZURE_DOCS,
                    issue_target=issue_target,
                ),
            )
        ),
    )

    result = await KnowledgeTools().resolve_kb_source(
        folder=SRC_TYPESPEC_AZURE_DOCS,
        blob_path=f"{SRC_TYPESPEC_AZURE_DOCS}/howtos#arm#resource-operations.md",
    )

    assert result.owner == "Azure"
    assert result.repo == "typespec-azure"
    assert result.branch == "main"
    assert result.path == "./website/src/content/docs/docs"
    assert "upstream_url" not in type(result).model_fields
    assert result.source_url == "https://github.com/Azure/typespec-azure.git"
    assert result.model_dump(mode="json")["issue_target"] == (
        vars(issue_target) if issue_target is not None else None
    )


@pytest.mark.asyncio
@pytest.mark.parametrize("service_type", [None, "management-plane", "data-plane"])
async def test_dotnet_search_returns_azure_and_upstream_docs(monkeypatch, service_type):
    chunks = []
    for source_name, title in (
        (SRC_AZURE_SDK_FOR_NET_DOCS, "eng#packages#http-client-csharp-mgmt#docs#emitter.md"),
        (SRC_TYPESPEC_CSHARP_EMITTER_DOCS, "customization.md"),
    ):
        chunks.append(KnowledgeChunk(
            source=source_name,
            title=title,
            content="C# emitter guidance",
            link=f"https://example.com/{source_name}",
        ))
    search = AsyncMock(return_value=chunks)
    search_client = SimpleNamespace(
        fused_search=search,
        deduplicate_chunks=lambda results: results,
        top_k=10,
        expand_by_hierarchy=AsyncMock(side_effect=lambda chunk: chunk),
    )
    monkeypatch.setattr(knowledge_tools_module, "get_search_client", lambda: search_client)

    result = await KnowledgeTools().search_knowledge_base(
        queries=["How do I customize a C# client?"],
        tenant_id=TenantID.DOTNET_CHANNEL_QA_BOT.value,
        service_type=service_type,
    )

    assert {reference.source for reference in result.results} == {
        SRC_AZURE_SDK_FOR_NET_DOCS, SRC_TYPESPEC_CSHARP_EMITTER_DOCS
    }
    search.assert_awaited_once()
    filters = search.call_args.args[1]
    for source_name in (SRC_AZURE_SDK_FOR_NET_DOCS, SRC_TYPESPEC_CSHARP_EMITTER_DOCS):
        expected = f"context_id eq '{source_name}'"
        if service_type:
            expected += f" and (service_type eq '{service_type}' or service_type eq null)"
        assert filters[source_name] == expected
    assert search.call_args.kwargs["extra_filter"] == (
        "(page_type eq null or page_type eq '')"
    )
    assert [
        call.args[0]
        for call in search_client.expand_by_hierarchy.call_args_list
    ] == chunks
    assert all(
        not call.kwargs for call in search_client.expand_by_hierarchy.call_args_list
    )


@pytest.mark.asyncio
async def test_search_knowledge_tool() -> None:
    await app_config.init()
    query = "how to solve tsv failure"
    sources = [SRC_AZURE_REST_API_SPECS_DOCS]

    result = await KnowledgeTools().search_knowledge_base(
        queries=[query], sources=sources, tenant_id=TenantID.TYPESPEC_CHANNEL_QA_BOT
    )

    assert len(result.results) > 0


@pytest.mark.asyncio
async def test_read_knowledge_uses_configured_container(monkeypatch) -> None:
    download = AsyncMock(
        return_value=BlobContent(data=b"# API design", etag='"etag-1"')
    )
    monkeypatch.setattr(
        knowledge_tools_module,
        "cfg",
        lambda key, default="": "configured-knowledge" if key == "STORAGE_KNOWLEDGE_CONTAINER" else default,
    )
    monkeypatch.setattr(knowledge_tools_module, "download_blob", download)

    result = await KnowledgeTools().read_knowledge(
        blob_path="azure-sdk-docs-eng/docs#design#api-design.md"
    )

    assert result.content == "# API design"
    assert result.etag == '"etag-1"'
    download.assert_awaited_once_with(
        "configured-knowledge",
        "azure-sdk-docs-eng/docs#design#api-design.md",
        include_metadata=True,
    )


@pytest.mark.asyncio
async def test_read_knowledge_uses_injected_candidate_storage(monkeypatch) -> None:
    download = AsyncMock(
        return_value=BlobContent(data=b"# Candidate", etag='"etag-dev"')
    )
    candidate_blob_client = SimpleNamespace()
    candidate_settings = lambda key, default="": (
        "dev-knowledge" if key == "STORAGE_KNOWLEDGE_CONTAINER" else default
    )
    monkeypatch.setattr(knowledge_tools_module, "download_blob", download)

    result = await KnowledgeTools(
        settings=candidate_settings,
        blob_client=candidate_blob_client,
    ).read_knowledge(blob_path="azure-sdk-docs-eng/docs#design#api-design.md")

    assert result.content == "# Candidate"
    download.assert_awaited_once_with(
        "dev-knowledge",
        "azure-sdk-docs-eng/docs#design#api-design.md",
        include_metadata=True,
        client=candidate_blob_client,
    )


@pytest.mark.asyncio
async def test_update_knowledge_replaces_exact_content_and_runs_indexer(
    monkeypatch,
) -> None:
    download = AsyncMock(
        return_value=BlobContent(
            data=b"# API design\n\nOld guidance.\n",
            etag='"etag-current"',
        )
    )
    upload = AsyncMock()
    search_client = SimpleNamespace(run_indexer=AsyncMock(return_value="succeeded"))
    monkeypatch.setattr(
        knowledge_tools_module,
        "cfg",
        lambda key, default="": "configured-knowledge" if key == "STORAGE_KNOWLEDGE_CONTAINER" else default,
    )
    monkeypatch.setattr(knowledge_tools_module, "download_blob", download)
    monkeypatch.setattr(knowledge_tools_module, "upload_blob", upload)
    monkeypatch.setattr(knowledge_tools_module, "get_search_client", lambda: search_client)

    result = await KnowledgeTools().update_knowledge(
        blob_path="azure-sdk-docs-eng/docs#design#api-design.md",
        expected_content="Old guidance.",
        replacement_content="Corrected guidance.",
        etag='"etag-1"',
    )

    assert result.status == "updated"
    assert result.indexer_status == "succeeded"
    upload.assert_awaited_once_with(
        "configured-knowledge",
        "azure-sdk-docs-eng/docs#design#api-design.md",
        b"# API design\n\nCorrected guidance.\n",
        etag='"etag-1"',
    )
    search_client.run_indexer.assert_awaited_once_with()


@pytest.mark.asyncio
async def test_run_indexer_waits_until_success(monkeypatch) -> None:
    indexer_client = SimpleNamespace(
        run_indexer=AsyncMock(),
        get_indexer_status=AsyncMock(
            side_effect=[
                SimpleNamespace(
                    last_result=SimpleNamespace(
                        status=IndexerExecutionStatus.IN_PROGRESS
                    )
                ),
                SimpleNamespace(
                    last_result=SimpleNamespace(status=IndexerExecutionStatus.SUCCESS)
                ),
            ]
        ),
    )
    monkeypatch.setattr(azure_ai_search_module.asyncio, "sleep", AsyncMock())
    search_client = SearchClient.__new__(SearchClient)
    search_client._indexer_name = "knowledge-indexer"
    search_client._indexer_client = indexer_client

    result = await search_client.run_indexer()

    assert result == "succeeded"
    indexer_client.run_indexer.assert_awaited_once_with("knowledge-indexer")
    assert indexer_client.get_indexer_status.await_count == 2


@pytest.mark.asyncio
async def test_read_knowledge_rejects_unsafe_blob_path(monkeypatch) -> None:
    download = AsyncMock()
    monkeypatch.setattr(knowledge_tools_module, "download_blob", download)

    with pytest.raises(ValueError, match="normalized relative path"):
        await KnowledgeTools().read_knowledge(
            blob_path="azure-sdk-docs-eng/../secrets.md"
        )

    download.assert_not_awaited()


def test_build_reference_title_strips_markdown_links_and_empty_headers() -> None:
    title = knowledge_tools_module._build_reference_title(
        "Fallback Title",
        "API Review Workflow",
        "[](https://armwiki.azurewebsites.net/rpaas/api_review/api_review.html#api-review-on-call)API-Review On-Call",
        "[](https://armwiki.azurewebsites.net/rpaas/api_review/api_review.html#empty)",
    )

    assert title == "API Review Workflow | API-Review On-Call"
