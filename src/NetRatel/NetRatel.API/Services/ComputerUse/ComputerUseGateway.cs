using NetRatel.API.Gateway;
using NetRatel.Application.Presence;
using NetRatel.Shared.Contracts.ComputerUse;

namespace NetRatel.API.Services.ComputerUse;

public interface IComputerUseGateway
{
    Task<ComputerUseResult> ExecuteAsync(ClientKey client, Guid connectionId, ulong connectionEpoch,
        ComputerUseCommand command, CancellationToken cancellationToken);
}

/// <summary>Uses the authenticated Akka presence fence and the existing agent-only control transport.</summary>
public sealed class ComputerUseGateway(IAgentControlSessionRegistry controls, IClientPresenceRouter presence,
    TimeProvider timeProvider) : IComputerUseGateway
{
    internal static bool HasAuthority(ClientPresenceSnapshot snapshot, ClientKey client, DateTimeOffset now) =>
        snapshot.Client == client && snapshot.IsAuthoritative && snapshot.Status == ClientPresenceStatus.Online &&
        snapshot.ConnectionEpoch is > 0 && snapshot.ConnectionId is { } id && id != Guid.Empty &&
        snapshot.AuthenticationExpiresAtUtc > now;

    public async Task<ComputerUseResult> ExecuteAsync(ClientKey client, Guid connectionId, ulong connectionEpoch,
        ComputerUseCommand command, CancellationToken cancellationToken)
    {
        if (ComputerUseValidation.ValidateCommand(command) is { } code)
            return ComputerUseResult.Refused(command, code);
        var now = timeProvider.GetUtcNow();
        if (command.ExpiresAtUtc <= now) return ComputerUseResult.Refused(command, "session_expired");
        var snapshot = await presence.GetSnapshotAsync(client, cancellationToken).ConfigureAwait(false);
        now = timeProvider.GetUtcNow();
        if (!HasAuthority(snapshot, client, now) || snapshot.ConnectionId != connectionId ||
            snapshot.ConnectionEpoch != checked((long)connectionEpoch))
            return ComputerUseResult.Refused(command, "presence_changed");
        if (command.ExpiresAtUtc <= now) return ComputerUseResult.Refused(command, "session_expired");
        var deadline = command.ExpiresAtUtc < snapshot.AuthenticationExpiresAtUtc!.Value
            ? command.ExpiresAtUtc : snapshot.AuthenticationExpiresAtUtc.Value;
        var timeout = TimeSpan.FromSeconds(Math.Min(30, (deadline - now).TotalSeconds));
        try
        {
            return await controls.RequestComputerUseAsync(client, connectionId, connectionEpoch, command,
                timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (AgentControlSessionUnavailableException)
        {
            return ComputerUseResult.Refused(command, "computer_use_unavailable");
        }
        catch (OperationCanceledException)
        {
            return new(ComputerUseContract.Version, command.OperationId, command.SessionId,
                ComputerUseStatuses.Unknown, "execution_interrupted", Provider: command.Provider,
                MayHaveApplied: command.Operation == ComputerUseOperations.Act);
        }
    }
}
