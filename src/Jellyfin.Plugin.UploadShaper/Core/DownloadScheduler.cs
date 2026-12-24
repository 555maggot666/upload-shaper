namespace Jellyfin.Plugin.UploadShaper.Core;

/// <summary>One download known to a <see cref="DownloadScheduler"/>.</summary>
public sealed class DownloadFlow
{
    internal DownloadFlow(Guid userId) => UserId = userId;

    public Guid UserId { get; }

    internal long Start { get; set; }

    internal long Finish { get; set; }

    /// <summary>Size of the waiting request, 0 = not waiting.</summary>
    internal int Waiting { get; set; }
}

/// <summary>
/// Shares one budget between downloads: equally between users first, then equally between the downloads of a user
/// (start-time fair queueing, virtual time in bytes). A share that is not asked for goes to the others.
/// Not thread-safe; time is a monotonic value passed in.
/// </summary>
public sealed class DownloadScheduler
{
    /// <summary>How far behind a user or download may fall and still catch up; covers short write delays.</summary>
    public const long CreditBytes = 256 * 1024;

    // Unused send time that may be caught up, so that a late timer does not lower the rate.
    private static readonly TimeSpan Burst = TimeSpan.FromMilliseconds(50);

    // Users stay after their last download: reconnecting must not earn new credit. One entry per Jellyfin user at most.
    private readonly Dictionary<Guid, User> _users = new();
    private long _virtualTime;
    private TimeSpan _freeAt;

    /// <summary>When the next grant is possible (may be in the past); null = nobody is waiting.</summary>
    public TimeSpan? NextGrantAt => _users.Values.Any(u => u.IsWaiting) ? _freeAt : null;

    /// <summary>Forgets send time booked ahead, so that a former small budget does not keep blocking.</summary>
    public void ResetPacing(TimeSpan now)
    {
        if (_freeAt > now)
        {
            _freeAt = now;
        }
    }

    public DownloadFlow Open(Guid userId)
    {
        if (!_users.TryGetValue(userId, out var user))
        {
            _users[userId] = user = new User();
        }

        var flow = new DownloadFlow(userId);
        user.Flows.Add(flow);
        return flow;
    }

    /// <summary>Removes the download, waiting or not. Closing twice does nothing.</summary>
    public void Close(DownloadFlow flow)
    {
        ArgumentNullException.ThrowIfNull(flow);
        flow.Waiting = 0;
        _users[flow.UserId].Flows.Remove(flow);
    }

    /// <summary>The download waits to send <paramref name="bytes"/>; only one request per download at a time.</summary>
    public void Request(DownloadFlow flow, int bytes)
    {
        ArgumentNullException.ThrowIfNull(flow);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        var user = _users[flow.UserId];
        if (flow.Waiting > 0 || !user.Flows.Contains(flow))
        {
            throw new InvalidOperationException("The download is closed or already waiting.");
        }

        if (!user.IsWaiting)
        {
            user.Start = Math.Max(_virtualTime - CreditBytes, user.Finish);
        }

        flow.Start = Math.Max(user.VirtualTime - CreditBytes, flow.Finish);
        flow.Waiting = bytes;
    }

    /// <summary>Withdraws the waiting request, if any; nothing is charged.</summary>
    public void Cancel(DownloadFlow flow)
    {
        ArgumentNullException.ThrowIfNull(flow);
        flow.Waiting = 0;
    }

    /// <summary>
    /// Grants the next waiting request and returns its download; null if nobody waits or the budget is used up until
    /// <see cref="NextGrantAt"/>. Call repeatedly until it returns null.
    /// </summary>
    public DownloadFlow? TryGrant(TimeSpan now, long budgetBps)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(budgetBps);
        if (_freeAt > now)
        {
            return null;
        }

        var user = _users.Values.Where(u => u.IsWaiting).MinBy(u => u.Start);
        if (user is null)
        {
            return null;
        }

        var flow = user.Flows.Where(f => f.Waiting > 0).MinBy(f => f.Start)!;
        var bytes = flow.Waiting;
        flow.Waiting = 0;

        // Never backwards: a late joiner with credit must not hand further credit to the next one.
        _virtualTime = Math.Max(_virtualTime, user.Start);
        user.VirtualTime = Math.Max(user.VirtualTime, flow.Start);
        user.Finish = user.Start += bytes;
        flow.Finish = flow.Start + bytes;

        var earliest = now - Burst;
        _freeAt = (_freeAt > earliest ? _freeAt : earliest) + TimeSpan.FromSeconds(bytes * 8d / budgetBps);
        return flow;
    }

    private sealed class User
    {
        public List<DownloadFlow> Flows { get; } = new();

        public long Start { get; set; }

        public long Finish { get; set; }

        public long VirtualTime { get; set; }

        public bool IsWaiting => Flows.Exists(f => f.Waiting > 0);
    }
}
