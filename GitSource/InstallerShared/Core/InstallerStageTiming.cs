using System.Diagnostics;

namespace GameInstaller;

public sealed class InstallerStageTiming
{
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    private long total;
    private long completed;
    private double? sampledAt;
    private double? secondsPerUnit;

    public long Total => total;
    public long Completed => completed;
    public TimeSpan Elapsed => elapsed.Elapsed;

    public void Plan(long work, bool resetRate = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(work);
        total = work;
        completed = 0;
        sampledAt = null;
        if (resetRate)
            secondsPerUnit = null;
        elapsed.Restart();
    }

    public void Observe(long workCompleted)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(workCompleted, completed);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(workCompleted, total);
        double now = elapsed.Elapsed.TotalSeconds;
        if (workCompleted > completed && sampledAt is double previous && now > previous)
        {
            double sample = (now - previous) / (workCompleted - completed);
            secondsPerUnit = secondsPerUnit is double average ? average * .75 + sample * .25 : sample;
        }
        if (sampledAt is null || workCompleted > completed)
            sampledAt = now;
        completed = workCompleted;
    }

    public void Pause() => sampledAt = null;

    public TimeSpan? EstimateRemaining()
    {
        if (completed >= total)
            return TimeSpan.Zero;
        if (secondsPerUnit is not double rate)
            return null;
        double waited = sampledAt is double sample ? elapsed.Elapsed.TotalSeconds - sample : 0;
        double estimate = (total - completed) * rate - waited;
        return estimate > 0 && estimate < TimeSpan.MaxValue.TotalSeconds ? TimeSpan.FromSeconds(estimate) : null;
    }
}
