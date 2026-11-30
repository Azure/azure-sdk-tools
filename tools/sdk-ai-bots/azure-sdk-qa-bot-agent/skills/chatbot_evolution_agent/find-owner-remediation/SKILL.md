---
name: find-owner-remediation
description: "Diagnose wrong mentioning, missed owner mentions, or contact redirections paired with the chat agent's find-owner skill, and propose support-contact.yaml or owner-routing fixes. WHEN: a mentioned expert redirects the author to someone else, the bot mentioned or referred the wrong owner/reviewer/support contact, missed a required owner mention, or validating a closed mention-config fix."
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

## Classification

- **`retrieval_mismatch`** — the bot failed to load `find-owner`, or `support-contact.yaml` (or `config/support-channel.yaml`) is outdated, missing a recurring area, or mis-scoped.
- **`reasoning_gap`** — `support-contact.yaml` or PR evidence already gave the right owner, but the bot selected the wrong contact or misused `{{mention:...}}` vs `{{contact:...}}`.
- Classify as a KB defect (`outdated_content` or `insufficient_content`) only when a KB document explicitly named the wrong owner and `support-contact.yaml` is not the dominant cause. Never mutate dev KB for `support-contact.yaml` changes.

## Minimal fix selection

Propose the smallest repository change under `### Suggested change`:

- **Update `github_usernames`** on an existing `support_areas` `key` when its listed owner is wrong or outdated.
- **Narrow or clarify `description`** (including `Excludes ...` boundaries) on the matched `key` when an overly broad description caused a false match.
- **Add a new `support_areas` entry** (`key`, `description`, `github_usernames`) when a durable, recurring support area is missing and caused fallback to the wrong owner.
- **Update routing instructions** (citing file and line) when `support-contact.yaml` already has the right area and owner.

## Verification rules

- **Verify GitHub logins:** Propose an exact `github_usernames` value only from authoritative evidence (`support-contact.yaml`, linked PR `CODEOWNERS`/reviews/comments, or an explicit GitHub handle in the thread). If the thread gives only a display name or alias without a verified GitHub login, never guess one—record the recommended person/role and note that a maintainer must confirm the GitHub username.
- **Marker scope:** Set the issue marker `scope` to `tools/sdk-ai-bots/azure-sdk-qa-bot-agent/skills/chat_agent/find-owner/references/support-contact.yaml#<key>` (using the affected or proposed `key`) so distinct support-area fixes do not collide.
- **Validation:** In validation mode, pass `conversation_type` from input to `chat(..., target="prod")` and evaluate the returned `mentions` along with the answer text.
