using System.IO;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SleepTimer.Middleware;

/// <summary>
/// Middleware that injects the Sleep Timer auto-loader script into Jellyfin's
/// main HTML page response. The auto-loader checks localStorage and only loads
/// the full inject script if the user has installed the button on this device.
/// Nothing here survives a server restart: the timer state itself lives in
/// memory in SleepTimerManager.
/// </summary>
public class SleepTimerMiddleware
{
    // Marker used both to build the tag and to avoid injecting it twice.
    private const string ScriptMarker = "sleeptimer-autoloader.js";

    private readonly RequestDelegate _next;
    private readonly ILogger<SleepTimerMiddleware> _logger;

    /// <summary>
    /// Creates the middleware.
    /// </summary>
    /// <param name="next">The next middleware in the pipeline.</param>
    /// <param name="logger">Logger for middleware diagnostics.</param>
    public SleepTimerMiddleware(RequestDelegate next, ILogger<SleepTimerMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    /// <summary>
    /// Intercepts HTML responses for the web client entry points and injects the
    /// auto-loader script tag before the closing body tag. Non-HTML, non-entry and
    /// compressed responses pass through untouched.
    /// </summary>
    /// <param name="context">The HTTP context for the current request.</param>
    public async Task InvokeAsync(HttpContext context)
    {
        // Capture the response body so we can modify it
        var originalBodyStream = context.Response.Body;

        // Only intercept GET requests to the main web entry points.
        var path = context.Request.Path.Value ?? string.Empty;
        var pathBase = context.Request.PathBase.Value ?? string.Empty;
        var method = context.Request.Method ?? string.Empty;

        // Skip non-GET requests entirely
        if (!string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            await _next(context);
            return;
        }

        if (!IsWebEntryPath(path, pathBase))
        {
            await _next(context);
            return;
        }

        var memoryStream = new MemoryStream();

        try
        {
            // Buffer the response so we can modify the HTML
            context.Response.Body = memoryStream;

            await _next(context);

            // A compressed body is a byte stream, not text. Appending markup to it
            // corrupts the page (the gzip trailer no longer matches the payload), so
            // any content coding we did not ask for is forwarded byte-for-byte.
            if (context.Response.Headers.ContentEncoding.Count > 0)
            {
                memoryStream.Position = 0;
                context.Response.Body = originalBodyStream;

                if (memoryStream.Length > 0)
                {
                    await memoryStream.CopyToAsync(originalBodyStream);
                }

                return;
            }

            // Reset stream and read the response body
            memoryStream.Position = 0;
            using var reader = new StreamReader(memoryStream, Encoding.UTF8);
            var html = await reader.ReadToEndAsync();

            // Only modify HTML responses — this filters out API calls, static
            // assets, and other non-page responses that matched the path pattern
            var contentType = context.Response.ContentType ?? string.Empty;
            if (contentType.Contains("text/html", StringComparison.OrdinalIgnoreCase))
            {
                // Idempotent: a page that already carries the tag is left alone
                if (!html.Contains(ScriptMarker, StringComparison.Ordinal))
                {
                    var tag = BuildScriptTag(context);

                    // Inject before </body>, or append if no </body> tag
                    var bodyIndex = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
                    html = bodyIndex >= 0
                        ? html.Substring(0, bodyIndex) + tag + html.Substring(bodyIndex)
                        : html + tag;
                }

                // Update content length and write the modified HTML
                var modifiedBytes = Encoding.UTF8.GetBytes(html);
                context.Response.ContentLength = modifiedBytes.Length;

                context.Response.Body = originalBodyStream;
                await context.Response.Body.WriteAsync(modifiedBytes);
                return;
            }

            // Not HTML — pass through unchanged
            memoryStream.Position = 0;
            context.Response.Body = originalBodyStream;
            await memoryStream.CopyToAsync(originalBodyStream);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Sleep Timer middleware error");

            // Do NOT re-invoke _next: the response may have partially started and
            // re-invoking would corrupt it. Hand back whatever the server did
            // produce instead of replacing a working page with a blank one.
            context.Response.Body = originalBodyStream;

            try
            {
                if (!context.Response.HasStarted && memoryStream.Length > 0)
                {
                    memoryStream.Position = 0;
                    await memoryStream.CopyToAsync(originalBodyStream);
                }
            }
            catch (Exception inner)
            {
                _logger.LogDebug(inner, "Sleep Timer middleware could not flush the buffered response");
            }
        }
        finally
        {
            memoryStream.Dispose();
        }
    }

    /// <summary>
    /// Builds the script tag for the current request. Uses &lt;script src&gt; rather
    /// than inline JavaScript so a strict Content-Security-Policy does not block it,
    /// and prefixes the request's PathBase so installs served under a sub-path
    /// (/jellyfin, /media, ...) still resolve the file.
    /// </summary>
    /// <param name="context">Current request context, used for PathBase.</param>
    /// <returns>The HTML fragment to inject.</returns>
    private static string BuildScriptTag(HttpContext context)
    {
        var pathBase = context.Request.PathBase.HasValue
            ? context.Request.PathBase.Value!.TrimEnd('/')
            : string.Empty;

        return $"""
<script src="{pathBase}/web/ConfigurationPage?name={ScriptMarker}"></script>
""";
    }

    /// <summary>
    /// Decides whether a request is a web-client entry point. Handles both pipeline
    /// shapes — PathBase already stripped (/web/...) and unstripped
    /// (/jellyfin/web/...) — because this middleware is registered through
    /// IStartupFilter and runs either side of the PathBase mapping depending on how
    /// the host is configured.
    /// </summary>
    /// <param name="path">Request path.</param>
    /// <param name="pathBase">Request path base, if the host already mapped one.</param>
    /// <returns>True when the response is the web client's HTML shell.</returns>
    private static bool IsWebEntryPath(string path, string pathBase)
    {
        if (MatchesEntry(path))
        {
            return true;
        }

        // PathBase recorded on the request: strip it and retry.
        if (!string.IsNullOrEmpty(pathBase) &&
            path.StartsWith(pathBase, StringComparison.OrdinalIgnoreCase) &&
            path.Length > pathBase.Length)
        {
            if (MatchesEntry(path[pathBase.Length..]))
            {
                return true;
            }
        }

        // PathBase not mapped yet: the host base URL is a leading segment we cannot
        // name, so retry from the first /web segment. The prefix must look like a
        // path segment rather than a file name.
        var webIndex = path.IndexOf("/web/", StringComparison.OrdinalIgnoreCase);
        if (webIndex > 0 && !path[..webIndex].Contains('.', StringComparison.Ordinal))
        {
            if (MatchesEntry(path[webIndex..]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Matches the known web-client entry paths: the root document and the SPA
    /// fallback routes that Jellyfin serves as HTML.
    /// </summary>
    /// <param name="local">Path with any base URL already removed.</param>
    /// <returns>True when the path is an HTML entry point.</returns>
    private static bool MatchesEntry(string local)
    {
        if (local.Length == 0)
        {
            local = "/";
        }

        if (local is "/" or "/index.html" or "/web" or "/web/" or "/web/index.html")
        {
            return true;
        }

        // Jellyfin 12.x SPA fallback: /web/<route> without an extension is served as
        // index HTML. Skip API calls and the plugin's own configuration page.
        if (!local.StartsWith("/web/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var segment = local.AsSpan("/web/".Length);

        return !segment.Contains('.') &&
               !segment.StartsWith("api", StringComparison.OrdinalIgnoreCase) &&
               !segment.StartsWith("ConfigurationPage", StringComparison.OrdinalIgnoreCase);
    }
}
