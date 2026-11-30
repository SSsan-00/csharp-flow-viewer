using System.Diagnostics;
using System.Diagnostics.Tracing;

namespace Flow.Desktop;

[EventSource(Name = "CSharpFlowViewer-Performance")]
internal sealed class FlowTiming : EventSource
{
    internal static readonly FlowTiming Log = new();

    [NonEvent]
    internal void Record(string phase, long started, int version)
    {
        if (IsEnabled()) Completed(phase, Stopwatch.GetElapsedTime(started).TotalMilliseconds, version);
    }

    [NonEvent]
    internal Sample Measure(string phase) => new(phase, IsEnabled(EventLevel.Informational, Keywords.Detail) ? Stopwatch.GetTimestamp() : 0);

    internal readonly struct Sample(string phase, long started) : IDisposable
    {
        public void Dispose()
        {
            if (started != 0) Log.Detail(phase, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    public static class Keywords
    {
        public const EventKeywords Detail = (EventKeywords)1;
    }

    [Event(3, Level = EventLevel.Informational, Keywords = Keywords.Detail)]
    public void Detail(string phase, double elapsedMs) => WriteEvent(3, phase, elapsedMs);

    [Event(2, Level = EventLevel.Informational, Keywords = Keywords.Detail)]
    public void Count(string counter, int value)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Detail)) WriteEvent(2, counter, value);
    }

    [Event(1, Level = EventLevel.Informational)]
    public void Completed(string phase, double elapsedMs, int version) => WriteEvent(1, phase, elapsedMs, version);
}
