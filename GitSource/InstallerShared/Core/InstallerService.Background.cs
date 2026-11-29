using System.Security.Cryptography;
using System.Text;

namespace GameInstaller;

public sealed partial class InstallerService
{
    private string BackgroundDirectory(InstallerComponent component, InstallReceipt active)
    {
        string fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{definition.Id}|{component.Id}|{component.BackgroundPreparation!.OutputVersion}|{active.SourceStamp}")));
        return InstallFiles.Under(InstallFiles.Under(store.Prepared, component.Id), fingerprint);
    }

    private PreparedComponent? ReadOwnedPreparation(InstallerComponent component, string directory)
    {
        PreparedComponent? receipt = store.ReadPreparedComponent(directory);
        return receipt is not null && receipt.ProductId == definition.Id && receipt.ComponentId == component.Id &&
            receipt.Fingerprint == Path.GetFileName(directory) ? receipt : null;
    }

    private bool IsPrepared(InstallerComponent component, InstallReceipt active)
    {
        string directory = BackgroundDirectory(component, active);
        return ReadOwnedPreparation(component, directory) is { } receipt && receipt.Files.Length > 0 && receipt.Files.All(file =>
        {
            string path = InstallFiles.Under(Path.Combine(directory, "Content"), file.Path);
            InstallFiles.CheckNoLinks(path);
            var info = new FileInfo(path);
            return info.Exists && info.Length == file.Bytes;
        });
    }

    private async Task<bool> HasVerifiedPreparationAsync(InstallerComponent component, InstallReceipt active, CancellationToken token)
    {
        string directory = BackgroundDirectory(component, active);
        if (ReadOwnedPreparation(component, directory) is not { Files.Length: > 0 } receipt)
            return false;
        foreach (OwnedFile file in receipt.Files)
        {
            token.ThrowIfCancellationRequested();
            string path = InstallFiles.Under(Path.Combine(directory, "Content"), file.Path);
            InstallFiles.CheckNoLinks(path);
            if (!File.Exists(path) || !await FileMatchesAsync(path, file, token).ConfigureAwait(false))
                return false;
        }
        return true;
    }

    private Dictionary<string, string> BackgroundPaths(InstallReceipt active, InstallState state)
    {
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (InstallerComponent component in definition.Components.Where(item => item.BackgroundPreparation is not null))
            if (state.BackgroundSelection?.Contains(component.Id, StringComparer.OrdinalIgnoreCase) == true)
                paths.Add(component.Id, Path.Combine(BackgroundDirectory(component, active), "Content"));
        return paths;
    }

    private string[] InstalledComponents(InstallReceipt active, InstallState state)
    {
        if (state.Active != active.Id || state.BackgroundSelection is not { Length: > 0 } selection)
            return active.Components;
        var installed = new HashSet<string>(active.Components, StringComparer.OrdinalIgnoreCase);
        foreach (string id in selection)
            if (definition.Components.FirstOrDefault(item => item.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) is
                { BackgroundPreparation: not null } component && component.Requires.All(installed.Contains) && IsPrepared(component, active))
                installed.Add(component.Id);
        return installed.ToArray();
    }

    private async Task<InstallResult> FinishInstallAsync(InstallReceipt active, ResolvedGame? source, InstallRequest request,
        InstallerComponent[] jobs, AssetStore assets, IInstallerInteraction? interaction, InstallerEvents events,
        List<SkippedComponent> skipped, int total, CancellationToken token, string? previousActiveId, SetupSession? previousPending)
    {
        bool mayPlay = jobs.Length > 0 && skipped.Count == 0 || previousPending?.LimitedPlayAccepted == true;
        InstallState state = store.ReadState() with
        {
            Active = active.Id,
            BackgroundSelection = jobs.Select(job => job.Id).ToArray()
        };
        bool unfinished = skipped.Count > 0 || jobs.Length > 0;
        state = state with { Session = PlanSetupSession(request, previousPending, InstalledComponents(active, state), unfinished, mayPlay) };
        if (previousActiveId is not null && previousActiveId != active.Id)
            await PublishInstalledGenerationAsync(active, request, interaction, state, events, token).ConfigureAwait(false);
        else
        {
            await ApplySetupIntegrationAsync(active, request, interaction, token).ConfigureAwait(false);
            store.WriteState(state);
        }
        if (jobs.Length > 0)
        {
            await CompleteBackgroundAsync(active, source, request, jobs, assets, interaction, events, skipped, total - jobs.Length, token)
                .ConfigureAwait(false);
            WriteFinishedSession(active, request, previousPending, skipped.Count > 0);
        }
        events.Log("Install", $"Installed {definition.Name} {active.Version}.");
        events.Stage("Installation ready", null, total, total);
        events.Report("Installation ready", 1, 1);
        return Result(active) with { SkippedComponents = skipped.AsReadOnly() };
    }

    private async Task CompleteBackgroundAsync(InstallReceipt active, ResolvedGame? source, InstallRequest request,
        InstallerComponent[] jobs, AssetStore assets, IInstallerInteraction? interaction, InstallerEvents events,
        List<SkippedComponent> skipped, int foregroundStages, CancellationToken token)
    {
        if (jobs.Length == 0)
            return;
        var ready = new HashSet<string>(active.Components, StringComparer.OrdinalIgnoreCase);
        var needed = new List<InstallerComponent>();
        foreach (InstallerComponent job in jobs)
        {
            if (job.Requires.All(ready.Contains) && await HasVerifiedPreparationAsync(job, active, token).ConfigureAwait(false))
                ready.Add(job.Id);
            else
                needed.Add(job);
        }

        if (needed.Count > 0)
        {
            using var optional = CancellationTokenSource.CreateLinkedTokenSource(token);
            SetupSession? recorded = store.ReadSession();
            bool limitedPlay = recorded?.LimitedPlayAccepted == true;
            var status = new InstallerStatus(productDirectory, source, null, active.Version, ready.ToArray(),
                limitedPlay && active.Launch is not null && IsUsable(active))
            {
                RuntimeDirectory = store.Runtime, SettingsPending = definition.Settings.Count > 0 && store.ReadSettings() is null,
                PendingRequest = recorded?.Request ?? request, LimitedPlayAccepted = limitedPlay
            };
            var session = new InstallerBackgroundSession(status, optional, cancellation => LaunchCoreAsync(active.Id, cancellation), SaveSettingsCore);
            try
            {
                if (interaction is IInstallerBackgroundInteraction host)
                    await host.PreparationReadyAsync(session, token).ConfigureAwait(false);
                for (int index = 0; index < needed.Count; index++)
                {
                    token.ThrowIfCancellationRequested();
                    InstallerComponent job = needed[index];
                    if (optional.IsCancellationRequested)
                    {
                        skipped.Add(new(job.Id, job.Name, "Optional preparation stopped. You can resume it later."));
                        continue;
                    }
                    if (!job.Requires.All(ready.Contains))
                    {
                        skipped.Add(new(job.Id, job.Name, "An earlier required component did not finish."));
                        continue;
                    }
                    events.Stage(job.Name, index + 1 < needed.Count ? needed[index + 1].Name : "Review the result",
                        foregroundStages + index, foregroundStages + needed.Count);
                    try
                    {
                        await BuildBackgroundAsync(job, active, source, request, assets, interaction, events, optional.Token).ConfigureAwait(false);
                        ready.Add(job.Id);
                    }
                    catch (Exception error) when (!token.IsCancellationRequested)
                    {
                        if (error is OperationCanceledException)
                            await optional.CancelAsync().ConfigureAwait(false);
                        string reason = optional.IsCancellationRequested ? "Optional preparation stopped. You can resume it later." : InstallerLog.Clean(error.Message);
                        skipped.Add(new(job.Id, job.Name, reason));
                        events.Log(job.Name, reason, InstallerLogLevel.Warning);
                    }
                }
            }
            finally { await session.CloseAsync().ConfigureAwait(false); }
        }
        token.ThrowIfCancellationRequested();
    }

    private void WriteFinishedSession(InstallReceipt active, InstallRequest request, SetupSession? previous, bool unfinished)
    {
        if (PlanSetupSession(request, previous, InstalledComponents(active, store.ReadState()), unfinished,
            mayPlay: store.ReadSession()?.LimitedPlayAccepted == true) is { } session)
            store.WriteSession(session);
    }

    private async Task BuildBackgroundAsync(InstallerComponent component, InstallReceipt active, ResolvedGame? source,
        InstallRequest request, AssetStore assets, IInstallerInteraction? interaction, InstallerEvents events, CancellationToken token)
    {
        string destination = BackgroundDirectory(component, active);
        if (await HasVerifiedPreparationAsync(component, active, token).ConfigureAwait(false))
            return;
        string staged = store.NewStage(Guid.NewGuid().ToString("N"));
        string content = Path.Combine(staged, "Content");
        try
        {
            var available = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (InstallerAsset asset in definition.Required.Assets)
                available.Add(asset.Id, await assets.ResolveAsync(asset, token, canSkip: true).ConfigureAwait(false));
            await ApplyAsync(component.Content, component.Id, content, source, active.SourceStamp, active.Components, assets, available,
                events, request.AllowCapabilityChecks, true, interaction, token, store.Content(active.Id), component.BackgroundPreparation!.OutputVersion)
                .ConfigureAwait(false);
            (OwnedFile[] files, string[] directories) = await RecordContentAsync(content, token).ConfigureAwait(false);
            if (files.Length == 0)
                throw new InvalidDataException("Optional preparation did not produce any files.");
            store.WritePreparedComponent(staged, new PreparedComponent(definition.Id, component.Id, Path.GetFileName(destination), files, directories));
            token.ThrowIfCancellationRequested();
            string? previous = null;
            InstallFiles.CheckNoLinks(destination);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (Directory.Exists(destination))
            {
                if (ReadOwnedPreparation(component, destination) is null)
                    throw new InvalidDataException("The prepared content location belongs to another installation.");
                previous = destination + $".preserved-{Guid.NewGuid():N}";
                Directory.Move(destination, previous);
            }
            try { Directory.Move(staged, destination); }
            catch
            {
                if (previous is not null && !Path.Exists(destination))
                    Directory.Move(previous, destination);
                throw;
            }
            events.Log(component.Name, "Published verified optional content.");
        }
        finally
        {
            if (Directory.Exists(staged))
                TryCleanStage(staged, events);
        }
    }

    private async Task<RemoveResult> RemovePreparedComponentsAsync(InstallerEvents events, CancellationToken token)
    {
        int removed = 0;
        int preserved = 0;
        InstallFiles.CheckNoLinks(store.Prepared);
        if (!Directory.Exists(store.Prepared))
            return new RemoveResult(removed, preserved);
        foreach (string component in Directory.EnumerateDirectories(store.Prepared))
        {
            InstallFiles.CheckNoLinks(component);
            foreach (string directory in Directory.EnumerateDirectories(component))
            {
                token.ThrowIfCancellationRequested();
                string fingerprint = Path.GetFileName(directory);
                if (!InstallFiles.IsHash(fingerprint))
                    continue;
                PreparedComponent? receipt = store.ReadPreparedComponent(directory);
                if (receipt is null || receipt.ProductId != definition.Id || receipt.ComponentId != Path.GetFileName(component) ||
                    receipt.Fingerprint != fingerprint)
                    continue;
                RemoveResult result = await RemoveOwnedContentAsync(Path.Combine(directory, "Content"), receipt.Files, receipt.Directories, events, token)
                    .ConfigureAwait(false);
                removed += result.RemovedFiles;
                preserved += result.PreservedFiles;
                File.Delete(Path.Combine(directory, "receipt.json"));
                if (!Directory.EnumerateFileSystemEntries(directory).Any())
                    Directory.Delete(directory);
            }
            if (!Directory.EnumerateFileSystemEntries(component).Any())
                Directory.Delete(component);
        }
        if (!Directory.EnumerateFileSystemEntries(store.Prepared).Any())
            Directory.Delete(store.Prepared);
        return new RemoveResult(removed, preserved);
    }
}
