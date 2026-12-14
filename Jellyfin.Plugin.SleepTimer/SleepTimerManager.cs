using System.Collections.Concurrent;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SleepTimer;

/// <summary>
/// Manages sleep timers for all active playback sessions.
/// The server is the source of truth — the client calls the API for every
/// action (start, extend, cancel, popup response). A single monitor loop
/// polls all timers every second and acts as a fallback: if the client
/// never responds to the popup, the server hard-stops playback after the
/// grace period expires.
/// </summary>
public class SleepTimerManager : IDisposable
{
    private readonly ISessionManager _sessionManager;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, SleepTimer> _timers = new();
    private readonly Timer _cleanupTimer;
    private readonly Timer _monitorTimer;
    private bool _disposed;

    /// <summary>
    /// How long the client has to respond to the popup before the server
    /// hard-stops playback (seconds). Read from PluginConfiguration —
    /// defaults to 60 if not configured. Set to 0 to skip the popup
    /// entirely and stop playback immediately.
    /// </summary>
    private int _popupGracePeriodSeconds = 60;

    /// <summary>
    /// Whether the "Are you still watching?" popup is enabled.
    /// When false, playback stops immediately when the timer expires.
    /// </summary>
    private bool _enablePopup = true;

    /// <summary>
    /// Whether playback volume should fade to zero over the grace period
    /// before playback stops.
    /// </summary>
    private bool _enableVolumeFade;

    /// <summary>
    /// Longest timer the server will accept, in minutes. Guards DateTime.AddMinutes
    /// from overflow and stops a client from arming a timer for days.
    /// </summary>
    private const int MaxDurationMinutes = 1440;

    /// <summary>
    /// 1 while a monitor pass is in flight. System.Threading.Timer does not
    /// serialise callbacks, so a slow pass must not overlap the next one.
    /// </summary>
    private int _monitorRunning;

    /// <summary>
    /// How often the monitor loop checks all timers (milliseconds).
    /// </summary>
    private const int MonitorIntervalMs = 1000;

    /// <summary>
    /// The fade completes this many seconds before the server hard-stop,
    /// so a slightly late client tick cannot leave audio audible at the
    /// moment playback ends. Clamped so short grace periods still get a
    /// usable fade.
    /// </summary>
    private const int FadeLeadSeconds = 2;

    /// <summary>
    /// Creates the manager, starts the cleanup and monitor timers.
    /// </summary>
    public SleepTimerManager(ISessionManager sessionManager, ILogger logger)
    {
        _sessionManager = sessionManager;
        _logger = logger;
        _cleanupTimer = new Timer(CleanupExpiredTimers, null, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
        // Single monitor timer checks all active timers — no per-timer polling loops
        _monitorTimer = new Timer(MonitorAllTimers, null, TimeSpan.FromMilliseconds(MonitorIntervalMs), TimeSpan.FromMilliseconds(MonitorIntervalMs));

        // A timer only means something while something is playing. Without these, a
        // 30-minute timer set at 22:00 survived the viewer stopping at 22:05 and then
        // fired at 22:30 against whatever was playing by then.
        _sessionManager.PlaybackStopped += OnPlaybackStopped;
        _sessionManager.SessionEnded += OnSessionEnded;
    }

    /// <summary>
    /// Drops a timer when playback stops on its own. A stop issued by this manager has
    /// already removed the timer, so TryRemove fails and nothing is logged.
    /// </summary>
    /// <param name="sender">Event source.</param>
    /// <param name="e">Playback stop information.</param>
    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        DropTimerForEndedPlayback(e?.Session?.Id);
    }

    /// <summary>
    /// Drops a timer when the session disappears (browser closed, device gone).
    /// </summary>
    /// <param name="sender">Event source.</param>
    /// <param name="e">Session information.</param>
    private void OnSessionEnded(object? sender, SessionEventArgs e)
    {
        DropTimerForEndedPlayback(e?.SessionInfo?.Id);
    }

    /// <summary>
    /// Removes the timer for a session whose playback ended without the timer firing.
    /// </summary>
    /// <param name="sessionId">Session that stopped playing.</param>
    private void DropTimerForEndedPlayback(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        if (_timers.TryRemove(sessionId, out var timer) &&
            timer.State is SleepTimerState.Running or SleepTimerState.PopupPending)
        {
            timer.State = SleepTimerState.Cancelled;
            _logger.LogInformation(
                "Sleep timer dropped for session {SessionId}: playback ended before the timer fired",
                sessionId);
        }
    }

    /// <summary>
    /// Updates the runtime configuration values from PluginConfiguration.
    /// Called by Plugin.cs when the config is loaded or changed.
    /// </summary>
    /// <param name="gracePeriodSeconds">Popup grace period in seconds. 0 = no popup.</param>
    /// <param name="enablePopup">Whether the popup should be shown at all.</param>
    /// <param name="enableVolumeFade">Whether volume should fade before stopping.</param>
    public void UpdateConfiguration(int gracePeriodSeconds, bool enablePopup, bool enableVolumeFade)
    {
        _popupGracePeriodSeconds = gracePeriodSeconds;
        _enablePopup = enablePopup;
        _enableVolumeFade = enableVolumeFade;
        _logger.LogInformation(
            "Sleep Timer configuration updated: grace period = {Seconds}s, popup enabled = {Popup}, volume fade = {Fade}",
            gracePeriodSeconds,
            enablePopup,
            enableVolumeFade);
    }

    /// <summary>
    /// Computes the fade duration for a given grace period.
    /// The fade mirrors the popup duration but ends <see cref="FadeLeadSeconds"/>
    /// early so playback always stops on silence. Returns 0 when no fade should run.
    /// </summary>
    /// <param name="gracePeriodSeconds">Configured popup grace period.</param>
    /// <returns>Fade length in seconds, or 0 if the fade is not applicable.</returns>
    private static int ComputeFadeDuration(int gracePeriodSeconds)
    {
        if (gracePeriodSeconds <= 0)
        {
            return 0;
        }

        // Leave a small lead so the fade finishes before the hard stop.
        // For very short grace periods, take half the window instead of
        // producing a zero-length fade.
        var lead = Math.Min(FadeLeadSeconds, gracePeriodSeconds / 2);
        return Math.Max(1, gracePeriodSeconds - lead);
    }

    /// <summary>
    /// Raised when a timer is started, extended, or cancelled.
    /// </summary>
    public event EventHandler<SleepTimerEventArgs>? TimerUpdated;

    /// <summary>
    /// Raised when a timer fully expires and playback is stopped by the server.
    /// </summary>
    public event EventHandler<SleepTimerEventArgs>? TimerExpired;

    /// <summary>
    /// Start (or replace) a sleep timer for a session.
    /// If a timer already exists for this session, it is overwritten.
    /// </summary>
    /// <param name="sessionId">Jellyfin session ID.</param>
    /// <param name="userId">Jellyfin user ID.</param>
    /// <param name="durationMinutes">Countdown length in minutes.</param>
    public void StartTimer(
        string sessionId,
        Guid userId,
        int durationMinutes)
    {
        // Validate duration: reject zero/negative, and cap so EndTime cannot overflow.
        if (durationMinutes <= 0 || durationMinutes > MaxDurationMinutes)
        {
            _logger.LogWarning(
                "Rejecting sleep timer with invalid duration: {Minutes} minutes (allowed 1-{Max})",
                durationMinutes,
                MaxDurationMinutes);
            return;
        }

        var endTime = DateTime.UtcNow.AddMinutes(durationMinutes);
        var timer = new SleepTimer
        {
            SessionId = sessionId,
            UserId = userId,
            StartTime = DateTime.UtcNow,
            EndTime = endTime,
            DurationMinutes = durationMinutes,
            State = SleepTimerState.Running
        };

        _timers[sessionId] = timer;

        _logger.LogInformation("Sleep timer started for session {SessionId}: {Minutes} minutes (ends at {EndTime:HH:mm:ss} UTC)",
            sessionId, durationMinutes, endTime);

        TimerUpdated?.Invoke(this, new SleepTimerEventArgs(timer));
    }

    /// <summary>
    /// Cancel the timer for a session. Removes it from the active set.
    /// </summary>
    /// <param name="sessionId">Jellyfin session ID.</param>
    public void CancelTimer(string sessionId)
    {
        if (_timers.TryRemove(sessionId, out var timer))
        {
            timer.State = SleepTimerState.Cancelled;
            _logger.LogInformation("Sleep timer cancelled for session {SessionId}", sessionId);
            TimerUpdated?.Invoke(this, new SleepTimerEventArgs(timer));
        }
    }

    /// <summary>
    /// Get the timer for a session, or null if none exists.
    /// </summary>
    /// <param name="sessionId">Jellyfin session ID.</param>
    public SleepTimer? GetTimer(string sessionId)
    {
        return _timers.TryGetValue(sessionId, out var timer) ? timer : null;
    }

    /// <summary>
    /// Returns a snapshot of all active timers.
    /// </summary>
    public IEnumerable<SleepTimer> GetAllTimers()
    {
        return _timers.Values.ToList();
    }

    /// <summary>
    /// Add time to an existing timer. If the timer is in PopupPending,
    /// it reverts to Running and the popup is dismissed.
    /// </summary>
    /// <param name="sessionId">Jellyfin session ID.</param>
    /// <param name="additionalMinutes">Minutes to add to EndTime.</param>
    /// <returns>True when a timer was extended; false when none matched.</returns>
    public bool ExtendTimer(string sessionId, int additionalMinutes)
    {
        if (additionalMinutes <= 0 || additionalMinutes > MaxDurationMinutes)
        {
            _logger.LogWarning("Rejecting extend with invalid duration: {Minutes} minutes", additionalMinutes);
            return false;
        }

        if (_timers.TryGetValue(sessionId, out var timer))
        {
            // Bound the extension so repeated calls cannot overflow DateTime.
            timer.EndTime = timer.EndTime.AddMinutes(additionalMinutes);
            // If the timer was in popup-pending state, go back to running
            if (timer.State == SleepTimerState.PopupPending)
            {
                timer.State = SleepTimerState.Running;
                timer.PopupDeadline = null;
                timer.FadeEnabled = false;
                timer.FadeDurationSeconds = 0;
            }

            _logger.LogInformation("Sleep timer extended for session {SessionId}: +{Minutes} minutes (new end: {EndTime:HH:mm:ss} UTC)",
                sessionId, additionalMinutes, timer.EndTime);
            TimerUpdated?.Invoke(this, new SleepTimerEventArgs(timer));
            return true;
        }

        // Reporting success here made the client advance its own countdown while the
        // server had nothing to extend, so the two drifted until the OSD was rebuilt.
        _logger.LogWarning("Extend requested for session {SessionId} with no active timer", sessionId);
        return false;
    }

    /// <summary>
    /// Process the client's popup response.
    /// "continue" cancels the timer (user is still awake).
    /// "stop" immediately stops playback.
    /// </summary>
    /// <param name="sessionId">Jellyfin session ID.</param>
    /// <param name="action">"continue" or "stop".</param>
    public void HandlePopupResponse(string sessionId, string action)
    {
        if (!_timers.TryGetValue(sessionId, out var timer))
        {
            _logger.LogWarning("Popup response for unknown session {SessionId}", sessionId);
            return;
        }

        if (action == "stop")
        {
            // The user chose to stop now. Terminate the timer for real: leaving it in
            // the dictionary kept the monitor's PopupPending branch armed, so a second
            // Stop went out at the popup deadline and TimerByUser kept advertising a
            // timer that no longer existed, which re-showed the dialog after a reload.
            _logger.LogInformation("User chose to stop playback for session {SessionId}", sessionId);

            timer.State = SleepTimerState.Stopped;
            timer.IsExpired = true;
            _timers.TryRemove(sessionId, out _);
            _ = StopPlaybackAsync(timer);
            TimerExpired?.Invoke(this, new SleepTimerEventArgs(timer));
        }
        else if (action == "continue")
        {
            _logger.LogInformation("User chose to continue watching for session {SessionId}", sessionId);
            // Cancel the timer — user is still awake
            CancelTimer(sessionId);
        }
        else
        {
            _logger.LogWarning("Unknown popup action '{Action}' for session {SessionId}", action, sessionId);
        }
    }

    /// <summary>
    /// Monitor callback — runs every MonitorIntervalMs. Checks each timer:
    /// if Running and past EndTime, transitions to PopupPending (or stops
    /// immediately if popup is disabled); if PopupPending and past
    /// PopupDeadline, hard-stops playback.
    /// </summary>
    private void MonitorAllTimers(object? state)
    {
        if (_disposed) return;

        // Timer callbacks are not serialised. Skip a tick rather than let two passes
        // read and write the same timer state concurrently (double popup transition,
        // double Stop).
        if (Interlocked.CompareExchange(ref _monitorRunning, 1, 0) != 0)
        {
            return;
        }

        try
        {
            MonitorAllTimersCore();
        }
        finally
        {
            Interlocked.Exchange(ref _monitorRunning, 0);
        }
    }

    /// <summary>
    /// One pass over every active timer: start the popup at EndTime, hard-stop at the
    /// popup deadline, and stop immediately when the popup is disabled.
    /// </summary>
    internal void MonitorAllTimersCore()
    {
        var now = DateTime.UtcNow;

        foreach (var kvp in _timers)
        {
            var timer = kvp.Value;

            // Skip already-expired or cancelled timers
            if (timer.State == SleepTimerState.Stopped ||
                timer.State == SleepTimerState.Cancelled)
            {
                continue;
            }

            // Timer is running and has reached zero
            if (timer.State == SleepTimerState.Running && now >= timer.EndTime)
            {
                if (_enablePopup && _popupGracePeriodSeconds > 0)
                {
                    // Transition to popup-pending state
                    timer.State = SleepTimerState.PopupPending;
                    timer.PopupDeadline = now.AddSeconds(_popupGracePeriodSeconds);

                    // Capture fade settings now so a mid-popup config change
                    // cannot desync the client's ramp from the stop deadline.
                    timer.FadeDurationSeconds = _enableVolumeFade
                        ? ComputeFadeDuration(_popupGracePeriodSeconds)
                        : 0;
                    timer.FadeEnabled = timer.FadeDurationSeconds > 0;

                    _logger.LogInformation(
                        "Sleep timer expired for session {SessionId} — popup pending (grace period: {Seconds}s, fade: {Fade}s)",
                        timer.SessionId,
                        _popupGracePeriodSeconds,
                        timer.FadeDurationSeconds);

                    TimerUpdated?.Invoke(this, new SleepTimerEventArgs(timer));
                }
                else
                {
                    // Popup disabled — stop playback immediately
                    timer.State = SleepTimerState.Stopped;
                    timer.IsExpired = true;
                    _logger.LogInformation("Sleep timer expired for session {SessionId} — stopping playback (popup disabled)", timer.SessionId);
                    _ = StopPlaybackAsync(timer);
                    _timers.TryRemove(timer.SessionId, out _);
                    TimerExpired?.Invoke(this, new SleepTimerEventArgs(timer));
                }
            }

            // Popup grace period has expired → hard stop playback
            if (timer.State == SleepTimerState.PopupPending &&
                timer.PopupDeadline.HasValue && now >= timer.PopupDeadline.Value)
            {
                timer.State = SleepTimerState.Stopped;
                timer.IsExpired = true;
                _ = StopPlaybackAsync(timer);
                _timers.TryRemove(timer.SessionId, out _);
                TimerExpired?.Invoke(this, new SleepTimerEventArgs(timer));
            }
        }
    }

    /// <summary>
    /// Sends a Stop playstate command to the client via the session manager.
    /// Volume restoration is handled client-side before this fires — the
    /// server has no access to the browser's volume state.
    /// </summary>
    private async Task StopPlaybackAsync(SleepTimer timer)
    {
        try
        {
            var stopRequest = new PlaystateRequest
            {
                Command = PlaystateCommand.Stop
            };

            await _sessionManager.SendPlaystateCommand(
                null,
                timer.SessionId,
                stopRequest,
                CancellationToken.None);

            _logger.LogInformation("Playback stopped for session {SessionId} (sleep timer expired)", timer.SessionId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to stop playback for session {SessionId}", timer.SessionId);
        }
    }

    /// <summary>
    /// Periodic cleanup — removes stopped/cancelled timers whose EndTime
    /// is more than 5 minutes in the past. Frees memory from dead sessions.
    /// </summary>
    private void CleanupExpiredTimers(object? state)
    {
        var now = DateTime.UtcNow;
        foreach (var kvp in _timers)
        {
            if ((kvp.Value.State == SleepTimerState.Stopped || kvp.Value.State == SleepTimerState.Cancelled) &&
                now > kvp.Value.EndTime.AddMinutes(5))
            {
                _timers.TryRemove(kvp.Key, out _);
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
            return;

        _cleanupTimer.Dispose();
        _monitorTimer.Dispose();

        _sessionManager.PlaybackStopped -= OnPlaybackStopped;
        _sessionManager.SessionEnded -= OnSessionEnded;

        _disposed = true;
    }
}
