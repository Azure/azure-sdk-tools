---
name: pr-review-remediation
description: "Diagnose wrong PR reviewer or CODEOWNERS owner selection paired with the chat agent's pr-review skill, and propose repository CODEOWNERS or pr-review skill fixes. WHEN: a PR answer named or mentioned the wrong reviewer or code owner from CODEOWNERS or requested reviewers, or a human expert redirected the PR author to another durable reviewer or code owner."
---

# PR-Review Owner Remediation

Use this skill when a PR conversation involves wrong reviewer or code-owner selection paired with the `pr-review` skill, including when a human expert redirects the PR author to another durable reviewer or code owner.

## Defect gate

- Treat wrong PR reviewer or code-owner selection (or durable expert redirection) as a confirmed answer defect even when the bot's technical guidance was otherwise correct.
- Ignore temporary one-off handoffs (such as OOF coverage or ad-hoc delegation) when no durable ownership rule was violated.

## Files to inspect

Inspect the paired `pr-review` skill and PR ownership config with `get_file_contents`:

- `tools/sdk-ai-bots/azure-sdk-qa-bot-agent/skills/chat_agent/pr-review/SKILL.md` on `main` in `Azure/azure-sdk-tools`
- The PR repository's `.github/CODEOWNERS` (or `CODEOWNERS`, or `docs/CODEOWNERS`) on the PR's base branch (falling back to the default branch when no PR is involved), compared against the PR's changed file paths using GitHub's last-matching-pattern wins rule.

## Classification

- **`retrieval_mismatch`** — the bot failed to load `pr-review` or read `CODEOWNERS`, or the matched `CODEOWNERS` rule on the PR's base branch lists an outdated or wrong owner.
- **`reasoning_gap`** — `CODEOWNERS` or PR reviewer evidence already identified the right owner, but the bot misread `CODEOWNERS` pattern precedence, ignored the changed file paths, or misapplied `pr-review/SKILL.md` owner-selection guidance.

## Minimal fix selection

Propose the smallest change under `### Suggested change` (filing the system issue in `Azure/azure-sdk-pr`):

- **Update repository `CODEOWNERS`** when the bot accurately matched a rule in `<owner>/<repo>/.github/CODEOWNERS` (or `CODEOWNERS`, or `docs/CODEOWNERS`) whose listed owner is outdated or wrong—cite the target repository, file path, matched pattern/line, and proposed owner update.
- **Update `skills/chat_agent/pr-review/SKILL.md`** (citing file and line) when `CODEOWNERS` is already accurate and owner-selection rules failed.

## Verification rules

- **Verify GitHub logins:** Teams transcripts carry Microsoft UPNs (`<at>upn</at>`), Entra `sender_id` GUIDs, or aliases while `CODEOWNERS` stores GitHub logins; use `resolve_microsoft_users` to resolve Teams identities to verified GitHub logins (do not pass display names or `<at id="...">Display Name</at>` tags from human Teams messages, as any invalid item fails the whole batch). Propose an exact `CODEOWNERS` handle only from verified lookup results, linked PR `CODEOWNERS`/reviews/comments, or an explicit GitHub handle in the thread. If lookup cannot verify a GitHub login, never guess one—record the recommended person/role and note that a maintainer must confirm the GitHub username.
- **Marker scope:** Set `scope` to `<owner>/<repo>/.github/CODEOWNERS#<pattern>` (or matching `CODEOWNERS` / `docs/CODEOWNERS` path and matched pattern) for `CODEOWNERS` defects, or `tools/sdk-ai-bots/azure-sdk-qa-bot-agent/skills/chat_agent/pr-review/SKILL.md` for skill instruction updates.
