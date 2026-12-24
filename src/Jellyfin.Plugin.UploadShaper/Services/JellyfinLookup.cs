using System.Net;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UploadShaper.Services;

/// <summary>The Jellyfin queries the filter needs (behind an interface so that the filter is testable without a Jellyfin runtime).</summary>
public interface IJellyfinLookup
{
    /// <summary>Not in the local network.</summary>
    bool IsRemote(IPAddress address);

    string GetUserName(Guid userId);

    /// <summary>Title and source bitrate (bit/s, null = unknown); null if the item does not exist.</summary>
    ItemSummary? GetItem(Guid itemId, string? mediaSourceId);
}

public sealed record ItemSummary(string Name, long? SourceBps);

public sealed class JellyfinLookup : IJellyfinLookup
{
    private readonly INetworkManager _network;
    private readonly ILibraryManager _library;
    private readonly IMediaSourceManager _mediaSources;
    private readonly IUserManager _users;
    private readonly ILogger<JellyfinLookup> _logger;
    private readonly LogThrottle _throttle = new();

    public JellyfinLookup(
        INetworkManager network,
        ILibraryManager library,
        IMediaSourceManager mediaSources,
        IUserManager users,
        ILogger<JellyfinLookup> logger)
    {
        _network = network;
        _library = library;
        _mediaSources = mediaSources;
        _users = users;
        _logger = logger;
    }

    public bool IsRemote(IPAddress address) => !_network.IsInLocalNetwork(address);

    public string GetUserName(Guid userId) => _users.GetUserById(userId)?.Username ?? string.Empty;

    public ItemSummary? GetItem(Guid itemId, string? mediaSourceId)
    {
        var item = _library.GetItemById(itemId);
        if (item is null)
        {
            return null;
        }

        long? sourceBps = null;
        try
        {
            var sources = _mediaSources.GetStaticMediaSources(item, false);
            var source = sources.FirstOrDefault(s => !string.IsNullOrEmpty(mediaSourceId) && string.Equals(s.Id, mediaSourceId, StringComparison.OrdinalIgnoreCase))
                ?? sources.FirstOrDefault();
            sourceBps = source?.Bitrate;
        }
        catch (Exception ex)
        {
            if (_throttle.ShouldLog(ex.GetType().Name + ex.Message))
            {
                _logger.LogWarning(ex, "Upload Shaper: Could not determine the source bitrate of {Item}, it is treated as unknown.", item.Name);
            }
        }

        return new ItemSummary(item.Name ?? string.Empty, sourceBps is > 0 ? sourceBps : null);
    }
}
