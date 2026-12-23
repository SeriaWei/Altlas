using System.ComponentModel;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;

using Altlas.Core;
using Altlas.Core.Logging;

namespace Altlas.Tools;

/// <summary>
/// Fetches a web page over HTTP(S) and returns its readable text.
/// </summary>
/// <remarks>
/// Many sites reject non-browser clients, so every request carries the header set a
/// current desktop Chrome would send (User-Agent, Accept, Accept-Language, Sec-Fetch-*,
/// client hints), a cookie jar, and automatic redirect and decompression handling. HTML
/// is converted to plain text by default; raw returns the body untouched. The download
/// and the returned text are capped, and long pages can be paged with startChar, so one
/// fetch never floods the conversation.
/// </remarks>
public sealed class WebFetchTool : ToolBase
{
    public WebFetchTool() : base("WebFetch", nameof(Fetch))
    {
    }

    // Legacy encodings (GBK/GB2312, Shift-JIS, Windows-1252, ...) only resolve once the
    // code-pages provider is registered; without it a Chinese site declared as gb2312
    // would fall back to UTF-8 and come back as mojibake.
    static WebFetchTool() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>Maximum body characters returned by a single call.</summary>
    internal const int MaxChars = 200_000;

    /// <summary>
    /// Maximum number of bytes read from the response stream. Kept modest because the body
    /// is held as bytes and then as several decoded strings (raw, tag-stripped, collapsed)
    /// while it is processed, so every downloaded byte costs several in memory.
    /// </summary>
    internal const int MaxDownloadBytes = 4 * 1024 * 1024;

    private const int DefaultMaxChars = 20_000;

    private const int RequestTimeoutSeconds = 60;

    /// <summary>How many redirects may be followed before the fetch is aborted.</summary>
    private const int MaxRedirects = 10;

    // A current desktop Chrome on Windows. Anti-bot checks commonly key off this string,
    // so keep it in sync with the client hints in ApplyBrowserHeaders.
    internal const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private const string AcceptHeader =
        "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,image/apng,*/*;q=0.8";

    private const string AcceptLanguageHeader = "zh-CN,zh;q=0.9,en-US;q=0.8,en;q=0.7";

    private const string AcceptEncodingHeader = "gzip, deflate, br";

    private static readonly Regex ScriptStyleBlock = new(
        @"<(script|style|noscript|svg|template)\b[^>]*>.*?</\1\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex HtmlComment = new(
        @"<!--.*?-->",
        RegexOptions.Singleline | RegexOptions.Compiled);

    // <!doctype html>, <![CDATA[...]]>, <?xml ...?> and other markup declarations are
    // not elements and carry no readable text; drop them before the tag walk.
    private static readonly Regex MarkupDeclaration = new(
        @"<![^>]*>|<\?[^>]*>",
        RegexOptions.Compiled);

    private static readonly Regex TitleTag = new(
        @"<title\b[^>]*>(.*?)</title\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex AnyHtmlTag = new(
        @"<(?<open>/?)(?<name>[a-zA-Z][a-zA-Z0-9-]*)[^>]*>",
        RegexOptions.Compiled);

    private static readonly Regex BlankLines = new(@"\n{3,}", RegexOptions.Compiled);

    private static readonly Regex HrefAttribute = new(
        @"\bhref\s*=\s*(?:""(?<value>[^""]*)""|'(?<value>[^']*)'|(?<value>[^\s""'=<>`]+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Cookie jar shared by every fetch, like a browser profile.</summary>
    private static readonly CookieContainer SharedCookies = new();

    /// <summary>
    /// Connection pool and automatic decompression shared by every fetch so keep-alive and
    /// TLS sessions survive across redirect hops and separate calls.
    /// </summary>
    private static readonly SocketsHttpHandler SharedHandler = new()
    {
        UseCookies = true,
        CookieContainer = SharedCookies,
        AllowAutoRedirect = false,
        // Decompress what the Accept-Encoding header advertises. The default is None, so
        // without this a gzip/br body would be handed back compressed.
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        MaxConnectionsPerServer = 8,
        ConnectTimeout = TimeSpan.FromSeconds(15),
    };

    // The tag that opens the block a <title> sits inside, so the title is reported once
    // in the header and not repeated by the block walk.
    private static readonly HashSet<string> TitleContainerTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "head", "html", "body",
    };

    [Description("Fetch a web page or HTTP resource with browser-like headers (User-Agent, Accept, Sec-Fetch-*, cookies) so ordinary anti-bot checks accept the request. HTML is converted to readable plain text by default; set raw=true for the original body. Follows redirects and decompresses gzip/br. Use startChar to page through long pages.")]
    public async Task<string> Fetch(
        [Description("Absolute http:// or https:// URL to fetch.")] string url,
        [Description("Return the raw response body instead of extracting text from HTML. Default: false.")] bool raw = false,
        [Description("Max characters to return (capped at 200000). Default: 20000.")] int maxChars = DefaultMaxChars,
        [Description("0-based character offset into the extracted body, for paging. Default: 0.")] int startChar = 0,
        [Description("Optional extra request headers, one per line as 'Name: Value' (e.g. Referer, Cookie, Authorization).")] string? headers = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            return "[ERROR] Empty url.";

        url = url.Trim();

        // The model sometimes sends a bare host; assume https rather than failing on it.
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (!url.Contains('.') || url.IndexOfAny([' ', '\t', '\n', '\r']) >= 0)
                return $"[ERROR] Not an absolute http(s) URL: {url}";

            url = "https://" + url;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return $"[ERROR] Only http and https URLs are supported: {url}";
        }

        maxChars = Math.Clamp(maxChars, 1, MaxChars);
        startChar = Math.Max(0, startChar);

        var extraHeaders = ParseHeaders(headers);

        Log.Debug("web", "Fetch <- {0}", LogFormatter.OneLine(uri.ToString()));

        try
        {
            return await FetchAsync(uri, raw, maxChars, startChar, extraHeaders, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            Log.Warning("web", "Fetch failed: {0}", ex.Message);
            return $"[ERROR] Request failed: {ex.Message}";
        }
        catch (TaskCanceledException ex)
        {
            Log.Warning("web", "Fetch timed out after {0}s: {1}", RequestTimeoutSeconds, ex.Message);
            return $"[ERROR] Request timed out after {RequestTimeoutSeconds}s.";
        }
        catch (IOException ex)
        {
            Log.Warning("web", "Fetch network error: {0}", ex.Message);
            return $"[ERROR] Network error: {ex.Message}";
        }
    }

    /// <summary>
    /// Performs the fetch: redirects are followed manually so the chain is recorded, every
    /// hop is replayed with the browser headers, and the cookie jar survives the whole
    /// redirect chain - and later fetches, since the handler and jar are process-wide.
    /// </summary>
    private static async Task<string> FetchAsync(
        Uri startUri,
        bool raw,
        int maxChars,
        int startChar,
        IReadOnlyDictionary<string, string>? extraHeaders,
        CancellationToken ct)
    {
        // The handler is shared across fetches: pooling connections keeps the TLS session
        // reusable across hops and calls (which reads as a normal browser visiting several
        // pages instead of a new client each time), and cookies set by one page are sent on
        // the next, as in a browser profile. The cheap per-call HttpClient wrapper carries
        // the timeout; it never disposes the shared handler.
        using var client = new HttpClient(SharedHandler, disposeHandler: false)
        {
            Timeout = TimeSpan.FromSeconds(RequestTimeoutSeconds),
        };

        var redirectChain = new List<Uri>();
        var requestUri = startUri;
        HttpResponseMessage? response = null;

        try
        {
            for (int hop = 0; hop <= MaxRedirects; hop++)
            {
                ct.ThrowIfCancellationRequested();

                response?.Dispose();
                response = null;

                using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
                ApplyBrowserHeaders(request, requestUri, redirectChain.Count > 0 ? redirectChain[^1] : null, extraHeaders);

                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

                if ((int)response.StatusCode is >= 300 and <= 399 &&
                    response.Headers.Location is { } location)
                {
                    redirectChain.Add(requestUri);

                    if (!TryResolveRedirect(requestUri, location.ToString(), out var next))
                        return "[ERROR] Redirect target is not a valid absolute URL: " + location;

                    if (hop == MaxRedirects)
                        return "[ERROR] Too many redirects.";

                    requestUri = next;
                    continue;
                }

                break;
            }

            using (response!)
            {
                var status = (int)response!.StatusCode;
                if (status is < 200 or >= 400)
                {
                    var reason = response.ReasonPhrase;
                    var hint = status switch
                    {
                        401 or 403 => " (blocked? try raw=true, or pass extra headers such as Cookie/Authorization via headers)",
                        429 => " (rate limited)",
                        _ => string.Empty,
                    };
                    return $"[ERROR] HTTP {status}{(string.IsNullOrEmpty(reason) ? string.Empty : " " + reason)}{hint}";
                }

                var body = await ReadBodyAsync(response, ct);
                var contentType = response.Content.Headers.ContentType?.MediaType;
                var finalUri = response.RequestMessage?.RequestUri ?? requestUri;

                string title = string.Empty;
                string bodyText;

                if (raw || !IsHtmlLike(contentType, body))
                {
                    bodyText = body;
                }
                else
                {
                    bodyText = ExtractText(body, out title);
                }

                return ComposeResult(finalUri, status, contentType, bodyText, title, raw, maxChars, startChar, redirectChain);
            }
        }
        finally
        {
            response?.Dispose();
        }
    }

    /// <inheritdoc/>
    public override string FormatCall(ToolCallArguments args) =>
        args.Raw("url") ?? ToolDisplay.Generic(args);

    /// <inheritdoc/>
    public override string FormatResult(object? result)
    {
        // One console line: the URL plus the response status. A full body is a
        // conversation payload, not console material (the model already has it).
        var text = result?.ToString() ?? string.Empty;
        if (text.StartsWith("[ERROR]", StringComparison.Ordinal))
            return text;

        var firstLine = text.Split('\n')[0].TrimEnd('\r');

        // "[Fetched: <url> | <status> | ..." - clip after the status so the console
        // line stays short even for long URLs. The URL itself never contains " | ".
        var separator = firstLine.IndexOf(" | ", StringComparison.Ordinal);
        if (separator < 0)
            return firstLine;

        var statusEnd = firstLine.IndexOf(" | ", separator + 3, StringComparison.Ordinal);
        return statusEnd < 0 ? firstLine : firstLine[..statusEnd];
    }

    // ------------------------------------------------------------------ request

    /// <summary>
    /// Applies the header set a current desktop Chrome sends on a top-level navigation,
    /// plus the client hints anti-bot checks read. The values are kept consistent with
    /// <see cref="BrowserUserAgent"/>: the Sec-Fetch-* and Sec-CH-* values describe a
    /// real Chrome 131 navigation, not a generic HTTP client.
    /// </summary>
    private static void ApplyBrowserHeaders(
        HttpRequestMessage request,
        Uri target,
        Uri? referer,
        IReadOnlyDictionary<string, string>? extraHeaders)
    {
        request.Headers.UserAgent.ParseAdd(BrowserUserAgent);
        request.Headers.Accept.ParseAdd(AcceptHeader);
        request.Headers.AcceptLanguage.ParseAdd(AcceptLanguageHeader);
        request.Headers.AcceptEncoding.ParseAdd(AcceptEncodingHeader);
        request.Headers.CacheControl?.NoCache = true;
        request.Headers.Pragma.ParseAdd("1");

        // Top-level navigation shape: the browser tells the server the request was
        // navigated into the address bar, not issued by a script.
        request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", referer is null ? "none" : "same-origin");
        request.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "navigate");
        request.Headers.TryAddWithoutValidation("Sec-Fetch-User", "?1");
        request.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "document");
        request.Headers.TryAddWithoutValidation("Sec-CH-UA", "\"Google Chrome\";v=\"131\", \"Chromium\";v=\"131\", \"Not?A_Brand\";v=\"24\"");
        request.Headers.TryAddWithoutValidation("Sec-CH-UA-Mobile", "?0");
        request.Headers.TryAddWithoutValidation("Sec-CH-UA-Platform", "\"Windows\"");

        request.Headers.TryAddWithoutValidation("Upgrade-Insecure-Requests", "1");

        if (referer is not null)
            request.Headers.Referrer = referer;

        if (extraHeaders is null)
            return;

        // Model-supplied headers (Cookie, Authorization, Referer overrides) go last so
        // they can override anything above, including the default referrer.
        foreach (var (name, value) in extraHeaders)
            request.Headers.TryAddWithoutValidation(name, value);
    }

    /// <summary>
    /// Parses the optional extra-header argument: one "Name: Value" per line. Malformed
    /// lines are skipped silently - the model can retry with a corrected header, and a
    /// fetch should not fail on one bad line. Names must be HTTP token characters and
    /// values must be free of control characters (in particular CR/LF), so a model-supplied
    /// value cannot inject extra lines into the request.
    /// </summary>
    private static IReadOnlyDictionary<string, string>? ParseHeaders(string? headers)
    {
        if (string.IsNullOrWhiteSpace(headers))
            return null;

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in headers.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r').Trim();
            var colon = line.IndexOf(':');
            if (colon <= 0)
                continue;

            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (name.Length == 0 || !IsHeaderToken(name) || !IsHeaderValueSafe(value))
                continue;

            result[name] = value;
        }

        return result.Count == 0 ? null : result;
    }

    private static bool IsHeaderToken(string name)
    {
        foreach (var c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && "!#$%&'*+-.^_`|~".IndexOf(c) < 0)
                return false;
        }

        return true;
    }

    private static bool IsHeaderValueSafe(string value)
    {
        // Printable ASCII, horizontal tab and obs-text (0x80-0xFF) only: CR, LF, NUL and
        // other control characters are invalid in a header or could split the request.
        foreach (var c in value)
        {
            if (c == '\t')
                continue;

            if (c < 0x20 || (c >= 0x7F && c < 0xA0) || c > 0xFF)
                return false;
        }

        return true;
    }

    /// <summary>Resolves a redirect Location against the request URI.</summary>
    private static bool TryResolveRedirect(Uri requestUri, string location, out Uri resolved)
    {
        if (Uri.TryCreate(requestUri, location, out var candidate) &&
            (candidate.Scheme == Uri.UriSchemeHttp || candidate.Scheme == Uri.UriSchemeHttps))
        {
            resolved = candidate;
            return true;
        }

        resolved = requestUri;
        return false;
    }

    // ------------------------------------------------------------------ response reading

    /// <summary>
    /// Reads the response body as text. The stream is capped at
    /// <see cref="MaxDownloadBytes"/> so a runaway page cannot exhaust memory; the
    /// charset comes from the Content-Type header, then the meta tag, else UTF-8.
    /// </summary>
    private static async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);

        var buffer = new byte[81920];
        using var memory = new MemoryStream();
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (memory.Length + read > MaxDownloadBytes)
            {
                // Keep what was read and mark the rest as cut: the caller still gets a
                // usable prefix instead of an error, and the footer reports the cap.
                memory.Write(buffer, 0, (int)(MaxDownloadBytes - memory.Length));
                break;
            }

            memory.Write(buffer, 0, read);
        }

        var bytes = memory.ToArray();
        var contentTypeCharset = response.Content.Headers.ContentType?.CharSet;
        var encoding = ResolveCharset(contentTypeCharset, bytes);

        Log.Debug("web", "Read {0:N0} bytes ({1})", bytes.Length, contentTypeCharset ?? "no charset");
        return encoding.GetString(bytes);
    }

    /// <summary>
    /// Picks the charset for a body: BOM first, then the Content-Type charset, then a
    /// &lt;meta charset&gt; in an HTML head, then UTF-8. A charset nobody supports falls
    /// back to UTF-8 rather than throwing mid-read.
    /// </summary>
    private static Encoding ResolveCharset(string? contentTypeCharset, byte[] bytes)
    {
        if (HasBom(bytes, 0xEF, 0xBB, 0xBF))
            return new UTF8Encoding(false, true);
        if (HasBom(bytes, 0xFF, 0xFE) && (bytes.Length < 4 || bytes[2] != 0))
            return Encoding.Unicode;
        if (HasBom(bytes, 0xFE, 0xFF))
            return Encoding.BigEndianUnicode;
        if (HasBom(bytes, 0x00, 0x00, 0xFE, 0xFF))
            return new UTF32Encoding(true, false, true);
        if (HasBom(bytes, 0xFF, 0xFE, 0x00, 0x00))
            return new UTF32Encoding(false, false, true);

        var candidate = !string.IsNullOrWhiteSpace(contentTypeCharset)
            ? contentTypeCharset
            : FindMetaCharset(bytes);

        if (!string.IsNullOrWhiteSpace(candidate))
        {
            try
            {
                return Encoding.GetEncoding(candidate.Trim());
            }
            catch (ArgumentException)
            {
                // Unsupported or bogus charset name; fall through to UTF-8.
            }
            catch (NotSupportedException)
            {
                // Numeric code page with no provider registered; fall through to UTF-8.
            }
        }

        return Encoding.UTF8;
    }

    private static bool HasBom(byte[] bytes, params byte[] bom)
    {
        if (bytes.Length < bom.Length)
            return false;

        for (int i = 0; i < bom.Length; i++)
        {
            if (bytes[i] != bom[i])
                return false;
        }

        return true;
    }

    /// <summary>Finds the charset named by a &lt;meta charset&gt; in the first KB of an HTML body.</summary>
    private static string? FindMetaCharset(byte[] bytes)
    {
        // Only the head of the document can carry the charset declaration; scanning the
        // whole body for it would waste time on every fetch.
        var head = bytes.Length > 4096 ? bytes.AsSpan(0, 4096) : bytes.AsSpan(0, bytes.Length);
        var text = Encoding.Latin1.GetString(head); // ASCII-safe scan; the match is ASCII too

        var match = Regex.Match(text, @"<meta\b[^>]*?\bcharset\s*=\s*[""']?\s*([A-Za-z0-9_\-:.]+)", RegexOptions.IgnoreCase);
        if (match.Success)
            return match.Groups[1].Value;

        match = Regex.Match(text, @"<meta\b[^>]*?content\s*=\s*[""'][^""']*charset\s*=\s*([A-Za-z0-9_\-:.]+)", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>True when the content type says HTML/XML or the body starts with a markup sign.</summary>
    private static bool IsHtmlLike(string? contentType, string body)
    {
        if (contentType is not null &&
            (contentType.Contains("html", StringComparison.OrdinalIgnoreCase) ||
             contentType.Contains("xml", StringComparison.OrdinalIgnoreCase) ||
             contentType.Contains("xhtml", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (contentType is "text/plain" or "application/json" or "application/javascript" or "application/x-javascript")
            return false;

        var trimmed = body.AsSpan(0, Math.Min(512, body.Length)).ToString().TrimStart();
        return trimmed.StartsWith('<') && trimmed.IndexOf('>') >= 0;
    }

    // ------------------------------------------------------------------ HTML -> text

    /// <summary>
    /// Converts HTML to readable plain text: scripts/styles/conditions removed, tags
    /// turned into the whitespace their block level implies, entities decoded. The
    /// document title is returned through <paramref name="title"/> so the result can
    /// lead with it once.
    /// </summary>
    internal static string ExtractText(string html, out string title)
    {
        title = string.Empty;

        var processed = HtmlComment.Replace(html, string.Empty);
        processed = MarkupDeclaration.Replace(processed, string.Empty);
        processed = ScriptStyleBlock.Replace(processed, string.Empty);

        // A <title> inside <head> is not a block tag, so it would otherwise vanish with
        // the rest of the markup; capture it first, then blank it so it is not repeated.
        var titleMatch = TitleTag.Match(processed);
        if (titleMatch.Success)
        {
            title = DecodeEntities(titleMatch.Groups[1].Value).Trim();
            processed = processed.Remove(titleMatch.Index, titleMatch.Length);
        }

        var builder = new StringBuilder(processed.Length);
        int last = 0;
        var pendingHref = string.Empty;

        foreach (Match match in AnyHtmlTag.Matches(processed))
        {
            builder.Append(processed.AsSpan(last, match.Index - last));
            last = match.Index + match.Length;

            var name = match.Groups["name"].Value;
            if (TitleContainerTags.Contains(name))
                continue;

            var closing = match.Groups["open"].Value.Length > 0;
            switch (name.ToLowerInvariant())
            {
                case "a":
                    // Keep the target so a link is still usable from the plain-text
                    // result: "docs (https://example.com/docs)".
                    if (!closing)
                    {
                        pendingHref = ExtractHref(match.Value);
                    }
                    else if (pendingHref.Length > 0)
                    {
                        builder.Append(" (").Append(pendingHref).Append(')');
                        pendingHref = string.Empty;
                    }
                    break;
                case "br":
                case "hr":
                    builder.Append('\n');
                    break;
                case "li":
                case "dd":
                case "dt":
                    if (!closing) builder.Append(' ');
                    builder.Append("- ");
                    break;
                case "p":
                case "div":
                case "section":
                case "article":
                case "header":
                case "footer":
                case "nav":
                case "main":
                case "aside":
                case "pre":
                case "blockquote":
                case "form":
                case "fieldset":
                case "table":
                case "thead":
                case "tbody":
                case "tr":
                case "td":
                case "th":
                case "dl":
                    builder.Append('\n');
                    break;
                case "h1":
                case "h2":
                case "h3":
                case "h4":
                case "h5":
                case "h6":
                    builder.Append('\n');
                    if (!closing) builder.Append('\n');
                    break;
            }
        }

        builder.Append(processed.AsSpan(last));

        var text = DecodeEntities(builder.ToString());

        // Collapse runs of whitespace the markup produced, then blank lines between
        // blocks, so the result reads like a document rather than a tag soup.
        text = text.Replace('\r', ' ');
        text = BlankLines.Replace(text, "\n\n");
        text = Regex.Replace(text, "[ \\t]+", " ");
        text = Regex.Replace(text, @" ?\n ?", "\n");

        // A list marker alone on a line carries no information (the text after it was
        // already consumed or the item was empty), so drop those lines entirely. The
        // marker may carry a trailing space that the whitespace collapse already ate.
        text = Regex.Replace(text, @"^[ \t]*-[ \t]*(?=\n)", string.Empty, RegexOptions.Multiline);

        // &nbsp; decodes to U+00A0, which looks like a space but is not one; normalise
        // it so the text is plain and searchable.
        text = text.Replace('\u00A0', ' ');

        // Collapse again after removing orphan markers, so the result stays tight.
        text = BlankLines.Replace(text, "\n\n");

        return text.Trim();
    }

    /// <summary>
    /// Returns the usable link target from an opening &lt;a&gt; tag, or an empty string for
    /// missing, in-page fragment and script links (which add nothing in plain text).
    /// </summary>
    private static string ExtractHref(string tag)
    {
        var match = HrefAttribute.Match(tag);
        if (!match.Success)
            return string.Empty;

        var href = DecodeEntities(match.Groups["value"].Value).Trim();
        if (href.Length == 0 || href.StartsWith('#'))
            return string.Empty;

        if (href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
            href.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return string.Empty;

        return href;
    }

    /// <summary>Decodes HTML entities (named ones the text extractor cares about, plus numeric ones).</summary>
    internal static string DecodeEntities(string text)
    {
        if (text.IndexOf('&') < 0)
            return text;

        return HttpUtility.HtmlDecode(text);
    }

    // ------------------------------------------------------------------ result assembly

    /// <summary>
    /// Assembles the final result: an optional title line, the [Fetched: ...] header,
    /// the body window (paged with startChar, capped at maxChars), and a footer that
    /// says where to continue or that the body was cut.
    /// </summary>
    private static string ComposeResult(
        Uri finalUri,
        int status,
        string? contentType,
        string bodyText,
        string title,
        bool raw,
        int maxChars,
        int startChar,
        List<Uri> redirectChain)
    {
        var header = new StringBuilder();
        header.Append($"[Fetched: {finalUri} | {status}");
        if (!string.IsNullOrWhiteSpace(contentType))
            header.Append(" | ").Append(contentType);
        header.Append(" | ").Append(FormatSize(bodyText.Length)).Append(']');

        if (!string.IsNullOrEmpty(title))
            header.AppendLine().Append("Title: ").AppendLine(title);

        if (redirectChain.Count > 0 && !SameHost(finalUri, redirectChain[0]))
        {
            header.AppendLine()
                .Append("Note: redirected across hosts: ")
                .AppendJoin(" -> ", redirectChain.Select(u => u.Host));
        }

        var footer = new StringBuilder();

        if (startChar > 0)
        {
            if (startChar >= bodyText.Length)
            {
                footer.AppendLine()
                    .Append($"[startChar {startChar} is beyond the end of the body ({bodyText.Length:N0} chars)]");
                return header.ToString() + Environment.NewLine + footer.ToString().TrimEnd();
            }

            footer.Append("Continuing from character ").Append(startChar).Append(". ");
        }

        // Always slice from startChar: a short body must still honour the offset so the
        // window matches the "Continuing from character N" line above it.
        var window = bodyText.Substring(startChar, Math.Min(maxChars, bodyText.Length - startChar));

        var shownTo = startChar + window.Length;
        var truncated = shownTo < bodyText.Length;

        if (truncated)
        {
            footer.Append("Page truncated: ").Append(bodyText.Length - shownTo)
                .Append(" more characters. Use startChar=").Append(shownTo).Append(" to continue.");
        }
        else if (startChar == 0)
        {
            footer.Append("Complete body.");
        }
        else
        {
            footer.Append("End of body.");
        }

        var sb = new StringBuilder();
        sb.Append(header);
        sb.AppendLine().Append(window);
        sb.AppendLine().Append(footer);
        return sb.ToString();
    }

    private static bool SameHost(Uri a, Uri b) =>
        string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase);

    private static string FormatSize(int length) =>
        length >= 1_000_000 ? $"{length / 1_000_000d:0.#} MB"
            : length >= 1_000 ? $"{length / 1_000d:0.#} KB"
            : $"{length} chars";
}