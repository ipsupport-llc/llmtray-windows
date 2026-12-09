using LLMTray.Core.Downloads;
using Xunit;

namespace LLMTray.Core.Tests;

public sealed class DownloadRateTests
{
    [Fact]
    public void TellsTheSpeedAndTimeLeftFromRecentSamples()
    {
        var t = TimeSpan.Zero;
        var rate = new DownloadRate(() => t);
        var job = new object();
        rate.Add(job, 0);
        t = TimeSpan.FromSeconds(2);
        rate.Add(job, 20_000_000);
        // Under 3 seconds of samples: nothing yet.
        Assert.Null(rate.BytesPerSecond);
        Assert.Null(rate.Left(20_000_000, 100_000_000));

        t = TimeSpan.FromSeconds(4);
        rate.Add(job, 40_000_000);
        Assert.Equal(10_000_000, rate.BytesPerSecond);
        Assert.Equal(TimeSpan.FromSeconds(6), rate.Left(40_000_000, 100_000_000));
        Assert.Null(rate.Left(40_000_000, null));
    }

    [Fact]
    public void OnlyTheLast20SecondsCount()
    {
        var t = TimeSpan.Zero;
        var rate = new DownloadRate(() => t);
        var job = new object();
        long bytes = 0;
        // 10 MB/s for 30 s, then 1 MB/s.
        for (var s = 0; s <= 55; s++)
        {
            t = TimeSpan.FromSeconds(s);
            rate.Add(job, bytes);
            bytes += s < 30 ? 10_000_000 : 1_000_000;
        }
        // At 55 s the window (35–55 s) holds only the slower speed; a 30-second one (25–55 s) would still hold fast seconds.
        Assert.Equal(1_000_000, rate.BytesPerSecond!.Value, 3);

        var sparse = new DownloadRate(() => t);
        t = TimeSpan.Zero;
        sparse.Add(job, 0);
        t = TimeSpan.FromSeconds(25);
        sparse.Add(job, 250_000_000);
        // Two samples 25 s apart: the older one is past the 20-second window, so there's nothing recent to tell from
        // (the notice's timer samples every second, so a running download never gets here).
        Assert.Null(sparse.BytesPerSecond);
    }

    [Fact]
    public void AStallShowsAsAFallingSpeedAndNoTimeLeft()
    {
        var t = TimeSpan.Zero;
        var rate = new DownloadRate(() => t);
        var job = new object();
        rate.Add(job, 0);
        t = TimeSpan.FromSeconds(5);
        rate.Add(job, 50_000_000);
        Assert.Equal(10_000_000, rate.BytesPerSecond);
        // The timer's samples while nothing comes: the same count, time passing.
        for (var s = 6; s <= 30; s++)
        {
            t = TimeSpan.FromSeconds(s);
            rate.Add(job, 50_000_000);
        }
        Assert.Equal(0, rate.BytesPerSecond);
        Assert.Null(rate.Left(50_000_000, 100_000_000));
    }

    [Fact]
    public void AnotherJobOrASmallerCountStartsOver()
    {
        var t = TimeSpan.Zero;
        var rate = new DownloadRate(() => t);
        var first = new object();
        rate.Add(first, 0);
        t = TimeSpan.FromSeconds(5);
        rate.Add(first, 50);
        Assert.Equal(10, rate.BytesPerSecond);

        // Another job with a larger count: the job alone starts it over.
        t = TimeSpan.FromSeconds(6);
        rate.Add(new object(), 500);
        Assert.Null(rate.BytesPerSecond);

        var again = new DownloadRate(() => t);
        again.Add(first, 100);
        t = TimeSpan.FromSeconds(10);
        again.Add(first, 400);
        t = TimeSpan.FromSeconds(11);
        again.Add(first, 5);
        Assert.Null(again.BytesPerSecond);

        rate.Add(null, 0);
        Assert.Null(rate.BytesPerSecond);
    }

    [Fact]
    public void AnEstimateTooFarOutIsNotShown()
    {
        var t = TimeSpan.Zero;
        var rate = new DownloadRate(() => t);
        var job = new object();
        rate.Add(job, 0);
        t = TimeSpan.FromSeconds(10);
        rate.Add(job, 100_000);
        // 50 GB at 10 KB/s: about 58 days.
        Assert.Null(rate.Left(0, 50_000_000_000));
        Assert.NotNull(rate.Left(0, 1_000_000_000));
    }
}
