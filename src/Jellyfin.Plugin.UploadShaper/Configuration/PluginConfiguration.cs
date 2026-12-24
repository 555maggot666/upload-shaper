using System.Xml.Serialization;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.UploadShaper.Configuration;

/// <summary>
/// Plugin configuration; all bitrates in Mbps (1 Mbps = 1_000_000 bit/s).
/// Lists are arrays: XmlSerializer appends the file values to the defaults of a prefilled list property, arrays are replaced.
/// Unknown elements are ignored when loading.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    public PluginConfiguration()
    {
        LimitsMbps = new double[] { 10, 6, 4 };
        UnlimitedDownloadUserIds = Array.Empty<string>();
    }

    public bool Enabled { get; set; } = true;

    public double UploadCapacityMbps { get; set; } = 30;

    public double SafetyReserveMbps { get; set; } = 3;

    [XmlArray("LimitsMbps")]
    [XmlArrayItem("Mbps")]
    public double[] LimitsMbps { get; set; }

    /// <summary>JSON source for the current upload; empty = no measurement.</summary>
    public string MeasurementUrl { get; set; } = string.Empty;

    public int AveragingWindowSeconds { get; set; } = 60;

    public int GraceSeconds { get; set; } = 30;

    /// <summary>A stream paused this long no longer reserves bandwidth until it resumes; 0 = never.</summary>
    public int ReleasePausedAfterMinutes { get; set; } = 10;

    /// <summary>Direct downloads of remote clients share one bandwidth budget.</summary>
    public bool LimitDownloads { get; set; } = true;

    /// <summary>Minimum for all downloads together; null = 4, at most the maximum.</summary>
    public double? DownloadMinMbps { get; set; }

    /// <summary>Maximum for all downloads together; null = 20, at most the upload capacity.</summary>
    public double? DownloadMaxMbps { get; set; }

    /// <summary>
    /// Ids of the users whose downloads are never limited. Strings, not Guids: one unreadable Guid would make
    /// the whole file fail to load.
    /// </summary>
    [XmlArray("UnlimitedDownloadUserIds")]
    [XmlArrayItem("UserId")]
    public string[] UnlimitedDownloadUserIds { get; set; }

    /// <summary>
    /// Fixed low limits for new streams and all limited downloads together. Only changed by the switch
    /// (<see cref="Plugin.SetBandwidthSaver"/>), a normal save keeps it.
    /// </summary>
    public bool BandwidthSaver { get; set; }

    /// <summary>Limit of each new stream in bandwidth saver mode; null = 2.5, at most the upload capacity.</summary>
    public double? BandwidthSaverStreamMbps { get; set; }

    /// <summary>All limited downloads together in bandwidth saver mode; null = 3, at most the upload capacity.</summary>
    public double? BandwidthSaverDownloadMbps { get; set; }

    /// <returns>A copy that differs only in <see cref="BandwidthSaver"/>; the lists are shared.</returns>
    public PluginConfiguration WithBandwidthSaver(bool enabled)
    {
        var copy = (PluginConfiguration)MemberwiseClone();
        copy.BandwidthSaver = enabled;
        return copy;
    }
}
