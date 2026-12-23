using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Runtime.CompilerServices;
using Altlas.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// Verifies the HTTP 429 retry wrapper: it retries with a delay, stops after the
/// configured limit, and leaves other failures untouched.
/// </summary>
public class RetryingChatClientTests
{
    [Fact]
    public async Task GetResponseAsync_RetriesRateLimitedResponses()
    {
        var inner = new FlakyChatClient(attempt => attempt switch
        {
            1 => throw RateLimited(),
            2 => throw RateLimited(),
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")),
        });
        var delays = new List<TimeSpan>();
        var client = new RetryingChatClient(inner, baseDelay: TimeSpan.FromSeconds(2), delay: RecordDelay(delays));

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        Assert.Equal("ok", response.Text);
        Assert.Equal(3, inner.Attempts);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)], delays);
    }

    [Fact]
    public async Task GetResponseAsync_GivesUpAfterMaxRetries()
    {
        var inner = new FlakyChatClient(_ => throw RateLimited());
        var delays = new List<TimeSpan>();
        var client = new RetryingChatClient(
            inner,
            maxRetries: 3,
            baseDelay: TimeSpan.FromSeconds(1),
            delay: RecordDelay(delays));

        await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));

        Assert.Equal(4, inner.Attempts); // initial attempt + 3 retries
        Assert.Equal(3, delays.Count);
    }

    [Fact]
    public async Task GetResponseAsync_DoesNotRetryOtherFailures()
    {
        var inner = new FlakyChatClient(_ => throw new HttpRequestException(
            "server error", null, HttpStatusCode.InternalServerError));
        var delays = new List<TimeSpan>();
        var client = new RetryingChatClient(inner, delay: RecordDelay(delays));

        await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));

        Assert.Equal(1, inner.Attempts);
        Assert.Empty(delays);
    }

    [Fact]
    public async Task GetResponseAsync_RecoversFromClientResultException429()
    {
        var inner = new FlakyChatClient(attempt => attempt == 1
            ? throw new ClientResultException(new FakePipelineResponse(429), null)
            : new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        var client = new RetryingChatClient(inner, baseDelay: TimeSpan.FromSeconds(1), delay: RecordDelay([]));

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        Assert.Equal("ok", response.Text);
        Assert.Equal(2, inner.Attempts);
    }

    [Fact]
    public async Task GetResponseAsync_HonoursRetryAfterHeader()
    {
        var response429 = new FakePipelineResponse(429);
        response429.SetHeader("Retry-After", "7");

        var inner = new FlakyChatClient(attempt => attempt == 1
            ? throw new ClientResultException(response429, null)
            : new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        var delays = new List<TimeSpan>();
        var client = new RetryingChatClient(inner, baseDelay: TimeSpan.FromSeconds(1), delay: RecordDelay(delays));

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        Assert.Equal([TimeSpan.FromSeconds(7)], delays);
    }

    [Fact]
    public async Task GetResponseAsync_CapsOversizedRetryAfter()
    {
        var response429 = new FakePipelineResponse(429);
        response429.SetHeader("Retry-After", "7200");

        var inner = new FlakyChatClient(attempt => attempt == 1
            ? throw new ClientResultException(response429, null)
            : new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        var delays = new List<TimeSpan>();
        var client = new RetryingChatClient(inner, delay: RecordDelay(delays));

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        // A provider asking for two hours must not stall the turn for that long.
        Assert.Equal([RetryingChatClient.MaxDelay], delays);
    }

    [Fact]
    public async Task OnRetry_ReportsAttemptLimitAndDelay()
    {
        var inner = new FlakyChatClient(attempt => attempt <= 2
            ? throw RateLimited()
            : new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        var notices = new List<RateLimitRetryInfo>();
        var client = new RetryingChatClient(
            inner,
            maxRetries: 4,
            baseDelay: TimeSpan.FromSeconds(3),
            delay: RecordDelay([]))
        {
            OnRetry = notices.Add,
        };

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        Assert.Equal([1, 2], notices.Select(n => n.Attempt));
        Assert.All(notices, n => Assert.Equal(4, n.MaxRetries));
        Assert.Equal([TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6)], notices.Select(n => n.Delay));
        // The provider's message travels with the notice so the user knows why.
        Assert.Contains("rate limited", notices[0].Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RateLimitRetryInfo_FormatsNoticeForTheUi()
    {
        var info = new RateLimitRetryInfo(
            2, 5, TimeSpan.FromSeconds(4), "HTTP 429 (quota_exceeded_error: 8)");

        Assert.Equal(
            "Rate limited (HTTP 429) \u2014 retry 2/5 in 4s: HTTP 429 (quota_exceeded_error: 8)",
            info.ToNotice());

        Assert.Equal(
            "Rate limited (HTTP 429) \u2014 retry 1/5 in 1.5s",
            new RateLimitRetryInfo(1, 5, TimeSpan.FromSeconds(1.5), null).ToNotice());
    }

    [Fact]
    public async Task Streaming_RetriesWhenFailureHappensBeforeAnyOutput()
    {
        var inner = new FlakyStreamingChatClient();
        var delays = new List<TimeSpan>();
        var client = new RetryingChatClient(inner, baseDelay: TimeSpan.FromSeconds(1), delay: RecordDelay(delays));

        var chunks = new List<string>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
            chunks.Add(update.Text);

        Assert.Equal(["hello"], chunks);
        Assert.Equal(2, inner.Attempts);
        Assert.Single(delays);
    }

    [Fact]
    public async Task Streaming_DoesNotRetryAfterOutputHasBeenEmitted()
    {
        var inner = new PartialThenFailStreamingChatClient();
        var delays = new List<TimeSpan>();
        var client = new RetryingChatClient(inner, baseDelay: TimeSpan.FromSeconds(1), delay: RecordDelay(delays));

        var chunks = new List<string>();
        await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
                chunks.Add(update.Text);
        });

        Assert.Equal(["partial"], chunks);
        Assert.Equal(1, inner.Attempts);
        Assert.Empty(delays);
    }

    private static HttpRequestException RateLimited() =>
        new("rate limited", null, HttpStatusCode.TooManyRequests);

    private static Func<TimeSpan, CancellationToken, Task> RecordDelay(List<TimeSpan> delays) =>
        (delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        };

    /// <summary>Returns (or throws) based on the 1-based attempt number.</summary>
    private sealed class FlakyChatClient(Func<int, ChatResponse> responder) : IChatClient
    {
        public int Attempts { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken ct = default)
        {
            Attempts++;
            return Task.FromResult(responder(Attempts));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken ct = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>Fails with 429 on the first attempt, then streams a chunk.</summary>
    private sealed class FlakyStreamingChatClient : IChatClient
    {
        public int Attempts { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken ct = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            Attempts++;

            if (Attempts == 1)
                throw RateLimited();

            yield return new ChatResponseUpdate(ChatRole.Assistant, "hello");
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>Streams one chunk, then fails with 429.</summary>
    private sealed class PartialThenFailStreamingChatClient : IChatClient
    {
        public int Attempts { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken ct = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            Attempts++;

            yield return new ChatResponseUpdate(ChatRole.Assistant, "partial");
            await Task.Yield();
            throw RateLimited();
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>Minimal PipelineResponse used to build a ClientResultException.</summary>
    private sealed class FakePipelineResponse(int status) : PipelineResponse
    {
        private readonly FakeHeaders _headers = new();

        public override int Status => status;
        public override string ReasonPhrase => string.Empty;
        protected override PipelineResponseHeaders HeadersCore => _headers;

        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override Stream ContentStream { get; set; } = new MemoryStream();
        public override BinaryData Content => BinaryData.FromString("{}");

        public void SetHeader(string name, string value) => _headers.Set(name, value);

        public override BinaryData BufferContent(CancellationToken cancellationToken = default) => Content;

        public override ValueTask<BinaryData> BufferContentAsync(CancellationToken cancellationToken = default)
            => new(Content);

        public override void Dispose() { }
    }

    private sealed class FakeHeaders : PipelineResponseHeaders
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

        public void Set(string name, string value) => _values[name] = value;

        public override bool TryGetValue(string name, out string value)
            => _values.TryGetValue(name, out value!);

        public override bool TryGetValues(string name, out IEnumerable<string> values)
        {
            if (_values.TryGetValue(name, out var value))
            {
                values = [value];
                return true;
            }

            values = [];
            return false;
        }

        public override IEnumerator<KeyValuePair<string, string>> GetEnumerator()
            => _values.GetEnumerator();
    }
}
