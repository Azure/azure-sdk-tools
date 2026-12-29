# Chatbot Super Agent

The Chatbot Super Agent is the engineering coordinator in **Weekly Sync up: Teams Chatbot**. It picks up chatbot engineering problems, investigates linked evidence, routes the work, and verifies the real outcome. Engineers, Evolution, and deployment owners still own the fix.

The diagrams describe the full design. The [MVP scope](#mvp-scope) defines which capabilities the internal Teams deployment supports.

## Team collaboration

| Teams surface | Role |
| --- | --- |
| **Weekly Sync up: Teams Chatbot** | Primary workspace for requests, triage, assignments, status, and decisions |
| **Chatbot-onboarded Azure SDK channels** | Real user questions, chatbot replies, and source context from every channel where the chatbot is onboarded |
| **Azure SDK QA Bot** | Development environment for reproduction and validation |
| **Azure SDK Q&A Bot Testing** | Testing environment for validation before production rollout |
| **Weekly Chatbot Deployment Sync** | Deployment, identity, permission, and infrastructure ownership |

The Super Agent silently observes an approved set of chatbot-onboarded channels. Human messages can start a candidate case without an `@mention`. Teams does not deliver messages authored by other bots, so scoped Microsoft Graph readers retrieve the QA Bot reply and the rest of the source thread.

The agent reports proactive findings only in **Weekly Sync up: Teams Chatbot**. It does not reply in source channels or contact support users. Team members can also assign a case directly in the internal group.

## Teams experience

![Chatbot Super Agent Teams experience](images/chatbot-super-agent/agent-experience.svg)

- In an onboarded channel, the agent can recognize a possible chatbot problem without an `@mention`. It reads the complete thread, investigates silently, and reports a concise finding in the internal team group.
- A teammate can `@` the agent in the internal team group and ask it to investigate a linked case. The agent confirms once, works quietly, and returns with findings or one required question.
- A teammate can ask for the current result, blocker, owner, or next check. The agent does not send routine progress updates.

Intent recognition decides whether a source conversation contains a possible chatbot problem. Product policy controls which channels the agent may observe and which actions it may take. Proactive findings become visible only in the internal team group.

## Work routing

| Work | Owner and Super Agent behavior |
| --- | --- |
| Chatbot answer quality, feedback, or stale knowledge | Evolution owns remediation. The Super Agent invokes Evolution for an exact linked QA record, returns the result, and follows existing work |
| Runtime, security, or service defect | A verified engineer owns the fix. The Super Agent may create one issue and assign that owner when authorized |
| Deployment, identity, or permission problem | The deployment owner handles the change. The Super Agent gathers evidence and verifies the deployed outcome |
| Review or test request | The Super Agent returns analysis. It creates no issue unless the investigation confirms a defect |

The Super Agent can invoke the Chatbot Evolution Agent through one bounded tool. It does not edit code, create or merge pull requests, deploy, reassign existing issues, or change issue status directly.

## Architecture

![Chatbot Super Agent runtime architecture](images/chatbot-super-agent/agent-architecture.svg)

A Microsoft Foundry Hosted Agent runs as an Agent 365 Group Autopilot across the internal team group and an approved set of chatbot-onboarded channels. The blueprint uses `publishAsAutopilot: true`, `publishScope: "Tenant"`, and `canRespondWithoutMention: true`. User messages arrive through `ActivityAgentServerHost` using Activity Protocol 2.0. Teams does not deliver messages authored by other bots, so scoped Microsoft Graph readers retrieve the QA Bot reply and supporting records.

Onboarded channels are observation surfaces. **Weekly Sync up: Teams Chatbot** is the coordination and reporting surface. The agent does not post proactive findings in source channels.

The application validates every model decision and keeps credentials, arbitrary queries, and side effects outside the model's control. It rechecks source and audience permissions before each read or reply. The Evolution tool accepts only an exact `teams_channel:` QA record from the teammate's message and calls one configured agent version through least-privilege Foundry access. Evolution retains its own destination and write-policy controls. Private evidence never enters a public issue.

## Task lifecycle

![Chatbot Super Agent task lifecycle](images/chatbot-super-agent/case-lifecycle.svg)

Every accepted request or recognized concern becomes one durable task.

- The task starts in `queued`, moves to `investigating`, and produces `findings_ready`.
- An analysis-only task reports or records its findings and closes.
- Work that needs answer-quality remediation invokes Evolution and waits for its background response. Other work routes to a verified owner or one authorized GitHub issue.
- A Foundry Routine resumes the task when a check is due. The agent verifies the actual chatbot behavior in the relevant dev or testing environment, reports the outcome, and closes.
- A task can pause for one required answer. Closed, cancelled, and failed tasks do not reopen on late events.

`FoundryStateStore` preserves completed steps across waits and restarts. External writes use idempotency keys and result reconciliation, so an uncertain GitHub response never creates a second issue.

## MVP scope

An allowlisted teammate sends the agent a direct Teams message. The agent suggests who should handle the problem and one safe next check, or asks for one missing detail.

The Activity validation deployment uses the separate `chatbot-super-agent-activity-poc` resource with a standard Teams agent identity to test direct delivery and long-running execution independently from Autopilot identity. The existing `chatbot-super-agent` resource retains its immutable Autopilot classification. The validation agent ignores group messages and does not validate continuous group monitoring.

The MVP has one action tool and no persistent case or conversation state. Every accepted direct message starts a one-shot resilient task. A task completing within five seconds returns one normal reply; a slower task receives a friendly acknowledgement and sends its result proactively in the same chat. The task input includes the Activity SDK's filtered proactive-conversation record so a recovered task can deliver its result after the original process exits.

Normal messages run the bounded triage model call. When an authorized teammate reports a potentially wrong QA Bot answer and includes an exact `teams_channel:` QA record ID, the model can select `analyze_chatbot_case` without the teammate naming Evolution. Deterministic code validates the record reference and invokes the fixed production Evolution Agent as a stored background response. The task polls for at most ten minutes and returns a bounded result with only approved issue links. The Super Agent does not directly create or update GitHub or Azure DevOps work items.

`long-running-probe` remains a synthetic three-phase task for about 75 seconds. The validation agent does not observe source channels or retrieve live evidence except through the Evolution result. A recovered task can start a new Evolution request because the background response ID is not durable task state, so the MVP does not claim exact-once recovery for this delegation. See [development and deployment](../azure-sdk-qa-bot-agent/DEVELOP.md#chatbot-super-agent) for setup.

## Proactive discovery pilot

One development instance joins **Weekly Sync up: Teams Chatbot** and observes an allowlist of chatbot-onboarded channels. The pilot supports direct internal requests and silent, intent-driven discovery. All proactive findings are reported only in the internal team group. The team reviews the recorded work before enabling issue creation.

The pilot succeeds when unrelated messages start no task, investigations route to the correct owner, existing Evolution work and issues are reused, follow-up checks verify the real outcome, and retries do not duplicate completed steps or issues.

## References

- [Superagent philosophy](https://github.com/deepseek-ai/dsh-superagent-prototype/blob/main/docs/000-philosophy.md)
- [Autopilot identity and scope](https://learn.microsoft.com/azure/foundry/agents/concepts/autopilot-overview)
- [Build and publish an Autopilot](https://learn.microsoft.com/azure/foundry/agents/how-to/agent-365)
- [Foundry Routines](https://learn.microsoft.com/azure/foundry/agents/concepts/routines)
- [Python Routines Autopilot sample](https://github.com/microsoft-foundry/foundry-samples/tree/main/samples/python/autopilot-agents/routines)
- [Long-running Hosted Agent resilience](https://learn.microsoft.com/azure/foundry/agents/concepts/long-running-agent-resilience)
- [Manage long-running task state](https://learn.microsoft.com/azure/foundry/agents/how-to/manage-task-state)
- [Chatbot troubleshooting guide](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/azure-sdk-qa-bot-agent/TROUBLESHOOTING.md)
- [Evolution Agent design](https://github.com/Azure/azure-sdk-tools/blob/main/tools/sdk-ai-bots/docs/chatbot-evolution-agent-design.md)
