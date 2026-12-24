using System.Globalization;
using Jellyfin.Plugin.UploadShaper.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.UploadShaper;

/// <summary>Upload Shaper: limits the streaming bitrate of remote clients to what fits into the free upload.</summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    // Saving and the switch both replace the configuration; neither may undo the other.
    private readonly object _configurationLock = new();

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override Guid Id => new("6f0d3a52-8c1e-4b7a-9d24-5e7b1c9a3f68");

    public override string Name => "Upload Shaper";

    public override string Description =>
        "Gives each new remote stream the highest stream limit that fits into the free upload bandwidth.";

    /// <summary>A normal save: everything but the bandwidth saver switch, which a page loaded earlier may have outdated.</summary>
    public override void UpdateConfiguration(BasePluginConfiguration configuration)
    {
        lock (_configurationLock)
        {
            if (configuration is PluginConfiguration config)
            {
                config.BandwidthSaver = Configuration.BandwidthSaver;
            }

            var previous = Configuration;
            try
            {
                base.UpdateConfiguration(configuration);
            }
            catch
            {
                // The base class takes over before it saves: the switch must not store unsaved settings later.
                Configuration = previous;
                throw;
            }
        }
    }

    /// <summary>
    /// Switches the bandwidth saver, stores it and applies it. If storing fails it throws and nothing changes.
    /// </summary>
    /// <returns>False if it already was in that state.</returns>
    public bool SetBandwidthSaver(bool enabled)
    {
        lock (_configurationLock)
        {
            if (Configuration.BandwidthSaver == enabled)
            {
                return false;
            }

            var changed = Configuration.WithBandwidthSaver(enabled);
            SaveConfiguration(changed);
            Configuration = changed;
            ConfigurationChanged?.Invoke(this, changed);
            return true;
        }
    }

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = "UploadShaper",
            EmbeddedResourcePath = string.Format(CultureInfo.InvariantCulture, "{0}.Configuration.configPage.html", GetType().Namespace),
            EnableInMainMenu = true,
            MenuSection = "server",
            DisplayName = "Upload Shaper"
        };
    }
}
