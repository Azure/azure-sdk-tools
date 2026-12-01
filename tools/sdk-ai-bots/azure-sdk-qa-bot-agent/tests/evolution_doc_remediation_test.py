"""Regression checks for document-aware Evolution Agent remediation contracts."""

from __future__ import annotations

import ast
import asyncio
import inspect
import re
from pathlib import Path

import pytest
from agent_framework import FileSkillsSource

from tools.knowledge_tools import KnowledgeTools

_ROOT = Path(__file__).resolve().parent.parent
_INSTRUCTION_PATH = _ROOT / "agents/chatbot_evolution_agent/instruction.md"
_INIT_PATH = _ROOT / "agents/chatbot_evolution_agent/init.py"


def _registered_knowledge_tools() -> set[str]:
    tree = ast.parse(_INIT_PATH.read_text(encoding="utf-8"))
    names: set[str] = set()
    for node in ast.walk(tree):
        if (
            isinstance(node, ast.Attribute)
            and isinstance(node.value, ast.Name)
            and node.value.id == "knowledge_tools"
        ):
            names.add(node.attr)
    return names


def test_instruction_kb_tools_match_registered_agent_tools() -> None:
    instruction = _INSTRUCTION_PATH.read_text(encoding="utf-8")
    registered = _registered_knowledge_tools()
    assert registered == {
        "list_knowledge_sources",
        "resolve_kb_source",
        "search_knowledge_base",
        "read_knowledge",
        "update_knowledge",
    }
    for name in registered:
        assert hasattr(KnowledgeTools, name)
        assert f"`{name}`" in instruction

    referenced_kb_tools = set(
        re.findall(r"`([a-z_]*(?:knowledge|kb_source)[a-z_]*)`", instruction)
    )
    assert referenced_kb_tools <= registered


def test_kb_remediation_enforces_doc_worthiness_and_general_ownership_rules() -> None:
    instruction = _INSTRUCTION_PATH.read_text(encoding="utf-8")
    taxonomy = instruction.split("### Classification taxonomy", 1)[1].split(
        "## KB remediation", 1
    )[0]
    kb_remediation = instruction.split("## KB remediation", 1)[1].split(
        "## Issue routing", 1
    )[0]

    assert "Doc-worthiness gate" in taxonomy
    for excluded in (
        "bugs",
        "transient infrastructure failures",
        "one-off",
        "unconfirmed thread opinions",
    ):
        assert excluded in taxonomy
    assert "ungrounded speculation" in taxonomy
    assert "grounding or abstention instruction" in taxonomy

    for tool_name in (
        "`list_knowledge_sources`",
        "`search_knowledge_base`",
        "`resolve_kb_source`",
        "`read_knowledge`",
    ):
        assert tool_name in kb_remediation

    assert "Generalize and integrate" in kb_remediation
    assert "Generated documentation" not in kb_remediation
    assert "typespec_azure_docs" not in kb_remediation
    assert "retrieval_mismatch" in kb_remediation
    assert "reasoning_gap" in kb_remediation


def test_issue_format_is_goal_oriented_and_preserves_tracking_marker() -> None:
    instruction = _INSTRUCTION_PATH.read_text(encoding="utf-8")
    issue_format = instruction.split("## Issue format", 1)[1].split(
        "## Output", 1
    )[0]

    assert (
        '<!-- chatbot-evolution source="<source>" '
        'classification="<classification>" scope="<scope>" -->'
    ) in issue_format
    assert "`[Teams Chatbot]: <concise summary>`" in issue_format
    assert "### Documentation goal" in issue_format
    assert "Target audience & scope" not in issue_format
    assert "### Candidate validation reference" in issue_format
    assert "### Expected behavior" in issue_format
    assert "rather than copying verbatim" in issue_format
    assert "### Fixed document" not in instruction


def test_instruction_keeps_core_general_and_pairs_evolution_skills(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    instruction = _INSTRUCTION_PATH.read_text(encoding="utf-8")
    analysis = instruction.split("### Analysis mode", 1)[1].split(
        "### Validation mode", 1
    )[0]
    validation = instruction.split("### Validation mode", 1)[1].split(
        "### Validation semantics", 1
    )[0]
    taxonomy = instruction.split("### Classification taxonomy", 1)[1].split(
        "## KB remediation", 1
    )[0]
    issue_format = instruction.split("## Issue format", 1)[1].split(
        "## Output", 1
    )[0]

    # Core instruction stays feature-agnostic and delegates specifics to paired skills.
    assert "support-contact.yaml" not in instruction
    assert "find-owner" not in instruction
    assert "CODEOWNERS" not in instruction
    assert "paired evolution skill" in analysis
    assert "never classify them as KB defects" in taxonomy
    assert "authoritative KB source lacks or misstates durable guidance" in taxonomy
    assert "repository config file read directly by the bot" in taxonomy
    assert "### Suggested change" in issue_format
    assert "<file>#<key>" in issue_format
    assert "conversation_type" in validation
    assert "`mentions`" in validation

    # Evolution agent wires FileSkillsSource + SkillsProvider with container-safe path.
    init_source = _INIT_PATH.read_text(encoding="utf-8")
    assert "FileSkillsSource(skills_dir).get_skills()" in init_source
    assert "skills_dir = _get_evolution_skill_dir()" in init_source
    assert "SkillsProvider(skills)" in init_source

    from agents.chatbot_evolution_agent import init as evolution_agent_init

    monkeypatch.setattr(
        evolution_agent_init.tenant_skills,
        "__file__",
        str(Path("/app/skills/tenant_skills.py")),
    )
    assert evolution_agent_init._get_evolution_skill_dir() == Path(
        "/app/skills/chatbot_evolution_agent"
    )

    # Paired skill is discoverable via FileSkillsSource alongside chat_agent/find-owner.
    skills_source = FileSkillsSource(_ROOT / "skills" / "chatbot_evolution_agent")
    get_skills_fn = skills_source.get_skills
    if "context" in inspect.signature(get_skills_fn).parameters:
        discovered = asyncio.run(get_skills_fn(None))  # type: ignore[arg-type]
    else:
        discovered = asyncio.run(get_skills_fn())
    assert {skill.frontmatter.name for skill in discovered} == {
        "find-owner-remediation"
    }

    paired_skill_path = (
        _ROOT
        / "skills"
        / "chatbot_evolution_agent"
        / "find-owner-remediation"
        / "SKILL.md"
    )
    assert paired_skill_path.is_file()
    skill_text = paired_skill_path.read_text(encoding="utf-8")
    for required in (
        "OOF coverage",
        "skills/chat_agent/find-owner/references/support-contact.yaml",
        "Update `github_usernames`",
        "Narrow or clarify `description`",
        "Add a new `support_areas` entry",
        "Update repository `CODEOWNERS`",
        "PR's base branch",
        "last-matching-pattern wins",
        "never guess one",
        "support-contact.yaml#<key>",
        ".github/CODEOWNERS#<pattern>",
    ):
        assert required in skill_text
