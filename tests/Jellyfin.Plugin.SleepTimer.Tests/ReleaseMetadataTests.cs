using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.SleepTimer.Tests;

/// <summary>
/// Guards the release metadata that fails quietly when it drifts: a GUID that differs
/// from Plugin.Id installs as a second plugin, a version that differs between the
/// project and the manifest advertises an update that never arrives, and the config
/// page's copies of the grace cap and the install key must match the code they mirror.
/// </summary>
public class ReleaseMetadataTests
{
    private static readonly string Root = RepoRoot();

    private static string RepoRoot()
    {
        var value = typeof(ReleaseMetadataTests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "RepoRoot").Value!;
        return Path.GetFullPath(value);
    }

    private static string Read(params string[] parts)
        => File.ReadAllText(Path.Combine(new[] { Root }.Concat(parts).ToArray()));

    private static JsonElement TopEntry()
    {
        using var document = JsonDocument.Parse(Read("manifest.json"));
        return document.RootElement[0].Clone();
    }

    [Fact]
    public void The_plugin_guid_is_identical_in_the_plugin_the_manifest_and_the_config_page()
    {
        var guid = Plugin.PluginGuid.ToString();

        Assert.Contains($"guid: \"{guid}\"", Read("build.yaml"));
        Assert.Equal(guid, TopEntry().GetProperty("guid").GetString());
        Assert.Contains(
            $"var PLUGIN_GUID = '{guid}';",
            Read("Jellyfin.Plugin.SleepTimer", "Configuration", "configPage.html"));
    }

    [Fact]
    public void The_manifest_version_matches_the_project_and_build_yaml()
    {
        var version = TopEntry().GetProperty("versions")[0].GetProperty("version").GetString()!;
        var csproj = Read("Jellyfin.Plugin.SleepTimer", "Jellyfin.Plugin.SleepTimer.csproj");

        Assert.Matches(@"^\d+\.\d+\.\d+\.0$", version);
        Assert.Contains($"<AssemblyVersion>{version}</AssemblyVersion>", csproj);
        Assert.Contains($"<FileVersion>{version}</FileVersion>", csproj);
        Assert.Contains($"version: \"{version}\"", Read("build.yaml"));
    }

    [Fact]
    public void The_manifest_abi_matches_the_pinned_jellyfin_packages()
    {
        var pinned = Regex.Match(Read("Directory.Build.props"), "<JellyfinVersion>([^<]+)</JellyfinVersion>").Groups[1].Value;
        Assert.NotEqual(string.Empty, pinned);

        var abi = $"{pinned}.0";
        Assert.Equal(abi, TopEntry().GetProperty("versions")[0].GetProperty("targetAbi").GetString());
        Assert.Contains($"targetAbi: \"{abi}\"", Read("build.yaml"));
    }

    [Fact]
    public void The_config_page_uses_the_one_grace_cap_and_install_key()
    {
        var page = Read("Jellyfin.Plugin.SleepTimer", "Configuration", "configPage.html");
        var cap = PluginConfiguration.MaxPopupGracePeriodSeconds;

        Assert.Contains($"max=\"{cap}\"", page);

        // The clamp must read the input's own max attribute; a second literal in the
        // script is a copy that drifts the day the constant changes.
        Assert.DoesNotContain($"> {cap}", page);
        Assert.Contains("parseInt(graceInput.max, 10)", page);
        Assert.Single(Regex.Matches(page, $@"\b{cap}\b"));

        var key = Regex.Match(page, "INJECT_KEY = '([^']+)'").Groups[1].Value;
        Assert.NotEqual(string.Empty, key);
        Assert.Contains(
            $"getItem('{key}')",
            Read("Jellyfin.Plugin.SleepTimer", "Configuration", "sleeptimer-autoloader.js"));
    }
}
