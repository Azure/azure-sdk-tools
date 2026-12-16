"""Convert Microsoft Graph Teams messages into Bot Framework activities."""

from __future__ import annotations

import base64
import binascii
from datetime import datetime, timezone
from html.parser import HTMLParser
import json
import logging
from typing import Any
from urllib.parse import parse_qs, quote, unquote, urljoin, urlparse

from utils.teams_image import MAX_IMAGE_BYTES, _image_data_uri, validate_teams_image_url

logger = logging.getLogger(__name__)


class _InlineImageParser(HTMLParser):
    """Collect HTML image source URLs without downloading their content."""

    def __init__(self) -> None:
        super().__init__(convert_charrefs=True)
        self.sources: list[str] = []

    def handle_starttag(self, tag: str, attrs: list[tuple[str, str | None]]) -> None:
        if tag == "img":
            source = dict(attrs).get("src")
            if source:
                self.sources.append(source)


class ActivityConverterService:
    """Convert a Graph chatMessage payload to a Bot Framework Activity payload."""

    def resolve_message_details(self, chat_message: dict[str, Any]) -> dict[str, Any]:
        """Inline forwarded message content and prepend any non-empty subject title."""
        resolved = self._inline_forwarded_messages(chat_message)
        body = resolved.get("body")
        if not isinstance(body, dict):
            return resolved
        subject = resolved.get("subject")
        if isinstance(subject, str) and subject.strip():
            resolved = dict(resolved)
            resolved["body"] = {
                **body,
                "content": f"title: {subject.strip()}\n\n{body.get('content') or ''}",
            }
        return resolved

    def _inline_forwarded_messages(self, chat_message: dict[str, Any]) -> dict[str, Any]:
        """Inline forwardedMessageReference attachment content into body.content."""
        body = chat_message.get("body")
        if not isinstance(body, dict):
            return chat_message
        attachments = chat_message.get("attachments") or []
        if not any(
            isinstance(a, dict) and a.get("contentType") == "forwardedMessageReference"
            for a in attachments
        ):
            return chat_message

        content = body.get("content") or ""
        for attachment in attachments:
            if (
                not isinstance(attachment, dict)
                or attachment.get("contentType") != "forwardedMessageReference"
                or not attachment.get("content")
            ):
                continue
            forwarded: Any = attachment["content"]
            try:
                parsed = json.loads(forwarded) if isinstance(forwarded, str) else forwarded
                if isinstance(parsed, dict):
                    forwarded = (
                        (parsed.get("body") or {}).get("content")
                        or ((parsed.get("message") or {}).get("body") or {}).get("content")
                        or ((parsed.get("originalMessage") or {}).get("body") or {}).get("content")
                        or parsed.get("content")
                        or forwarded
                    )
            except (json.JSONDecodeError, TypeError, AttributeError):
                pass
            placeholder = f'<attachment id="{attachment.get("id", "")}"></attachment>'
            content = content.replace(placeholder, str(forwarded))

        resolved = dict(chat_message)
        resolved["body"] = {**body, "content": content}
        return resolved

    def prepare_activity_images(
        self,
        activity: dict[str, Any],
        image_results: list[dict[str, Any]],
    ) -> dict[str, Any]:
        """Validate and embed downloaded Teams image bytes as data URIs."""
        images: dict[str, str] = {}
        max_b64_len = 4 * ((MAX_IMAGE_BYTES + 2) // 3)
        for image in image_results:
            if not image or image.get("body") is None:
                continue
            body = image["body"]
            url = image.get("url")
            raw_content = body.get("$content") if isinstance(body, dict) else None
            content_type = body.get("$content-type") if isinstance(body, dict) else None
            if (
                not isinstance(url, str)
                or not url
                or not isinstance(raw_content, str)
                or not isinstance(content_type, str)
            ):
                logger.warning("Skipping invalid Teams image payload")
                continue
            try:
                validate_teams_image_url(url)
                if len(raw_content) > max_b64_len:
                    raise ValueError("Teams image exceeds the 5 MiB limit")
                try:
                    decoded = base64.b64decode(raw_content, validate=True)
                except binascii.Error as exc:
                    raise ValueError("Teams image contains invalid base64") from exc
                mime = content_type.split(";", 1)[0].strip().lower()
                images[url] = _image_data_uri(decoded, mime)
            except ValueError as exc:
                logger.warning("Skipping rejected Teams image (%s): %s", url, exc)

        updated = dict(activity)
        updated["attachments"] = [
            {**attachment, "contentUrl": images[attachment["contentUrl"]]}
            if isinstance(attachment, dict) and attachment.get("contentUrl") in images
            else attachment
            for attachment in (activity.get("attachments") or [])
        ]
        return updated

    def convert_to_activity(self, chat_message: dict[str, Any]) -> dict[str, Any]:
        """Return a Bot Framework activity dictionary from a Graph chatMessage."""
        chat_message = self._inline_forwarded_messages(chat_message)
        web_url = chat_message.get("webUrl") or ""
        tenant_id = self._extract_tenant_id(web_url)
        body = chat_message.get("body") or {}
        channel_identity = chat_message.get("channelIdentity") or {}
        from_user = ((chat_message.get("from") or {}).get("user") or {})
        created_at = chat_message.get("createdDateTime") or self._utc_now_iso()

        return {
            "label": chat_message.get("subject") or "",
            "valueType": "",
            "listenFor": [],
            "type": "message",
            "id": chat_message.get("id") or "",
            "timestamp": created_at,
            "localTimestamp": created_at,
            "channelId": "msteams",
            "serviceUrl": "https://smba.trafficmanager.net/apac/" + tenant_id,
            "text": body.get("content") or "",
            "textFormat": "plain",
            "attachments": self._convert_attachments(chat_message),
            "from": {
                "id": from_user.get("id") or "",
                "name": from_user.get("displayName") or "",
                "aadObjectId": from_user.get("id") or "",
                "role": "user",
            },
            "conversation": {
                "name": chat_message.get("subject") or "",
                "isGroup": True,
                "conversationType": "channel",
                "tenantId": tenant_id,
                "id": (channel_identity.get("channelId") or "")
                + ";messageid="
                + (chat_message.get("replyToId") or ""),
            },
            "recipient": {
                "id": "28:189f38c2-e2a7-433d-944e-b1166e5402c2",
                "name": "Azure SDK Q&A Bot",
            },
            "entities": [
                *self._convert_mentions(chat_message.get("mentions") or []),
                {
                    "locale": chat_message.get("locale"),
                    "country": "US",
                    "platform": "Windows",
                    "timezone": "Asia/Shanghai",
                    "type": "clientInfo",
                },
            ],
            "channelData": {
                "teamsChannelId": channel_identity.get("channelId") or "",
                "teamsTeamId": channel_identity.get("teamId") or "",
                "channel": {
                    "id": channel_identity.get("channelId") or "",
                },
                "tenant": {
                    "id": tenant_id,
                },
            },
            "locale": chat_message.get("locale") or "en-US",
            "localTimezone": "Asia/Shanghai",
            "callerId": "urn:botframework:azure",
        }

    def _extract_tenant_id(self, web_url: str) -> str:
        query = parse_qs(urlparse(web_url).query)
        return query.get("tenantId", [""])[0]

    def _convert_attachments(self, chat_message: dict[str, Any]) -> list[dict[str, Any]]:
        """Return Bot Framework attachment dictionaries for HTML and inline images.

        Each dictionary has a contentType and either content (original HTML) or
        contentUrl (validated image URL). Image URLs are deduplicated; unsupported
        sources are logged and skipped. Non-HTML messages return an empty list.
        """
        body = chat_message.get("body") or {}
        attachments: list[dict[str, Any]] = []
        parser = _InlineImageParser()
        if body.get("contentType") == "html":
            attachments.append({"contentType": "text/html", "content": body.get("content")})
            parser.feed(body.get("content") or "")
        seen: set[str] = set()
        for source in parser.sources:
            try:
                url = self._resolve_inline_image_url(source, chat_message)
            except ValueError:
                logger.warning(
                    "Ignoring unsupported inline image in message %s",
                    chat_message.get("id") or "",
                )
                continue
            if url not in seen:
                seen.add(url)
                # The actual MIME type is checked when the image is downloaded.
                attachments.append({"contentType": "image/*", "contentUrl": url})
        return attachments

    def _resolve_inline_image_url(self, source: str, chat_message: dict[str, Any]) -> str:
        """Return a validated absolute image URL, resolving relative HTML sources.

        Graph hosted-content URLs must belong to this message or reply.
        Raise ValueError for unsupported URLs or mismatched message ownership.
        No image is downloaded here.
        """
        channel = chat_message.get("channelIdentity") or {}
        message_id = chat_message.get("id") or ""
        root_id = chat_message.get("replyToId") or message_id
        message_url = ""
        if channel.get("teamId") and channel.get("channelId") and message_id:
            message_url = (
                "https://graph.microsoft.com/v1.0/teams/"
                + quote(channel["teamId"], safe="")
                + "/channels/" + quote(channel["channelId"], safe="")
                + "/messages/" + quote(root_id, safe="")
            )
            if root_id != message_id:
                message_url += "/replies/" + quote(message_id, safe="")
            message_url += "/"
        url = urljoin(message_url, source)
        validate_teams_image_url(url)
        parsed = urlparse(url)
        if (
            parsed.hostname == "graph.microsoft.com"
            and parsed.path.split("/", 3)[2] == "teams"
        ):
            if not message_url:
                raise ValueError("Graph images require source message metadata")
            image_message_path = parsed.path.split("/", 2)[2].rsplit(
                "/hostedContents/", 1
            )[0]
            expected_path = urlparse(message_url).path.split("/", 2)[2].rstrip("/")
            if unquote(image_message_path) != unquote(expected_path):
                raise ValueError("Graph image must belong to the source message")
        return url

    def _convert_mentions(self, mentions: list[dict[str, Any]]) -> list[dict[str, Any]]:
        """Return Bot Framework mention entities with mentioned, text, and type fields."""
        converted_mentions: list[dict[str, Any]] = []
        for mention in mentions:
            application = ((mention.get("mentioned") or {}).get("application") or {})
            application_id = application.get("id")
            converted_mentions.append({
                "mentioned": {
                    "id": f"28:{application_id}" if application_id else "",
                    "name": application.get("displayName") or "",
                },
                "text": f"<at>{mention.get('mentionText')}</at>",
                "type": "mention",
            })
        return converted_mentions

    def _utc_now_iso(self) -> str:
        return datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")