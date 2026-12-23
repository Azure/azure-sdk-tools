"""Read-only execution for the Evolution Agent's evaluation-cases skill."""

import asyncio
import json
import re
from collections.abc import Awaitable, Callable
from datetime import date, datetime
from urllib.parse import unquote, urlsplit

import httpx
from openai import AsyncOpenAI

from models.evaluation import (
    AnswerAssessment,
    DocumentHistory,
    EvaluationCase,
    EvaluationDocument,
    EvaluationResult,
    ScoredAnswer,
)
from models.knowledge_retrieve import KnowledgeRetrieveRequest, KnowledgeRetrieveResponse

Retrieve = Callable[[KnowledgeRetrieveRequest], Awaitable[KnowledgeRetrieveResponse]]
Complete = Callable[[str], Awaitable[str]]
History = Callable[[str, date], Awaitable[DocumentHistory]]


class EvaluationCasesSkill:
    """Run the fixed adjudication flow without model-controlled tools."""

    def __init__(self, retrieve: Retrieve, complete: Complete, history: History) -> None:
        self._retrieve = retrieve
        self._complete = complete
        self._history = history

    async def evaluate_case(self, case: EvaluationCase) -> EvaluationResult:
        """Judge one failed pipeline case within the hosted request budget."""
        async with asyncio.timeout(210):
            return await adjudicate(case, self._retrieve, self._complete, self._history)


def create_judge(client: AsyncOpenAI, model: str, instruction: str) -> Complete:
    """Create a stateless judge that receives only one answer at a time."""
    async def complete(payload: str) -> str:
        response = await client.chat.completions.create(
            model=model,
            messages=[
                {"role": "system", "content": instruction},
                {"role": "user", "content": payload},
            ],
            response_format={"type": "json_object"},
            timeout=60.0,
        )
        if (
            not response.choices or response.choices[0].finish_reason != "stop"
            or not response.choices[0].message.content
        ):
            raise ValueError("The judge did not return a complete assessment")
        return response.choices[0].message.content

    return complete


async def check_github_history(
    client: httpx.AsyncClient, link: str, evaluation_date: date
) -> DocumentHistory:
    """Look up the latest file commit for supported public links, not arbitrary URLs."""
    try:
        parsed = urlsplit(link)
    except ValueError:
        return DocumentHistory(reason="Invalid source link.")
    parts = [unquote(part) for part in parsed.path.strip("/").split("/")]
    if (
        parsed.scheme != "https" or parsed.netloc.lower() != "github.com"
        or len(parts) < 5 or parts[2] != "blob"
        or parts[3] not in {"main", "master", "vNext"}
        or not all(
            re.fullmatch(r"[A-Za-z0-9_.-]+", part) and part not in {".", ".."}
            for part in parts[:2]
        )
        or any(part in {"", ".", ".."} or "/" in part for part in parts[4:])
    ):
        return DocumentHistory(reason="History is not supported for this source link.")
    owner, repo, _, branch, *file_path = parts
    try:
        response = await client.get(
            f"https://api.github.com/repos/{owner}/{repo}/commits",
            params={"sha": branch, "path": "/".join(file_path), "per_page": 1},
            follow_redirects=False,
        )
        response.raise_for_status()
        commits = response.json()
        if commits == []:
            return DocumentHistory(reason="No commit history was returned for the file.")
        commit = commits[0]
        committed_at = commit["commit"]["committer"]["date"]
        details = DocumentHistory(
            commit_url=commit["html_url"], committed_at=committed_at
        )
        commit_date = datetime.fromisoformat(committed_at).date()
    except (httpx.HTTPError, ValueError, TypeError, KeyError, IndexError):
        return DocumentHistory(reason="GitHub history could not be checked.")
    if commit_date > evaluation_date:
        details.status = "changed_since_evaluation"
    elif commit_date < evaluation_date:
        details.status = "no_changes_found_since_evaluation"
    else:
        details.reason = "The latest change and evaluation occurred on the same UTC date."
    return details


async def _assess_answer(
    complete: Complete, case: EvaluationCase, answer: str, role: str,
    sources: dict[str, str],
) -> ScoredAnswer:
    payload = json.dumps({
        "question": case.question,
        "answer": answer,
        "answer_role": role,
        "evaluation_date": case.evaluation_date.isoformat(),
        "failed_evaluators": case.failed_evaluators,
        "sources": sources,
    }, ensure_ascii=False)
    assessment = AnswerAssessment.model_validate_json(await complete(payload))
    for item in assessment.evidence:
        if not item.quote.strip() or item.quote not in sources.get(item.source, ""):
            raise ValueError("Judge evidence does not match a supplied source excerpt")
    if not assessment.evidence and (
        assessment.accuracy != "unverified" or assessment.completeness != "unverified"
    ):
        raise ValueError("Judge returned a confirmed assessment without evidence")
    return ScoredAnswer(**assessment.model_dump(), accuracy_score=assessment.score)


def _same_document_url(left: str, right: str) -> bool:
    try:
        left_url, right_url = urlsplit(left), urlsplit(right)
    except ValueError:
        return False
    return (
        left_url.scheme.lower() == right_url.scheme.lower()
        and left_url.netloc.lower() == right_url.netloc.lower()
        and left_url.path.rstrip("/") == right_url.path.rstrip("/")
        and left_url.query == right_url.query
    )


async def adjudicate(
    case: EvaluationCase, retrieve: Retrieve, complete: Complete, history: History,
) -> EvaluationResult:
    """Adjudicate exactly one case using the bot's current tenant-scoped evidence."""
    result = EvaluationResult(
        testcase=case.testcase, evaluation_date=case.evaluation_date,
        failed_evaluators=case.failed_evaluators, verdict="unresolved",
        reason="Knowledge retrieval returned no passages.",
    )
    if case.failed_evaluators == ["route_channel"]:
        result.verdict = "routing_only"
        result.case_outcome = "routing_only"
        result.reason = "The artifact records no failed answer-quality evaluator."
        return result

    query = case.question
    if case.expected_reference_doc:
        query = f"{case.question}\nExpected reference document: {case.expected_reference_doc}"
    knowledge = await retrieve(
        KnowledgeRetrieveRequest(tenant_id=case.tenant_id, query=query)
    )
    passages = knowledge.knowledge_list or []
    if knowledge.has_result != bool(passages):
        raise ValueError("Knowledge retrieval returned inconsistent results")
    passages = [passage for passage in passages if passage.content.strip()]
    if not passages:
        if case.expected_reference_doc:
            result.reason = "The specified expected reference document returned no passages."
        return result
    if case.expected_reference_doc:
        passages = [
            passage for passage in passages
            if _same_document_url(passage.link, str(case.expected_reference_doc))
        ]
        if not passages:
            result.reason = "The specified expected reference document was not retrieved."
            return result

    sources = {}
    links = list(dict.fromkeys(passage.link for passage in passages))
    histories = await asyncio.gather(*(history(link, case.evaluation_date) for link in links))
    history_by_link = dict(zip(links, histories))
    for index, passage in enumerate(passages, 1):
        source_id = f"{passage.link or passage.source} [passage {index}]"
        sources[source_id] = passage.content
        result.documents.append(EvaluationDocument(
            source_id=source_id, title=passage.title, link=passage.link,
            blob_path=passage.blob_path, history=history_by_link[passage.link],
        ))

    expected = await _assess_answer(complete, case, case.expected, "expected", sources)
    actual = await _assess_answer(complete, case, case.actual, "actual", sources)
    result.expected, result.actual = expected, actual
    result.judgment_basis = "current_retrieved_knowledge"
    result.reason = "Judged against current indexed knowledge; historical applicability is not verified."

    failed_completeness = any("completeness" in item.lower() for item in case.failed_evaluators)
    result.expected_answer_invalid = expected.invalid
    result.actual_answer_invalid = actual.invalid
    if actual.deficient:
        result.case_outcome = "failure"
        if expected.deficient:
            result.case_update_recommendation = (
                "Correct the expected answer as well as the chatbot answer; "
                "both are deficient under current evidence."
            )
    elif actual.sound:
        result.case_outcome = "false_positive"
        if expected.deficient:
            result.expected_answer_invalid = True
            result.case_update_recommendation = (
                "False positive: correct the expected answer or reference criteria "
                "to match the applicable documentation."
            )
        elif failed_completeness:
            result.expected_answer_invalid = True
            result.case_update_recommendation = (
                "False positive: revise the case's expected answer or completeness criteria "
                "to remove requirements that are not needed to answer the question."
            )
    else:
        result.actual_answer_invalid = None

    if expected.deficient and actual.deficient:
        result.verdict = "both_deficient"
    elif expected.sound and actual.deficient:
        result.verdict = "true_failure"
    elif expected.deficient and actual.sound:
        result.verdict = "false_failure_bad_reference"
    elif expected.sound and actual.sound:
        result.verdict = "no_answer_defect"

    lhs, rhs = expected.accuracy_score, actual.accuracy_score
    if lhs is not None and rhs is not None:
        result.accuracy_comparison = "expected" if lhs > rhs else "actual" if rhs > lhs else "tie"

    cited = {item.source for item in expected.evidence}
    if expected.deficient and any(
        doc.source_id in cited and doc.history.status == "changed_since_evaluation"
        for doc in result.documents
    ):
        result.reference_may_be_outdated = True
    return result
