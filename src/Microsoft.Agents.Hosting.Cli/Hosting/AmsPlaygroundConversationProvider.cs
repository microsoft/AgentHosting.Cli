using Microsoft.Agents.Hosting.Cli.Core.Operations;
using Microsoft.Agents.Hosting.Cli.Core.Playground;

namespace Microsoft.Agents.Hosting.Cli.Hosting;

/// <summary>Creates a hosted Direct Line conversation for a playground launch through AMS.</summary>
internal sealed class AmsPlaygroundConversationProvider
{
    private const string DirectLineChannel = "directline";

    private readonly Func<AgentDeploymentAmsChannelTokenRequest, CancellationToken, Task<DeploymentResult<DeploymentChannelToken>>> _issueToken;
    private readonly Func<DateTimeOffset> _utcNow;

    public AmsPlaygroundConversationProvider(
        Func<AgentDeploymentAmsChannelTokenRequest, CancellationToken, Task<DeploymentResult<DeploymentChannelToken>>> issueToken,
        Func<DateTimeOffset> utcNow)
    {
        _issueToken = issueToken ?? throw new ArgumentNullException(nameof(issueToken));
        _utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
    }

    public async Task<PlaygroundConnection> CreateAsync(PlaygroundRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var userId = $"dl_{Guid.NewGuid():D}";
        var issuedAtUtc = _utcNow();
        var result = await _issueToken(new AgentDeploymentAmsChannelTokenRequest
        {
            AgentId = request.AgentId,
            AgentName = request.AgentName,
            DeploymentId = request.DeploymentId,
            DeploymentName = request.DeploymentName,
            EnvironmentId = request.EnvironmentId,
            ChannelName = DirectLineChannel,
            SiteName = request.SiteName,
            UserId = userId,
        }, cancellationToken).ConfigureAwait(false);

        var session = result.Payload ?? throw new PlaygroundLaunchException(
            PlaygroundLaunchFailureKind.InvalidTarget,
            "The hosted playground conversation could not be created.",
            "Verify the hosted agent and deployment, then try again.");
        var conversation = new PlaygroundConnection.Conversation(session, userId, issuedAtUtc);
        PlaygroundConversationHandoff.Validate(conversation, _utcNow());
        return conversation;
    }
}
