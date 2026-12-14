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
/// <remarks>
/// <para>
/// A timer lives as long as its session plays. When playback stops on that
/// session the timer is <em>interrupted</em>, not dropped: the web client
/// reports a stop and a start at every episode auto-advance, and a sleep
/// timer set for a TV binge must carry over those. If playback does not
/// resume within <see cref="PlaybackResumeGrace"/>, the timer is dropped,
/// so a timer set before the viewer stopped watching cannot fire against
/// whatever plays later. A session that ends (browser closed, device gone)
/// drops its timer immediately.
/// </para>
/// <para>
/// A timer that has already reached its popup state is not interrupted by a
/// stop report: it has fired, so its deadline keeps running and the hard stop
/// still happens when playback moves on to the next episode.
/// </para>
/// <para>
/// Every state transition — the monitor pass, the read paths that catch an
/// overdue timer up, extend, the popup response and the session events —
/// happens under one lock, because they all mutate the same timers. Stop
/// commands are sent after the lock is released: they are network I/O and must
/// not be held against the state machine.
/// </para>
/// </remarks>
public class SleepTimerManager : IDisposable
{
    private readonly ISessionManager _sessionManager;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, SleepTimer> _timers = new();
    private readonly ITimer _monitorTimer;

    /// <summary>
    /// Serialises every read-modify-write of timer state. A timer is a mutable
    /// object shared by the monitor callback, HTTP requests and session events;
    /// without this one expiry can transition twice and send two Stops.
    /// </summary>
    private readonly object _sync = new();

    private volatile bool _disposed;

    /// <summary>
    /// How long the client has to respond to the popup before the server
    /// hard-stops playback (seconds). Read from PluginConfiguration.
    /// 0 disables the popup: playback stops the moment the timer ends.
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
    /// Longest timer the server will accept, in minutes. A policy limit that
    /// keeps a caller from arming a timer for days, not an overflow guard:
    /// even <see cref="int.MaxValue"/> minutes cannot overflow a
    /// <see cref="DateTime"/> from any date before the year 5900.
    /// </summary>
    internal const int MaxDurationMinutes = 1440;

    /// <summary>
    /// How long an interrupted timer waits for playback to resume on the
    /// same session. The web client reports the start of the next episode
    /// within a few seconds of the stop report, so fifteen seconds covers
    /// an auto-advance with margin while still dropping a timer promptly
    /// once the viewer has clearly stopped watching.
    /// </summary>
    internal static readonly TimeSpan PlaybackResumeGrace = TimeSpan.FromSeconds(15);

    /// <summary>
    /// 1 while a monitor pass is in flight. Timer callbacks are not
    /// serialised, so a slow pass must not overlap the next one and queue a
    /// backlog behind the state lock.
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
    /// Creates the manager with the system clock and starts the monitor loop.
    /// </summary>
    /// <param name="sessionManager">Jellyfin session manager.</param>
    /// <param name="logger">Logger.</param>
    public SleepTimerManager(ISessionManager sessionManager, ILogger logger)
        : this(sessionManager, logger, TimeProvider.System)
    {
    }

    /// <summary>
    /// Creates the manager on a given clock. Used by tests, which drive time
    /// and call <see cref="Tick"/> instead of waiting for real seconds.
    /// </summary>
    /// <param name="sessionManager">Jellyfin session manager.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="clock">Source of the current time.</param>
    internal SleepTimerManager(ISessionManager sessionManager, ILogger logger, TimeProvider clock)
    {
        _sessionManager = sessionManager;
        _logger = logger;
        _clock = clock;

        // Single monitor timer checks all active timers — no per-timer polling loops.
        _monitorTimer = clock.CreateTimer(
            MonitorAllTimers,
            null,
            TimeSpan.FromMilliseconds(MonitorIntervalMs),
            TimeSpan.FromMilliseconds(MonitorIntervalMs));

        _sessionManager.PlaybackStopped += OnPlaybackStopped;
        _sessionManager.PlaybackStart += OnPlaybackStart;
        _sessionManager.SessionEnded += OnSessionEnded;
    }

    /// <summary>
    /// Current time according to the manager's clock.
    /// </summary>
    internal DateTime UtcNow => _clock.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Updates the runtime configuration values from PluginConfiguration.
    /// Called by Plugin.cs when the config is loaded or changed.
    /// </summary>
    /// <param name="gracePeriodSeconds">Popup grace period in seconds. 0 = no popup.</param>
    /// <param name="enablePopup">Whether the popup should be shown at all.</param>
    /// <param name="enableVolumeFade">Whether volume should fade before stopping.</param>
    public void UpdateConfiguration(int gracePeriodSeconds, bool enablePopup, bool enableVolumeFade)
    {
        lock (_sync)
        {
            _popupGracePeriodSeconds = gracePeriodSeconds;
            _enablePopup = enablePopup;
            _enableVolumeFade = enableVolumeFade;
        }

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
    /// Start (or replace) a sleep timer for a session.
    /// If a timer already exists for this session, it is overwritten.
    /// </summary>
    /// <param name="sessionId">Jellyfin session ID.</param>
    /// <param name="userId">Jellyfin user ID that owns the timer.</param>
    /// <param name="durationMinutes">Countdown length in minutes (1 to <see cref="MaxDurationMinutes"/>).</param>
    /// <param name="deviceId">Device the timer belongs to; empty when unknown.</param>
    /// <returns>A snapshot of the started timer, or null when the duration was rejected.</returns>
    public SleepTimer? StartTimer(
        string sessionId,
        Guid userId,
        int durationMinutes,
        string deviceId = "")
    {
        if (durationMinutes <= 0 || durationMinutes > MaxDurationMinutes)
        {
            _logger.LogWarning(
                "Rejecting sleep timer with invalid duration: {Minutes} minutes (allowed 1-{Max})",
                durationMinutes,
                MaxDurationMinutes);
            return null;
        }

        var timer = new SleepTimer();
        lock (_sync)
        {
            var now = UtcNow;
            timer.SessionId = sessionId;
            timer.UserId = userId;
            timer.DeviceId = deviceId;
            timer.StartTime = now;
            timer.EndTime = now.AddMinutes(durationMinutes);
            timer.State = SleepTimerState.Running;
            timer.InterruptedAt = null;

            _timers[sessionId] = timer;
        }

        _logger.LogInformation("Sleep timer started for session {SessionId}: {Minutes} minutes (ends at {EndTime:HH:mm:ss} UTC)",
            sessionId, durationMinutes, timer.EndTime);

        return timer.Clone();
    }

    /// <summary>
    /// Cancel the timer for a session. Removes it from the active set.
    /// </summary>
    /// <param name="sessionId">Jellyfin session ID.</param>
    public void CancelTimer(string sessionId)
    {
        bool removed;
        lock (_sync)
        {
            removed = _timers.TryRemove(sessionId, out _);
        }

        if (removed)
        {
            _logger.LogInformation("Sleep timer cancelled for session {SessionId}", sessionId);
        }
    }

    /// <summary>
    /// Get the timer for a session, or null if none exists. A timer whose
    /// end time has passed is brought to its current state first, so a read
    /// at expiry never sees a stale "running" state.
    /// </summary>
    /// <param name="sessionId">Jellyfin session ID.</param>
    /// <param name="asOf">
    /// Time to evaluate the timer against; defaults to the manager's clock. A caller
    /// that also formats times (the API) passes the instant it uses for its own
    /// numbers, so the reported state and the reported remaining seconds cannot
    /// disagree.
    /// </param>
    /// <returns>A snapshot of the timer, or null when there is none.</returns>
    public SleepTimer? GetTimer(string sessionId, DateTime? asOf = null)
    {
        var now = asOf ?? UtcNow;
        SleepTimer? snapshot = null;
        SleepTimer? toStop = null;

        lock (_sync)
        {
            if (_timers.TryGetValue(sessionId, out var timer))
            {
                toStop = Advance(timer, now);
                if (_timers.ContainsKey(sessionId))
                {
                    snapshot = timer.Clone();
                }
            }
        }

        if (toStop != null)
        {
            _ = StopPlaybackAsync(toStop);
        }

        return snapshot;
    }

    /// <summary>
    /// Returns a snapshot of all active timers, each brought to its current state.
    /// </summary>
    /// <param name="asOf">Time to evaluate the timers against. See <see cref="GetTimer"/>.</param>
    /// <returns>The timers still armed after the refresh.</returns>
    public IReadOnlyList<SleepTimer> GetAllTimers(DateTime? asOf = null)
    {
        var now = asOf ?? UtcNow;
        var active = new List<SleepTimer>();
        List<SleepTimer>? toStop = null;

        lock (_sync)
        {
            foreach (var timer in _timers.Values)
            {
                var stopped = Advance(timer, now);
                if (stopped != null)
                {
                    (toStop ??= new List<SleepTimer>()).Add(stopped);
                    continue;
                }

                if (_timers.ContainsKey(timer.SessionId))
                {
                    active.Add(timer.Clone());
                }
            }
        }

        if (toStop != null)
        {
            foreach (var timer in toStop)
            {
                _ = StopPlaybackAsync(timer);
            }
        }

        return active;
    }

    /// <summary>
    /// Add time to an existing timer. If the timer is in PopupPending,
    /// it reverts to Running and the popup is dismissed.
    /// </summary>
    /// <param name="sessionId">Jellyfin session ID.</param>
    /// <param name="additionalMinutes">Minutes to add to EndTime.</param>
    /// <returns>
    /// The end time the timer now has, or null when nothing was extended — no such timer,
    /// an invalid amount, or a timer that had already ended and was stopped instead.
    /// </returns>
    public DateTime? ExtendTimer(string sessionId, int additionalMinutes)
    {
        if (additionalMinutes <= 0 || additionalMinutes > MaxDurationMinutes)
        {
            _logger.LogWarning("Rejecting extend with invalid duration: {Minutes} minutes", additionalMinutes);
            return null;
        }

        SleepTimer? toStop = null;
        DateTime? newEnd = null;

        lock (_sync)
        {
            if (!_timers.TryGetValue(sessionId, out var timer))
            {
                // Reporting success here made the client advance its own countdown while the
                // server had nothing to extend, so the two drifted until the OSD was rebuilt.
                _logger.LogWarning("Extend requested for session {SessionId} with no active timer", sessionId);
                return null;
            }

            var now = UtcNow;

            // Catch the timer up first. A deadline that passed since the last monitor pass
            // (or with the popup disabled) means this timer has already ended, and reviving
            // it would hand back minutes the viewer never asked to keep — so it is stopped
            // and the extend is refused.
            toStop = Advance(timer, now);

            if (toStop == null && _timers.ContainsKey(sessionId))
            {
                // Measured from the later of EndTime and now: a timer that has already fired
                // (PopupPending) has an EndTime in the past, and adding to that would hand
                // back an instant that is still past — the next pass would re-open the popup
                // instead of the viewer getting the minutes they asked for.
                var baseline = timer.EndTime > now ? timer.EndTime : now;

                // Repeated "+30m" taps must not walk a timer arbitrarily far into the
                // future: the limit that bounds a start bounds the result too.
                var ceiling = now.AddMinutes(MaxDurationMinutes);
                var requestedEnd = baseline.AddMinutes(additionalMinutes);
                timer.EndTime = requestedEnd > ceiling ? ceiling : requestedEnd;
                newEnd = timer.EndTime;

                // If the timer was in popup-pending state, go back to running
                if (timer.State == SleepTimerState.PopupPending)
                {
                    timer.State = SleepTimerState.Running;
                    timer.PopupDeadline = null;
                    timer.FadeEnabled = false;
                    timer.FadeDurationSeconds = 0;
                }
            }
        }

        if (toStop != null)
        {
            _ = StopPlaybackAsync(toStop);
            return null;
        }

        if (newEnd == null)
        {
            // Advance dropped it: the resume grace elapsed while it was interrupted, so
            // there was nothing left to extend.
            _logger.LogWarning("Extend requested for session {SessionId} after its timer had ended", sessionId);
            return null;
        }

        _logger.LogInformation("Sleep timer extended for session {SessionId}: +{Minutes} minutes (new end: {EndTime:HH:mm:ss} UTC)",
            sessionId, additionalMinutes, newEnd.Value);
        return newEnd;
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
        SleepTimer? toStop = null;

        lock (_sync)
        {
            if (!_timers.TryGetValue(sessionId, out var timer))
            {
                _logger.LogWarning("Popup response for unknown session {SessionId}", sessionId);
                return;
            }

            if (action == "stop")
            {
                // Terminate the timer for real: leaving it in the dictionary kept the
                // monitor's PopupPending branch armed, so a second Stop went out at the popup
                // deadline and TimerByUser kept advertising a timer that no longer existed,
                // which re-showed the dialog after a reload. Removing by identity means a
                // response that lost a race against a new timer leaves that timer alone.
                if (RemoveTimer(timer))
                {
                    _logger.LogInformation("User chose to stop playback for session {SessionId}", sessionId);
                    toStop = timer;
                }
            }
            else if (action == "continue")
            {
                _logger.LogInformation("User chose to continue watching for session {SessionId}", sessionId);
                RemoveTimer(timer);
            }
            else
            {
                _logger.LogWarning("Unknown popup action '{Action}' for session {SessionId}", action, sessionId);
            }
        }

        if (toStop != null)
        {
            _ = StopPlaybackAsync(toStop);
        }
    }

    /// <summary>
    /// One monitor pass. Starts the popup for every timer that reached its end
    /// time, hard-stops at the popup deadline, and drops timers whose playback
    /// did not resume after an interruption.
    /// </summary>
    internal void Tick()
    {
        var now = UtcNow;
        List<SleepTimer>? toStop = null;

        lock (_sync)
        {
            foreach (var timer in _timers.Values)
            {
                var stopped = Advance(timer, now);
                if (stopped != null)
                {
                    (toStop ??= new List<SleepTimer>()).Add(stopped);
                }
            }
        }

        if (toStop != null)
        {
            foreach (var timer in toStop)
            {
                _ = StopPlaybackAsync(timer);
            }
        }
    }

    /// <summary>
    /// Brings a timer up to date with the clock and drops it when its life is
    /// over. Called by the monitor and by the read paths, so a client that asks
    /// exactly at expiry gets the new state rather than one the monitor has not
    /// written yet.
    /// </summary>
    /// <param name="timer">Timer to bring up to date. The caller holds <see cref="_sync"/>.</param>
    /// <param name="now">Current time.</param>
    /// <returns>The timer when playback must be stopped for it, otherwise null.</returns>
    private SleepTimer? Advance(SleepTimer timer, DateTime now)
    {
        if (timer.State == SleepTimerState.Interrupted)
        {
            // Anchored to the stop report rather than to when this pass noticed it,
            // so a stalled process cannot hand the timer a longer life than the
            // viewer's actual stop earned.
            if (timer.InterruptedAt is { } interruptedAt && now - interruptedAt >= PlaybackResumeGrace)
            {
                RemoveTimer(timer);
                _logger.LogInformation(
                    "Sleep timer dropped for session {SessionId}: playback did not resume within {Grace}s",
                    timer.SessionId,
                    PlaybackResumeGrace.TotalSeconds);
            }

            return null;
        }

        // Timer is running and has reached zero
        if (timer.State == SleepTimerState.Running && now >= timer.EndTime)
        {
            if (_enablePopup && _popupGracePeriodSeconds > 0)
            {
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
            }
            else
            {
                _logger.LogInformation("Sleep timer expired for session {SessionId} — stopping playback (popup disabled)", timer.SessionId);
                return RemoveTimer(timer) ? timer : null;
            }

            return null;
        }

        // Popup grace period has expired → hard stop playback
        if (timer.State == SleepTimerState.PopupPending && now >= timer.PopupDeadline)
        {
            return RemoveTimer(timer) ? timer : null;
        }

        return null;
    }

    /// <summary>
    /// Removes this exact timer, not whatever now sits under its key. A stale
    /// reference — one taken before a new Start replaced the timer — must not
    /// take the replacement down with it.
    /// </summary>
    /// <remarks>
    /// Relies on <see cref="SleepTimer"/> having reference equality (it overrides
    /// neither <c>Equals</c> nor <c>GetHashCode</c>). Introducing value equality
    /// on the model would silently turn this back into a remove-by-key.
    /// </remarks>
    /// <param name="timer">Timer to remove. The caller holds <see cref="_sync"/>.</param>
    /// <returns>True when this call removed it.</returns>
    private bool RemoveTimer(SleepTimer timer)
        => _timers.TryRemove(new KeyValuePair<string, SleepTimer>(timer.SessionId, timer));

    /// <summary>
    /// Playback stopped on a session: keep its timer armed for a short while,
    /// because the next episode's start report follows within seconds when the
    /// item simply ended.
    /// </summary>
    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        var sessionId = e?.Session?.Id;
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        lock (_sync)
        {
            if (!_timers.TryGetValue(sessionId, out var timer) || timer.State != SleepTimerState.Running)
            {
                // An interrupted timer is already waiting for the same session to
                // resume. A popup-pending one has already fired: it keeps its
                // deadline, so an auto-advance in the middle of the grace period
                // still ends in the promised hard stop instead of a second,
                // dialog-less grace period that the client cannot show.
                return;
            }

            timer.State = SleepTimerState.Interrupted;
            timer.InterruptedAt = UtcNow;
            timer.PopupDeadline = null;
            timer.FadeEnabled = false;
            timer.FadeDurationSeconds = 0;
        }

        _logger.LogInformation("Sleep timer interrupted for session {SessionId}: playback stopped, kept for {Grace}s in case playback resumes", sessionId, PlaybackResumeGrace.TotalSeconds);
    }

    /// <summary>
    /// Playback started on a session: re-arm a timer that was waiting for it.
    /// </summary>
    private void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e)
    {
        var sessionId = e?.Session?.Id;
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        lock (_sync)
        {
            if (_timers.TryGetValue(sessionId, out var timer) && timer.State == SleepTimerState.Interrupted)
            {
                timer.State = SleepTimerState.Running;
                timer.InterruptedAt = null;
                _logger.LogInformation("Sleep timer resumed for session {SessionId}: playback started before the grace period ended", sessionId);
            }
        }
    }

    /// <summary>
    /// The session is gone (browser closed, device offline): nothing will ever
    /// resume on it, so the timer goes now.
    /// </summary>
    private void OnSessionEnded(object? sender, SessionEventArgs e)
    {
        var sessionId = e?.SessionInfo?.Id;
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        bool removed;
        lock (_sync)
        {
            removed = _timers.TryRemove(sessionId, out _);
        }

        if (removed)
        {
            _logger.LogInformation("Sleep timer dropped for session {SessionId}: session ended", sessionId);
        }
    }

    /// <summary>
    /// Monitor callback — runs every MonitorIntervalMs.
    /// </summary>
    private void MonitorAllTimers(object? state)
    {
        if (_disposed)
        {
            return;
        }

        // Timer callbacks are not serialised. Skip a tick rather than queue a
        // backlog behind the state lock; the transitions themselves are serialised
        // by _sync, so an overlapping pass could not double-transition anyway.
        if (Interlocked.CompareExchange(ref _monitorRunning, 1, 0) != 0)
        {
            return;
        }

        try
        {
            Tick();
        }
        finally
        {
            Interlocked.Exchange(ref _monitorRunning, 0);
        }
    }

    /// <summary>
    /// Sends a Stop playstate command to the client via the session manager.
    /// Volume restoration is handled client-side before this fires — the
    /// server has no access to the browser's volume state.
    /// </summary>
    /// <remarks>
    /// Takes a timer that has already been removed from the dictionary by identity.
    /// It reads the timer after the state lock has been released, which is only sound
    /// while the instance is unreachable from the dictionary.
    /// </remarks>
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

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        _monitorTimer.Dispose();

        _sessionManager.PlaybackStopped -= OnPlaybackStopped;
        _sessionManager.PlaybackStart -= OnPlaybackStart;
        _sessionManager.SessionEnded -= OnSessionEnded;
    }
}
