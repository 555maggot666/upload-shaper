namespace Jellyfin.Plugin.UploadShaper.Core;

/// <summary>How a restart ended.</summary>
public enum RestartResult
{
    /// <summary>A new limit was requested and the new playback was reported.</summary>
    Confirmed,

    /// <summary>A new limit was requested, but the new playback was not reported in time.</summary>
    NotReported,

    /// <summary>No new limit was requested; the reservation is as it was.</summary>
    NoRequest,

    /// <summary>The stream was told to stop while the restart was pending.</summary>
    Stopped,

    /// <summary>The command could not be sent and no new limit was requested; the reservation is as it was.</summary>
    SendFailed,
}

/// <summary>
/// A restart that waits for the client. Created, changed and completed only by the <see cref="ReservationAllocator"/>,
/// under its lock; see <see cref="ReservationAllocator.BeginRestart"/>.
/// </summary>
public sealed class PendingRestart
{
    // Completed under the allocator's lock, so continuations must not run inline.
    private readonly TaskCompletionSource<RestartResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal PendingRestart(SessionKey session, Guid itemId, string? oldPlaySessionId)
    {
        Session = session;
        ItemId = itemId;
        OldPlaySessionId = oldPlaySessionId;
    }

    public SessionKey Session { get; }

    public Guid ItemId { get; }

    public Task<RestartResult> Completion => _completion.Task;

    /// <summary>The play that is to be replaced; null = unknown.</summary>
    internal string? OldPlaySessionId { get; }

    /// <summary>The client has asked for a new limit.</summary>
    internal bool Requested { get; set; }

    internal void Complete(RestartResult result) => _completion.SetResult(result);
}
