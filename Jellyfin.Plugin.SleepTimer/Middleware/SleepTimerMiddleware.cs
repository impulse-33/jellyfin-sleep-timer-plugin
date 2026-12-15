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
    /// auto-loader script tag before the closing body tag. Non-HTML and non-entry
    /// responses pass through untouched, and so does a body that arrives already
    /// compressed (for example by a proxy), since coded bytes cannot be edited.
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

        if (!IsWebEntryPath(path, pathBase, out var urlPrefix))
        {
            await _next(context);
            return;
        }

        // Jellyfin compresses text/html for every browser that offers a coding, and
        // coded bytes cannot carry the tag. Ask the rest of the pipeline for a plain
        // body; the index page is a few kilobytes, so nothing is lost. A body that
        // still arrives coded (a proxy compressed it upstream) is forwarded untouched.
        context.Request.Headers.AcceptEncoding = "identity";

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
            // assets, and other non-page responses that matched the path pattern.
            // Only a 200 may carry a body we rewrite: a 304/204 with a text/html
            // content type must reach the client without one, and Kestrel rejects
            // a body on those statuses.
            var contentType = context.Response.ContentType ?? string.Empty;
            if (context.Response.StatusCode == StatusCodes.Status200OK
                && contentType.Contains("text/html", StringComparison.OrdinalIgnoreCase))
            {
                // Idempotent: a page that already carries the tag is left alone
                if (!html.Contains(ScriptMarker, StringComparison.Ordinal))
                {
                    var tag = BuildScriptTag(urlPrefix);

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
    /// and prefixes the request's base path so installs served under a sub-path
    /// (/jellyfin, /media, ...) still resolve the file.
    /// </summary>
    /// <param name="urlPrefix">Base path the browser used, without a trailing slash, or empty.</param>
    /// <returns>The HTML fragment to inject.</returns>
    private static string BuildScriptTag(string urlPrefix)
    {
        return $""""
<script src="{urlPrefix}/web/ConfigurationPage?name={ScriptMarker}"></script>
"""";
    }

    /// <summary>
    /// Decides whether a request is a web-client entry point and, when it is,
    /// reports the base path the browser used. Jellyfin wraps its pipeline in
    /// <c>app.Map(BaseUrl)</c>: the base path becomes the request's PathBase only
    /// inside that branch and is restored to its original value on the way out.
    /// This middleware runs outside the branch (IStartupFilter), so it normally
    /// sees the full path (/jellyfin/web/...) and an empty PathBase. A host that
    /// did map a PathBase is handled as well.
    /// </summary>
    /// <param name="path">Request path.</param>
    /// <param name="pathBase">Request path base, if the host already mapped one.</param>
    /// <param name="urlPrefix">Base path the browser used, without a trailing slash; empty when none.</param>
    /// <returns>True when the response is the web client's HTML shell.</returns>
    private bool IsWebEntryPath(string path, string pathBase, out string urlPrefix)
    {
        urlPrefix = string.Empty;

        if (!string.IsNullOrEmpty(pathBase))
        {
            // PathBase mapped by the host: the path is either already relative to it
            // or still carries it in full. Either way the browser's URL started with it.
            if (MatchesEntry(path)
                || (path.StartsWith(pathBase, StringComparison.OrdinalIgnoreCase)
                    && path.Length > pathBase.Length
                    && MatchesEntry(path[pathBase.Length..])))
            {
                var mapped = pathBase.TrimEnd('/');

                // A host mapped at "/" has no prefix to carry, but still wants the tag.
                if (mapped.Length == 0)
                {
                    return true;
                }

                if (IsSafePrefix(mapped))
                {
                    urlPrefix = mapped;
                    return true;
                }

                _logger.LogDebug("Sleep Timer: not injecting into {Path} — PathBase {PathBase} is not a plain path prefix", SanitizeForLog(path), SanitizeForLog(pathBase));
            }

            return false;
        }

        if (MatchesEntry(path))
        {
            return true;
        }

        // PathBase not mapped (the usual case at this position in the pipeline): the
        // base URL is the leading path segment(s) before /web/, which cannot be
        // named in advance. It is taken from a request-derived string that is later
        // interpolated into an HTML attribute, so it must look like path segments
        // and nothing else.
        var webIndex = path.IndexOf("/web/", StringComparison.OrdinalIgnoreCase);
        if (webIndex > 0 && MatchesEntry(path[webIndex..]))
        {
            var prefix = path[..webIndex];
            if (IsSafePrefix(prefix))
            {
                urlPrefix = prefix;
                return true;
            }

            // Skipped rather than risk embedding it. Debug, not warning: any request
            // with a /web/ segment can reach this line, so a warning would be noise.
            _logger.LogDebug("Sleep Timer: not injecting into {Path} — the segment before /web/ is not a plain path prefix", SanitizeForLog(path));
        }

        return false;
    }

    /// <summary>
    /// Makes a request-derived string safe to log: <c>Request.Path</c> is percent-decoded,
    /// so a <c>%0A</c> in it would otherwise put a forged line in the server log.
    /// </summary>
    /// <param name="value">String to log.</param>
    /// <returns>Control characters replaced with '?'.</returns>
    private static string SanitizeForLog(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            builder.Append(char.IsControl(c) ? '?' : c);
        }

        return builder.ToString();
    }

    /// <summary>
    /// True when the prefix is nothing but ordinary path segments. The prefix ends
    /// up in a quoted HTML attribute, and <c>Request.Path</c> is percent-decoded, so
    /// a request for <c>/x%22%3E/web/</c> would otherwise yield a quote (and any
    /// markup after it) inside the tag. A whitelist of segment characters makes the
    /// tag safe to build by interpolation without a further encoding step.
    /// </summary>
    /// <param name="prefix">Candidate prefix, leading slash included.</param>
    /// <returns>True when the prefix is safe to embed.</returns>
    private static bool IsSafePrefix(string prefix)
    {
        const int MaxPrefixLength = 200;

        if (prefix.Length == 0 || prefix.Length > MaxPrefixLength || prefix[0] != '/')
        {
            return false;
        }

        // Split('/') on a leading slash yields an empty first element, so every
        // following segment must be non-empty: no "//", no trailing slash.
        var segments = prefix.Split('/');
        for (var i = 1; i < segments.Length; i++)
        {
            var segment = segments[i];
            if (segment.Length == 0 || segment is "." or "..")
            {
                return false;
            }

            foreach (var c in segment)
            {
                if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '~' or '-'))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Matches the known web-client entry paths: the root document, /web/, and the
    /// paths a client-side route leaves in the address bar. Jellyfin 12 has no
    /// server-side fallback, so a deep link like /web/movies only reaches this code if
    /// a proxy or the host answers it with the index document.
    /// </summary>
    /// <param name="local">Path with any base URL already removed.</param>
    /// <returns>True when the path is an HTML entry point.</returns>
    private static bool MatchesEntry(string local)
    {
        if (local.Length == 0)
        {
            local = "/";
        }

        if (local.Equals("/", StringComparison.OrdinalIgnoreCase)
            || local.Equals("/index.html", StringComparison.OrdinalIgnoreCase)
            || local.Equals("/web", StringComparison.OrdinalIgnoreCase)
            || local.Equals("/web/", StringComparison.OrdinalIgnoreCase)
            || local.Equals("/web/index.html", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Deep links: /web/<route> without a file extension. Jellyfin's own pipeline
        // answers these with the index document only when something in front of it does
        // (a reverse proxy rewrite), so this is a best-effort match, not a host feature.
        // API calls and the plugin's own configuration page are excluded.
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
