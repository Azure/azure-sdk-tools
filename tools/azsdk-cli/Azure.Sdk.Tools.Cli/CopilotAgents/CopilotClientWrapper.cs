using Microsoft.Copilot;

namespace Azure.Sdk.Tools.Cli.CopilotAgents;

/// <summary>
/// Production wrapper that delegates to the actual CopilotClient.
/// </summary>
public class CopilotClientWrapper(CopilotClient client) : ICopilotClientWrapper
{
    public async Task<ICopilotSessionWrapper> CreateSessionAsync(
        CreateSessionOptions options,
        CancellationToken cancellationToken = default)
    {
        var session = await client.CreateSessionAsync(options, cancellationToken);
        return new CopilotSessionWrapper(session);
    }

    public async Task<CopilotAuthStatus> GetAuthStatusAsync(CancellationToken cancellationToken = default)
    {
        var authStatus = await client.GetAuthStatusAsync(cancellationToken);
        return new CopilotAuthStatus(authStatus.IsAuthenticated);
    }
}
