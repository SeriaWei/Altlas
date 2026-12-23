using System.Net;
using System.Text;
using Altlas.Tools;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// Exercises <see cref="WebFetchTool"/> against a local listener: the browser header set,
/// the HTML-to-text extraction, redirect handling, the cookie jar, raw passthrough, paging
/// and charset detection. The listener is the only way to see what the tool actually sends,
/// so every header-level promise is asserted against real request bytes.
/// </summary>
public class WebFetchToolTests : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly string _prefix;
    private readonly WebFetchTool _tool = new();

    private static int _instanceCounter;

    // Unique per test instance so the shared static cookie jar cannot make a run pass
    // without actually setting and replaying the cookie.
    private readonly string _sessionCookie = $"session{Interlocked.Increment(ref _instanceCounter)}";

    /// <summary>Headers of the most recent request, keyed case-insensitively.</summary>
    private Dictionary<string, string> _lastHeaders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Query string of the most recent request, for redirect/echo endpoints.</summary>
    private string? _lastQuery;

    public WebFetchToolTests()
    {
        _prefix = $"http://127.0.0.1:{GetFreePort()}/";
        _listener.Prefixes.Add(_prefix);
        _listener.Start();
        _ = Task.Run(ServeLoopAsync);
    }

    private static int GetFreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private async Task ServeLoopAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch { return; }

            _lastHeaders = ctx.Request.Headers.AllKeys
                .Where(k => k != null)
                .ToDictionary(k => k!, k => ctx.Request.Headers[k] ?? "", StringComparer.OrdinalIgnoreCase);
            _lastQuery = ctx.Request.Url?.Query;

            var path = ctx.Request.Url?.AbsolutePath ?? "/";

            // /echo: returns the request headers as JSON so header assertions can read them.
            if (path == "/echo")
            {
                var sb = new StringBuilder("{");
                bool first = true;
                foreach (var (key, value) in _lastHeaders)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append('"').Append(EscapeJson(key)).Append("\":\"").Append(EscapeJson(value)).Append('"');
                }
                sb.Append('}');
                await WriteAsync(ctx, Encoding.UTF8.GetBytes(sb.ToString()), "application/json");
                continue;
            }

            // /page: a small HTML document with title, script, style, entities and blocks.
            if (path == "/page")
            {
                const string html = """
                    <!DOCTYPE html>
                    <html><head><title>Hello &amp; World</title>
                    <style>body { color: red; }</style>
                    <script>var x = 1;</script>
                    </head><body>
                    <h1>Heading</h1>
                    <p>First &lt;paragraph&gt; &amp; more.</p>
                    <ul><li>one</li><li>two</li></ul>
                    <p>See <a href="https://example.com/docs">the docs</a>.</p>
                    </body></html>
                    """;
                await WriteAsync(ctx, Encoding.UTF8.GetBytes(html), "text/html; charset=utf-8");
                continue;
            }

            // /raw: an HTML body served as text/plain - the tool must not rewrite it.
            if (path == "/raw")
            {
                const string body = "<html><body><p>plain body</p></body></html>";
                await WriteAsync(ctx, Encoding.UTF8.GetBytes(body), "text/plain");
                continue;
            }

            // /redirect: 302 to /page; /redirect2 chains two hops.
            if (path == "/redirect")
            {
                ctx.Response.StatusCode = 302;
                ctx.Response.Headers["Location"] = _prefix + "page";
                ctx.Response.Close();
                continue;
            }

            if (path == "/redirect2")
            {
                ctx.Response.StatusCode = 301;
                ctx.Response.Headers["Location"] = _prefix + "redirect";
                ctx.Response.Close();
                continue;
            }

            // /cookie: sets a cookie and redirects back to itself, so the second request in
            // the same fetch must replay it; a later fetch must replay it too.
            if (path == "/cookie")
            {
                var cookie = ctx.Request.Headers["Cookie"] ?? string.Empty;
                if (!cookie.Contains($"{_sessionCookie}=abc123", StringComparison.Ordinal))
                {
                    ctx.Response.Headers["Set-Cookie"] = $"{_sessionCookie}=abc123; Path=/";
                    ctx.Response.StatusCode = 302;
                    ctx.Response.Headers["Location"] = _prefix + "cookie";
                    ctx.Response.Close();
                }
                else
                {
                    await WriteAsync(ctx, Encoding.UTF8.GetBytes(cookie), "text/plain");
                }
                continue;
            }

            // /error: 404 with a body.
            if (path == "/error")
            {
                ctx.Response.StatusCode = 404;
                await WriteAsync(ctx, Encoding.UTF8.GetBytes("not found"), "text/plain");
                continue;
            }

            // /charset: a page with a meta charset and no HTTP charset - the tool must
            // find the declared encoding from the body.
            if (path == "/charset")
            {
                var html = "<html><head><meta charset=\"utf-8\"></head><body><p>中文内容</p></body></html>";
                await WriteAsync(ctx, Encoding.UTF8.GetBytes(html), "text/html");
                continue;
            }

            // /gbk: a legacy Chinese page (GB2312 declared in meta, no HTTP charset).
            if (path == "/gbk")
            {
                var html = "<html><head><meta charset=\"gb2312\"></head><body><p>中文内容</p></body></html>";
                var gbk = Encoding.GetEncoding("gb2312");
                await WriteAsync(ctx, gbk.GetBytes(html), "text/html");
                continue;
            }

            await WriteAsync(ctx, Array.Empty<byte>(), "text/plain");
        }
    }

    private static async Task WriteAsync(HttpListenerContext ctx, byte[] body, string contentType)
    {
        ctx.Response.ContentType = contentType;
        ctx.Response.ContentLength64 = body.Length;
        await ctx.Response.OutputStream.WriteAsync(body);
        ctx.Response.Close();
    }

    private static string EscapeJson(string value) =>
        value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    // ------------------------------------------------------------------ tests

    [Fact]
    public async Task Fetch_HtmlPage_ExtractsReadableTextWithTitle()
    {
        var result = await _tool.Fetch(_prefix + "page");

        Assert.Contains("[Fetched:", result);
        Assert.Contains("Title: Hello & World", result);
        Assert.Contains("Heading", result);
        Assert.Contains("First <paragraph> & more.", result);
        Assert.Contains("- one", result);
        Assert.Contains("- two", result);
        Assert.Contains("See the docs (https://example.com/docs).", result); // link target kept
        Assert.DoesNotContain("var x = 1;", result);       // <script> removed
        Assert.DoesNotContain("color: red", result);        // <style> removed
        Assert.DoesNotContain("<html>", result);            // markup stripped
    }

    [Fact]
    public async Task Fetch_SendsBrowserHeaders()
    {
        await _tool.Fetch(_prefix + "echo");

        Assert.Equal(WebFetchTool.BrowserUserAgent, _lastHeaders["User-Agent"]);
        Assert.Contains("text/html", _lastHeaders["Accept"]);
        Assert.Equal("gzip, deflate, br", _lastHeaders["Accept-Encoding"]);
        Assert.Equal("navigate", _lastHeaders["Sec-Fetch-Mode"]);
        Assert.Equal("document", _lastHeaders["Sec-Fetch-Dest"]);
        Assert.Equal("?1", _lastHeaders["Sec-Fetch-User"]);
        Assert.Equal("none", _lastHeaders["Sec-Fetch-Site"]);
        Assert.Equal("?0", _lastHeaders["Sec-CH-UA-Mobile"]);
        Assert.Contains("Chrome", _lastHeaders["Sec-CH-UA"]);
    }

    [Fact]
    public async Task Fetch_Redirect_IsFollowed()
    {
        var result = await _tool.Fetch(_prefix + "redirect");

        Assert.Contains("Title: Hello & World", result);
        Assert.DoesNotContain("ERROR", result);
    }

    [Fact]
    public async Task Fetch_ChainedRedirects_AreFollowed()
    {
        var result = await _tool.Fetch(_prefix + "redirect2");

        Assert.Contains("Title: Hello & World", result);
        Assert.DoesNotContain("ERROR", result);
    }

    [Fact]
    public async Task Fetch_CookieJar_ReplaysCookiesWithinOneFetchAndAcrossFetches()
    {
        // The endpoint answers only once its own cookie comes back: the first request gets a
        // Set-Cookie plus a redirect, so reaching the plain-text body proves the cookie was
        // stored and replayed across the hop.
        var result = await _tool.Fetch(_prefix + "cookie", raw: true);

        Assert.Contains($"{_sessionCookie}=abc123", result);
        Assert.DoesNotContain("ERROR", result);

        // The shared jar also keeps the cookie for the next fetch, like a browser profile.
        var second = await _tool.Fetch(_prefix + "cookie", raw: true);
        Assert.Contains($"{_sessionCookie}=abc123", second);
        Assert.Contains("Complete body.", second);
    }

    [Fact]
    public async Task Fetch_Raw_ReturnsBodyUntouched()
    {
        var result = await _tool.Fetch(_prefix + "raw", raw: true);

        Assert.Contains("<html><body><p>plain body</p></body></html>", result);
        Assert.DoesNotContain("Title:", result);
    }

    [Fact]
    public async Task Fetch_MaxChars_TruncatesWithContinueHint()
    {
        var result = await _tool.Fetch(_prefix + "page", maxChars: 10);

        Assert.Contains("Page truncated", result);
        Assert.Contains("Use startChar=", result);
    }

    [Fact]
    public async Task Fetch_StartChar_PagesTheBody()
    {
        var first = await _tool.Fetch(_prefix + "page", maxChars: 10);
        var startCharMatch = System.Text.RegularExpressions.Regex.Match(first, @"startChar=(\d+)");
        Assert.True(startCharMatch.Success);

        var second = await _tool.Fetch(_prefix + "page", maxChars: 100, startChar: int.Parse(startCharMatch.Groups[1].Value));

        Assert.Contains("Continuing from character", second);
        Assert.DoesNotContain("ERROR", second);
    }

    [Fact]
    public async Task Fetch_GzipResponse_IsDecompressed()
    {
        // HttpListener refuses to set Content-Encoding (it is a restricted header), so a
        // gzip response is served over a raw TCP listener and fetched through the real
        // tool: this exercises WebFetchTool's own decompression configuration, not a
        // hand-built client that could keep working after the tool's config regresses.
        var plain = Encoding.UTF8.GetBytes("gzip payload here");
        using var compressedStream = new MemoryStream();
        using (var gzip = new System.IO.Compression.GZipStream(compressedStream, System.IO.Compression.CompressionLevel.Optimal, true))
        {
            await gzip.WriteAsync(plain);
        }
        var compressed = compressedStream.ToArray();

        using var tcp = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var port = ((IPEndPoint)tcp.LocalEndpoint).Port;

        var serveTask = Task.Run(async () =>
        {
            using var socket = await tcp.AcceptTcpClientAsync();
            var stream = socket.GetStream();

            // Read until the end of the request headers (the blank line), bounded so a
            // client that never finishes cannot wedge the test.
            var headerBuffer = new List<byte>();
            var single = new byte[1];
            while (headerBuffer.Count < 8192)
            {
                var read = await stream.ReadAsync(single);
                if (read == 0) break;
                headerBuffer.Add(single[0]);
                if (headerBuffer.Count >= 4 &&
                    headerBuffer[^4] == '\r' && headerBuffer[^3] == '\n' &&
                    headerBuffer[^2] == '\r' && headerBuffer[^1] == '\n')
                    break;
            }

            var header = $"HTTP/1.1 200 OK\r\nContent-Encoding: gzip\r\nContent-Type: text/plain\r\nContent-Length: {compressed.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(header));
            await stream.WriteAsync(compressed);
            await stream.FlushAsync();
        });

        var result = await _tool.Fetch($"http://127.0.0.1:{port}/", raw: true);
        await serveTask;

        Assert.Contains("[Fetched:", result);
        Assert.Contains("gzip payload here", result);
        Assert.DoesNotContain("ERROR", result);
    }

    [Fact]
    public async Task Fetch_MetaCharset_IsDetected()
    {
        var result = await _tool.Fetch(_prefix + "charset", raw: true);

        Assert.Contains("中文内容", result);
        Assert.DoesNotContain("ERROR", result);
    }

    [Fact]
    public async Task Fetch_LegacyChineseCharset_IsDecodedNotMojibake()
    {
        // A GB2312 page has to go through the registered code-pages provider; without it
        // the decoder falls back to UTF-8 and the body turns into replacement characters.
        var result = await _tool.Fetch(_prefix + "gbk", raw: true);

        Assert.Contains("中文内容", result);
        Assert.DoesNotContain("\uFFFD", result);
        Assert.DoesNotContain("ERROR", result);
    }

    [Fact]
    public async Task Fetch_StartChar_OnShortBody_SlicesFromTheOffset()
    {
        // The body is far shorter than maxChars, but startChar must still be honoured so the
        // returned window matches the "Continuing from character N" line.
        var result = await _tool.Fetch(_prefix + "raw", raw: true, startChar: 15);

        Assert.Contains("Continuing from character 15", result);
        Assert.Contains("plain body</p></body></html>", result);
        Assert.DoesNotContain("<html>", result);
    }

    [Fact]
    public async Task Fetch_ExtraHeaders_RejectInjectedAndMalformedLines()
    {
        await _tool.Fetch(_prefix + "echo", headers: "X-Good: yes\nBad Name: nope\nX-Evil: a\rb");

        Assert.Equal("yes", _lastHeaders["X-Good"]);
        Assert.DoesNotContain("X-Evil", _lastHeaders.Keys);
        Assert.DoesNotContain("Bad Name", _lastHeaders.Keys);
    }

    [Fact]
    public async Task Fetch_HttpError_ReturnsError()
    {
        var result = await _tool.Fetch(_prefix + "error");

        Assert.StartsWith("[ERROR] HTTP 404", result);
    }

    [Fact]
    public async Task Fetch_InvalidUrl_ReturnsError()
    {
        var result = await _tool.Fetch("not a url");

        Assert.StartsWith("[ERROR]", result);
    }

    [Fact]
    public async Task Fetch_EmptyUrl_ReturnsError()
    {
        var result = await _tool.Fetch("   ");

        Assert.Equal("[ERROR] Empty url.", result);
    }

    [Fact]
    public async Task Fetch_BareHost_IsUpgradedToHttps()
    {
        // An out-of-range port makes the upgraded URL fail validation before any socket is
        // opened. The error still carries the https:// form, proving the bare host was
        // upgraded instead of rejected as "not absolute" — and the test never touches DNS
        // or the network.
        var result = await _tool.Fetch("example.invalid:99999");

        Assert.StartsWith("[ERROR]", result);
        Assert.DoesNotContain("Not an absolute", result);
        Assert.Contains("https://example.invalid:99999", result);
    }

    [Fact]
    public void FormatResult_ShowsTheStatusLine()
    {
        var formatted = _tool.FormatResult("[Fetched: http://x/ | 200 | text/html | 1.2 KB]\nbody\n[Complete body.]");

        Assert.Equal("[Fetched: http://x/ | 200", formatted);
    }

    [Fact]
    public void FormatResult_ShowsErrors()
    {
        var formatted = _tool.FormatResult("[ERROR] HTTP 404 Not Found");

        Assert.StartsWith("[ERROR]", formatted);
    }

    [Fact]
    public void ExtractText_DecodesEntitiesAndStripsTags()
    {
        var text = WebFetchTool.ExtractText(
            "<div>Hello &amp; <b>world</b> &lt;3</div>", out var title);

        Assert.Equal(string.Empty, title);
        Assert.Contains("Hello & world <3", text);
        Assert.DoesNotContain("<div>", text);   // markup gone
        Assert.DoesNotContain("<b>", text);     // inline tag gone
    }

    [Fact]
    public void ExtractText_CapturesTitleOnce()
    {
        var text = WebFetchTool.ExtractText(
            "<html><head><title>My Page</title></head><body>body text</body></html>", out var title);

        Assert.Equal("My Page", title);
        Assert.DoesNotContain("My Page", text);
        Assert.Contains("body text", text);
    }

    public async ValueTask DisposeAsync()
    {
        _listener.Close();
        await Task.CompletedTask;
    }
}