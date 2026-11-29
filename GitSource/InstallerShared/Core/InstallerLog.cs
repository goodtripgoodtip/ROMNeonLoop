using System.Text;
using System.Text.RegularExpressions;

namespace GameInstaller;

public enum InstallerLogLevel { Info, Warning, Error }

public sealed record InstallerLogEntry(DateTimeOffset Timestamp, InstallerLogLevel Level, string Area, string Message);

public interface IInstallerLogger
{
    void Write(InstallerLogEntry entry);
}

public sealed class InstallerLog : IInstallerLogger, IDisposable
{
    private static readonly Regex UrlQuery = new(@"(https?://[^\s?#]+)[?#][^\s]+", RegexOptions.IgnoreCase);
    private readonly StreamWriter writer;
    private readonly IProgress<InstallerLogEntry>? observer;
    private readonly IInstallerLogger? additionalSink;

    public InstallerLog(string directory, IProgress<InstallerLogEntry>? observer = null, IInstallerLogger? additionalSink = null)
    {
        Directory.CreateDirectory(directory);
        Path = System.IO.Path.Combine(directory, $"setup-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.log");
        writer = new StreamWriter(new FileStream(Path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false))
        {
            AutoFlush = true
        };
        this.observer = observer;
        this.additionalSink = additionalSink;
    }

    public string Path { get; }

    public void Write(InstallerLogEntry entry)
    {
        var safeEntry = entry with { Area = Clean(entry.Area), Message = Clean(entry.Message) };
        lock (writer)
            writer.WriteLine($"{safeEntry.Timestamp:O} [{safeEntry.Level}] [{safeEntry.Area}] {safeEntry.Message}");
        try { observer?.Report(safeEntry); }
        catch (Exception) { }
        try { additionalSink?.Write(safeEntry); }
        catch (Exception) { }
    }

    internal static string Clean(string value) => UrlQuery.Replace(value.Replace('\r', ' ').Replace('\n', ' '), "$1?[redacted]");

    public static string RedactPaths(string details, IEnumerable<string?> localPaths)
    {
        ArgumentNullException.ThrowIfNull(details);
        ArgumentNullException.ThrowIfNull(localPaths);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? path in localPaths)
        {
            if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path))
                continue;
            string folder = System.IO.Path.TrimEndingDirectorySeparator(path);
            if (folder == System.IO.Path.GetPathRoot(folder))
                continue;
            paths.Add(folder.Replace('/', '\\'));
            paths.Add(folder.Replace('\\', '/'));
        }
        foreach (string path in paths.OrderByDescending(path => path.Length))
            details = details.Replace(path, "[local folder]", StringComparison.OrdinalIgnoreCase);
        return UrlQuery.Replace(details, "$1?[redacted]");
    }

    public void Dispose()
    {
        lock (writer)
            writer.Dispose();
    }
}

internal sealed class InstallerEvents(IInstallerLogger? logger, IProgress<InstallerProgress>? progress)
{
    private readonly InstallerStageTiming timing = new();
    private InstallerPhaseRun? phaseRun;
    private string? stage;
    private string? nextStage;
    private int stagesCompleted;
    private int stageCount;

    internal void Log(string area, string message, InstallerLogLevel level = InstallerLogLevel.Info)
    {
        try { logger?.Write(new InstallerLogEntry(DateTimeOffset.Now, level, InstallerLog.Clean(area), InstallerLog.Clean(message))); }
        catch (Exception) { }
    }

    internal void Stage(string label, string? next, int done, int count)
    {
        stage = label;
        nextStage = next;
        stagesCompleted = done;
        stageCount = count;
        Log("Setup", next is null ? label : $"{label}. Next: {next}.");
        Report(label);
    }

    internal InstallerPhaseRun? BeginPhases(InstallerStep step)
    {
        if (step.Phases.Count == 0)
            return null;
        var run = new InstallerPhaseRun(step.Phases, step.PreparationPhaseId, this);
        run.BeginPreparation();
        Volatile.Write(ref phaseRun, run);
        Report(step.Name);
        return run;
    }

    internal void EndPhases(InstallerPhaseRun run) => Interlocked.CompareExchange(ref phaseRun, null, run);

    internal void Report(string message, long? completed = null, long? total = null)
    {
        if (progress is null)
            return;

        TimeSpan? elapsed = null;
        TimeSpan? remaining = null;
        lock (timing)
        {
            if (total is long count && completed is long done && count > 0 && done >= 0 && done <= count)
            {
                if (count != timing.Total || done < timing.Completed)
                    timing.Plan(count);
                timing.Observe(done);
                elapsed = timing.Elapsed;
                remaining = timing.EstimateRemaining();
            }
            else if (timing.Total != 0)
                timing.Plan(0);
        }

        progress.Report(new InstallerProgress(message, completed, total)
        {
            Elapsed = elapsed,
            EstimatedRemaining = remaining,
            Stage = stage,
            NextStage = nextStage,
            StagesCompleted = stagesCompleted,
            StageCount = stageCount,
            PhaseProgress = Volatile.Read(ref phaseRun)?.Snapshot()
        });
    }
}
