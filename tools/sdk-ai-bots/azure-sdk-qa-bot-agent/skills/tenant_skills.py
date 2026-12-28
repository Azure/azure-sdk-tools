"""Skill definitions for the Azure SDK QA Bot Agent.

Supplies Copilot and Agent Framework skills from the existing tenant configuration.
Each tenant becomes a Skill with:
  - description: advertised in the system prompt (~100 tokens each)
  - content: the full QA guideline + tenant_id + knowledge source names
    so the agent can self-route without an LLM call.
"""

from __future__ import annotations

import logging
from functools import lru_cache
from pathlib import Path

import yaml
from agent_framework import InlineSkill, Skill, SkillFrontmatter
from copilot import SkillProviderDescriptor

from config.tenant_config import (
    TenantID,
    get_tenant_config,
    get_tenant_skill_map,
    load_tenant_qa_guideline,
)
from skills.support_channels import support_channels_content

logger = logging.getLogger(__name__)

# Derive skill name mapping from centralized tenant config
_TENANT_SKILL_MAP: dict[TenantID, str] = get_tenant_skill_map()

# Short descriptions for system-prompt advertisement
_SKILL_DESCRIPTIONS: dict[TenantID, str] = {
    TenantID.API_STEWARDSHIP_BOARD_QA_BOT: (
        "Data-plane only (not ARM/management-plane) spec-to-SDK lifecycle: "
        "data-plane API modeling and REST design "
        "(endpoints, LROs, service access boundaries); specification validation "
        "and API Stewardship Board review "
        "(readiness, scheduling, async reviews, Office Hours, signoff); "
        "SDK design, clients, library/package naming and approval, "
        "documentation and SDK exposure; preview/GA versioning, compatibility, "
        "breaking changes, "
        "deprecation, retirement and customer notification."
    ),
    TenantID.API_SPEC_REVIEW_BOT: (
        "Azure REST API specification PR review process: requirements, "
        "validation errors, LintDiff, Avocado, breaking-change approvals, "
        "review status, scheduling, blockers, and merge process in "
        "azure-rest-api-specs repos. Best suited for PR validation checks, "
        "breaking-change approvals, or merge blockers; for TypeSpec authoring, "
        "API/resource modeling, spec folder layout, or TypeSpec PR design "
        "reviews, prefer `typespec` even if a PR link or check exposed the issue."
    ),
    TenantID.AZURE_SDK_ONBOARDING: (
        "Azure SDK onboarding process: service onboarding phases, SDK lifecycle, "
        "Azure SDK Tools Agent usage, and release plan creation, status, readiness, "
        "lifecycle, and troubleshooting. Use typespec instead for specification "
        "service-folder organization or RPaaS registration paths coupled to that "
        "folder layout."
    ),
    TenantID.AZSDK_TOOLS_AGENT_QA_BOT: (
        "Azure SDK Tools Agent (azsdk CLI/MCP): agent and MCP server setup and "
        "reliability, tool capabilities, internal agent failures, and authoring azsdk "
        "CLI tools and skills. Triage errors surfaced by the Agent, but use the "
        "relevant specialist skill when the failing layer is a downstream TypeSpec, "
        "language SDK, build, test, or pipeline."
    ),
    TenantID.AZURE_TYPESPEC_AUTHORING: (
        "Advanced TypeSpec authoring: ARM and data-plane API design, Azure Templates, "
        "decorators, code generation, RPC compliance, and complete transformations "
        "of supplied TypeSpec code. Keep this preloaded skill for Authoring tenant "
        "requests, including requests to apply diagnostics or suppressions."
    ),
    TenantID.TYPESPEC_CHANNEL_QA_BOT: (
        "TypeSpec language and Azure API design (ARM/management-plane and data-plane): "
        "syntax, decorators, patterns, Azure extensions, TypeSpec PR design reviews, "
        "migration from OpenAPI, validation, tspconfig, specification service-folder "
        "organization, and RPaaS registration paths coupled to that layout. "
        "Best suited for TypeSpec channel questions and `.tsp` modeling or PR design "
        "reviews; keep `typespec-authoring` when preloaded for Authoring tenant requests."
    ),
    TenantID.TYPESPEC_EMITTER_QA_BOT: (
        "TypeSpec emitter framework (EF v2) and Alloy framework guidance: "
        "emitter architecture, implementation patterns, and sample references."
    ),
    TenantID.PYTHON_CHANNEL_QA_BOT: (
        "Azure Python SDK: code generation, tsp-client, validation, testing, "
        "release processes, runtime usage."
    ),
    TenantID.DOTNET_CHANNEL_QA_BOT: (
        "Azure .NET SDK: code generation, validation, testing, release, "
        "pipeline troubleshooting."
    ),
    TenantID.JAVA_CHANNEL_QA_BOT: (
        "Azure Java SDK: code generation, AutoRest Java, validation, testing, "
        "release, pipeline troubleshooting."
    ),
    TenantID.JAVASCRIPT_CHANNEL_QA_BOT: (
        "Azure JavaScript/TypeScript SDK: code generation, validation, testing, "
        "release, pipeline troubleshooting."
    ),
    TenantID.GOLANG_CHANNEL_QA_BOT: (
        "Azure Go SDK: code generation, validation, testing, release, "
        "pipeline troubleshooting."
    ),
    TenantID.AZURE_MCP_SERVER: (
        "Azure MCP Server: setup, commands, authentication, remote hosting, "
        "service onboarding, tool design, troubleshooting, and support."
    ),
    TenantID.GENERAL_QA_BOT: (
        "General Azure SDK guidance: cross-language questions, API design, "
        "topics spanning multiple domains."
    ),
}


@lru_cache(maxsize=None)
def build_skill_content(tenant_id: TenantID) -> str:
    """Build skill content combining tenant_id, knowledge sources, and guideline."""
    config = get_tenant_config(tenant_id)
    if config is None:
        return ""

    parts: list[str] = []

    # Tenant ID for search_knowledge_base
    parts.append(f"[skill_tenant_id]: {tenant_id.value}")

    # Knowledge sources
    if config.sources:
        parts.append("\n[skill_knowledge_sources]")
        for src in config.sources:
            parts.append(f"- {src.name}: {src.description}")

    # Full guideline
    guideline = load_tenant_qa_guideline(tenant_id)
    if guideline:
        parts.append(f"\n[skill_guideline]\n{guideline}")

    return "\n".join(parts)


def tenant_skill_catalog(agent_name: str) -> dict[str, tuple[str, str]]:
    """Map each assigned skill name to its description and instructions."""
    skills = {}
    for tenant_id, skill_name in _TENANT_SKILL_MAP.items():
        config = get_tenant_config(tenant_id)
        if config is None or config.agent.name != agent_name:
            continue
        content = build_skill_content(tenant_id)
        if not content:
            logger.warning("Skipping tenant skill: tenant=%s", tenant_id.value)
            continue
        skills[skill_name] = (_SKILL_DESCRIPTIONS.get(tenant_id, ""), content)
        logger.info(
            "Created skill: %s (tenant=%s)",
            skill_name,
            tenant_id.value,
        )
    return skills


class ChatSkills:
    """Request-scoped Copilot skill provider. Only loaded tenant skills authorize searches."""

    def __init__(self, tenant: TenantID, catalog: dict[str, tuple[str, str]]):
        self.active = {tenant}
        self.catalog = {} if tenant == TenantID.AZURE_TYPESPEC_AUTHORING else catalog

    def list_skills(self) -> list[SkillProviderDescriptor]:
        return [
            SkillProviderDescriptor.from_dict({"name": name, "description": desc})
            for name, (desc, _) in self.catalog.items()
        ]

    def read_skill(self, name: str) -> str | None:
        if name not in self.catalog:
            return None
        if target := get_skill_to_tenant_map().get(name):
            self.active.add(target)
        return self.catalog[name][1]


def chat_skills(agent_name: str) -> dict[str, tuple[str, str]]:
    catalog = tenant_skill_catalog(agent_name)
    # Authoring is preloaded only for its own tenant and cannot be selected by other tenants.
    if authoring := get_skill_name_for_tenant(TenantID.AZURE_TYPESPEC_AUTHORING):
        catalog.pop(authoring, None)
    if channels := support_channels_content():
        catalog["support-channels"] = ("Look up Teams support channels for handoffs.", channels)
    # Package references with their skill rather than granting the runtime filesystem access.
    root = Path(__file__).parent / "chat_agent"
    for path in root.glob("*/SKILL.md"):
        _, header, body = path.read_text(encoding="utf-8").split("---", 2)
        metadata = yaml.safe_load(header)
        for ref in sorted((path.parent / "references").glob("*")):
            if ref.is_file():
                body += f"\n\n## references/{ref.name}\n{ref.read_text(encoding='utf-8')}"
        catalog[metadata["name"]] = (metadata["description"], body)
    return catalog


def create_tenant_skills(agent_name: str) -> list[Skill]:
    """Create skills for agents hosted with Agent Framework."""
    return [
        InlineSkill(frontmatter=SkillFrontmatter(name=name, description=description), instructions=content)
        for name, (description, content) in tenant_skill_catalog(agent_name).items()
    ]


def get_skill_to_tenant_map() -> dict[str, TenantID]:
    """Return a mapping from skill name to tenant ID string."""
    return {
        skill_name: tenant_id for tenant_id, skill_name in _TENANT_SKILL_MAP.items()
    }


def get_skill_name_for_tenant(tenant_id: TenantID) -> str | None:
    """Return the skill name registered for *tenant_id*, or ``None``."""
    return _TENANT_SKILL_MAP.get(tenant_id)
