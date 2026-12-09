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

        // Old samples leave the 20-second window: a slower network shows soon.
        for (var s = 5; s <= 40; s++)
        {
            t = TimeSpan.FromSeconds(s);
            rate.Add(job, 40_000_000 + (s - 4) * 1_000_000L);
        }
        Assert.Equal(1_000_000, rate.BytesPerSecond!.Value, 3);
    }

    [Fact]
    public void AnotherJobOrARestartStartsOver()
    {
        var t = TimeSpan.Zero;
        var rate = new DownloadRate(() => t);
        var first = new object();
        rate.Add(first, 0);
        t = TimeSpan.FromSeconds(5);
        rate.Add(first, 50);
        Assert.Equal(10, rate.BytesPerSecond);

        t = TimeSpan.FromSeconds(6);
        rate.Add(new object(), 10);
        Assert.Null(rate.BytesPerSecond);

        var again = new DownloadRate(() => t);
        again.Add(first, 100);
        t = TimeSpan.FromSeconds(10);
        again.Add(first, 400);
        t = TimeSpan.FromSeconds(11);
        // Fewer bytes than before: a retry from the start.
        again.Add(first, 5);
        Assert.Null(again.BytesPerSecond);

        rate.Add(null, 0);
        Assert.Null(rate.BytesPerSecond);
        // Stalled: no time left to tell.
        Assert.Null(rate.Left(0, 100));
    }
}
