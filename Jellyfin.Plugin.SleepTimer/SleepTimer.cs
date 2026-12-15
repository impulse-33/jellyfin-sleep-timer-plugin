namespace Jellyfin.Plugin.SleepTimer;

/// <summary>
/// Data model for a single sleep timer associated with a Jellyfin playback session.
/// The server holds the authoritative copy; the client mirrors it through the API.
/// Instances are owned by <see cref="SleepTimerManager"/> and mutated by it; callers
/// read them as snapshots right after a manager call.
/// </summary>
public class SleepTimer
{
    /// <summary>
    /// Identity of this timer instance, generated when it is started and echoed by
    /// clients. A popup response, extend or cancel that names a different id belongs
    /// to a timer that has since been replaced and must not touch the replacement.
    /// </summary>
    public string TimerId { get; set; } = string.Empty;

    /// <summary>
    /// Jellyfin session ID this timer is bound to.
    /// </summary>
    public string SessionId { get; set; } = string.Empty;

    /// <summary>
    /// Device the timer was started for, taken from the caller's
    /// "Jellyfin-DeviceId" claim. A user watching on a phone and a TV can have a
    /// timer on each; the API prefers the one belonging to the calling device.
    /// </summary>
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>
    /// Jellyfin user ID that owns this timer.
    /// </summary>
    public Guid UserId { get; set; }

    /// <summary>
    /// When the timer was started (UTC). Orders a user's timers newest-first when several
    /// devices have one each.
    /// </summary>
    public DateTime StartTime { get; set; }

    /// <summary>
    /// When the timer should expire (UTC). Expiry is detected by comparing
    /// this against the manager's clock.
    /// </summary>
    public DateTime EndTime { get; set; }

    /// <summary>
    /// Current lifecycle state. See <see cref="SleepTimerState"/>.
    /// </summary>
    public SleepTimerState State { get; set; } = SleepTimerState.Running;

    /// <summary>
    /// Deadline for the "Are you still watching?" grace period (UTC).
    /// Set when the timer transitions from Running to PopupPending and cleared
    /// again otherwise. If the client doesn't respond before this time, the
    /// server hard-stops playback.
    /// </summary>
    public DateTime? PopupDeadline { get; set; }

    /// <summary>
    /// When playback stopped on the session while the timer was armed (UTC).
    /// Set while the timer is <see cref="SleepTimerState.Interrupted"/>: it waits
    /// for playback to resume until this plus the manager's resume grace period,
    /// then it is dropped.
    /// </summary>
    public DateTime? InterruptedAt { get; set; }

    /// <summary>
    /// Whether the volume fade is active for this timer's popup cycle.
    /// Set when the timer transitions to PopupPending, based on the
    /// EnableVolumeFade plugin setting at that moment.
    /// </summary>
    public bool FadeEnabled { get; set; }

    /// <summary>
    /// Length of the volume fade in seconds. Captured at the moment the
    /// timer transitions to PopupPending so a mid-fade config change does
    /// not leave the client fading against a moving target.
    /// </summary>
    public int FadeDurationSeconds { get; set; }

    /// <summary>
    /// Copies this timer. The manager hands these copies out of its state lock,
    /// so a caller serialising one cannot observe a half-applied transition.
    /// </summary>
    /// <returns>A copy of the timer at the moment of the call.</returns>
    public SleepTimer Clone() => (SleepTimer)MemberwiseClone();
}

/// <summary>
/// Lifecycle states for a sleep timer.
/// </summary>
public enum SleepTimerState
{
    /// <summary>
    /// Counting down toward EndTime.
    /// </summary>
    Running,

    /// <summary>
    /// Countdown has reached zero. The "Are you still watching?" popup is
    /// showing on the client. The server waits for a response until
    /// PopupDeadline, then hard-stops if none comes.
    /// </summary>
    PopupPending,

    /// <summary>
    /// Playback stopped on the session before the timer fired. The timer stays
    /// armed briefly so it survives the stop/start pair of an episode
    /// auto-advance, and is dropped if playback does not resume.
    /// </summary>
    Interrupted
}
