using System.Diagnostics.Tracing;

// Hold a real producer after it computed the old result and before the UI dispatcher can publish it.
internal sealed class PublicationBarrier : EventListener
{
    public readonly TaskCompletionSource Held = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int EntryId { get; set; } = int.MinValue;
    private int attempts;
    public int Attempts => Volatile.Read(ref attempts);

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "CSharpFlowViewer-Performance")
            EnableEvents(source, EventLevel.Informational, EventKeywords.All);
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (e.EventId == 2 && e.Payload is ["annotation-migration-before-publish", int id]
            && id == EntryId)
        {
            Interlocked.Increment(ref attempts);
            if (Held.TrySetResult()) Release.Task.Wait(TimeSpan.FromSeconds(90));
        }
    }
}
