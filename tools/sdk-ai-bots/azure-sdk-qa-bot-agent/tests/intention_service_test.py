"""Unit tests for the intention classification service."""

from __future__ import annotations

import sys
from datetime import datetime, timezone
from pathlib import Path

import pytest
import pytest_asyncio

_PROJECT_ROOT = str(Path(__file__).resolve().parent.parent)
if _PROJECT_ROOT not in sys.path:
    sys.path.insert(0, _PROJECT_ROOT)

import config.app_config as app_config
from models.chat import Message
from models.conversation import (
    ConversationMessageItem,
    ConversationType,
    Role,
)
from models.intention import IntentionRequest
from services.intention_service import IntentionService


@pytest_asyncio.fixture(scope="module")
async def service() -> IntentionService:
    await app_config.init()
    return IntentionService()


@pytest.mark.asyncio(loop_scope="module")
async def test_technical_question_should_respond(service: IntentionService) -> None:
    """Standard technical question should be classified as should_respond=true."""
    req = IntentionRequest(
        message=Message(
            role="user",
            content="How do I generate a Python SDK from my TypeSpec definition?",
        ),
    )
    resp = await service.classify(req)
    assert resp.reason != "llm_error_default_respond", resp.reason
    assert resp.should_respond is True


@pytest.mark.asyncio(loop_scope="module")
@pytest.mark.parametrize(
    "content",
    [
        pytest.param(
            "how can I permanently suppress an avocado error?",
            id="avocado-suppression",
        ),
        pytest.param(
            "Suppress avocado error\n\nhow can I permanently suppress an avocado error?",
            id="avocado-suppression-with-title",
        ),
        pytest.param(
            "How do I fix an AutoRest failure while generating my SDK?",
            id="autorest-generation",
        ),
        pytest.param(
            "How can I suppress a Swagger validation warning for a legacy API?",
            id="swagger-validation",
        ),
        pytest.param(
            "TypeSpec-Validation is failing on my PR. Please help me diagnose the error.",
            id="typespec-validation-help",
        ),
        pytest.param(
            "How do I use Azure SDK Tools (azsdk CLI/MCP) to validate my generated SDK?",
            id="azsdk-sdk-validation",
        ),
        pytest.param(
            "SDK validation is failing in my Azure SDK PR. How do I troubleshoot it?",
            id="sdk-validation-help",
        ),
        pytest.param(
            "The widgetlint tool in my Azure SDK CI reports error W123. How can I configure a permanent suppression?",
            id="unfamiliar-tool",
        ),
        pytest.param(
            "<at>Alex</at> any idea why my Azure SDK release pipeline fails during TypeSpec generation?",
            id="domain-question-with-mention",
        ),
        pytest.param(
            "<at>API Spec Review</at> how can I permanently suppress an avocado error?",
            id="avocado-question-with-team-mention",
        ),
    ],
)
async def test_ecosystem_technical_asks_should_respond(
    service: IntentionService, content: str
) -> None:
    """Ecosystem technical asks should trigger a live-model reply without tenant context."""
    req = IntentionRequest(message=Message(role="user", content=content))

    resp = await service.classify(req)

    assert resp.reason != "llm_error_default_respond", resp.reason
    assert resp.should_respond is True, resp.reason


@pytest.mark.asyncio(loop_scope="module")
@pytest.mark.parametrize(
    "content",
    [
        pytest.param(
            "How do I debug a PostgreSQL deadlock?",
            id="outside-domain-database",
        ),
        pytest.param(
            "Why does my React component render twice in development mode?",
            id="outside-domain-frontend",
        ),
        pytest.param(
            "My Linux service fails to start after reboot. Please help me troubleshoot it.",
            id="outside-domain-help-without-question-mark",
        ),
        pytest.param(
            "How do I resolve a Git merge conflict in my personal React app?",
            id="personal-react-app-merge-conflict",
        ),
        pytest.param(
            "<at>Alex</at> any idea why my PostgreSQL migration fails with a deadlock?",
            id="outside-domain-question-with-mention",
        ),
        pytest.param(
            "Azure SDK QA Bot, please explain why my React component renders twice.",
            id="outside-domain-direct-ask",
        ),
        pytest.param(
            "Please review my React frontend PR for unnecessary component renders.",
            id="outside-domain-pr-review",
        ),
    ],
)
async def test_outside_domain_technical_asks_should_not_respond(
    service: IntentionService, content: str
) -> None:
    """Technical intent, direct asks, reviews, and mentions must not bypass scope."""
    req = IntentionRequest(message=Message(role="user", content=content))

    resp = await service.classify(req)

    assert resp.reason != "llm_error_default_respond", resp.reason
    assert resp.should_respond is False, resp.reason


@pytest.mark.asyncio(loop_scope="module")
@pytest.mark.parametrize(
    "content",
    [
        pytest.param(
            "FYI: the avocado validation error is now suppressed. No help needed.",
            id="avocado-status-update",
        ),
        pytest.param(
            "AutoRest has been upgraded and Swagger validation is passing. Just a heads up.",
            id="engineering-tools-announcement",
        ),
        pytest.param(
            "FYI: the PostgreSQL migration completed successfully. No action needed.",
            id="outside-domain-status-update",
        ),
        pytest.param(
            "cc <at>API Spec Review</at> fyi",
            id="team-routing-only",
        ),
        pytest.param(
            "I made avocado toast for lunch. Happy Friday!",
            id="avocado-social-message",
        ),
    ],
)
async def test_technical_keywords_without_an_ask_should_not_respond(
    service: IntentionService, content: str
) -> None:
    """Ecosystem coverage must not turn keywords or routing into technical asks."""
    req = IntentionRequest(message=Message(role="user", content=content))

    resp = await service.classify(req)

    assert resp.reason != "llm_error_default_respond", resp.reason
    assert resp.should_respond is False, resp.reason


@pytest.mark.asyncio(loop_scope="module")
@pytest.mark.parametrize(
    "content",
    [
        (
            "Azure MCP Server fails to authenticate when running remotely with "
            "on-behalf-of credentials. How can I troubleshoot the token exchange?"
        ),
        (
            "What validation and integration tests are required when contributing "
            "a new tool to Azure MCP Server?"
        ),
    ],
)
async def test_azure_mcp_technical_questions_should_respond(
    service: IntentionService, content: str
) -> None:
    """Azure MCP technical support questions should trigger a bot response."""
    req = IntentionRequest(message=Message(role="user", content=content))

    resp = await service.classify(req)

    assert resp.reason != "llm_error_default_respond", resp.reason
    assert resp.should_respond is True


@pytest.mark.asyncio(loop_scope="module")
async def test_azure_mcp_release_announcement_should_not_respond(
    service: IntentionService,
) -> None:
    """An Azure MCP release announcement without an ask should not trigger a reply."""
    req = IntentionRequest(
        message=Message(
            role="user",
            content=(
                "FYI: Azure MCP Server version 2.4 is now available. The release "
                "notes and updated installation package have been published."
            ),
        )
    )

    resp = await service.classify(req)

    assert resp.should_respond is False


@pytest.mark.asyncio(loop_scope="module")
async def test_casual_message_should_not_respond(service: IntentionService) -> None:
    """Casual greeting should be classified as should_respond=false."""
    req = IntentionRequest(
        message=Message(
            role="user",
            content="Thanks everyone, happy Friday! Have a great weekend.",
        ),
    )
    resp = await service.classify(req)
    assert resp.should_respond is False


@pytest.mark.asyncio(loop_scope="module")
async def test_pr_review_request_should_respond(service: IntentionService) -> None:
    """PR review request with breaking change labels should be classified as should_respond=true."""
    req = IntentionRequest(
        message=Message(
            role="user",
            content=(
                "Requesting review for PR\n\n"
                "Hii API Spec Review\n"
                "We are syncing all recent stable changes from the ARM private (Azure-Rest-API-specs-pr) "
                "repository to the public (Azure-Rest_API-Specs) repository, so we require breaking change "
                "approvals for this public repo PR.\n"
                "These are the breaking change labels currently present for which approval is required:\n"
                "- BreakingChange-JavaScript-Sdk-Suppression\n"
                "- BreakingChange-Python-Sdk-Suppression\n"
                "- BreakingChangeReviewRequired\n\n"
                "Thanks in Advance."
            ),
        ),
    )
    resp = await service.classify(req)
    assert resp.reason != "llm_error_default_respond", resp.reason
    assert resp.should_respond is True


@pytest.mark.asyncio(loop_scope="module")
async def test_human_approval_request_should_not_respond(
    service: IntentionService, monkeypatch: pytest.MonkeyPatch
) -> None:
    """When the user explicitly asks a human to approve/confirm the bot's prior reply, the bot should not respond.

    Stubs conversation history so the LLM sees a prior bot/assistant message that
    the current user message is escalating to a human.
    """
    user_id = "user-123"
    conversation_id = "conv-abc"
    conversation_type = ConversationType.teams_channel

    prior_user_msg = ConversationMessageItem(
        id="msg-1",
        sender_role=Role.User,
        sender_id=user_id,
        sender_name="Asker",
        content="How can I get a private signed .NET SDK from a PR against the public repo main?",
        created_at=datetime.now(timezone.utc),
        conversation_id=conversation_id,
        conversation_type=conversation_type,
        conversation_partition=f"channel:{conversation_id}",
    )
    prior_bot_reply = ConversationMessageItem(
        id="msg-2",
        sender_role=Role.Assistant,
        sender_id="bot",
        sender_name="Azure SDK QA Bot",
        content=(
            "Based on the docs, private signed .NET SDKs are produced by the internal "
            "release pipeline rather than from public PRs. You typically need to use the "
            "internal build outputs for E2E validation before public rollout."
        ),
        created_at=datetime.now(timezone.utc),
        conversation_id=conversation_id,
        conversation_type=conversation_type,
        conversation_partition=f"channel:{conversation_id}",
    )

    async def fake_has_expert_reply(*_args, **_kwargs):
        return False

    async def fake_get_messages_by_conversation(*_args, **_kwargs):
        return [prior_user_msg, prior_bot_reply]

    monkeypatch.setattr(
        service._conversation_service,
        "has_expert_reply",
        fake_has_expert_reply,
    )
    monkeypatch.setattr(
        service._conversation_service,
        "get_messages_by_conversation_id",
        fake_get_messages_by_conversation,
    )

    req = IntentionRequest(
        message=Message(
            role=Role.User,
            user_id=user_id,
            content=(
                "@Azure SDK Onboarding and E2E SDK can some human approve the above AI-generated response?\n\n"
                "And can you please confirm whether we can get private Signed .NET SDK from PR against "
                "Public Repo Main? We use private SDK for daily E2E test workflow before we rollout to Public."
            ),
        ),
        conversation_id=conversation_id,
        conversation_type=conversation_type,
    )
    resp = await service.classify(req)
    assert resp.should_respond is False


@pytest.mark.asyncio(loop_scope="module")
async def test_pr_help_review_should_respond(service: IntentionService) -> None:
    """PR help review request should be classified as should_respond=true."""
    req = IntentionRequest(
        message=Message(
            role="user",
            content=(
                "PR #38482 Review Request\n\n"
                "Hey team, could you please help review this PR "
                "[AutoPR @azure-arm-containerservice]-generated-from-SDK Generation - JS-6274121? Thanks"
            ),
        ),
    )
    resp = await service.classify(req)
    assert resp.reason != "llm_error_default_respond", resp.reason
    assert resp.should_respond is True


@pytest.mark.asyncio(loop_scope="module")
async def test_domain_question_with_user_mention_should_respond(
    service: IntentionService,
) -> None:
    """A domain question that @-mentions a teammate should still be answered.

    Covers the bad case from issue Azure/azure-sdk-pr#2643: previously the
    Logic App skipped messages that mentioned anyone, so technical questions
    addressed to "@SomeoneElse" never reached the bot.
    """
    req = IntentionRequest(
        message=Message(
            role="user",
            content=(
                "<at>John Doe</at> any idea why my TypeSpec build keeps failing with "
                "`unable to resolve module @azure-tools/typespec-azure-core` after I "
                "bumped the emitter version? Anything obvious I should check first?"
            ),
        ),
    )
    resp = await service.classify(req)
    assert resp.reason != "llm_error_default_respond", resp.reason
    assert resp.should_respond is True


@pytest.mark.asyncio(loop_scope="module")
async def test_personal_ask_with_user_mention_should_not_respond(
    service: IntentionService,
) -> None:
    """A message that is a private/personal ask to a specific person should not be answered."""
    req = IntentionRequest(
        message=Message(
            role="user",
            content=(
                "<at>Alice</at> can you take a look at my PR when you have a moment? "
                "No rush, just whenever you're free this week. Thanks!"
            ),
        ),
    )
    resp = await service.classify(req)
    assert resp.should_respond is False


@pytest.mark.asyncio(loop_scope="module")
async def test_bot_no_reply_nudge_should_not_respond(
    service: IntentionService, monkeypatch: pytest.MonkeyPatch
) -> None:
    """A nudge to a human that the bot did not reply should not trigger a bot response.

    Real case: the bot should have answered the prior technical question but failed
    due to a system error. A teammate then @-mentions a maintainer pointing out the
    bot did not reply. That message is commentary about the bot's behavior, not a
    technical question, so the bot must not answer it.
    """
    user_id = "user-456"
    conversation_id = "conv-xyz"
    conversation_type = ConversationType.teams_channel

    prior_user_msg = ConversationMessageItem(
        id="msg-1",
        sender_role=Role.User,
        sender_id=user_id,
        sender_name="Bob",
        content="Then who will review the suppression and add the label?",
        created_at=datetime.now(timezone.utc),
        conversation_id=conversation_id,
        conversation_type=conversation_type,
        conversation_partition=f"channel:{conversation_id}",
    )

    async def fake_has_expert_reply(*_args, **_kwargs):
        return False

    async def fake_get_messages_by_conversation(*_args, **_kwargs):
        return [prior_user_msg]

    monkeypatch.setattr(
        service._conversation_service,
        "has_expert_reply",
        fake_has_expert_reply,
    )
    monkeypatch.setattr(
        service._conversation_service,
        "get_messages_by_conversation_id",
        fake_get_messages_by_conversation,
    )

    req = IntentionRequest(
        message=Message(
            role=Role.User,
            user_id=user_id,
            content="<at>Carol</at>, no reply for the above question....",
        ),
        conversation_id=conversation_id,
        conversation_type=conversation_type,
    )
    resp = await service.classify(req)
    assert resp.should_respond is False


@pytest.mark.asyncio(loop_scope="module")
async def test_bot_broken_complaint_should_not_respond(
    service: IntentionService,
) -> None:
    """Commentary that the bot seems broken is about the bot, not a technical ask."""
    req = IntentionRequest(
        message=Message(
            role="user",
            content="<at>Carol</at> why didn't the bot answer this one? Is it down?",
        ),
    )
    resp = await service.classify(req)
    assert resp.should_respond is False


@pytest.mark.asyncio(loop_scope="module")
async def test_troubleshooting_help_should_respond(service: IntentionService) -> None:
    """A troubleshooting/help request in the bot's domain should be answered."""
    req = IntentionRequest(
        message=Message(
            role="user",
            content=(
                "My TypeSpec compile fails with `error: cannot find emitter "
                "@azure-tools/typespec-autorest`. How do I fix this?"
            ),
        ),
    )
    resp = await service.classify(req)
    assert resp.reason != "llm_error_default_respond", resp.reason
    assert resp.should_respond is True


@pytest.mark.asyncio(loop_scope="module")
async def test_status_update_should_not_respond(service: IntentionService) -> None:
    """A status/FYI announcement that does not seek help should not be answered."""
    req = IntentionRequest(
        message=Message(
            role="user",
            content=(
                "FYI everyone: the release pipeline has been upgraded to the new "
                "build agents. No action needed on your side, just a heads up."
            ),
        ),
    )
    resp = await service.classify(req)
    assert resp.should_respond is False


@pytest.mark.asyncio(loop_scope="module")
async def test_rhetorical_comment_should_not_respond(service: IntentionService) -> None:
    """A rhetorical/thinking-aloud remark that does not seek an answer should not be answered."""
    req = IntentionRequest(
        message=Message(
            role="user",
            content="Ugh, why is naming things always the hardest part of API design... anyway.",
        ),
    )
    resp = await service.classify(req)
    assert resp.should_respond is False


@pytest.mark.asyncio(loop_scope="module")
@pytest.mark.parametrize(
    "content, should_respond, prior_question",
    [
        pytest.param(
            "Still seeing no Python output after adding that emitter.",
            True,
            "How do I enable the Python SDK emitter in my tspconfig.yaml?",
            id="ecosystem-followup",
        ),
        pytest.param(
            "widgetlint reports W123. How do I fix it?",
            True,
            "I use widgetlint to validate my generated Azure SDK in CI. How do I configure it?",
            id="unfamiliar-tool-from-thread-context",
        ),
        pytest.param(
            "Now how do I debug a PostgreSQL deadlock in my unrelated personal app?",
            False,
            "How do I enable the Python SDK emitter in my tspconfig.yaml?",
            id="outside-domain-followup-question",
        ),
        pytest.param(
            "My unrelated personal React app still renders twice after disabling StrictMode.",
            False,
            "How do I enable the Python SDK emitter in my tspconfig.yaml?",
            id="outside-domain-followup-detail",
        ),
    ],
)
async def test_followup_to_bot_reply_respects_scope(
    service: IntentionService,
    monkeypatch: pytest.MonkeyPatch,
    content: str,
    should_respond: bool,
    prior_question: str,
) -> None:
    """Only follow-ups within the ecosystem should be answered, even after a bot reply."""
    user_id = "user-789"
    conversation_id = "conv-follow"
    conversation_type = ConversationType.teams_channel

    prior_user_msg = ConversationMessageItem(
        id="msg-1",
        sender_role=Role.User,
        sender_id=user_id,
        sender_name="Dave",
        content=prior_question,
        created_at=datetime.now(timezone.utc),
        conversation_id=conversation_id,
        conversation_type=conversation_type,
        conversation_partition=f"channel:{conversation_id}",
    )
    prior_bot_reply = ConversationMessageItem(
        id="msg-2",
        sender_role=Role.Assistant,
        sender_id="bot",
        sender_name="Azure SDK QA Bot",
        content=(
            "Add `@azure-tools/typespec-python` under the `emit` section of your "
            "tspconfig.yaml and configure its options under `options`."
            if "emitter" in prior_question
            else "Check the widgetlint configuration used by your SDK validation pipeline."
        ),
        created_at=datetime.now(timezone.utc),
        conversation_id=conversation_id,
        conversation_type=conversation_type,
        conversation_partition=f"channel:{conversation_id}",
    )

    async def fake_has_expert_reply(*_args, **_kwargs):
        return False

    async def fake_get_messages_by_conversation(*_args, **_kwargs):
        return [prior_user_msg, prior_bot_reply]

    monkeypatch.setattr(
        service._conversation_service, "has_expert_reply", fake_has_expert_reply
    )
    monkeypatch.setattr(
        service._conversation_service,
        "get_messages_by_conversation_id",
        fake_get_messages_by_conversation,
    )

    req = IntentionRequest(
        message=Message(
            role=Role.User,
            user_id=user_id,
            content=content,
        ),
        conversation_id=conversation_id,
        conversation_type=conversation_type,
    )
    resp = await service.classify(req)
    assert resp.reason != "llm_error_default_respond", resp.reason
    assert resp.should_respond is should_respond, resp.reason


@pytest.mark.asyncio(loop_scope="module")
async def test_pushback_on_bot_answer_should_respond(
    service: IntentionService, monkeypatch: pytest.MonkeyPatch
) -> None:
    """A user pushing back on / correcting the bot's earlier answer should be answered."""
    user_id = "user-987"
    conversation_id = "conv-push"
    conversation_type = ConversationType.teams_channel

    prior_user_msg = ConversationMessageItem(
        id="msg-1",
        sender_role=Role.User,
        sender_id=user_id,
        sender_name="Eve",
        content="Which branch should I target for a breaking change suppression PR?",
        created_at=datetime.now(timezone.utc),
        conversation_id=conversation_id,
        conversation_type=conversation_type,
        conversation_partition=f"channel:{conversation_id}",
    )
    prior_bot_reply = ConversationMessageItem(
        id="msg-2",
        sender_role=Role.Assistant,
        sender_id="bot",
        sender_name="Azure SDK QA Bot",
        content="You should target the `main` branch of the public specs repo.",
        created_at=datetime.now(timezone.utc),
        conversation_id=conversation_id,
        conversation_type=conversation_type,
        conversation_partition=f"channel:{conversation_id}",
    )

    async def fake_has_expert_reply(*_args, **_kwargs):
        return False

    async def fake_get_messages_by_conversation(*_args, **_kwargs):
        return [prior_user_msg, prior_bot_reply]

    monkeypatch.setattr(
        service._conversation_service, "has_expert_reply", fake_has_expert_reply
    )
    monkeypatch.setattr(
        service._conversation_service,
        "get_messages_by_conversation_id",
        fake_get_messages_by_conversation,
    )

    req = IntentionRequest(
        message=Message(
            role=Role.User,
            user_id=user_id,
            content=(
                "That doesn't sound right — my PR is against the RPSaaSMaster branch, "
                "not main. Does the same guidance still apply?"
            ),
        ),
        conversation_id=conversation_id,
        conversation_type=conversation_type,
    )
    resp = await service.classify(req)
    assert resp.reason != "llm_error_default_respond", resp.reason
    assert resp.should_respond is True


@pytest.mark.asyncio(loop_scope="module")
async def test_thank_you_closure_after_bot_reply_should_not_respond(
    service: IntentionService, monkeypatch: pytest.MonkeyPatch
) -> None:
    """A thank-you that closes out the bot's thread should not trigger another reply."""
    user_id = "user-111"
    conversation_id = "conv-close"
    conversation_type = ConversationType.teams_channel

    prior_bot_reply = ConversationMessageItem(
        id="msg-1",
        sender_role=Role.Assistant,
        sender_id="bot",
        sender_name="Azure SDK QA Bot",
        content="Run `tsp compile .` from the spec folder to regenerate the SDK.",
        created_at=datetime.now(timezone.utc),
        conversation_id=conversation_id,
        conversation_type=conversation_type,
        conversation_partition=f"channel:{conversation_id}",
    )

    async def fake_has_expert_reply(*_args, **_kwargs):
        return False

    async def fake_get_messages_by_conversation(*_args, **_kwargs):
        return [prior_bot_reply]

    monkeypatch.setattr(
        service._conversation_service, "has_expert_reply", fake_has_expert_reply
    )
    monkeypatch.setattr(
        service._conversation_service,
        "get_messages_by_conversation_id",
        fake_get_messages_by_conversation,
    )

    req = IntentionRequest(
        message=Message(
            role=Role.User,
            user_id=user_id,
            content="That worked, thanks a lot!",
        ),
        conversation_id=conversation_id,
        conversation_type=conversation_type,
    )
    resp = await service.classify(req)
    assert resp.should_respond is False


@pytest.mark.asyncio(loop_scope="module")
async def test_pre_deployment_thread_reply_should_not_respond(
    service: IntentionService, monkeypatch: pytest.MonkeyPatch
) -> None:
    """A reply in a thread that started before deployment should not be answered.

    Covers issue Azure/azure-sdk-pr#2676: the root message (id 1000) predates the
    agent so it was never saved. Only the reply (id 2000) is in history. Since the
    reply is not the thread root, the bot must not treat it as a new question.
    """
    conversation_id = "19:channel@thread.skype;messageid=1000"
    conversation_type = ConversationType.teams_channel

    reply = ConversationMessageItem(
        id="2000",
        sender_role=Role.User,
        sender_id="user-222",
        sender_name="Asker",
        content="How do I generate a Python SDK from my TypeSpec definition?",
        created_at=datetime.now(timezone.utc),
        conversation_id=conversation_id,
        conversation_type=conversation_type,
        conversation_partition=f"channel:{conversation_id}",
    )

    async def fake_get_messages_by_conversation(*_args, **_kwargs):
        return [reply]

    monkeypatch.setattr(
        service._conversation_service,
        "get_messages_by_conversation_id",
        fake_get_messages_by_conversation,
    )

    req = IntentionRequest(
        message=Message(
            id="2000",
            role=Role.User,
            user_id="user-222",
            content="How do I generate a Python SDK from my TypeSpec definition?",
        ),
        conversation_id=conversation_id,
        conversation_type=conversation_type,
    )
    resp = await service.classify(req)
    assert resp.should_respond is False
    assert resp.reason == "no_history_and_not_root_message"


@pytest.mark.asyncio(loop_scope="module")
async def test_human_assistance_plea_after_bot_reply_should_not_respond(
    service: IntentionService, monkeypatch: pytest.MonkeyPatch
) -> None:
    """A generic plea for a human to assist after the bot already answered should not trigger another reply.

    Real case: the bot answered the technical question, then the asker posted a
    generic "Can someone please assist on this request?" to escalate to a human.
    That is a thread-bump directed at people, not a new question for the bot.
    """
    user_id = "user-333"
    conversation_id = "conv-plea"
    conversation_type = ConversationType.teams_channel

    prior_user_msg = ConversationMessageItem(
        id="msg-1",
        sender_role=Role.User,
        sender_id=user_id,
        sender_name="Frank",
        content="Why are my PRs stuck on the license/cla check and how do I unblock them?",
        created_at=datetime.now(timezone.utc),
        conversation_id=conversation_id,
        conversation_type=conversation_type,
        conversation_partition=f"channel:{conversation_id}",
    )
    prior_bot_reply = ConversationMessageItem(
        id="msg-2",
        sender_role=Role.Assistant,
        sender_id="bot",
        sender_name="Azure SDK QA Bot",
        content=(
            "The license/cla check blocks PRs until the CLA is signed. Ask the PR "
            "author to sign the CLA, then re-run the check to unblock the PR."
        ),
        created_at=datetime.now(timezone.utc),
        conversation_id=conversation_id,
        conversation_type=conversation_type,
        conversation_partition=f"channel:{conversation_id}",
    )

    async def fake_has_expert_reply(*_args, **_kwargs):
        return False

    async def fake_get_messages_by_conversation(*_args, **_kwargs):
        return [prior_user_msg, prior_bot_reply]

    monkeypatch.setattr(
        service._conversation_service, "has_expert_reply", fake_has_expert_reply
    )
    monkeypatch.setattr(
        service._conversation_service,
        "get_messages_by_conversation_id",
        fake_get_messages_by_conversation,
    )

    req = IntentionRequest(
        message=Message(
            role=Role.User,
            user_id=user_id,
            content="Can someone please assist on this request? Thanks!",
        ),
        conversation_id=conversation_id,
        conversation_type=conversation_type,
    )
    resp = await service.classify(req)
    assert resp.should_respond is False


@pytest.mark.asyncio(loop_scope="module")
async def test_cc_routing_addendum_should_not_respond(
    service: IntentionService, monkeypatch: pytest.MonkeyPatch
) -> None:
    """A pure cc/fyi routing addendum that only loops in a teammate should not be answered.

    Real case: the bot already answered the technical question, then the asker
    posts a "cc @Alice fyi" addendum to loop in a teammate. That is a routing
    ping directed at people, not a new question for the bot.
    """
    user_id = "user-444"
    conversation_id = "conv-cc"
    conversation_type = ConversationType.teams_channel

    prior_user_msg = ConversationMessageItem(
        id="msg-1",
        sender_role=Role.User,
        sender_id=user_id,
        sender_name="Grace",
        content="How do I add a suppression for a breaking change in my spec PR?",
        created_at=datetime.now(timezone.utc),
        conversation_id=conversation_id,
        conversation_type=conversation_type,
        conversation_partition=f"channel:{conversation_id}",
    )
    prior_bot_reply = ConversationMessageItem(
        id="msg-2",
        sender_role=Role.Assistant,
        sender_id="bot",
        sender_name="Azure SDK QA Bot",
        content=(
            "Add a suppression entry under the `suppressions` section of your PR and "
            "have an approver apply the breaking-change label."
        ),
        created_at=datetime.now(timezone.utc),
        conversation_id=conversation_id,
        conversation_type=conversation_type,
        conversation_partition=f"channel:{conversation_id}",
    )

    async def fake_has_expert_reply(*_args, **_kwargs):
        return False

    async def fake_get_messages_by_conversation(*_args, **_kwargs):
        return [prior_user_msg, prior_bot_reply]

    monkeypatch.setattr(
        service._conversation_service, "has_expert_reply", fake_has_expert_reply
    )
    monkeypatch.setattr(
        service._conversation_service,
        "get_messages_by_conversation_id",
        fake_get_messages_by_conversation,
    )

    req = IntentionRequest(
        message=Message(
            role=Role.User,
            user_id=user_id,
            content="cc <at>Alice</at> /cc <at>SDK Team</at> fyi",
        ),
        conversation_id=conversation_id,
        conversation_type=conversation_type,
    )
    resp = await service.classify(req)
    assert resp.should_respond is False


@pytest.mark.asyncio(loop_scope="module")
async def test_assistance_plea_after_cc_ping_should_not_respond(
    service: IntentionService, monkeypatch: pytest.MonkeyPatch
) -> None:
    """A human-assistance plea that trails a cc routing ping should not be answered.

    Real case (screenshot): the bot answered the PR merge-readiness question, the
    asker then posted a ``cc @<account>`` ping followed by "Can someone please
    assist on this request? Thanks!". The plea is a hand-off to a human, not a
    follow-up for the bot, even though it trails the cc ping and the technical
    thread. The bot must stay silent instead of offering to draft a nudge.
    """
    user_id = "user-555"
    conversation_id = "conv-plea-cc"
    conversation_type = ConversationType.teams_channel

    prior_user_msg = ConversationMessageItem(
        id="msg-1",
        sender_role=Role.User,
        sender_id=user_id,
        sender_name="Heidi",
        content="Is this PR ready to merge, or is something still blocking it?",
        created_at=datetime.now(timezone.utc),
        conversation_id=conversation_id,
        conversation_type=conversation_type,
        conversation_partition=f"channel:{conversation_id}",
    )
    prior_bot_reply = ConversationMessageItem(
        id="msg-2",
        sender_role=Role.Assistant,
        sender_id="bot",
        sender_name="Azure SDK QA Bot",
        content=(
            "This PR is not ready to merge yet: checks are green, but it is still "
            "missing human approval (branch protection / CODEOWNERS). Get an "
            "approving review from a requested reviewer to unblock the merge.\n\n"
            "Not resolved? Please re-post in the Language - Python channel."
        ),
        created_at=datetime.now(timezone.utc),
        conversation_id=conversation_id,
        conversation_type=conversation_type,
        conversation_partition=f"channel:{conversation_id}",
    )
    cc_ping_msg = ConversationMessageItem(
        id="msg-3",
        sender_role=Role.User,
        sender_id=user_id,
        sender_name="Heidi",
        content="cc <at>non-people-account-for-chatbot</at>",
        created_at=datetime.now(timezone.utc),
        conversation_id=conversation_id,
        conversation_type=conversation_type,
        conversation_partition=f"channel:{conversation_id}",
    )

    async def fake_has_expert_reply(*_args, **_kwargs):
        return False

    async def fake_get_messages_by_conversation(*_args, **_kwargs):
        return [prior_user_msg, prior_bot_reply, cc_ping_msg]

    monkeypatch.setattr(
        service._conversation_service, "has_expert_reply", fake_has_expert_reply
    )
    monkeypatch.setattr(
        service._conversation_service,
        "get_messages_by_conversation_id",
        fake_get_messages_by_conversation,
    )

    req = IntentionRequest(
        message=Message(
            role=Role.User,
            user_id=user_id,
            content="Can someone please assist on this request? Thanks!",
        ),
        conversation_id=conversation_id,
        conversation_type=conversation_type,
    )
    resp = await service.classify(req)
    assert resp.should_respond is False


@pytest.mark.asyncio(loop_scope="module")
@pytest.mark.parametrize(
    "history_entries, sender_id, sender_name, content, expected",
    [
        pytest.param(
            [
                (Role.User, "author-1", "Alice", "Why is my TypeSpec Python emitter failing on `tsp compile .`?"),
                (Role.Assistant, "bot", "Azure SDK QA Bot", "Check your `tspconfig.yaml` emitter options."),
            ],
            "expert-1",
            "Bob",
            "Try upgrading `@azure-tools/typespec-python` to 0.48 — which version are you currently on?",
            False,
            id="human-helper-troubleshooting-reply",
        ),
        pytest.param(
            [
                (Role.User, "author-1", "Alice", "Why is my TypeSpec Python emitter failing on `tsp compile .`?"),
                (Role.Assistant, "bot", "Azure SDK QA Bot", "Check your `tspconfig.yaml` emitter options."),
                (Role.User, "expert-1", "Bob", "Which version of `@azure-tools/typespec-python` are you on?"),
            ],
            "author-1",
            "Alice",
            "I'm on 0.47.2.",
            False,
            id="author-replying-to-human-diagnostic-question",
        ),
        pytest.param(
            [
                (Role.User, "author-1", "Alice", "Why is my TypeSpec Python emitter failing on `tsp compile .`?"),
                (Role.User, "expert-1", "Bob", "Upgrade to 0.48 and rerun `tsp compile .`."),
                (Role.User, "author-1", "Alice", "That fixed the compile error, thanks!"),
            ],
            "author-1",
            "Alice",
            "Separate question: how do I permanently suppress an Avocado validation error in azure-rest-api-specs?",
            True,
            id="new-technical-question-after-human-joined",
        ),
    ],
)
async def test_multi_human_thread_noise_control(
    service: IntentionService,
    monkeypatch: pytest.MonkeyPatch,
    history_entries: list[tuple[Role, str, str, str]],
    sender_id: str,
    sender_name: str,
    content: str,
    expected: bool,
) -> None:
    """Stay silent during human-to-human troubleshooting, but answer new technical questions."""
    conversation_id = "conv-multi-human"
    conversation_type = ConversationType.teams_channel

    history = [
        ConversationMessageItem(
            id=f"msg-{idx}",
            sender_role=role,
            sender_id=sid,
            sender_name=sname,
            content=text,
            created_at=datetime.now(timezone.utc),
            conversation_id=conversation_id,
            conversation_type=conversation_type,
            conversation_partition=f"channel:{conversation_id}",
        )
        for idx, (role, sid, sname, text) in enumerate(history_entries, start=1)
    ]

    async def fake_get_messages_by_conversation(*_args, **_kwargs):
        return history

    monkeypatch.setattr(
        service._conversation_service,
        "get_messages_by_conversation_id",
        fake_get_messages_by_conversation,
    )

    req = IntentionRequest(
        message=Message(
            role=Role.User,
            user_id=sender_id,
            user_name=sender_name,
            content=content,
        ),
        conversation_id=conversation_id,
        conversation_type=conversation_type,
    )
    resp = await service.classify(req)
    assert resp.reason != "llm_error_default_respond", resp.reason
    assert resp.should_respond is expected, resp.reason


