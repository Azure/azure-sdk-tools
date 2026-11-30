"""Regression checks for document-aware Evolution Agent remediation contracts."""

from __future__ import annotations

import ast
import re
from pathlib import Path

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


def test_instruction_covers_wrong_mentioning_detection_and_config_remediation() -> None:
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
    mention_remediation = instruction.split("## Mention-config remediation", 1)[1].split(
        "## Issue routing", 1
    )[0]
    issue_format = instruction.split("## Issue format", 1)[1].split(
        "## Output", 1
    )[0]

    assert "wrong mentioning" in analysis
    assert "redirects the author to someone else" in analysis
    assert "OOF coverage" in analysis
    assert (
        "tools/sdk-ai-bots/azure-sdk-qa-bot-agent/skills/chat_agent/find-owner/references/support-contact.yaml"
        in analysis
    )

    assert "support-contact.yaml" in taxonomy
    assert "never classify them as KB defects" in taxonomy
    assert "{{mention:...}}" in taxonomy

    for required in (
        "Update `github_usernames`",
        "Narrow or clarify `description`",
        "Add a new `support_areas` entry",
        "never guess one",
        "support-contact.yaml#<key>",
    ):
        assert required in mention_remediation

    assert "### Suggested config update" in issue_format
    assert "conversation_type" in validation
    assert "`mentions`" in validation
