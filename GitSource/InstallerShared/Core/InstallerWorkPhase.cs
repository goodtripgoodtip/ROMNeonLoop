namespace GameInstaller;

public sealed record InstallerWorkPhase(string Id, string Name, string? Description = null);

public sealed record InstallerPhaseStatus(InstallerWorkPhase Phase, long? Completed, long? Total,
    TimeSpan? EstimatedRemaining, bool IsComplete);

public sealed record InstallerPhaseProgress(IReadOnlyList<InstallerPhaseStatus> Phases, string? ActivePhaseId,
    TimeSpan? EstimatedRemaining, TimeSpan? MeasuredRemaining);

internal sealed class InstallerPhaseRun(IReadOnlyList<InstallerWorkPhase> phases, string? preparationPhaseId, InstallerEvents events) : IDisposable
{
    private sealed class PhaseState(InstallerWorkPhase phase)
    {
        internal InstallerWorkPhase Phase { get; } = phase;
        internal InstallerStageTiming Timing { get; } = new();
        internal bool Planned { get; set; }
    }

    private readonly PhaseState[] states = phases.Select(phase => new PhaseState(phase)).ToArray();
    private readonly object sync = new();
    private PhaseState? active;

    internal bool HasPhase(string id) => states.Any(state => state.Phase.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    internal void BeginPreparation()
    {
        if (preparationPhaseId is { } id)
            Select(id);
    }

    internal void FinishPreparation()
    {
        if (preparationPhaseId is not { } id)
            return;
        lock (sync)
        {
            PhaseState phase = Find(id);
            Complete(phase);
            if (active == phase)
                active = null;
        }
    }

    internal bool Select(string id)
    {
        lock (sync)
            return Activate(Find(id));
    }

    internal void Plan(string id, long total, long completed = 0)
    {
        lock (sync)
        {
            PhaseState phase = Find(id);
            ArgumentOutOfRangeException.ThrowIfNegative(completed);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(completed, total);
            phase.Timing.Plan(total);
            phase.Timing.Observe(completed);
            phase.Timing.Pause();
            phase.Planned = true;
        }
    }

    internal bool Observe(string id, long completed, long total)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(completed);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(completed, total);
        lock (sync)
        {
            PhaseState phase = Find(id);
            bool changed = Activate(phase);
            if (!phase.Planned || total != phase.Timing.Total || completed < phase.Timing.Completed)
                phase.Timing.Plan(total);
            phase.Planned = true;
            phase.Timing.Observe(completed);
            return changed;
        }
    }

    internal void Reset()
    {
        lock (sync)
        {
            active = null;
            foreach (PhaseState state in states)
            {
                state.Planned = false;
                state.Timing.Plan(0);
            }
            BeginPreparation();
        }
    }

    internal void Finish()
    {
        lock (sync)
        {
            foreach (PhaseState state in states)
                Complete(state);
            active = null;
        }
    }

    internal InstallerPhaseProgress Snapshot()
    {
        lock (sync)
        {
            InstallerPhaseStatus[] items = states.Select(state => new InstallerPhaseStatus(state.Phase,
                state.Planned ? state.Timing.Completed : null, state.Planned ? state.Timing.Total : null,
                state.Planned ? state.Timing.EstimateRemaining() : null,
                state.Planned && state.Timing.Completed == state.Timing.Total)).ToArray();
            TimeSpan measured = TimeSpan.Zero;
            foreach (InstallerPhaseStatus item in items)
                if (item.EstimatedRemaining is { } time)
                    measured = TimeSpan.MaxValue - measured < time ? TimeSpan.MaxValue : measured + time;
            return new InstallerPhaseProgress(Array.AsReadOnly(items), active?.Phase.Id,
                items.All(item => item.EstimatedRemaining.HasValue) ? measured : null,
                items.Any(item => item.EstimatedRemaining.HasValue && !item.IsComplete) ? measured : null);
        }
    }

    private PhaseState Find(string id) => states.FirstOrDefault(state => state.Phase.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) ??
        throw new ArgumentException($"Unknown preparation phase: {id}.", nameof(id));

    private bool Activate(PhaseState phase)
    {
        if (active == phase)
            return false;
        active?.Timing.Pause();
        active = phase;
        return true;
    }

    private static void Complete(PhaseState phase)
    {
        phase.Timing.Observe(phase.Timing.Total);
        phase.Timing.Pause();
        phase.Planned = true;
    }

    public void Dispose() => events.EndPhases(this);
}
