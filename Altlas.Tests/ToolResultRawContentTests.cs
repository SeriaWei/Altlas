using Altlas.Core;
using Altlas.Tools;
using Microsoft.Extensions.AI;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// <see cref="ToolResultInfo"/> carries two fields: <c>Summary</c> for the console and
/// <c>RawResult</c> for the model. The engine writes <c>RawResult</c> into the session
/// history, so a formatter that suppresses successful output for display purposes must
/// not also suppress it for the model — otherwise the model sees an empty tool result.
/// </summary>
public class ToolResultRawContentTests
{
    private sealed class RecordingObserver : IToolObserver
    {
        public List<ToolResultInfo> Results { get; } = new();
        public void OnCall(ToolCallInfo call) { }
        public void OnResult(ToolResultInfo result) => Results.Add(result);
    }

    private static ToolCallLogger Wrap(ToolRegistration registration, ToolGuard guard)
        => new((AIFunction)registration.Tool, null, null, registration.Formatter, guard);

    [Fact]
    public async Task ReadFile_Success_KeepsFileContentForTheModel_ButNotForTheConsole()
    {
        var dir = Path.Combine(Path.GetTempPath(), "altlas_raw_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "sample.txt"), "hello from the file");

        var registration = ToolRegistry.CreateTools(dir).Single(t => t.Tool.Name == "ReadFile");
        var guard = new ToolGuard();
        var observer = new RecordingObserver();
        guard.AddObserver(observer);

        var logger = Wrap(registration, guard);
        await logger.InvokeAsync(new AIFunctionArguments { ["path"] = "sample.txt" });

        var result = Assert.Single(observer.Results);

        // The console stays quiet on a successful read...
        Assert.Equal("", result.Summary);

        // ...but the model must still receive the content.
        Assert.Contains("hello from the file", result.RawResult);

        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task Engine_WritesReadFileContentIntoSessionHistoryForTheModel()
    {
        var dir = Path.Combine(Path.GetTempPath(), "altlas_raw_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "sample.txt"), "hello from the file");

        var session = new SessionManager();
        var engine = new AgentEngine(
            new ReadFileCallingChatClient(),
            session,
            ToolRegistry.CreateTools(dir));

        await engine.RunTurnAsync("read sample.txt");

        // The tool result message the model will see on the next turn must carry the
        // file content, not the blank display summary.
        var toolMessage = session.OriginalHistory.FirstOrDefault(m => m.Role == ChatRole.Tool);
        Assert.NotNull(toolMessage);
        Assert.Contains(toolMessage!.Contents.OfType<FunctionResultContent>(),
            c => (c.Result?.ToString() ?? "").Contains("hello from the file"));

        Directory.Delete(dir, true);
    }

    /// <summary>Asks for ReadFile once, then answers.</summary>
    private sealed class ReadFileCallingChatClient : IChatClient
    {
        private int _calls;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            if (++_calls == 1)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant,
                [
                    new FunctionCallContent("call_1", "ReadFile",
                        new Dictionary<string, object?> { ["path"] = "sample.txt" }),
                ]);
                await Task.Yield();
            }
            else
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, "finished");
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
