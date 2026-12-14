using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SleepTimer.Services;

/// <summary>
/// REST API controller for sleep timer operations.
/// The frontend calls these endpoints for every timer action so the server
/// stays in sync. Endpoints: start, extend, cancel, popup response, and
/// timer queries (by session or user).
/// Every endpoint acts on the identity of the caller from the authenticated
/// principal, never on a user id supplied in the request body, so one logged-in
/// user cannot stop, extend or cancel another user's playback.
/// </summary>
[ApiController]
[Authorize]
[Route("SleepTimer")]
public class SleepTimerService : ControllerBase
{
    /// <summary>
    /// Claim carrying the authenticated user id. Jellyfin's
    /// CustomAuthenticationHandler sets it for every token-authenticated request.
    /// </summary>
    private const string UserIdClaim = "Jellyfin-UserId";

    /// <summary>
    /// Claim carrying the device id of the requesting player.
    /// </summary>
    private const string DeviceIdClaim = "Jellyfin-DeviceId";

    /// <summary>
    /// Role Jellyfin assigns to administrators.
    /// </summary>
    private const string AdministratorRole = "Administrator";

    /// <summary>
    /// Longest timer accepted, in minutes. Same value the manager enforces: one
    /// constant, so the request check cannot drift from the timer it guards.
    /// </summary>
    private const int MaxDurationMinutes = SleepTimerManager.MaxDurationMinutes;

    private readonly ISessionManager _sessionManager;
    private readonly SleepTimerManager _timerManager;
    private readonly ILogger<SleepTimerService> _logger;

    /// <summary>
    /// Creates the controller. The manager is the plugin's single live instance,
    /// registered by <see cref="PluginServiceRegistrator"/>.
    /// </summary>
    /// <param name="sessionManager">Jellyfin session manager.</param>
    /// <param name="timerManager">The plugin's timer manager.</param>
    /// <param name="logger">Logger.</param>
    public SleepTimerService(ISessionManager sessionManager, SleepTimerManager timerManager, ILogger<SleepTimerService> logger)
    {
        _sessionManager = sessionManager;
        _timerManager = timerManager;
        _logger = logger;
    }

    private bool IsAdministrator => User.IsInRole(AdministratorRole);

    /// <summary>
    /// Reads the caller's device id from the authenticated principal. Jellyfin sets it
    /// for every token-authenticated request, so a user watching on two players can be
    /// told apart from the request itself.
    /// </summary>
    /// <returns>The device id, or null when the request carries none.</returns>
    private string? CallerDeviceId()
    {
        var raw = User.FindFirst(DeviceIdClaim)?.Value;

        return string.IsNullOrEmpty(raw) ? null : raw;
    }

    /// <summary>
    /// Finds the caller's playing session, preferring the one on the device that made
    /// the request and falling back to the most recently active playing session.
    /// </summary>
    /// <param name="callerId">Authenticated caller.</param>
    /// <returns>The session to act on, or null when the caller is not playing anywhere.</returns>
    private SessionInfo? FindCallerSession(Guid callerId)
    {
        var deviceId = CallerDeviceId();

        return _sessionManager.Sessions
            .Where(s => s.UserId == callerId && s.NowPlayingItem != null)
            .OrderByDescending(s => !string.IsNullOrEmpty(deviceId) && s.DeviceId == deviceId)
            .ThenByDescending(s => s.LastActivityDate)
            .FirstOrDefault();
    }

    /// <summary>
    /// Reads the caller's user id from the authenticated principal.
    /// </summary>
    /// <returns>The caller's id, or null when the request carries no user identity.</returns>
    private Guid? CallerUserId()
    {
        var raw = User.FindFirst(UserIdClaim)?.Value;

        return Guid.TryParse(raw, out var id) && id != Guid.Empty ? id : null;
    }

    /// <summary>
    /// True when the caller may act on a timer owned by <paramref name="ownerId"/>.
    /// Administrators may act on any timer; everyone else only on their own.
    /// </summary>
    /// <param name="ownerId">User id recorded on the timer.</param>
    /// <param name="callerId">Authenticated caller.</param>
    /// <returns>True when the action is permitted.</returns>
    private bool MayActOn(Guid ownerId, Guid callerId)
    {
        return ownerId == callerId || IsAdministrator;
    }

    /// <summary>
    /// Projects a timer into the JSON shape the web client expects. The
    /// remaining times are computed against the manager's clock so the
    /// numbers agree with the state the manager just reported.
    /// </summary>
    /// <param name="timer">Timer snapshot to project.</param>
    /// <param name="now">The same instant the snapshot was evaluated at.</param>
    /// <returns>An anonymous object matching the client contract.</returns>
    private static object ToDto(SleepTimer timer, DateTime now)
    {
        return new
        {
            timer.SessionId,
            timer.DeviceId,
            timer.UserId,
            StartTime = timer.StartTime.ToString("o"),
            EndTime = timer.EndTime.ToString("o"),
            timer.DurationMinutes,
            State = timer.State.ToString(),
            RemainingSeconds = Math.Max(0, (int)(timer.EndTime - now).TotalSeconds),
            PopupRemainingSeconds = timer.PopupDeadline.HasValue ? Math.Max(0, (int)(timer.PopupDeadline.Value - now).TotalSeconds) : (int?)null,
            timer.FadeEnabled,
            timer.FadeDurationSeconds
        };
    }

    /// <summary>
    /// Returns all active timers across all sessions. Administrator only: the payload
    /// contains every session and user id on the server.
    /// </summary>
    [HttpGet]
    [Route("Timers")]
    public IActionResult GetTimers()
    {
        if (!IsAdministrator)
        {
            return Forbid();
        }

        var now = _timerManager.UtcNow;
        return Ok(_timerManager.GetAllTimers(now).Select(t => ToDto(t, now)).ToList());
    }

    /// <summary>
    /// Returns the timer for a specific session, or 404 if there is none or the caller
    /// does not own it. Used by the client on page load to sync with an existing timer.
    /// </summary>
    /// <param name="sessionId">Jellyfin session ID.</param>
    [HttpGet]
    [Route("Timer/{sessionId}")]
    public IActionResult GetTimer(string sessionId)
    {
        var callerId = CallerUserId();
        if (callerId == null)
        {
            return Unauthorized(new { message = "No user identity on the request." });
        }

        var now = _timerManager.UtcNow;
        var timer = _timerManager.GetTimer(sessionId, now);
        if (timer == null || !MayActOn(timer.UserId, callerId.Value))
        {
            return NotFound();
        }

        return Ok(ToDto(timer, now));
    }

    /// <summary>
    /// Returns the active timer for the caller, or 404 if none. The route parameter is
    /// kept for client compatibility and must match the authenticated caller.
    /// </summary>
    /// <param name="userId">Jellyfin user ID (GUID) — must be the caller.</param>
    [HttpGet]
    [Route("TimerByUser/{userId}")]
    public IActionResult GetTimerByUser(string userId)
    {
        if (!Guid.TryParse(userId, out var uid))
        {
            return BadRequest("Invalid user ID format.");
        }

        var callerId = CallerUserId();
        if (callerId == null)
        {
            return Unauthorized(new { message = "No user identity on the request." });
        }

        if (uid != callerId.Value && !IsAdministrator)
        {
            return NotFound();
        }

        var now = _timerManager.UtcNow;
        var candidates = _timerManager.GetAllTimers(now).Where(t => t.UserId == uid).ToList();
        var deviceId = CallerDeviceId();

        // The caller's own device wins, newest first within each tier. The second tier —
        // the most recently started timer on any of their devices — is only reached when
        // the request carries no device id or the timer was started elsewhere.
        var timer = candidates
            .OrderByDescending(t => !string.IsNullOrEmpty(deviceId) && t.DeviceId == deviceId)
            .ThenByDescending(t => t.StartTime)
            .FirstOrDefault();
        if (timer == null)
        {
            return NotFound();
        }

        return Ok(ToDto(timer, now));
    }

    /// <summary>
    /// Start a sleep timer for the caller. If SessionId is omitted, the caller's own
    /// playing session is used.
    /// </summary>
    /// <param name="request">Start request. Any UserId in the body is ignored.</param>
    [HttpPost]
    [Route("Start")]
    public IActionResult StartTimer([FromBody] StartTimerRequest request)
    {
        var callerId = CallerUserId();
        if (callerId == null)
        {
            return Unauthorized(new { message = "No user identity on the request." });
        }

        if (request.DurationMinutes <= 0 || request.DurationMinutes > MaxDurationMinutes)
        {
            return BadRequest($"DurationMinutes must be between 1 and {MaxDurationMinutes}.");
        }

        SessionInfo? session;

        if (!string.IsNullOrWhiteSpace(request.SessionId))
        {
            session = _sessionManager.Sessions.FirstOrDefault(s => s.Id == request.SessionId);

            // Do not confirm that another user's session exists.
            if (session == null || !MayActOn(session.UserId, callerId.Value))
            {
                return NotFound("Session not found.");
            }
        }
        else
        {
            session = FindCallerSession(callerId.Value);

            if (session == null)
            {
                return BadRequest("No active playing session found for the current user.");
            }
        }

        // The owner is the user the session belongs to, not the caller: a timer an
        // administrator starts on someone else's session is that user's timer, so the
        // viewer can see and cancel it from their own player. The device follows the
        // session for the same reason — the caller may be on a different one.
        var deviceId = string.IsNullOrEmpty(session.DeviceId) ? CallerDeviceId() ?? string.Empty : session.DeviceId;
        var started = _timerManager.StartTimer(session.Id, session.UserId, request.DurationMinutes, deviceId);
        if (started == null)
        {
            // Unreachable after the range check above; the manager's cap and the
            // check must agree, so surface it rather than report a start.
            return BadRequest($"DurationMinutes must be between 1 and {MaxDurationMinutes}.");
        }

        // The manager's end time is the one the client will be synced against.
        return Ok(new
        {
            message = $"Sleep timer started for {request.DurationMinutes} minutes",
            sessionId = session.Id,
            endTime = started.EndTime.ToString("o")
        });
    }

    /// <summary>
    /// Cancel a timer by session ID. Called when the user cancels the timer or
    /// dismisses the popup with "Continue Watching".
    /// </summary>
    /// <param name="sessionId">Jellyfin session ID.</param>
    [HttpDelete]
    [Route("Cancel/{sessionId}")]
    public IActionResult CancelTimer(string sessionId)
    {
        var callerId = CallerUserId();
        if (callerId == null)
        {
            return Unauthorized(new { message = "No user identity on the request." });
        }

        var timer = _timerManager.GetTimer(sessionId);
        if (timer == null)
        {
            return NotFound("No sleep timer for that session.");
        }

        if (!MayActOn(timer.UserId, callerId.Value))
        {
            _logger.LogDebug(
                "Refusing cancel of session {SessionId} owned by {OwnerId} for caller {CallerId}",
                sessionId,
                timer.UserId,
                callerId.Value);

            return NotFound("No sleep timer for that session.");
        }

        _timerManager.CancelTimer(sessionId);
        return Ok(new { message = "Sleep timer cancelled" });
    }

    /// <summary>
    /// Add time to an existing timer. If SessionId is omitted, the caller's own playing
    /// session is used.
    /// </summary>
    /// <param name="request">Extend request. Any UserId in the body is ignored.</param>
    [HttpPost]
    [Route("Extend")]
    public IActionResult ExtendTimer([FromBody] ExtendTimerRequest request)
    {
        var callerId = CallerUserId();
        if (callerId == null)
        {
            return Unauthorized(new { message = "No user identity on the request." });
        }

        if (request.AdditionalMinutes <= 0 || request.AdditionalMinutes > MaxDurationMinutes)
        {
            return BadRequest($"AdditionalMinutes must be between 1 and {MaxDurationMinutes}.");
        }

        var sessionId = request.SessionId;

        if (string.IsNullOrWhiteSpace(sessionId))
        {
            sessionId = FindCallerSession(callerId.Value)?.Id;
        }

        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return BadRequest("No active session found for the current user.");
        }

        var timer = _timerManager.GetTimer(sessionId);
        if (timer == null || !MayActOn(timer.UserId, callerId.Value))
        {
            return NotFound("No sleep timer for that session.");
        }

        if (!_timerManager.ExtendTimer(sessionId, request.AdditionalMinutes))
        {
            // The manager refuses invalid or missing timers. Reporting success here used
            // to advance the client's own countdown while the server had nothing to
            // extend, so the two drifted until the OSD was rebuilt.
            return NotFound("Sleep timer could not be extended.");
        }

        // The manager caps the result, so the client follows this end time instead of
        // adding the minutes to its own countdown.
        var extended = _timerManager.GetTimer(sessionId);
        return Ok(new
        {
            message = $"Sleep timer extended by {request.AdditionalMinutes} minutes",
            endTime = extended?.EndTime.ToString("o")
        });
    }

    /// <summary>
    /// Report the user's popup choice. "continue" cancels the timer; "stop" stops
    /// playback. Also called when the popup countdown reaches zero on the client side.
    /// </summary>
    /// <param name="request">Popup response. Any UserId in the body is ignored.</param>
    [HttpPost]
    [Route("PopupResponse")]
    public IActionResult PopupResponse([FromBody] PopupResponseRequest request)
    {
        var callerId = CallerUserId();
        if (callerId == null)
        {
            return Unauthorized(new { message = "No user identity on the request." });
        }

        if (request.Action != "stop" && request.Action != "continue")
        {
            return BadRequest("Action must be \"stop\" or \"continue\".");
        }

        var sessionId = request.SessionId;

        if (string.IsNullOrWhiteSpace(sessionId))
        {
            sessionId = FindCallerSession(callerId.Value)?.Id;
        }

        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return BadRequest("No active session found for the current user.");
        }

        var timer = _timerManager.GetTimer(sessionId);
        if (timer == null || !MayActOn(timer.UserId, callerId.Value))
        {
            return NotFound("No sleep timer for that session.");
        }

        _timerManager.HandlePopupResponse(sessionId, request.Action);
        return Ok(new { message = $"Popup response: {request.Action}" });
    }
}

/// <summary>
/// Request body for starting a timer. UserId is accepted so older clients keep
/// deserialising and ignored: the owner is always the authenticated caller.
/// </summary>
public class StartTimerRequest
{
    /// <summary>
    /// Ignored. Present for client compatibility only.
    /// </summary>
    public Guid UserId { get; set; }

    /// <summary>
    /// Optional. Defaults to the caller's own playing session.
    /// </summary>
    public string? SessionId { get; set; }

    /// <summary>
    /// Countdown length in minutes.
    /// </summary>
    public int DurationMinutes { get; set; }
}

/// <summary>
/// Request body for extending a timer. UserId is accepted for compatibility and ignored.
/// </summary>
public class ExtendTimerRequest
{
    /// <summary>
    /// Ignored. Present for client compatibility only.
    /// </summary>
    public Guid UserId { get; set; }

    /// <summary>
    /// Optional. Defaults to the caller's own playing session.
    /// </summary>
    public string? SessionId { get; set; }

    /// <summary>
    /// Minutes to add to the existing EndTime.
    /// </summary>
    public int AdditionalMinutes { get; set; }
}

/// <summary>
/// Request body for reporting a popup response. UserId is accepted for compatibility
/// and ignored.
/// </summary>
public class PopupResponseRequest
{
    /// <summary>
    /// Ignored. Present for client compatibility only.
    /// </summary>
    public Guid UserId { get; set; }

    /// <summary>
    /// Optional. Defaults to the caller's own playing session.
    /// </summary>
    public string? SessionId { get; set; }

    /// <summary>
    /// "continue" (cancel timer, keep watching) or "stop" (stop playback).
    /// </summary>
    public string Action { get; set; } = string.Empty;
}
