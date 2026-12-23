# Chatbot Super Agent pilot

This pilot tests one path: Teams message → Foundry Activity host → Responses API → plain text reply. It suggests a troubleshooting step from the current message only. It cannot inspect logs, open issues, assign owners, change code, or deploy services.

The pilot uses a separate Python environment because its native Activity dependencies differ from the backend dependencies.

## Run locally

Run the following commands in PowerShell 7 from this directory. Use Python 3.12 or 3.13 and an Azure CLI identity with access to the development Foundry project.

```powershell
python -m venv .venv
.\.venv\Scripts\Activate.ps1
python -m pip install -r requirements.txt
python -m pip install pytest pyright
$env:AZURE_AI_PROJECT_ENDPOINT = '<project-endpoint>'
$env:AZURE_AI_MODEL_DEPLOYMENT_NAME = '<model-deployment-name>'
$env:TEAMS_TENANT_ID = '<tenant-id>'
$env:TEAMS_PILOT_USER_IDS = '<comma-separated-user-object-ids>'
python main.py
```

The anonymous local server listens on loopback only. Do not expose it through a tunnel. In a second terminal, run the following check with a non-sensitive question. It uses the configured model and can incur inference charges.

```powershell
$message = @{
    type = 'message'; id = 'test-1'; channelId = 'msteams'
    serviceUrl = 'https://smba.trafficmanager.net/teams/'
    conversation = @{ id = 'test-chat'; conversationType = 'personal'; tenantId = $env:TEAMS_TENANT_ID }
    from = @{ id = 'pilot'; aadObjectId = $env:TEAMS_PILOT_USER_IDS.Split(',')[0] }
    recipient = @{ id = 'agent'; role = 'agenticUser' }
    deliveryMode = 'expectReplies'
    text = 'Introduce yourself. What should I check first if the chatbot stops responding?'
}
$reply = Invoke-RestMethod -Method Post -Uri 'http://127.0.0.1:8088/activity/messages' -ContentType 'application/json' -Body ($message | ConvertTo-Json -Depth 5)
$reply.activities.text
```

Expect one model-generated reply. `expectReplies` returns the reply in the HTTP response instead of sending it to Teams. A readiness check or HTTP 202 alone does not verify delivery.

Stop the server with Ctrl+C. Run the offline checks in the activated environment:

```powershell
python -m pytest tests -q
pyright --pythonversion 3.12 main.py tests
```

## Deploy

Use the existing [Agent CD pipeline](../../pipelines/agent-cd.yml) with `environment=dev` and `agentName=chatbot_super_agent`. The deployment script builds the isolated Dockerfile, applies the shared blocking guardrail, creates an Activity 2.0 hosted agent version, and marks the agent as a Microsoft 365 Digital Worker.

The development App Configuration store must define `AI_FOUNDRY_AGENT_COMPLETION_MODEL`, `TEAMS_TENANT_ID`, and `CHATBOT_SUPER_AGENT_PILOT_USER_IDS`. The pilot user setting accepts comma-separated Entra object IDs. Deployment fails when any required setting is absent.

An active hosted version is not a Teams publication. Publishing the blueprint, obtaining administrator approval, and hiring an Autopilot instance remain separate tenant operations.
