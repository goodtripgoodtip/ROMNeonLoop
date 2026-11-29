namespace GameInstaller;

public interface IInstallerBackgroundInteraction : IInstallerInteraction
{
    Task PreparationReadyAsync(InstallerBackgroundSession session, CancellationToken cancellationToken);
}

public sealed class InstallerBackgroundSession
{
    private readonly SemaphoreSlim gate = new(1);
    private readonly CancellationTokenSource preparation;
    private readonly Func<CancellationToken, Task<int>> launch;
    private readonly Action<IReadOnlyDictionary<string, bool>> saveSettings;
    private bool closed;

    internal InstallerBackgroundSession(InstallerStatus status, CancellationTokenSource preparation,
        Func<CancellationToken, Task<int>> launch, Action<IReadOnlyDictionary<string, bool>> saveSettings)
    {
        Status = status;
        this.preparation = preparation;
        this.launch = launch;
        this.saveSettings = saveSettings;
    }

    public InstallerStatus Status { get; }

    public async Task StopPreparationAsync()
    {
        try { await preparation.CancelAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { }
    }

    public async Task<int> LaunchAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureOpen();
            return await launch(cancellationToken).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    public async Task SaveSettingsAsync(IReadOnlyDictionary<string, bool> settings, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureOpen();
            saveSettings(settings);
        }
        finally { gate.Release(); }
    }

    internal async Task CloseAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try { closed = true; }
        finally { gate.Release(); }
    }

    private void EnsureOpen()
    {
        if (closed)
            throw new InvalidOperationException("Optional preparation has finished. Use the main setup window to play or change settings.");
    }
}
