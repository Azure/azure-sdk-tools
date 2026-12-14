"""Tests for verified GitHub-to-Microsoft identity lookup."""

from types import SimpleNamespace
from unittest.mock import AsyncMock

import httpx
import pytest
from azure.core.exceptions import ClientAuthenticationError

from models.identity import ResolvedGitHubUser, ResolveGitHubUsersResult
from tools import identity_tools
from tools.identity_tools import IdentityTools


def test_result_rejects_legacy_mentions_key():
    with pytest.raises(ValueError, match="Extra inputs are not permitted"):
        ResolveGitHubUsersResult.model_validate({"mentions": {}})


def test_resolved_user_requires_plain_contact_text():
    with pytest.raises(ValueError, match="plain_text"):
        ResolvedGitHubUser.model_validate({
            "text": "<at>person@example.test</at>",
            "mentioned": {"id": "verified-user", "name": "Person"},
        })


def _link():
    return {
        "github": {"login": "Linked-User"},
        "aad": {
            "id": " 11111111-2222-3333-4444-555555555555 ",
            "preferredName": " Linked Person ",
            "userPrincipalName": "linked.person@microsoft.com",
        },
    }


def _portal(monkeypatch, *, status=200, payload=None, fail=False, headers=None):
    requests = []

    def handle(request):
        requests.append(request)
        if fail:
            raise httpx.ReadTimeout("timeout", request=request)
        return httpx.Response(status, json=payload, headers=headers)

    client_type = httpx.AsyncClient
    monkeypatch.setattr(
        identity_tools.httpx,
        "AsyncClient",
        lambda **kwargs: client_type(transport=httpx.MockTransport(handle), **kwargs),
    )
    credential = SimpleNamespace(
        get_token=AsyncMock(return_value=SimpleNamespace(token="test-token"))
    )
    monkeypatch.setattr(identity_tools, "get_credential", lambda: credential)
    return credential, requests


@pytest.mark.asyncio
async def test_lookup_uses_entra_auth_and_deduplicates_logins(monkeypatch):
    credential, requests = _portal(monkeypatch, payload=_link())

    result = await IdentityTools().resolve_github_users(
        usernames=["@Linked-User", "linked-user"]
    )

    credential.get_token.assert_awaited_once_with(
        "api://2efaf292-00a0-426c-ba7d-f5d2b214b8fc/.default"
    )
    assert len(requests) == 1
    assert requests[0].url.path == "/api/people/links/github/linked-user"
    assert requests[0].headers["authorization"] == "Bearer test-token"
    assert requests[0].headers["api-version"] == "2019-10-01"
    assert requests[0].url.params["showOrganizations"] == "false"
    mention = result.users["linked-user"]
    assert result.errors == {}
    assert mention.text == "<at>linked.person@microsoft.com</at>"
    assert mention.mentioned.name == "Linked Person"
    assert mention.mentioned.id == "11111111-2222-3333-4444-555555555555"
    assert mention.plain_text == "Linked Person (linked.person@microsoft.com)"
    assert set(result.model_dump()) == {"users", "errors"}
    assert set(mention.model_dump()) == {"text", "mentioned", "plain_text"}


@pytest.mark.asyncio
async def test_lookup_supplies_html_safe_microsoft_markup(monkeypatch):
    payload = _link()
    payload["aad"]["userPrincipalName"] = "person&team@microsoft.com"
    _portal(monkeypatch, payload=payload)
    result = await IdentityTools().resolve_github_users(usernames=["linked-user"])
    assert result.users["linked-user"].text == "<at>person&amp;team@microsoft.com</at>"
    assert result.users["linked-user"].plain_text == "Linked Person (person&team@microsoft.com)"


@pytest.mark.asyncio
async def test_partial_lookup_keeps_only_verified_contact_details(monkeypatch):
    _portal(monkeypatch, payload=_link())
    result = await IdentityTools().resolve_github_users(usernames=["linked-user", "other-user"])
    assert set(result.users) == {"linked-user"}
    assert set(result.errors) == {"other-user"}


@pytest.mark.asyncio
@pytest.mark.parametrize("status, payload, expected", [
    (404, {}, "No linked Microsoft account"),
    (200, {**_link(), "isServiceAccount": True}, "service account"),
    (401, {}, "HTTP 401"),
    (403, {}, "HTTP 403"),
    (429, {}, "HTTP 429"),
    (500, {}, "HTTP 500"),
])
async def test_unavailable_identity_never_becomes_a_mention(
    monkeypatch, caplog, status, payload, expected
):
    _portal(monkeypatch, status=status, payload=payload)
    result = await IdentityTools().resolve_github_users(usernames=["linked-user"])
    assert result.users == {}
    assert expected in result.errors["linked-user"]
    if status not in {200, 404}:
        assert result.errors["linked-user"] in caplog.text


@pytest.mark.asyncio
@pytest.mark.parametrize("payload", [
    [],
    {"github": {"login": "other-user"}, "aad": _link()["aad"]},
    {"github": {"login": "linked-user"}},
    {"github": {"login": "linked-user"}, "aad": {**_link()["aad"], "id": "not-a-guid"}},
    {"github": {"login": "linked-user"}, "aad": {**_link()["aad"], "preferredName": " "}},
    {"github": {"login": "linked-user"}, "aad": {**_link()["aad"], "userPrincipalName": ""}},
    {"github": {"login": "linked-user"}, "aad": {**_link()["aad"], "userPrincipalName": " "}},
    {"github": {"login": "linked-user"}, "aad": {**_link()["aad"], "userPrincipalName": None}},
])
async def test_invalid_mapping_is_reported_without_exposing_payload(monkeypatch, payload):
    _portal(monkeypatch, payload=payload)
    result = await IdentityTools().resolve_github_users(usernames=["linked-user"])
    assert result.users == {}
    assert result.errors["linked-user"] == "The portal returned an invalid Microsoft account mapping."


@pytest.mark.asyncio
async def test_network_failure_is_not_reported_as_an_unlinked_user(monkeypatch):
    _portal(monkeypatch, fail=True)
    result = await IdentityTools().resolve_github_users(usernames=["linked-user"])
    assert result.users == {}
    assert "could not be reached" in result.errors["linked-user"]


@pytest.mark.asyncio
async def test_redirects_do_not_forward_portal_credentials(monkeypatch):
    _, requests = _portal(
        monkeypatch, status=302, headers={"location": "https://example.com/sign-in"}
    )
    result = await IdentityTools().resolve_github_users(usernames=["linked-user"])
    assert len(requests) == 1
    assert result.users == {}
    assert "HTTP 302" in result.errors["linked-user"]


@pytest.mark.asyncio
async def test_authentication_failure_is_explicit_and_does_not_log_credentials(monkeypatch, caplog):
    credential, requests = _portal(monkeypatch)
    credential.get_token.side_effect = ClientAuthenticationError("sensitive authentication details")
    result = await IdentityTools().resolve_github_users(usernames=["linked-user", "other"])
    assert result.users == {}
    assert set(result.errors) == {"linked-user", "other"}
    assert all("Unable to authenticate" in error for error in result.errors.values())
    assert requests == []
    assert "could not acquire a portal token" in caplog.text
    assert "sensitive authentication details" not in caplog.text


@pytest.mark.asyncio
@pytest.mark.parametrize("usernames", [[], ["user"] * 11, ["org/team"], ["../user"], ["a" * 40]])
async def test_invalid_requests_fail_before_authentication(monkeypatch, usernames):
    credential, requests = _portal(monkeypatch)
    with pytest.raises(ValueError):
        await IdentityTools().resolve_github_users(usernames=usernames)
    credential.get_token.assert_not_awaited()
    assert requests == []


def test_resolve_microsoft_users_is_registered_in_tool_registry():
    from models.identity import ResolveMicrosoftUsersResult
    from tools import TOOL_REGISTRY

    assert "resolve_github_users" not in TOOL_REGISTRY
    assert TOOL_REGISTRY["resolve_microsoft_users"] is ResolveMicrosoftUsersResult


def _portal_router(monkeypatch, handler):
    requests = []

    def handle(request):
        requests.append(request)
        return handler(request)

    client_type = httpx.AsyncClient
    monkeypatch.setattr(
        identity_tools.httpx,
        "AsyncClient",
        lambda **kwargs: client_type(transport=httpx.MockTransport(handle), **kwargs),
    )
    credential = SimpleNamespace(
        get_token=AsyncMock(return_value=SimpleNamespace(token="test-token"))
    )
    monkeypatch.setattr(identity_tools, "get_credential", lambda: credential)
    return credential, requests


@pytest.mark.asyncio
async def test_resolve_microsoft_users_supports_aad_id_upn_at_tag_and_alias(monkeypatch):
    link = {
        "github": {"login": "Linked-User"},
        "aad": {
            "id": "11111111-2222-3333-4444-555555555555",
            "preferredName": "Linked Person",
            "userPrincipalName": "linked.person@microsoft.com",
            "alias": "linkedp",
        },
    }

    def handle(request):
        if request.url.path in {
            "/api/people/links/aad/11111111-2222-3333-4444-555555555555",
            "/api/people/links/aad/userPrincipalName/linked.person@microsoft.com",
            "/api/people/links/aad/mailNickname/linkedp",
        }:
            return httpx.Response(200, json=[link])
        return httpx.Response(404, json={})

    credential, requests = _portal_router(monkeypatch, handle)

    result = await IdentityTools().resolve_microsoft_users(
        identifiers=[
            "11111111-2222-3333-4444-555555555555",
            "<at>linked.person@microsoft.com</at>",
            "linked.person@microsoft.com",
            "@linkedp",
        ]
    )

    credential.get_token.assert_awaited_once_with(
        "api://2efaf292-00a0-426c-ba7d-f5d2b214b8fc/.default"
    )
    assert len(requests) == 3
    assert result.errors == {}
    for key in (
        "11111111-2222-3333-4444-555555555555",
        "linked.person@microsoft.com",
        "linkedp",
    ):
        user = result.users[key]
        assert user.github_usernames == ["Linked-User"]
        assert user.aad_id == "11111111-2222-3333-4444-555555555555"
        assert user.name == "Linked Person"
        assert user.upn == "linked.person@microsoft.com"
        assert user.alias == "linkedp"


@pytest.mark.asyncio
async def test_resolve_microsoft_users_falls_back_from_upn_to_mail(monkeypatch):
    link = {
        "github": {"login": "mail-user"},
        "aad": {
            "id": "11111111-2222-3333-4444-555555555555",
            "preferredName": "Mail Person",
            "userPrincipalName": "alias@microsoft.com",
            "alias": "alias",
        },
    }

    def handle(request):
        if request.url.path == "/api/people/links/aad/userPrincipalName/first.last@microsoft.com":
            return httpx.Response(200, json=[])
        if request.url.path == "/api/people/links/aad/mail/first.last@microsoft.com":
            return httpx.Response(200, json=[link])
        return httpx.Response(404, json={})

    _, requests = _portal_router(monkeypatch, handle)
    result = await IdentityTools().resolve_microsoft_users(
        identifiers=["first.last@microsoft.com"]
    )
    assert [r.url.path for r in requests] == [
        "/api/people/links/aad/userPrincipalName/first.last@microsoft.com",
        "/api/people/links/aad/mail/first.last@microsoft.com",
    ]
    assert result.errors == {}
    assert result.users["first.last@microsoft.com"].github_usernames == ["mail-user"]


@pytest.mark.asyncio
async def test_resolve_microsoft_users_skips_service_accounts_and_handles_missing(monkeypatch):
    def handle(request):
        if request.url.path.endswith("/svc"):
            return httpx.Response(200, json=[{**_link(), "isServiceAccount": True}])
        if request.url.path.endswith("/mixed"):
            return httpx.Response(
                200,
                json=[{**_link(), "isServiceAccount": True}, _link()],
            )
        return httpx.Response(404, json={})

    _portal_router(monkeypatch, handle)
    result = await IdentityTools().resolve_microsoft_users(
        identifiers=["svc", "mixed", "missing"]
    )
    assert result.users["mixed"].github_usernames == ["Linked-User"]
    assert "service account" in result.errors["svc"]
    assert "No linked GitHub account" in result.errors["missing"]


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "payload",
    [
        {"not": "a-list"},
        [{"github": {"login": "valid-user"}, "aad": {**_link()["aad"], "id": "22222222-2222-3333-4444-555555555555"}}],
        [{"github": {"login": "bad/login"}, "aad": _link()["aad"]}],
    ],
)
async def test_resolve_microsoft_users_rejects_invalid_mappings(monkeypatch, payload):
    _portal(monkeypatch, payload=payload)
    result = await IdentityTools().resolve_microsoft_users(
        identifiers=["11111111-2222-3333-4444-555555555555"]
    )
    assert result.users == {}
    assert (
        result.errors["11111111-2222-3333-4444-555555555555"]
        == "The portal returned an invalid Microsoft account mapping."
    )


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "identifiers",
    [[], ["a"] * 11, [""], ["../escape"], ["foo/bar"], ["bad user"], ["<at> </at>"]],
)
async def test_resolve_microsoft_users_invalid_identifiers_fail_before_auth(
    monkeypatch, identifiers
):
    credential, requests = _portal(monkeypatch)
    with pytest.raises(ValueError):
        await IdentityTools().resolve_microsoft_users(identifiers=identifiers)
    credential.get_token.assert_not_awaited()
    assert requests == []
