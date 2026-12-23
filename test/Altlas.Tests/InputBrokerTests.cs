using Altlas.Tui;
using Altlas.Ui;

namespace Altlas.Tests;

public class InputBrokerTests
{
    private static Task<LineRead> ReadAsync(InputBroker broker, string prompt, bool ignoreWake = false, string? draft = null) =>
        Task.Run(() => broker.Read(prompt, initialText: draft, ignoreWake: ignoreWake));

    private static void WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Condition was not met in time.");
            Thread.Sleep(5);
        }
    }

    [Fact]
    public async Task Submit_ReturnsSubmittedText()
    {
        var broker = new InputBroker();
        var read = ReadAsync(broker, "> ");

        WaitUntil(() => broker.Active is not null);
        broker.Submit("hello");

        var result = await read;
        Assert.Equal(LineReadStatus.Submitted, result.Status);
        Assert.Equal("hello", result.Text);
        Assert.Null(broker.Active);
    }

    [Fact]
    public async Task Wake_InterruptsReplReadAndKeepsDraft()
    {
        var broker = new InputBroker();
        var read = ReadAsync(broker, "> ", draft: "half typed");

        WaitUntil(() => broker.Active is not null);
        broker.SetDraft("half typed more");
        broker.Wake();

        var result = await read;
        Assert.Equal(LineReadStatus.Interrupted, result.Status);
        Assert.Equal("half typed more", result.Text);
    }

    [Fact]
    public async Task Wake_DoesNotInterruptPriorityRead_UntilItResolves()
    {
        var broker = new InputBroker();
        var repl = ReadAsync(broker, "> ");
        WaitUntil(() => broker.Active is not null);

        var approval = ReadAsync(broker, "allow? ", ignoreWake: true);
        WaitUntil(() => broker.Active?.IgnoreWake == true);

        broker.Wake();
        Assert.False(repl.IsCompleted);

        broker.Submit("y");
        Assert.Equal("y", (await approval).Text);

        // The wake that arrived during the approval is delivered to the REPL read underneath.
        var interrupted = await repl;
        Assert.Equal(LineReadStatus.Interrupted, interrupted.Status);
    }

    [Fact]
    public async Task CancelActive_ReturnsCancelled()
    {
        var broker = new InputBroker();
        var read = ReadAsync(broker, "> ");

        WaitUntil(() => broker.Active is not null);
        broker.CancelActive();

        Assert.Equal(LineReadStatus.Cancelled, (await read).Status);
    }

    [Fact]
    public async Task HandleEscape_InterruptsTurnBeforeCancellingRead()
    {
        var broker = new InputBroker();
        var turnRunning = true;
        broker.EscapeRequested = () =>
        {
            if (!turnRunning)
                return false;
            turnRunning = false;
            return true;
        };

        var read = ReadAsync(broker, "> ");
        WaitUntil(() => broker.Active is not null);

        broker.HandleEscape();
        Assert.False(read.IsCompleted);

        broker.HandleEscape();
        Assert.Equal(LineReadStatus.Cancelled, (await read).Status);
    }

    [Fact]
    public async Task EndInput_ReturnsEofForPendingAndLaterReads()
    {
        var broker = new InputBroker();
        var pending = ReadAsync(broker, "> ");
        WaitUntil(() => broker.Active is not null);

        broker.EndInput();

        Assert.Equal(LineReadStatus.Eof, (await pending).Status);
        Assert.Equal(LineReadStatus.Eof, broker.Read("> ").Status);
    }
}
