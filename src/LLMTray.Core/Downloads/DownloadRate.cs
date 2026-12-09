namespace LLMTray.Core.Downloads;

/// <summary>
/// The speed of the running download and the time it still needs, from the
/// bytes received over the last 20 seconds: steady enough to read, quick to
/// follow a network that changes. Nothing until 3 seconds of samples are in.
/// </summary>
public sealed class DownloadRate(Func<TimeSpan>? clock = null)
{
    static readonly TimeSpan Window = TimeSpan.FromSeconds(20), Least = TimeSpan.FromSeconds(3);
    readonly Func<TimeSpan> now = clock ?? Stopwatch();
    readonly Queue<(TimeSpan At, long Received)> samples = new();
    object? job;

    static Func<TimeSpan> Stopwatch()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        return () => watch.Elapsed;
    }

    /// <summary>Bytes per second; null while it can't be told yet.</summary>
    public double? BytesPerSecond { get; private set; }

    /// <summary>A sample of <paramref name="current"/>: another job, or fewer bytes than before (a retry), starts over.</summary>
    public void Add(object? current, long received)
    {
        var at = now();
        if (!ReferenceEquals(current, job) || (samples.Count > 0 && received < samples.Last().Received))
        {
            samples.Clear();
            BytesPerSecond = null;
            job = current;
        }
        if (current is null) return;
        samples.Enqueue((at, received));
        while (samples.Count > 2 && at - samples.Peek().At > Window) samples.Dequeue();
        var first = samples.Peek();
        var span = at - first.At;
        BytesPerSecond = span >= Least ? (received - first.Received) / span.TotalSeconds : null;
    }

    /// <summary>The time left for <paramref name="total"/> bytes at the current speed; null when unknown or stalled.</summary>
    public TimeSpan? Left(long received, long? total) =>
        total is long t && t > received && BytesPerSecond is double rate && rate >= 1
            ? TimeSpan.FromSeconds(Math.Min((t - received) / rate, TimeSpan.FromDays(30).TotalSeconds))
            : null;
}
