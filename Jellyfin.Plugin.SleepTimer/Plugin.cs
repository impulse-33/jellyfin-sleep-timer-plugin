using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SleepTimer;

/// <summary>
/// Jellyfin Sleep Timer plugin entry point.
/// Registers the API controller, middleware, and web config page.
/// Stops playback after a user-defined duration with a grace-period popup.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages, IDisposable
{
    private readonly SleepTimerManager _timerManager;

    /// <summary>
    /// Wires up the SleepTimerManager and sets the singleton instance.
    /// Applies the current PluginConfiguration to the timer manager.
    /// Subscribes to config changes so runtime behavior updates without a restart.
    /// </summary>
    public Plugin(
        IApplicationPaths applicationPaths,
        IXmlSerializer xmlSerializer,
        ISessionManager sessionManager,
        ILogger<Plugin> logger)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;

        // The manager subscribes to the session events it needs; nothing here holds the
        // session manager or the logger afterwards.
        _timerManager = new SleepTimerManager(sessionManager, logger);

        // Apply current configuration to the timer manager
        ApplyConfigurationToManager();

        // Subscribe to config changes so settings take effect immediately
        ConfigurationChanged += OnConfigurationChangedHandler;
    }

    /// <summary>
    /// Pushes the current PluginConfiguration values into the SleepTimerManager.
    /// Called on startup and whenever config is saved.
    /// </summary>
    private void ApplyConfigurationToManager()
    {
        _timerManager.UpdateConfiguration(
            Configuration.PopupGracePeriodSeconds,
            Configuration.EnablePopup,
            Configuration.EnableVolumeFade);
    }

    /// <summary>
    /// Event handler for ConfigurationChanged — re-applies settings
    /// to the timer manager so runtime behavior updates without a restart.
    /// </summary>
    private void OnConfigurationChangedHandler(object? sender, BasePluginConfiguration e)
    {
        ApplyConfigurationToManager();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        ConfigurationChanged -= OnConfigurationChangedHandler;
        _timerManager.Dispose();
        if (Instance == this)
        {
            Instance = null;
        }
    }

    /// <inheritdoc />
    public override string Name => "Sleep Timer";

    /// <summary>
    /// The plugin's GUID. manifest.json, build.yaml and the config page's PLUGIN_GUID
    /// identify the plugin by this value; a mismatch installs as a second plugin.
    /// </summary>
    public static readonly Guid PluginGuid = new("a3f1c7d2-8e4b-4f6a-9c1d-2b5e8a7f3d60");

    /// <inheritdoc />
    public override Guid Id => PluginGuid;

    /// <summary>
    /// Singleton instance — read by <see cref="PluginServiceRegistrator"/> to hand the
    /// timer manager to the API controller.
    /// </summary>
    public static Plugin? Instance { get; private set; }

    /// <summary>
    /// The active timer manager for this server instance.
    /// </summary>
    public SleepTimerManager TimerManager => _timerManager;

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages()
    {
        return new[]
        {
            new PluginPageInfo
            {
                Name = "SleepTimer",
                DisplayName = "Sleep Timer",
                EnableInMainMenu = true,
                MenuSection = "Sleep Timer",
                EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html"
            },
            // Client-side injection script — adds the OSD button and timer logic
            new PluginPageInfo
            {
                Name = "sleep-timer-inject.js",
                EmbeddedResourcePath = GetType().Namespace + ".Configuration.sleep-timer-inject.js"
            },
            // Auto-loader injected into Jellyfin's main HTML by the middleware;
            // checks localStorage and loads sleep-timer-inject.js if installed
            new PluginPageInfo
            {
                Name = "sleeptimer-autoloader.js",
                EmbeddedResourcePath = GetType().Namespace + ".Configuration.sleeptimer-autoloader.js"
            }
        };
    }
}