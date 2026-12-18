"""Regression checks for find-owner publication access guidance."""

from pathlib import Path


def test_publication_access_requires_specific_ownership_evidence() -> None:
    skill = (
        Path(__file__).resolve().parent.parent
        / "skills/chat_agent/find-owner/SKILL.md"
    ).read_text(encoding="utf-8")

    assert "package-manager publication rights or namespace membership" in skill
    assert (
        "support area or retrieved evidence specifically establishes their ownership"
        in skill
    )
    assert "cite the verified process if available" in skill
    assert "a direct approver could not be confirmed" in skill
    assert "do not nominate release-plan, pipeline, or language contacts" in skill
    assert "without that evidence" in skill
