---
description: "End-to-end development lifecycle and skill/instruction index for tools/sdk-ai-bots"
applyTo: "tools/sdk-ai-bots/**"
---

# Chatbot development workflow

Follow this lifecycle when implementing, testing, reviewing, or releasing changes under `tools/sdk-ai-bots/`.

## 1. Security, Responsible AI, and config checks (before coding)

- Review trust boundaries, identities/RBAC, routes, external endpoints, memory/LLM flows, and write policies against [sdk-ai-bots-security.instructions.md](./sdk-ai-bots-security.instructions.md) and [azure-sdk-qa-bot-agent/SECURITY.md](../../tools/sdk-ai-bots/azure-sdk-qa-bot-agent/SECURITY.md).
- Apply Microsoft Responsible AI checks: blocking guardrails and direct-AOAI filtering, bounded tool loops, metadata-only logs and PII/secret redaction, grounded citations with AI provenance footers, and fail-closed write/kill-switch controls.
- Follow [no-hardcoded-resources.instructions.md](./no-hardcoded-resources.instructions.md); read endpoints, IDs, and settings from Azure App Configuration or environment variables.

## 2. Implement and validate locally

- Follow [sdk-ai-bots-python.instructions.md](./sdk-ai-bots-python.instructions.md) for Python changes.
- Add unit tests for new behavior, error paths, and caller auth (`tests/route_auth_test.py` for backend routes; use `os.tmpdir()` in `azure-sdk-qa-bot-knowledge-sync/tests/`).
- Run local component checks before pushing (`pytest` and `pyright` for Python packages; `npm run build` and `npm test` for TypeScript packages).

## 3. Bump versions and changelog (modified packages only)

- **`azure-sdk-qa-bot-agent`:** Bump `VERSION` in `tools/sdk-ai-bots/azure-sdk-qa-bot-agent/_version.py` and update `CHANGELOG.md`.
- **`azure-sdk-qa-bot` (frontend):** Bump `version` in `package.json` and `package-lock.json`, and update `DOCKER_IMAGE_TAG` in `env/.env.dev`, `env/.env.preprod`, and `env/.env.prod`.
- Leave untouched packages unchanged.

## 4. Deploy to `dev`, test, and evaluate

- Always deploy via Azure DevOps CD pipelines (never ad-hoc local deploys) from your working branch with the narrowest target, following [DEVELOP.md](../../tools/sdk-ai-bots/azure-sdk-qa-bot-agent/DEVELOP.md) and [azure-sdk-qa-bot-agent/README.md](../../tools/sdk-ai-bots/azure-sdk-qa-bot-agent/README.md#deployment):
  - **Agent CD (`8159`):** Deploy modified hosted agent(s) with `environment=dev` (tags the Foundry version with `metadata.branchname`).
  - **Server CD (`8128`):** Deploy backend/WebJob changes with `environment=dev` and the narrowest `deploymentTarget` (`server`, `knowledge-sync`, `wiki-index`, or `all`).
  - **Logic App CD (`8177` / `logicapp-mirror-cd.yml`):** Deploy Logic App changes for the affected `team` and `environment`.
- Test agent changes in the `dev` Teams channel with `[branch:<your-branch>] <question>`, and run Foundry evaluations (`tools - azure-sdk-ai-bot-evaluation` from the same branch: `full` on affected scenarios, `core` for shared changes, `full` all + safety cases for high-risk changes).
- Use the repo skills when working on evaluations or Evolution Agent prompts:
  - Run local evaluations: [sdk-ai-bot-run-evaluation](../skills/sdk-ai-bot-run-evaluation/SKILL.md)
  - Curate or update evaluation datasets: [sdk-ai-bot-eval-dataset](../skills/sdk-ai-bot-eval-dataset/SKILL.md)
  - Distill Evolution Agent feedback into prompt updates: [sdk-ai-bot-evolution-distill](../skills/sdk-ai-bot-evolution-distill/SKILL.md)

## 5. Pre-PR review and sequential promotion

- Run a fresh-context code review before pushing or opening a PR, and update `SECURITY.md`, `README.md`, or [TROUBLESHOOTING.md](../../tools/sdk-ai-bots/azure-sdk-qa-bot-agent/TROUBLESHOOTING.md) (plus flag `Chatbot-Threat-Model.md` / `.tm7` updates in `Azure/azure-sdk-pr` if trust boundaries, auth, tools, or external destinations changed).
- Promote environments **sequentially** (`dev` -> `preview` -> `prod`, never in parallel); note `knowledge-sync` and `wiki-index` support `dev`/`prod` only, and `feedback-jobs` / `chatbot_evolution_agent` are `prod`-only.
