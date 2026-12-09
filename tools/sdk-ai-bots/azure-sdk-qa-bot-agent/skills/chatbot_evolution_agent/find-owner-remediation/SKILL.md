---
name: find-owner-remediation
description: "Diagnose wrong owner or support-contact lookups paired with the chat agent's find-owner skill, and propose support-contact.yaml or find-owner skill fixes. WHEN: a human expert redirects the author to another durable owner or support contact, or the bot selected the wrong contact from support-contact.yaml or missed loading find-owner."
---

# Find-Owner Remediation

Use this skill when a conversation involves wrong owner or support-contact selection paired with the `find-owner` skill, including when a human expert redirects the author to someone else for durable ownership or support.

## Defect gate

- Treat wrong owner selection or durable expert redirection as a confirmed answer defect even when the bot's technical guidance was otherwise correct.
- Ignore temporary one-off handoffs (such as OOF coverage or ad-hoc delegation) when no durable ownership rule was violated.

## Files to inspect

Inspect the paired `find-owner` skill files on `main` in `Azure/azure-sdk-tools` with `get_file_contents`:

- `tools/sdk-ai-bots/azure-sdk-qa-bot-agent/skills/chat_agent/find-owner/references/support-contact.yaml`
- `tools/sdk-ai-bots/azure-sdk-qa-bot-agent/skills/chat_agent/find-owner/SKILL.md`

## Classification

- **`retrieval_mismatch`** — the bot failed to load `find-owner`, or `support-contact.yaml` is outdated, missing a recurring support area, or mis-scoped.
- **`reasoning_gap`** — `support-contact.yaml` already identified the right area and owner, but the bot selected the wrong contact or misapplied `find-owner/SKILL.md`.

## Minimal fix selection

Propose the smallest change under `### Suggested change` (filing the system issue in `Azure/azure-sdk-pr`):

- **Update `github_usernames`** on an existing `support_areas` `key` in `support-contact.yaml` when its listed owner is wrong or outdated.
- **Narrow or clarify `description`** (including `Excludes ...` boundaries) on the matched `key` when an overly broad description caused a false match.
- **Add a new `support_areas` entry** (`key`, `description`, `github_usernames`) when a durable, recurring support area is missing and caused fallback to the wrong owner.
- **Update `skills/chat_agent/find-owner/SKILL.md`** (citing file and line) when `support-contact.yaml` already has the right area and owner.

## Verification rules

- **Verify GitHub logins:** Teams transcripts carry Microsoft UPNs (`<at>upn</at>`), Entra `sender_id` GUIDs, or aliases while `support-contact.yaml` stores GitHub logins; use `resolve_microsoft_users` to resolve Teams identities to verified GitHub logins (do not pass display names or `<at id="...">Display Name</at>` tags from human Teams messages, as any invalid item fails the whole batch). Propose an exact `github_usernames` value only from verified lookup results, `support-contact.yaml`, linked PR evidence, or an explicit GitHub handle in the thread. If lookup cannot verify a GitHub login, never guess one—record the recommended person/role and note that a maintainer must confirm the GitHub username.
- **Marker scope:** Set `scope` to `tools/sdk-ai-bots/azure-sdk-qa-bot-agent/skills/chat_agent/find-owner/references/support-contact.yaml#<key>` (using the affected or proposed `key`) for config updates, or `tools/sdk-ai-bots/azure-sdk-qa-bot-agent/skills/chat_agent/find-owner/SKILL.md` for skill instruction updates.
