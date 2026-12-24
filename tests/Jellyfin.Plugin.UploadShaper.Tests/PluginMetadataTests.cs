using System.Text.Json;
using System.Text.RegularExpressions;
using MediaBrowser.Model.Updates;
using Xunit;

namespace Jellyfin.Plugin.UploadShaper.Tests;

/// <summary>The values the plugin and its page repeat must match build.yaml.</summary>
[Collection(PluginConfigurationTests.Collection)]
public sealed class PluginMetadataTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("us-metadata-").FullName;
    private readonly Plugin _plugin;

    public PluginMetadataTests() => _plugin = PluginConfigurationTests.Create(_directory);

    public void Dispose() => Directory.Delete(_directory, true);

    [Fact]
    public void Id_name_and_version_match_the_build_file()
    {
        Assert.Equal(Guid.Parse(BuildValue("guid")), _plugin.Id);
        Assert.Equal(BuildValue("name"), _plugin.Name);
        Assert.Equal(Version.Parse(BuildValue("version")), typeof(Plugin).Assembly.GetName().Version);
    }

    [Fact]
    public void The_configuration_page_is_registered_and_matches_the_build_file()
    {
        var page = Assert.Single(_plugin.GetPages());
        Assert.Equal("UploadShaper", page.Name);
        Assert.Equal(BuildValue("name"), page.DisplayName);

        var html = Resource(typeof(Plugin), page.EmbeddedResourcePath);
        Assert.Contains($"var PLUGIN_ID = '{BuildValue("guid")}';", html);
        Assert.Contains($"<title>{BuildValue("name")}</title>", html);
        Assert.Contains($"data-title=\"{BuildValue("name")}\"", html);
    }

    [Fact]
    public void The_checked_in_manifest_is_a_valid_plugin_repository()
    {
        var packages = JsonSerializer.Deserialize<PackageInfo[]>(Resource(typeof(PluginMetadataTests), "manifest.json"));
        var package = Assert.Single(packages!);
        Assert.Equal(Guid.Parse(BuildValue("guid")), package.Id);
        Assert.Equal(BuildValue("imageUrl"), package.ImageUrl);

        var versions = package.Versions.Select(entry => Version.Parse(entry.Version)).ToList();
        Assert.All(versions, version => Assert.True(version.Revision >= 0, $"{version} does not have four parts"));
        Assert.Equal(versions.Distinct().OrderDescending(), versions);
    }

    private static string BuildValue(string key)
    {
        var match = Regex.Match(Resource(typeof(PluginMetadataTests), "build.yaml"), $"(?m)^{key}: \"(.+)\"");
        Assert.True(match.Success, $"build.yaml has no {key}");
        return match.Groups[1].Value;
    }

    private static string Resource(Type assemblyOf, string name)
    {
        using var stream = assemblyOf.Assembly.GetManifestResourceStream(name);
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
