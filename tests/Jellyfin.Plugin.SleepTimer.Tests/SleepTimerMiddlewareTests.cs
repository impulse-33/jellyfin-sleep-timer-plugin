using System.Text;
using Jellyfin.Plugin.SleepTimer.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.SleepTimer.Tests;

public class SleepTimerMiddlewareTests
{
    private const string Marker = "sleeptimer-autoloader.js";

    /// <summary>
    /// Runs one request through the middleware with a stand-in for the rest of the
    /// pipeline, and returns the body the client receives plus the request headers
    /// the pipeline saw.
    /// </summary>
    private static async Task<Result> Run(string method, string path, string? pathBase, Func<HttpContext, Task> next, string? acceptEncoding = null)
    {
        var client = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.PathBase = pathBase ?? string.Empty;
        context.Response.Body = client;
        if (acceptEncoding != null)
        {
            context.Request.Headers.AcceptEncoding = acceptEncoding;
        }

        var seen = new Result();
        var nextCalls = 0;
        var middleware = new SleepTimerMiddleware(_ =>
        {
            nextCalls++;
            return next(context);
        }, NullLogger<SleepTimerMiddleware>.Instance);

        await middleware.InvokeAsync(context);

        seen.NextCalls = nextCalls;
        seen.AcceptEncodingSeenByPipeline = context.Request.Headers.AcceptEncoding.ToString();
        seen.ContentEncoding = context.Response.Headers.ContentEncoding.ToString();
        seen.ContentType = context.Response.ContentType;
        seen.ContentLength = context.Response.ContentLength;
        seen.Body = Encoding.UTF8.GetString(client.ToArray());
        return seen;
    }

    private static Func<HttpContext, Task> Html(string html) => context =>
    {
        context.Response.ContentType = "text/html; charset=utf-8";
        return context.Response.WriteAsync(html);
    };

    [Fact]
    public async Task Injects_the_auto_loader_once_into_the_web_index()
    {
        var html = "<html><head></head><body><div id='app'></div></body></html>";

        var first = await Run("GET", "/web/", null, Html(html));
        var second = await Run("GET", "/web/", null, Html(first.Body));

        Assert.Equal(1, Count(first.Body, Marker));
        Assert.Contains($"<script src=\"/web/ConfigurationPage?name={Marker}\"></script>", first.Body);
        Assert.EndsWith("</body></html>", first.Body);
        Assert.Equal(1, Count(second.Body, Marker));
        Assert.Equal(first.ContentLength, Encoding.UTF8.GetByteCount(first.Body));
    }

    [Theory]
    [InlineData("/web/")]
    [InlineData("/web")]
    [InlineData("/web/index.html")]
    [InlineData("/Web/Index.html")]
    [InlineData("/")]
    [InlineData("/index.html")]
    public async Task Entry_paths_are_recognised(string path)
    {
        var result = await Run("GET", path, null, Html("<body></body>"));

        Assert.Equal(1, Count(result.Body, Marker));
    }

    [Theory]
    [InlineData("POST", "/web/")]
    [InlineData("GET", "/api/system/info")]
    [InlineData("GET", "/web/api/system/info")]
    [InlineData("GET", "/web/ConfigurationPage")]
    [InlineData("GET", "/web/bundle.js")]
    [InlineData("GET", "/Users/Me")]
    public async Task Other_requests_pass_through_untouched(string method, string path)
    {
        var result = await Run(method, path, null, Html("<body></body>"));

        Assert.Equal(0, Count(result.Body, Marker));
        Assert.Equal(1, result.NextCalls);
    }

    [Fact]
    public async Task Non_html_responses_pass_through_byte_for_byte()
    {
        var json = "{\"a\":1,\"b\":[1,2,3]}";
        var result = await Run("GET", "/web/", null, context =>
        {
            context.Response.ContentType = "application/json";
            return context.Response.WriteAsync(json);
        });

        Assert.Equal(json, result.Body);
        Assert.Equal(0, Count(result.Body, Marker));
    }

    [Fact]
    public async Task A_body_compressed_upstream_is_forwarded_unchanged()
    {
        var bytes = new byte[] { 0x1f, 0x8b, 0x08, 0x00, 0xff, 0x00, 0x42 };
        var context = new DefaultHttpContext();
        var client = new MemoryStream();
        context.Request.Method = "GET";
        context.Request.Path = "/web/";
        context.Response.Body = client;
        var middleware = new SleepTimerMiddleware(async ctx =>
        {
            ctx.Response.Headers.ContentEncoding = "gzip";
            ctx.Response.ContentType = "text/html";
            await ctx.Response.Body.WriteAsync(bytes);
        }, NullLogger<SleepTimerMiddleware>.Instance);

        await middleware.InvokeAsync(context);

        Assert.Equal(bytes, client.ToArray());
        Assert.Equal("gzip", context.Response.Headers.ContentEncoding.ToString());
    }

    [Fact]
    public async Task Html_without_a_body_tag_gets_the_tag_appended()
    {
        var result = await Run("GET", "/web/", null, Html("<html><head></head></html>"));

        Assert.EndsWith($"<script src=\"/web/ConfigurationPage?name={Marker}\"></script>", result.Body);
    }

    [Fact]
    public async Task A_failure_downstream_flushes_what_was_produced_and_does_not_reinvoke()
    {
        var result = await Run("GET", "/web/", null, async context =>
        {
            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.WriteAsync("<html><body><p>partial</p>");
            throw new InvalidOperationException("downstream failure");
        });

        Assert.Equal(1, result.NextCalls);
        Assert.Equal("<html><body><p>partial</p>", result.Body);
    }

    /// <summary>
    /// Stand-in for Jellyfin's response compression middleware: codes the body
    /// whenever the request offers a coding the default provider accepts.
    /// </summary>
    private static Func<HttpContext, Task> CompressingNext(string html) => async context =>
    {
        context.Response.ContentType = "text/html; charset=utf-8";
        var accept = context.Request.Headers.AcceptEncoding.ToString();
        if (accept.Contains("gzip") || accept.Contains("br") || accept.Contains("deflate"))
        {
            using var coded = new MemoryStream();
            using (var gzip = new System.IO.Compression.GZipStream(coded, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            {
                var bytes = Encoding.UTF8.GetBytes(html);
                await gzip.WriteAsync(bytes);
            }

            context.Response.Headers.ContentEncoding = "gzip";
            await context.Response.Body.WriteAsync(coded.ToArray());
            return;
        }

        await context.Response.WriteAsync(html);
    };

    [Fact]
    public async Task Entry_requests_ask_the_pipeline_for_an_uncompressed_body()
    {
        // Every browser offers gzip/br, so a pipeline that compresses text/html hands
        // this middleware coded bytes; a coded body cannot carry the tag.
        var result = await Run("GET", "/web/", null, CompressingNext("<html><body></body></html>"), acceptEncoding: "gzip, deflate, br, zstd");

        Assert.Equal("identity", result.AcceptEncodingSeenByPipeline);
        Assert.Equal(string.Empty, result.ContentEncoding);
        Assert.Equal(1, Count(result.Body, Marker));
    }

    [Fact]
    public async Task Other_requests_keep_their_accept_encoding()
    {
        var result = await Run("GET", "/api/system/info", null, CompressingNext("{}"), acceptEncoding: "gzip");

        Assert.Equal("gzip", result.AcceptEncodingSeenByPipeline);
        Assert.Equal("gzip", result.ContentEncoding);
    }

    [Theory]
    [InlineData("/web/", "", "/web/ConfigurationPage?name=" + Marker)]
    [InlineData("/jellyfin/web/", "", "/jellyfin/web/ConfigurationPage?name=" + Marker)]
    [InlineData("/media/web/index.html", "", "/media/web/ConfigurationPage?name=" + Marker)]
    [InlineData("/web/", "/jellyfin", "/jellyfin/web/ConfigurationPage?name=" + Marker)]
    [InlineData("/web/", "/", "/web/ConfigurationPage?name=" + Marker)]
    public async Task The_tag_carries_the_prefix_the_browser_used(string path, string pathBase, string expectedSrc)
    {
        // Jellyfin maps its base URL only inside its own Map branch and restores the
        // original values on the way out, so the outermost middleware sees an empty
        // PathBase even though the browser's URL started with the prefix.
        var result = await Run("GET", path, pathBase, Html("<html><body></body></html>"));

        Assert.Contains($"<script src=\"{expectedSrc}\"></script>", result.Body);
    }

    [Fact]
    public async Task A_request_prefix_that_is_not_plain_path_segments_is_never_embedded()
    {
        // Request.Path arrives percent-decoded, so this is what the middleware sees for
        // /x%22%3E%3Cscript%3Ealert(1)%2F%2F/web/. Interpolated as-is it would close the
        // src attribute and put markup in the page.
        var result = await Run("GET", "/x\"><script>alert(1)//web/", null, Html("<html><body></body></html>"));

        Assert.Equal(0, Count(result.Body, Marker));
        Assert.Equal("<html><body></body></html>", result.Body);
    }

    [Fact]
    public async Task A_rejected_prefix_is_logged_without_control_characters()
    {
        // The path is percent-decoded on arrival, so a %0A in it would otherwise put a
        // forged line in the server log (Debug level, but still a log).
        var logger = new ListLogger<SleepTimerMiddleware>();
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/evil\ninjected/web/";
        context.Response.Body = new MemoryStream();
        var middleware = new SleepTimerMiddleware(_ => Task.CompletedTask, logger);

        await middleware.InvokeAsync(context);

        Assert.NotEmpty(logger.Messages);
        Assert.All(logger.Messages, message =>
        {
            Assert.DoesNotContain('\n', message);
            Assert.DoesNotContain('\r', message);
        });
    }

    private sealed class ListLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public List<string> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    [Fact]
    public async Task A_base_url_containing_a_dot_still_resolves()
    {
        var result = await Run("GET", "/media.local/web/", null, Html("<html><body></body></html>"));

        Assert.Contains($"<script src=\"/media.local/web/ConfigurationPage?name={Marker}\"></script>", result.Body);
    }

    [Fact]
    public async Task A_non_200_response_is_never_rewritten()
    {
        // A 304 that still carries a text/html content type must reach the client
        // without a body; setting ContentLength on it makes Kestrel throw.
        var result = await Run("GET", "/web/", null, context =>
        {
            context.Response.StatusCode = StatusCodes.Status304NotModified;
            context.Response.ContentType = "text/html; charset=utf-8";
            return Task.CompletedTask;
        });

        Assert.Equal(0, Count(result.Body, Marker));
        Assert.Null(result.ContentLength);
    }

    private static int Count(string haystack, string needle)
    {
        var count = 0;
        for (var i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0; i = haystack.IndexOf(needle, i + 1, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private sealed class Result
    {
        public string Body { get; set; } = string.Empty;
        public int NextCalls { get; set; }
        public string AcceptEncodingSeenByPipeline { get; set; } = string.Empty;
        public string ContentEncoding { get; set; } = string.Empty;
        public string? ContentType { get; set; }
        public long? ContentLength { get; set; }
    }
}
