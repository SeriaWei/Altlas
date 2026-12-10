using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Altlas.Core;

/// <summary>
/// Thrown by <see cref="TurnTrackingChatClient"/> when a request would exceed the
/// configured turn limit. The agent loop treats it as a normal stop condition.
/// </summary>
public sealed class TurnLimitExceededException : Exception
{
    public TurnLimitExceededException(int maxTurns)
        : base($"Turn limit of {maxTurns} reached.")
    {
        MaxTurns = maxTurns;
    }

    /// <summary>The configured maximum number of LLM requests.</summary>
    public int MaxTurns { get; }
}

/// <summary>
/// Counts model requests (one per agent turn) and optionally stops the function-calling
/// loop after a limit. It sits directly above the raw provider client, so each tool
/// round-trip is counted exactly once by the function-invoking layer above it.
/// </summary>
public sealed class TurnTrackingChatClient : DelegatingChatClient
{
    private int _calls;
    private int _maxCalls;

    public TurnTrackingChatClient(IChatClient innerClient, int? maxCalls = null)
        : base(innerClient)
    {
        _maxCalls = maxCalls ?? -1;
    }

    /// <summary>Number of model requests made since the last <see cref="Reset"/>.</summary>
    public int Calls => Volatile.Read(ref _calls);

    /// <summary>Maximum requests allowed, or null for no limit.</summary>
    public int? MaxCalls
    {
        get
        {
            var value = Volatile.Read(ref _maxCalls);
            return value < 0 ? null : value;
        }
        set => Volatile.Write(ref _maxCalls, value ?? -1);
    }

    /// <summary>True once a request was rejected because the limit was reached.</summary>
    public bool LimitReached { get; private set; }

    /// <summary>Starts a fresh count for a new agent turn.</summary>
    public void Reset()
    {
        Interlocked.Exchange(ref _calls, 0);
        LimitReached = false;
    }

    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken ct = default)
    {
        BeforeRequest();
        return base.GetResponseAsync(messages, options, ct);
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        BeforeRequest();

        await foreach (var update in base
            .GetStreamingResponseAsync(messages, options, ct)
            .ConfigureAwait(false))
        {
            yield return update;
        }
    }

    private void BeforeRequest()
    {
        var call = Interlocked.Increment(ref _calls);
        if (MaxCalls is { } limit && call > limit)
        {
            LimitReached = true;
            throw new TurnLimitExceededException(limit);
        }
    }

    /// <summary>Returns true when the exception (or anything it wraps) is a turn-limit signal.</summary>
    public static bool IsLimitException(Exception? ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is TurnLimitExceededException)
                return true;
        }

        return ex is AggregateException aggregate
            && aggregate.InnerExceptions.Any(IsLimitException);
    }
}
