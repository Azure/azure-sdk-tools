---
applyTo: "tools/sdk-ai-bots/**/*.py"
---

# Chatbot Python changes

Read and apply the shared [Python coding guidelines](../../tools/sdk-ai-bots/docs/python-coding-guidelines.md) before generating or modifying Python code in this subtree. The same standards apply to human-written and agent-generated code.

- Keep changes focused. Explain unresolved conflicts with legacy code instead of silently changing behavior or performing unrelated refactoring.
- Run the affected component's existing checks (see its `README.md` or CI workflow) and add focused behavioral tests. Report the commands run and any checks that could not be completed.
