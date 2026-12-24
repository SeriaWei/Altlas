using Altlas.Core;
using Altlas.Tools;
using Microsoft.Extensions.AI;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// The runtime owns a single <see cref="ToolRecorder"/> and rebuilds the engine on model
/// switches, new/resumed sessions and AGENTS.md reloads. Each rebuild must not register
/// the same recorder with the guard again: duplicate observers make one tool call record
/// N times, which silently corrupts the conversation history fed back to the model.
/// </summary>
public class ToolObserverRegistrationTests
{
    private sealed class RecordingObserver : IToolObserver
    {
        public List<ToolCallInfo> Calls { get; } = new();
        public List<ToolResultInfo> Results { get; } = new();

        public void OnCall(ToolCallInfo call) => Calls.Add(call);

        public void OnResult(ToolResultInfo result) => Results.Add(result);
    }

    private static AgentEngine BuildEngine(ToolGuard guard, ToolRecorder recorder)
        => new(
            new StaticChatClient(),
            new SessionManager(),
            ToolRegistry.CreateTools(Path.GetTempPath()),
            guard: guard,
            recorder: recorder);

    [Fact]
    public async Task RebuildingEngineWithTheSameRecorder_RecordsEachToolCallOnce()
    {
        var guard = new ToolGuard();
        var recorder = new ToolRecorder();

        // The runtime rebuilds the engine three times (model switch, new session, reload)
        // while keeping one guard and one recorder.
        for (var i = 0; i < 3; i++)
            BuildEngine(guard, recorder);

        await guard.BeforeInvokeAsync(new FakeTool("Glob"), "*", new AIFunctionArguments { ["pattern"] = "*" });
        guard.AfterInvoke("Glob", "ok", "ok", TimeSpan.Zero, ToolOutcome.Success);

        Assert.Single(recorder.Calls);
        Assert.Single(recorder.Results);
    }

    [Fact]
    public async Task AddObserver_SameInstanceTwice_IsRegisteredOnce()
    {
        var guard = new ToolGuard();
        var observer = new RecordingObserver();

        guard.AddObserver(observer).AddObserver(observer);

        await guard.BeforeInvokeAsync(new FakeTool("Glob"), "*", new AIFunctionArguments { ["pattern"] = "*" });

        Assert.Single(observer.Calls);
    }

    /// <summary>Never actually calls the model; the tests only exercise the guard wiring.</summary>
    private sealed class StaticChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
            => Empty();

        private static async IAsyncEnumerable<ChatResponseUpdate> Empty()
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
