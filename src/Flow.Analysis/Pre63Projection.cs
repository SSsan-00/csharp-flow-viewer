using Flow.Model;

namespace Flow.Analysis;

/// <summary>Replays the display rules of the last revision before #63 against a loaded analysis snapshot.</summary>
public static class Pre63Projection
{
    public const string Commit = "77b1f2ce0b9e029be89a2720210f4ad8375569eb";

    // All three projectors are synchronous. Keeping this scope thread-local also covers nested
    // Razor-generated and context-bound JS projections without changing the saved inputs or caches.
    [ThreadStatic]
    private static bool active;

    internal static bool Active => active;

    public static FlowDiagram Reconstruct(Func<FlowDiagram> analyze)
    {
        var previous = active;
        try
        {
            active = true;
            return analyze();
        }
        finally { active = previous; }
    }
}
