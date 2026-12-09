namespace LLMTray.Core.Downloads;

/// <summary>
/// The speed of the running download and the time it still needs, from the
/// bytes read from the network (<see cref="DownloadState.Transferred"/>) over
/// the last 20 seconds: steady enough to read, quick to follow a network that
/// changes or stops. Nothing until 3 seconds of samples are in.
/// </summary>
public sealed class DownloadRate(Func<TimeSpan>? clock = null)
{
    static readonly TimeSpan Window = TimeSpan.FromSeconds(20), Least = TimeSpan.FromSeconds(3);
    /// <summary>Longer than this isn't shown: an estimate that far out says nothing.</summary>
    static readonly TimeSpan Longest = TimeSpan.FromDays(7);
    readonly Func<TimeSpan> now = clock ?? Stopwatch();
    readonly Queue<(TimeSpan At, long Transferred)> samples = new();
    object? job;

    static Func<TimeSpan> Stopwatch()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        return () => watch.Elapsed;
    }

    /// <summary>Bytes per second; null while it can't be told yet.</summary>
    public double? BytesPerSecond { get; private set; }

    /// <summary>
    /// A sample: the job and the bytes it has read from the network. Taken on
    /// every progress report and on a timer, so a stall shows as a falling speed.
    /// Another job, or a smaller count, starts over.
    /// </summary>
    public void Add(object? current, long transferred)
    {
        var at = now();
        if (!ReferenceEquals(current, job) || (samples.Count > 0 && transferred < samples.Last().Transferred))
        {
            samples.Clear();
            BytesPerSecond = null;
            job = current;
        }
        if (current is null) return;
        samples.Enqueue((at, transferred));
        while (samples.Count > 1 && at - samples.Peek().At > Window) samples.Dequeue();
        var first = samples.Peek();
        var span = at - first.At;
        BytesPerSecond = span >= Least ? (transferred - first.Transferred) / span.TotalSeconds : null;
    }

    /// <summary>The time left for the bytes still to come at the current speed; null when unknown, stalled or too far out.</summary>
    public TimeSpan? Left(long received, long? total)
    {
        if (total is not long t || t <= received || BytesPerSecond is not double rate || rate < 1) return null;
        var seconds = (t - received) / rate;
        return seconds > Longest.TotalSeconds ? null : TimeSpan.FromSeconds(seconds);
    }
}
