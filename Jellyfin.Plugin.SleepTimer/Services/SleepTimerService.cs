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
    /// Role Jellyfin assigns to administrators.
    /// </summary>
    private const string AdministratorRole = "Administrator";

    /// <summary>
    /// Longest timer accepted, in minutes. Keeps DateTime.AddMinutes away from
    /// overflow and stops a caller arming a timer for days.
    /// </summary>
    private const int MaxDurationMinutes = 1440;

    private readonly ISessionManager _sessionManager;
    private readonly ILogger<SleepTimerService> _logger;

    /// <summary>
    /// Creates the controller.
    /// </summary>
    /// <param name="sessionManager">Jellyfin session manager.</param>
    /// <param name="logger">Logger.</param>
    public SleepTimerService(ISessionManager sessionManager, ILogger<SleepTimerService> logger)
    {
        _sessionManager = sessionManager;
        _logger = logger;
    }

    private bool IsAdministrator => User.IsInRole(AdministratorRole);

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
    /// Projects a timer into the JSON shape the web client expects.
    /// </summary>
    /// <param name="timer">Timer to project.</param>
    /// <returns>An anonymous object matching the client contract.</returns>
    private static object ToDto(SleepTimer timer)
    {
        return new
        {
            timer.SessionId,
            timer.UserId,
            StartTime = timer.StartTime.ToString("o"),
            EndTime = timer.EndTime.ToString("o"),
            timer.DurationMinutes,
            State = timer.State.ToString(),
            RemainingSeconds = Math.Max(0, (int)timer.Remaining.TotalSeconds),
            PopupRemainingSeconds = timer.PopupRemaining.HasValue ? Math.Max(0, (int)timer.PopupRemaining.Value.TotalSeconds) : (int?)null,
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

        var manager = Plugin.Instance?.TimerManager;
        if (manager == null)
        {
            return StatusCode(503, "Sleep Timer plugin not initialized");
        }

        return Ok(manager.GetAllTimers().Select(ToDto).ToList());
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
        var manager = Plugin.Instance?.TimerManager;
        if (manager == null)
        {
            return StatusCode(503, "Sleep Timer plugin not initialized");
        }

        var callerId = CallerUserId();
        if (callerId == null)
        {
            return Unauthorized(new { message = "No user identity on the request." });
        }

        var timer = manager.GetTimer(sessionId);
        if (timer == null || !MayActOn(timer.UserId, callerId.Value))
        {
            return NotFound();
        }

        return Ok(ToDto(timer));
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
        var manager = Plugin.Instance?.TimerManager;
        if (manager == null)
        {
            return StatusCode(503, "Sleep Timer plugin not initialized");
        }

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

        var timer = manager.GetAllTimers().FirstOrDefault(t => t.UserId == uid);
        if (timer == null)
        {
            return NotFound();
        }

        return Ok(ToDto(timer));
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
        var manager = Plugin.Instance?.TimerManager;
        if (manager == null)
        {
            return StatusCode(503, "Sleep Timer plugin not initialized");
        }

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
            session = _sessionManager.Sessions
                .Where(s => s.UserId == callerId.Value && s.NowPlayingItem != null)
                .OrderByDescending(s => s.LastActivityDate)
                .FirstOrDefault();

            if (session == null)
            {
                return BadRequest("No active playing session found for the current user.");
            }
        }

        manager.StartTimer(session.Id, callerId.Value, request.DurationMinutes);

        return Ok(new
        {
            message = $"Sleep timer started for {request.DurationMinutes} minutes",
            sessionId = session.Id,
            endTime = DateTime.UtcNow.AddMinutes(request.DurationMinutes).ToString("o")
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
        var manager = Plugin.Instance?.TimerManager;
        if (manager == null)
        {
            return StatusCode(503, "Sleep Timer plugin not initialized");
        }

        var callerId = CallerUserId();
        if (callerId == null)
        {
            return Unauthorized(new { message = "No user identity on the request." });
        }

        var timer = manager.GetTimer(sessionId);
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

        manager.CancelTimer(sessionId);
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
        var manager = Plugin.Instance?.TimerManager;
        if (manager == null)
        {
            return StatusCode(503, "Sleep Timer plugin not initialized");
        }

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
            sessionId = _sessionManager.Sessions
                .Where(s => s.UserId == callerId.Value && s.NowPlayingItem != null)
                .OrderByDescending(s => s.LastActivityDate)
                .FirstOrDefault()?.Id;
        }

        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return BadRequest("No active session found for the current user.");
        }

        var timer = manager.GetTimer(sessionId);
        if (timer == null || !MayActOn(timer.UserId, callerId.Value))
        {
            return NotFound("No sleep timer for that session.");
        }

        if (!manager.ExtendTimer(sessionId, request.AdditionalMinutes))
        {
            // The manager refuses invalid or missing timers. Reporting success here used
            // to advance the client's own countdown while the server had nothing to
            // extend, so the two drifted until the OSD was rebuilt.
            return NotFound("Sleep timer could not be extended.");
        }

        return Ok(new { message = $"Sleep timer extended by {request.AdditionalMinutes} minutes" });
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
        var manager = Plugin.Instance?.TimerManager;
        if (manager == null)
        {
            return StatusCode(503, "Sleep Timer plugin not initialized");
        }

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
            sessionId = _sessionManager.Sessions
                .Where(s => s.UserId == callerId.Value && s.NowPlayingItem != null)
                .OrderByDescending(s => s.LastActivityDate)
                .FirstOrDefault()?.Id;
        }

        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return BadRequest("No active session found for the current user.");
        }

        var timer = manager.GetTimer(sessionId);
        if (timer == null || !MayActOn(timer.UserId, callerId.Value))
        {
            return NotFound("No sleep timer for that session.");
        }

        manager.HandlePopupResponse(sessionId, request.Action);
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
