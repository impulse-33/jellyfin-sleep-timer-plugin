using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Logging.Abstractions;
using Jellyfin.Plugin.SleepTimer.Services;

namespace Jellyfin.Plugin.SleepTimer.Tests;

/// <summary>
/// Helpers that turn the controller into a plain object under test: a default HTTP
/// context carrying the claims Jellyfin's authentication handler sets, and unpacking
/// of the action results. Actions are invoked directly with their request objects;
/// model binding is not under test here.
/// </summary>
internal static class ControllerTestExtensions
{
    public const string UserIdClaim = "Jellyfin-UserId";
    public const string DeviceIdClaim = "Jellyfin-DeviceId";

    /// <summary>
    /// Principal as built by Jellyfin.Api/Auth/CustomAuthenticationHandler.cs for a
    /// token-authenticated user; administrators carry the Administrator role.
    /// </summary>
    public static ClaimsPrincipal Caller(Guid userId, bool administrator = false, string deviceId = "device-caller")
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, "user"),
            new(ClaimTypes.Role, administrator ? "Administrator" : "User"),
            new(UserIdClaim, userId.ToString("N")),
            new(DeviceIdClaim, deviceId)
        };

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "CustomAuthentication"));
    }

    public static SleepTimerService CreateService(SleepTimerManager manager, FakeSessionManager sessions, ClaimsPrincipal? caller = null)
    {
        var http = new DefaultHttpContext { User = caller ?? new ClaimsPrincipal() };
        return new SleepTimerService(sessions.Instance, manager, NullLogger<SleepTimerService>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
    }

    public static int Status(this IActionResult result) => result switch
    {
        ObjectResult o => o.StatusCode ?? 200,
        StatusCodeResult s => s.StatusCode,
        ForbidResult => 403,
        ChallengeResult => 401,
        _ => 200
    };

    public static T Body<T>(this IActionResult result)
    {
        var value = ((ObjectResult)result).Value;
        return value is T typed
            ? typed
            : throw new InvalidOperationException($"body is {value?.GetType().Name ?? "null"}, expected {typeof(T).Name}");
    }

    /// <summary>
    /// Reads the anonymous timer DTO the controller returns as a property dictionary.
    /// </summary>
    public static Dictionary<string, object?> Fields(this IActionResult result)
    {
        var value = ((ObjectResult)result).Value!;
        return value.GetType().GetProperties().ToDictionary(p => p.Name, p => p.GetValue(value));
    }
}
