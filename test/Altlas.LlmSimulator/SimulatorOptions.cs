namespace Altlas.LlmSimulator;

/// <summary>Bound from the <c>Simulator</c> configuration section (e.g. <c>--Simulator:TokenDelayMs=10</c>).</summary>
public sealed class SimulatorOptions
{
    /// <summary>Pause between streamed token pieces, simulating generation speed. A request can override it with <c>delay=</c>.</summary>
    public int TokenDelayMs { get; set; } = 20;
}
