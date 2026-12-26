using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;
using JellyfinPlayMethod = MediaBrowser.Model.Session.PlayMethod;

namespace Jellyfin.Plugin.UploadShaper.Services;

/// <summary>The Jellyfin queries of the status response (behind an interface so that the mapping is testable without a Jellyfin runtime).</summary>
public interface IStatusLookup
{
    /// <summary>Series and episode info plus image tag; null if the item is missing or the query fails.</summary>
    ItemDetails? GetItemDetails(Guid itemId);

    /// <summary>Playing sessions with play method and position; sessions without a device or item are left out.</summary>
    IReadOnlyList<PlaybackSession> GetPlayback();
}

/// <param name="Name">Title of the item itself (for an episode the episode title).</param>
/// <param name="ImageItemId">The series for an episode, else the item itself; null = no image.</param>
/// <param name="ImageTag">Image tag of <paramref name="ImageItemId"/>; null = no image.</param>
public sealed record ItemDetails(string? Name, string? SeriesName, int? Season, int? Episode, Guid? ImageItemId, string? ImageTag);

public enum PlaybackMethod { DirectPlay, DirectStream, Transcode }

/// <param name="Method">Null = not known.</param>
/// <param name="VideoDirect">Transcode only: the video is not re-encoded; else null.</param>
/// <param name="TargetBps">Transcode only: target bitrate of the transcode (bit/s); null = unknown.</param>
/// <param name="Paused">The state in the player.</param>
/// <param name="PositionTicks">Estimated for now; null = unknown.</param>
/// <param name="RunTimeTicks">Runtime of the item; null = unknown.</param>
public sealed record PlaybackSession(
    Guid UserId, string DeviceId, Guid ItemId, PlaybackMethod? Method, bool? VideoDirect, long? TargetBps,
    bool Paused, long? PositionTicks, long? RunTimeTicks);

public sealed class StatusLookup : IStatusLookup
{
    private readonly ILibraryManager _library;
    private readonly IImageProcessor _images;
    private readonly ISessionManager _sessions;
    private readonly PlaybackTracker _tracker;
    private readonly ILogger<StatusLookup> _logger;
    private readonly LogThrottle _throttle = new();

    public StatusLookup(ILibraryManager library, IImageProcessor images, ISessionManager sessions, PlaybackTracker tracker, ILogger<StatusLookup> logger)
    {
        _library = library;
        _images = images;
        _sessions = sessions;
        _tracker = tracker;
        _logger = logger;
    }

    public ItemDetails? GetItemDetails(Guid itemId)
    {
        try
        {
            if (_library.GetItemById(itemId) is not { } item)
            {
                return null;
            }

            if (item is Episode episode)
            {
                var series = episode.Series ?? _library.GetItemById(episode.SeriesId) as Series;
                var (imageId, tag) = PrimaryImage(series);
                return new ItemDetails(item.Name, series?.Name ?? episode.SeriesName, episode.ParentIndexNumber, episode.IndexNumber, imageId, tag);
            }

            var (id, itemTag) = PrimaryImage(item);
            return new ItemDetails(item.Name, null, null, null, id, itemTag);
        }
        catch (Exception ex)
        {
            if (_throttle.ShouldLog("item" + ex.GetType().Name + ex.Message))
            {
                _logger.LogWarning(ex, "Upload Shaper: Could not read the details of item {ItemId}, the status view omits cover and series info.", itemId);
            }

            return null;
        }
    }

    public IReadOnlyList<PlaybackSession> GetPlayback()
    {
        var result = new List<PlaybackSession>();
        try
        {
            foreach (var session in _sessions.Sessions)
            {
                try
                {
                    if (session.DeviceId is null || _tracker.Of(session) is not { } playback)
                    {
                        continue;
                    }

                    var transcode = playback.Method == JellyfinPlayMethod.Transcode;
                    result.Add(new PlaybackSession(
                        session.UserId,
                        session.DeviceId,
                        playback.Item.Id,
                        playback.Method switch
                        {
                            null => null,
                            JellyfinPlayMethod.Transcode => PlaybackMethod.Transcode,
                            JellyfinPlayMethod.DirectStream => PlaybackMethod.DirectStream,
                            _ => PlaybackMethod.DirectPlay,
                        },
                        transcode ? session.TranscodingInfo?.IsVideoDirect : null,
                        transcode ? session.TranscodingInfo?.Bitrate : null,
                        playback.Paused,
                        playback.PositionTicks,
                        playback.RunTimeTicks));
                }
                catch (Exception ex)
                {
                    LogSessions(ex);
                }
            }
        }
        catch (Exception ex)
        {
            LogSessions(ex);
        }

        return result;
    }

    private void LogSessions(Exception ex)
    {
        if (_throttle.ShouldLog("sessions" + ex.GetType().Name + ex.Message))
        {
            _logger.LogWarning(ex, "Upload Shaper: Could not read the sessions for the status view, the play method and the position are omitted.");
        }
    }

    // A failing image tag only drops the cover; series name, season and episode are kept.
    private (Guid? ItemId, string? Tag) PrimaryImage(BaseItem? item)
    {
        if (item is null)
        {
            return (null, null);
        }

        try
        {
            if (!item.HasImage(ImageType.Primary, 0))
            {
                return (null, null);
            }

            var tag = _images.GetImageCacheTag(item, item.GetImageInfo(ImageType.Primary, 0));
            return string.IsNullOrEmpty(tag) ? (null, null) : (item.Id, tag);
        }
        catch (Exception ex)
        {
            if (_throttle.ShouldLog("image" + ex.GetType().Name + ex.Message))
            {
                _logger.LogWarning(ex, "Upload Shaper: Could not read the image tag of item {ItemId}, the status view omits the cover.", item.Id);
            }

            return (null, null);
        }
    }
}
