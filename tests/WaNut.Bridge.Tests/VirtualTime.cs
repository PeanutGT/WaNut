namespace WaNut.Bridge.Tests;

/// <summary>A monotonic clock that only moves when a test moves it.</summary>
internal sealed class VirtualTime : TimeProvider
{
    public TimeSpan Now { get; set; }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Now.Ticks;
}
