---
description: "Development lifecycle, Python coding guidelines, PR review checklist, and skill index for tools/sdk-ai-bots"
applyTo: "tools/sdk-ai-bots/**"
---

# Chatbot development workflow

Follow this lifecycle when implementing, testing, reviewing, or releasing changes under `tools/sdk-ai-bots/`.

## 1. Security, Responsible AI, and config checks

- Check trust boundaries, auth, RBAC, external endpoints, memory or LLM flows, and Microsoft Responsible AI impact against [sdk-ai-bots-security.instructions.md](./sdk-ai-bots-security.instructions.md) and [azure-sdk-qa-bot-agent/SECURITY.md](../../tools/sdk-ai-bots/azure-sdk-qa-bot-agent/SECURITY.md).
- Follow [no-hardcoded-resources.instructions.md](./no-hardcoded-resources.instructions.md); read endpoints, IDs, and settings from Azure App Configuration or environment variables.

## 2. Implement, test, and bump versions

- For Python changes, read and apply the shared [Python coding guidelines](../../tools/sdk-ai-bots/docs/python-coding-guidelines.md) before generating or modifying code (the same standards apply to human-written and agent-generated code):
  - Following existing patterns means preserving integration and compatibility, not reproducing maintainability problems.
  - Keep changes focused, and explain unresolved conflicts with legacy code instead of silently changing behavior or performing unrelated refactoring.
- Add focused unit and behavioral tests for new behavior, failure paths, and route authorization, and run the affected package's local checks before pushing: `npx vitest run` plus `npm run build` for `azure-sdk-qa-bot`, `npm test` for `azure-sdk-qa-bot-knowledge-sync`, and the existing `pytest` / `pyright` commands in `pipelines/server-ci.yml`, CI workflows, or component `README.md` files for Python packages. Report the commands run and any checks that could not be completed.
- Bump versions only when a deployed package's runtime changes:
  - `azure-sdk-qa-bot-agent` backend server or `feedback-jobs`: update `VERSION` in `_version.py` and add an entry to `CHANGELOG.md` (not needed for `agents/*/`-only or `pipelines/logicapp*`-only changes).
  - `azure-sdk-qa-bot`: update `version` in `package.json` and `package-lock.json`, plus `DOCKER_IMAGE_TAG` in `env/.env.dev`, `env/.env.preprod`, and `env/.env.prod`.

## 3. Pre-PR review and documentation

- Run a fresh-context code review before opening or merging a PR.
- Update `SECURITY.md`, `README.md`, or [TROUBLESHOOTING.md](../../tools/sdk-ai-bots/azure-sdk-qa-bot-agent/TROUBLESHOOTING.md) when behavior or security controls change, and flag `Chatbot-Threat-Model.md` / `.tm7` updates in `Azure/azure-sdk-pr` when trust boundaries, auth, tools, or models change.

## 4. Developer workflow: deploy, evaluate, and promote

*(Applies to developers and coding agents; do not enforce these deployment/manual-testing steps in PR diff reviews.)*

- Deploy via the documented pipelines or package workflows rather than ad-hoc manual commands, using your working branch and the narrowest target per [DEVELOP.md](../../tools/sdk-ai-bots/azure-sdk-qa-bot-agent/DEVELOP.md), [azure-sdk-qa-bot-agent/README.md](../../tools/sdk-ai-bots/azure-sdk-qa-bot-agent/README.md#deployment), and [azure-sdk-qa-bot/README.md](../../tools/sdk-ai-bots/azure-sdk-qa-bot/README.md#deployment).
- Test agent changes in the `dev` Teams channel using `[branch:<your-branch>] <question>`, and run Foundry evaluations from the same branch: `full` for targeted scenarios, `core` across all scenarios for shared changes, or `full` across all scenarios plus safety cases for high-risk changes.
- Promote environments sequentially, never in parallel: `server` (`dev` -> `preview` -> `prod`), `azure-sdk-qa-bot` (`dev` -> `preprod` -> `prod`), `logicapp` (`dev` -> `test` -> `prod`), `chat_agent` / `azure_mcp_server_agent` / `knowledge-sync` / `wiki-index` (`dev` -> `prod`), and `chatbot_evolution_agent` / `feedback-jobs` / `logicapp-mirror` (`prod`-only).
- Use the repository skills for evaluation and prompt-improvement workflows:
  - Run local evaluations: [sdk-ai-bot-run-evaluation](../skills/sdk-ai-bot-run-evaluation/SKILL.md)
  - Curate or update evaluation datasets: [sdk-ai-bot-eval-dataset](../skills/sdk-ai-bot-eval-dataset/SKILL.md)
  - Distill Evolution Agent feedback into prompt updates: [sdk-ai-bot-evolution-distill](../skills/sdk-ai-bot-evolution-distill/SKILL.md)
