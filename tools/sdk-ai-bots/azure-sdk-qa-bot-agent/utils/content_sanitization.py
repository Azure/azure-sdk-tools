"""Content and log sanitization backed by Microsoft Presidio."""

from __future__ import annotations

import logging
import threading
from enum import Enum
from functools import lru_cache

import spacy
from presidio_analyzer import AnalyzerEngine, Pattern, PatternRecognizer, RecognizerRegistry
from presidio_analyzer.nlp_engine import SpacyNlpEngine
from presidio_analyzer.predefined_recognizers import (
    CreditCardRecognizer,
    EmailRecognizer,
    IpRecognizer,
    PhoneRecognizer,
    UsSsnRecognizer,
)
from presidio_anonymizer import AnonymizerEngine
from presidio_anonymizer.entities import (
    RecognizerResult as AnonymizerRecognizerResult,
)

__all__ = [
    "ContentSanitizer",
    "LogSanitizationFilter",
    "SanitizationPolicy",
    "get_sanitizer",
    "install_log_sanitization",
    "sanitize_text",
]


class SanitizationPolicy(str, Enum):
    """Redaction scope for outbound content and logs."""

    PUBLIC = "public"
    INTERNAL = "internal"


_KEYED_SECRET_NAMES = (
    r"(?:password|passwd|account[_-]?key|shared[_-]?access[_-]?(?:key|signature))"
)
# Matches double-serialized JSON string values (\"...\"), including truncated values at end-of-input.
_ESCAPED_JSON_STRING = r'\\"(?:\\\\\\\\|\\\\\\"|\\\\[^\\"]|[^"\\]|\\(?!").)*(?:\\"|\\?\Z)'
_QUOTED_STRING = r'"(?:[^"\\]|\\.|"")*(?:"|\\?\Z)|\'(?:[^\'\\]|\\.|\'\')*(?:\'|\\?\Z)'
_CONN_STR_VALUE = r'[^;"\'}{\r\n]+(?=;\s*[A-Za-z_][A-Za-z0-9_]*=)'

_CREDENTIAL_PATTERNS: tuple[Pattern, ...] = (
    Pattern(
        name="github_token",
        regex=r"\b(?:gh[pousr]_[A-Za-z0-9_]{20,}|github_pat_[A-Za-z0-9_]{20,})\b",
        score=0.95,
    ),
    Pattern(
        name="private_key",
        regex=r"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?(?:-----END [A-Z0-9 ]*PRIVATE KEY-----|\Z)",
        score=0.95,
    ),
    Pattern(
        name="azure_key_or_sas",
        regex=r"(?i)(?:AccountKey|SharedAccessKey|SharedAccessSignature)=[^;\s]+|(?:[?&]|%3[fF]|%26)sig(?:=|%3[dD])[A-Za-z0-9%+/_=-]{16,}",
        score=0.9,
    ),
    Pattern(
        name="http_auth_or_jwt",
        regex=r"\b(?:Bearer\s+[A-Za-z0-9\-._~+/]{16,}=*|Basic\s+[A-Za-z0-9+/]{12,}=*|\beyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\b)",
        score=0.9,
    ),
    Pattern(
        name="api_or_client_secret",
        regex=r"(?i)\b(?:api[-_]?key|x-functions-key|client_secret|ado_pat|azure_devops_pat)\b(?:\\?['\"])?\s*[:=]\s*(?:\\?['\"])?[A-Za-z0-9\-._~+/=]{12,}(?:\\?['\"])?",
        score=0.9,
    ),
    Pattern(
        name="query_keyed_secret",
        regex=rf"(?i)(?<=[?&]){_KEYED_SECRET_NAMES}\s*=\s*[^\s&;\"'}}{{]+",
        score=0.9,
    ),
    Pattern(
        name="keyed_secret",
        regex=(
            rf"(?i)(?<![?&])\b{_KEYED_SECRET_NAMES}\b(?:\\?[\"'])?\s*[:=]\s*"
            rf"(?:{_ESCAPED_JSON_STRING}|{_QUOTED_STRING}|{_CONN_STR_VALUE}|[^\s;\"'}}{{]+)"
        ),
        score=0.9,
    ),
    Pattern(
        name="openai_or_foundry_key",
        regex=r"\bsk-(?:proj-)?[A-Za-z0-9\-_]{20,}\b",
        score=0.9,
    ),
)

_INTERNAL_URL_PATTERNS: tuple[Pattern, ...] = (
    Pattern(
        name="internal_url",
        regex=(
            r"(?i)https?://(?:teams\.microsoft\.com|eng\.ms|ms\.portal\.azure\.com|dev\.azure\.com/azure-sdk/internal)"
            r"(?:[/?#](?:[^\s)\]>\"']*[^\s)\]>\"'.,;:!?])?)?(?=$|[\s)\]>\"',;:!?]|\.(?![A-Za-z0-9-]))"
        ),
        score=0.95,
    ),
)

_POLICY_ENTITIES: dict[SanitizationPolicy, list[str]] = {
    SanitizationPolicy.INTERNAL: [
        "CREDENTIAL_OR_SECRET",
        "CREDIT_CARD",
        "US_SSN",
    ],
    SanitizationPolicy.PUBLIC: [
        "CREDENTIAL_OR_SECRET",
        "CREDIT_CARD",
        "US_SSN",
        "EMAIL_ADDRESS",
        "PHONE_NUMBER",
        "IP_ADDRESS",
        "INTERNAL_URL",
    ],
}

_DEFAULT_LOG_SANITIZATION_LOGGERS = ("uvicorn", "uvicorn.error", "uvicorn.access")


class _BlankSpacyNlpEngine(SpacyNlpEngine):
    """Blank spaCy pipeline so containers do not need a large NLP model download."""

    def load(self) -> None:
        self.nlp = {"en": spacy.blank("en")}


class ContentSanitizer:
    """Presidio-backed sanitizer for credentials, PII, and internal URLs."""

    def __init__(self) -> None:
        logging.getLogger("presidio-analyzer").setLevel(logging.WARNING)
        registry = RecognizerRegistry()
        for recognizer_cls in (
            EmailRecognizer,
            PhoneRecognizer,
            IpRecognizer,
            CreditCardRecognizer,
            UsSsnRecognizer,
        ):
            registry.add_recognizer(recognizer_cls())

        registry.add_recognizer(
            PatternRecognizer(
                supported_entity="CREDENTIAL_OR_SECRET",
                patterns=list(_CREDENTIAL_PATTERNS),
            )
        )
        registry.add_recognizer(
            PatternRecognizer(
                supported_entity="INTERNAL_URL",
                patterns=list(_INTERNAL_URL_PATTERNS),
            )
        )
        self._analyzer = AnalyzerEngine(
            registry=registry,
            nlp_engine=_BlankSpacyNlpEngine(),
        )
        self._anonymizer = AnonymizerEngine()

    def sanitize(
        self,
        text: str,
        *,
        policy: SanitizationPolicy = SanitizationPolicy.PUBLIC,
    ) -> str:
        """Redact sensitive entities from *text* according to *policy*."""
        if not text:
            return text

        results = self._analyzer.analyze(
            text=text,
            language="en",
            entities=_POLICY_ENTITIES[policy],
        )
        if not results:
            return text

        anonymizer_results = [
            AnonymizerRecognizerResult(
                entity_type=r.entity_type,
                start=r.start,
                end=r.end,
                score=r.score,
            )
            for r in results
        ]
        return self._anonymizer.anonymize(
            text=text,
            analyzer_results=anonymizer_results,
        ).text


@lru_cache(maxsize=1)
def get_sanitizer() -> ContentSanitizer:
    """Return the shared :class:`ContentSanitizer` instance."""
    return ContentSanitizer()


def sanitize_text(
    text: str,
    *,
    policy: SanitizationPolicy = SanitizationPolicy.PUBLIC,
) -> str:
    """Sanitize *text* using the shared :class:`ContentSanitizer`."""
    return get_sanitizer().sanitize(text, policy=policy)


class LogSanitizationFilter(logging.Filter):
    """Centralized logging filter and LogRecord sanitizer."""

    _local = threading.local()
    _factory_installed = False

    def filter(self, record: logging.LogRecord) -> bool:
        self.sanitize_record(record)
        return True

    @staticmethod
    def _sanitize(text: str) -> str:
        return sanitize_text(text, policy=SanitizationPolicy.INTERNAL)

    @classmethod
    def sanitize_record(cls, record: logging.LogRecord) -> None:
        """Redact sensitive values on a LogRecord in-place."""
        if getattr(record, "_sanitized", False) or getattr(cls._local, "active", False):
            return
        cls._local.active = True
        try:
            # Preserve uvicorn.access's 5-tuple args so uvicorn.logging.AccessFormatter can unpack them.
            if (
                record.name == "uvicorn.access"
                and isinstance(record.args, tuple)
                and len(record.args) == 5
            ):
                if isinstance(record.msg, str):
                    record.msg = cls._sanitize(record.msg)
                record.args = tuple(
                    cls._sanitize(arg) if isinstance(arg, str) else arg
                    for arg in record.args
                )
            else:
                try:
                    message = record.getMessage()
                except Exception:
                    message = str(record.msg)
                record.msg = cls._sanitize(message)
                record.args = ()

            if record.exc_info and not record.exc_text:
                record.exc_text = logging.Formatter().formatException(record.exc_info)
            # Clear exc_info after sanitizing exc_text so formatters/exporters cannot read raw exceptions.
            record.exc_info = None
            if record.exc_text:
                record.exc_text = cls._sanitize(record.exc_text)
            if record.stack_info:
                record.stack_info = cls._sanitize(record.stack_info)
            record._sanitized = True
        finally:
            cls._local.active = False

    @classmethod
    def install_factory(cls) -> None:
        """Wrap logging's LogRecordFactory so handlers added later also receive sanitized records."""
        if cls._factory_installed:
            return
        previous_factory = logging.getLogRecordFactory()

        def _sanitizing_factory(*args, **kwargs) -> logging.LogRecord:
            record = previous_factory(*args, **kwargs)
            cls.sanitize_record(record)
            return record

        logging.setLogRecordFactory(_sanitizing_factory)
        cls._factory_installed = True


def install_log_sanitization(*logger_names: str) -> None:
    """Attach :class:`LogSanitizationFilter` idempotently and wrap the LogRecordFactory."""
    LogSanitizationFilter.install_factory()
    names = (*_DEFAULT_LOG_SANITIZATION_LOGGERS, *logger_names)
    targets = [logging.getLogger(), *(logging.getLogger(name) for name in names)]
    for target in targets:
        for handler in target.handlers:
            if not any(isinstance(f, LogSanitizationFilter) for f in handler.filters):
                handler.addFilter(LogSanitizationFilter())
