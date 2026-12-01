---
name: find-owner-remediation
description: "Diagnose wrong mentioning, missed owner mentions, or contact redirections paired with the chat agent's find-owner and PR owner-routing flows, and propose support-contact.yaml, CODEOWNERS, or routing fixes. WHEN: a mentioned expert redirects the author to someone else, the bot mentioned or referred the wrong owner/reviewer/support contact (from support-contact.yaml or CODEOWNERS), missed a required owner mention, or validating a closed mention-config fix."
---

# Find-Owner & Mention Remediation

Use this skill when a conversation involves wrong mentioning, a missed owner mention, or a human expert redirecting the author to another person for durable ownership, review, or support.

## Defect gate

- Treat wrong mentioning or durable expert redirection as a confirmed answer defect even when the bot's technical guidance was otherwise correct.
- Ignore temporary one-off handoffs (such as OOF coverage or ad-hoc delegation) when no durable ownership or routing rule was violated.

## Files to inspect

Inspect the paired feature files on `main` in `Azure/azure-sdk-tools` with `get_file_contents`:

- `tools/sdk-ai-bots/azure-sdk-qa-bot-agent/skills/chat_agent/find-owner/references/support-contact.yaml`
- `tools/sdk-ai-bots/azure-sdk-qa-bot-agent/skills/chat_agent/find-owner/SKILL.md`
- `tools/sdk-ai-bots/azure-sdk-qa-bot-agent/agents/chat_agent/instruction.md`, the matching `prompts/tenants/*.md`, and `skills/chat_agent/pr-review/SKILL.md` (for PR questions)
- When the trace shows the bot read a repository's `CODEOWNERS` or used PR requested reviewers derived from it, also inspect that repository's `.github/CODEOWNERS` (or `CODEOWNERS`, or `docs/CODEOWNERS`) on the PR's base branch (falling back to the default branch when no PR is involved) and compare against the PR's changed file paths (applying GitHub's last-matching-pattern wins rule).

## Classification

- **`retrieval_mismatch`** — the bot failed to load `find-owner`, `support-contact.yaml` (or `config/support-channel.yaml`) is outdated, missing a recurring area, or mis-scoped, or a repository `CODEOWNERS` rule read by the bot lists an outdated or wrong owner.
- **`reasoning_gap`** — `support-contact.yaml`, `CODEOWNERS`, or PR evidence already identified the right owner, but the bot chose the wrong contact, misread `CODEOWNERS` pattern precedence, ignored higher-priority `find-owner` or approval rules, or misused `{{mention:...}}` vs `{{contact:...}}`.
- Classify as a KB defect (`missing_content`, `outdated_content`, or `insufficient_content`) only when an authoritative KB source lacks or misstates durable ownership guidance and `support-contact.yaml`, `CODEOWNERS`, and agent prompts are not the dominant cause. Never mutate dev KB for `support-contact.yaml` or `CODEOWNERS` changes.

## Minimal fix selection

Propose the smallest change under `### Suggested change` (filing the system issue in `Azure/azure-sdk-pr`):

- **Update `github_usernames`** on an existing `support_areas` `key` in `support-contact.yaml` when its listed owner is wrong or outdated.
- **Narrow or clarify `description`** (including `Excludes ...` boundaries) on the matched `key` when an overly broad description caused a false match.
- **Add a new `support_areas` entry** (`key`, `description`, `github_usernames`) when a durable, recurring support area is missing and caused fallback to the wrong owner (including when `find-owner` should override a generic `CODEOWNERS` entry).
- **Update repository `CODEOWNERS`** when the bot accurately matched a rule in `<owner>/<repo>/.github/CODEOWNERS` (or `CODEOWNERS`) whose listed owner is outdated or wrong—cite the target repository, file path, matched pattern/line, and proposed owner update (and note if a `support-contact.yaml` override is also needed).
- **Update routing instructions** (citing file and line) when `support-contact.yaml` and `CODEOWNERS` already have the right area and owner.

## Verification rules

- **Verify GitHub logins:** Propose an exact `github_usernames` or `CODEOWNERS` handle only from authoritative evidence (`support-contact.yaml`, linked PR `CODEOWNERS`/reviews/comments, or an explicit GitHub handle in the thread). If the thread gives only a display name or alias without a verified GitHub login, never guess one—record the recommended person/role and note that a maintainer must confirm the GitHub username.
- **Marker scope:**
  - For `support-contact.yaml` changes, set `scope` to `tools/sdk-ai-bots/azure-sdk-qa-bot-agent/skills/chat_agent/find-owner/references/support-contact.yaml#<key>` (using the affected or proposed `key`).
  - For repository `CODEOWNERS` changes, set `scope` to `<owner>/<repo>/.github/CODEOWNERS#<pattern>` (or `<owner>/<repo>/CODEOWNERS#<pattern>` matching the actual file path and matched pattern) so distinct ownership rules do not collide.
- **Validation:** In validation mode, pass `conversation_type` from input to `chat(..., target="prod")` and evaluate the returned `mentions` along with the answer text.
