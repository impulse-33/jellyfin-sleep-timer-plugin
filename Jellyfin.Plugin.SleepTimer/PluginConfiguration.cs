namespace Jellyfin.Plugin.SleepTimer;

/// <summary>
/// Plugin configuration for Sleep Timer.
/// Server-side options control default timer behavior, popup grace period,
/// and volume fading. The config page also handles per-device
/// install/uninstall of the player button via localStorage.
/// </summary>
/// <remarks>
/// The numeric settings clamp themselves. The config is loaded from XML on disk and
/// written by the dashboard's generic plugin-configuration endpoint, so neither path
/// validates what it stores: without a clamp a hand-edited file or a stray API call
/// leaves a negative grace period or a multi-day default in place, and the UI's
/// min/max attributes never see it.
/// </remarks>
public class PluginConfiguration : MediaBrowser.Model.Plugins.BasePluginConfiguration
{
    /// <summary>
    /// Longest popup grace period the plugin accepts, in seconds.
    /// </summary>
    public const int MaxPopupGracePeriodSeconds = 300;

    /// <summary>
    /// Longest default duration the plugin accepts, in minutes.
    /// </summary>
    public const int MaxDefaultDurationMinutes = 480;

    /// <summary>
    /// Shortest default duration the plugin accepts, in minutes.
    /// </summary>
    public const int MinDefaultDurationMinutes = 1;

    private int _defaultDurationMinutes = 30;
    private int _popupGracePeriodSeconds = 60;

    /// <summary>
    /// Default duration in minutes when a user starts a timer without
    /// selecting a preset. Currently informational — the client always
    /// sends an explicit duration — and clamped to
    /// <see cref="MinDefaultDurationMinutes"/>..<see cref="MaxDefaultDurationMinutes"/>.
    /// </summary>
    public int DefaultDurationMinutes
    {
        get => _defaultDurationMinutes;
        set => _defaultDurationMinutes = Math.Clamp(value, MinDefaultDurationMinutes, MaxDefaultDurationMinutes);
    }

    /// <summary>
    /// How long (in seconds) the "Are you still watching?" popup stays
    /// on screen before the server hard-stops playback. Default 60s.
    /// Set to 0 to disable the popup entirely — playback will stop
    /// immediately when the timer reaches zero.
    /// This value also drives the volume fade duration when
    /// <see cref="EnableVolumeFade"/> is true, so the two stay in sync.
    /// Clamped to 0..<see cref="MaxPopupGracePeriodSeconds"/>.
    /// </summary>
    public int PopupGracePeriodSeconds
    {
        get => _popupGracePeriodSeconds;
        set => _popupGracePeriodSeconds = Math.Clamp(value, 0, MaxPopupGracePeriodSeconds);
    }

    /// <summary>
    /// Whether the "Are you still watching?" popup is enabled.
    /// When false, playback stops immediately when the timer expires
    /// with no grace period or user interaction.
    /// </summary>
    public bool EnablePopup { get; set; } = true;

    /// <summary>
    /// Whether playback volume fades to zero over the popup grace period
    /// instead of stopping at full volume. The fade begins when the popup
    /// appears and completes just before playback stops.
    /// The original volume is restored after playback stops so the next
    /// session is not left muted.
    /// </summary>
    public bool EnableVolumeFade { get; set; }
}
