using System.Diagnostics;
using System.Globalization;

namespace GameInstaller;

public sealed partial class InstallerService
{
    private sealed class OptionalComponentFailed(InstallerComponent component, Exception error) : Exception(error.Message, error)
    {
        internal InstallerComponent Component { get; } = component;
    }

    private readonly InstallerDefinition definition;
    private readonly string package;
    private readonly InstallStore store;
    private readonly IInstallerLogger? logger;

    public InstallerService(InstallerDefinition definition, string packageDirectory, string? installParent = null, IInstallerLogger? logger = null)
        : this(definition, packageDirectory, installParent, logger, null) { }

    public InstallerService(InstallerDefinition definition, string packageDirectory, string? installParent,
        IInstallerLogger? logger, InstallerServiceOptions? options)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ValidateDefinition(definition);
        this.definition = definition;
        this.logger = logger;
        productDirectory = options?.ProductDirectory is { } destination ? SafeLocalDirectory(destination) :
            definition.Managed is not null && installParent is null ? GetManagedProductDirectory(definition) : GetProductDirectory(definition.Id, installParent);
        string stateDirectory = StateDirectory(productDirectory);
        RuntimeLocation? recorded = InstallStore.ReadRuntime(stateDirectory);
        string? runtime = recorded?.Directory;
        if (runtime is null && options?.RuntimeParent is { } runtimeParent)
        {
            if (definition.Managed is null || new InstallStore(stateDirectory, definition.Id).ReadState().Active is not null)
                throw new InvalidOperationException("Choose a separate runtime drive before creating a managed install.");
            runtime = InstallFiles.Under(SafeLocalDirectory(runtimeParent, allowDriveRoot: true), $"GameInstaller-{definition.Id}-{DirectoryKey(stateDirectory)}");
            InstallFiles.RequireSeparate(runtime, stateDirectory);
            InstallFiles.RequireSeparate(runtime, productDirectory);
        }
        if (runtime is null && definition.Managed?.ConsolidateStorage == true && SamePath(stateDirectory, productDirectory) &&
            !new InstallStore(stateDirectory, definition.Id).HasLegacyRuntime())
            runtime = InstallStore.CentralRuntime(stateDirectory);
        store = new InstallStore(stateDirectory, definition.Id, runtime);
        if (recorded is not null)
            store.ValidateRuntimeOwner();
        bundle = options?.Package;
        if (bundle is not null && (bundle.ProductId != definition.Id || bundle.Version != definition.Version))
            throw new InvalidDataException("The bundled setup package belongs to a different product or version.");
        loosePackage = Path.GetFullPath(packageDirectory);
        if (bundle is null && options?.UseInstalledPayload == true && store.IsManagedOwner() &&
            store.ReadPreparedPackage() is { } cached && cached.Version == definition.Version && InstallFiles.IsHash(cached.Fingerprint))
            retainedPackage = cached;
        string? fingerprint = bundle?.Fingerprint ?? retainedPackage?.Fingerprint;
        package = fingerprint is null ? loosePackage : Path.Combine(store.Cache, "Package", fingerprint);
        platform = definition.Managed is null ? null : options?.Platform ?? new WindowsInstallerPlatform(definition, options?.LauncherExecutable, bundle);
    }

    public static string DefaultInstallParent => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameInstaller");

    public static string GetProductDirectory(string productId, string? installParent = null)
    {
        InstallFiles.CheckSegment(productId);
        return InstallFiles.Under(Path.GetFullPath(installParent ?? DefaultInstallParent), productId);
    }

    public static string GetLogDirectory(string productId, string? installParent = null)
    {
        string directory = Path.Combine(GetProductDirectory(productId, installParent), "Logs");
        InstallFiles.CheckNoLinks(directory);
        return directory;
    }

    public async Task<InstallerStatus> InspectAsync(string? sourceGameDirectory = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        store.EnsureCurrentRuntime();
        InstallState state = store.ReadState();
        InstallReceipt? active = store.ReadReceipt(state.Active);
        ResolvedGame? source = null;
        string? problem = null;
        try { source = await FindSourceForInstallationAsync(sourceGameDirectory, active?.SourceDirectory, cancellationToken).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            problem = error.Message;
        }
        SetupSession? session = definition.Managed is null ? null : store.ReadSession();
        bool canLaunch = active?.Launch is not null && IsUsable(active) && (session is not { Complete: false, LimitedPlayAccepted: false });
        WindowsInstallState? windows = definition.Managed is null ? null : store.ReadWindows();
        return new InstallerStatus(productDirectory, source, problem, active?.Version, active is null ? [] : InstalledComponents(active, state), canLaunch)
        {
            RuntimeDirectory = store.Runtime, CanRemove = active is not null || windows is not null ||
                store.Generations().Any(id => store.ReadReceipt(id) is not null) || session is not null,
            SettingsPending = active is not null && definition.Settings.Count > 0 && store.ReadSettings() is null,
            Shortcuts = windows?.Registration?.Shortcuts, Network = windows?.Network ?? InstallerNetworkChoice.Unchanged,
            PendingRequest = session is { Complete: false } ? session.Request : null,
            LimitedPlayAccepted = session?.LimitedPlayAccepted == true,
            VersionRelation = VersionRelation(active?.Version, definition.Version),
            CanMigrateStorage = CanMigrateStorage(active, windows)
        };
    }

    public Task<InstallReview> PreviewAsync(InstallRequest request, CancellationToken cancellationToken = default) =>
        PreviewCoreAsync(request, null, cancellationToken);

    private async Task<InstallReview> PreviewCoreAsync(InstallRequest request, string? resumeIdentity, CancellationToken cancellationToken,
        string? savedSourceDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        request = NormalizeRequest(request);
        store.EnsureCurrentRuntime();
        store.VerifyRuntimeLocation();
        InstallState state = store.ReadState();
        InstallReceipt? active = store.ReadReceipt(state.Active);
        EnsureInstallVersion(request, active);
        if (request.Intent == InstallIntent.Upgrade)
        {
            if (request.Mode == SetupMode.Easy || request.Components is null)
                request = request with { Components = AvailableComponents(active!.Components.Concat(state.BackgroundSelection ?? [])) };
            if (request.Mode == SetupMode.Easy)
                request = request with { AllowCapabilityChecks = false, Shortcuts = null };
        }
        if (request.Intent == InstallIntent.AddComponents)
        {
            if (active is null)
                throw new InvalidOperationException("Install the base package first.");
            string[] chosenGroups = definition.Components.Where(item => request.Components?.Contains(item.Id) == true &&
                definition.ComponentGroups.Any(group => group.Exclusive && group.Id == item.GroupId)).Select(item => item.GroupId!).ToArray();
            request = request with { Components = InstalledComponents(active, state).Where(id => definition.Components.Any(item => item.Id == id && !chosenGroups.Contains(item.GroupId)))
                .Concat(request.Components ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() };
        }
        InstallerComponent[] selected = SelectComponents(request.Components);
        if (request.LocalAsset is { } local && (request.Intent != InstallIntent.AddComponents || !selected.Any(component =>
            component.ImportAssetId?.Equals(local.AssetId, StringComparison.OrdinalIgnoreCase) == true)))
            throw new ArgumentException("The supplied file must belong to one of the selected optional packs.", nameof(request));
        ResolvedGame? source = await FindSourceForInstallationAsync(request.SourceGameDirectory, savedSourceDirectory ?? active?.SourceDirectory,
            cancellationToken).ConfigureAwait(false);
        string? stamp = SourceStamp(source);
        request = request with { Components = Array.AsReadOnly(selected.Select(component => component.Id).ToArray()), SourceGameDirectory = source?.Directory };
        Dictionary<string, OwnedFile[]> retained = request.Intent is InstallIntent.Upgrade or InstallIntent.AddComponents
            ? await FindRetainedComponentsAsync(active, stamp, selected, cancellationToken).ConfigureAwait(false) : new();
        var actions = new List<InstallReviewAction>();
        bool preserveBlocks = HasPrivateNetwork && request.Network == InstallerNetworkChoice.Unchanged &&
            store.ReadWindows()?.Network == InstallerNetworkChoice.BlockOutbound;
        if (request.Intent == InstallIntent.Upgrade)
            actions.Add(new("Upgrade in place", $"Upgrade from {active!.Version} to {definition.Version}. Keep the current installation available until the replacement is ready."));
        if (preserveBlocks)
            actions.Add(new("Preserve network privacy", "If the private game copy changes, review its new outbound block rules before requesting Windows permission."));
        long sourceBytes = 0;
        if (definition.Mode == InstallMode.PrivateGameCopy)
        {
            foreach (var item in InstallFiles.Tree(source!.Directory, cancellationToken))
                if (!item.Directory)
                    sourceBytes += new FileInfo(item.Path).Length;
            actions.Add(new("Stage the private game copy", $"Read {sourceBytes:N0} bytes from {source.Directory} if a prepared base cannot be reused. Write the staged copy under {store.Staging}."));
        }
        var reviewAssets = new List<InstallReviewAsset>();
        DescribeContent("Base package", definition.Required, request, actions, reviewAssets);
        foreach (InstallerComponent component in selected)
        {
            if (component.BackgroundPreparation is not null && active is not null && active.SourceStamp == stamp &&
                await HasVerifiedPreparationAsync(component, active, cancellationToken).ConfigureAwait(false))
            {
                actions.Add(new(component.Name, "Keep the completed optional preparation."));
                continue;
            }
            if (component.BackgroundPreparation is not null && request.Intent == InstallIntent.Upgrade && request.Mode == SetupMode.Easy)
            {
                actions.Add(new(component.Name, "Leave optional preparation for a separate setup review."));
                continue;
            }
            if (retained.ContainsKey(component.Id))
            {
                actions.Add(new(component.Name, "Keep the verified files from the installed version."));
                continue;
            }
            string description = component.Description ?? "Apply the selected component.";
            if (component.BackgroundPreparation is { } work)
                description += $" Runs after the game is ready to play. {work.Description}";
            if (component.AllowSkip)
                description += " Setup can skip this component and report the reason.";
            actions.Add(new(component.Name, description));
            DescribeContent(component.Name, component.Content, request, actions, reviewAssets);
        }
        if (request.Network != InstallerNetworkChoice.Unchanged)
            actions.Add(new("Private-copy network", request.Network == InstallerNetworkChoice.BlockOutbound
                ? $"Outbound blocks on all profiles for {string.Join(", ", definition.Managed!.PrivateNetworkPrograms)}. Exact paths will be shown before approval."
                : "Restore normal network access by removing this product’s recorded outbound blocks."));
        if (definition.Managed is not null)
            actions.Add(new("Windows integration", $"Register the launcher and chosen shortcuts for {productDirectory}."));
        actions.Add(new("Activate the installation", $"Record installed files and activate the completed game under {store.Runtime}. Play is a separate action."));
        var storage = new InstallerStoragePlan(productDirectory, store.Runtime, store.Data, store.Cache, store.SettingsFile, sourceBytes, FreeBytes());
        return new InstallReview(definition, package, request, productDirectory, source, stamp, actions.ToArray(),
            reviewAssets.DistinctBy(asset => asset.Id, StringComparer.OrdinalIgnoreCase).ToArray(), storage, active, retained.Keys.ToArray(), resumeIdentity)
        {
            NoticePreviouslyAccepted = request.Intent == InstallIntent.Upgrade && definition.Notice is { } notice && AcceptedNotice(notice),
            PreservesOutboundBlocks = preserveBlocks
        };
    }

    public Task<InstallResult> InstallReviewedAsync(InstallReview review, IInstallerInteraction? interaction = null,
        IProgress<InstallerProgress>? progress = null, CancellationToken cancellationToken = default, string? acceptedNoticeVersion = null)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (!ReferenceEquals(review.Definition, definition) || !SamePath(review.ProductDirectory, productDirectory) || !SamePath(review.PackageDirectory, package))
            throw new ArgumentException("This review belongs to a different installer definition, package, or destination.", nameof(review));
        if (review.Notice is { } notice && acceptedNoticeVersion != notice.Version && !(review.NoticePreviouslyAccepted && AcceptedNotice(notice)))
            throw new InvalidOperationException("Explicit acceptance of the reviewed release terms is required before installing.");
        return InstallCoreAsync(review.Request, review, interaction, progress, cancellationToken, acceptedNoticeVersion);
    }

    public Task<InstallResult> InstallAsync(InstallRequest request, IInstallerInteraction? interaction = null,
        IProgress<InstallerProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (definition.Notice is not null)
            throw new InvalidOperationException("Use the reviewed install flow to show and accept the release terms.");
        if (request.DownloadPolicy is InstallDownloadPolicy.ApproveReviewed or InstallDownloadPolicy.OfflineUntilApprovedRoute ||
            request.LocalAsset is not null || request.Intent != InstallIntent.Install ||
            request.Network != InstallerNetworkChoice.Unchanged)
            throw new ArgumentException("Review the installation before approving downloads or managed changes.", nameof(request));
        return InstallCoreAsync(request, null, interaction, progress, cancellationToken);
    }

    private async Task<InstallResult> InstallCoreAsync(InstallRequest request, InstallReview? review, IInstallerInteraction? interaction,
        IProgress<InstallerProgress>? progress, CancellationToken cancellationToken, string? acceptedNoticeVersion = null)
    {
        var events = new InstallerEvents(logger, progress);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            request = NormalizeRequest(request);
            InstallerComponent[] selected = SelectComponents(request.Components);
            int total = selected.Length + 2;
            events.Stage("Base package", NextStage(selected, 0), 0, total);
            events.Log("Install", $"Preparing {definition.Name} {definition.Version}.");
            events.Report("Checking game and package files");
            ResolvedGame? source = await FindSourceAsync(request.SourceGameDirectory, cancellationToken).ConfigureAwait(false);
            string? stamp = SourceStamp(source);
            if (review is not null && (review.SourceStamp != stamp || review.Source?.BuildId != source?.BuildId))
                throw new InvalidOperationException("The source game changed after review. Review the installation again.");
            using FileStream operation = store.OpenLock();
            EnsureNoGame();
            InstallState state = store.ReadState();
            InstallReceipt? active = store.ReadReceipt(state.Active);
            EnsureInstallVersion(request, active);
            if (review is not null && (review.ActiveGeneration != active?.Id ||
                review.ResumeIdentity is { } identity && identity != SessionIdentity(store.ReadSession())))
                throw new InvalidOperationException("The installation or unfinished setup changed after review. Open a new review.");
            if (review?.Notice is { } terms && acceptedNoticeVersion != terms.Version && !AcceptedNotice(terms))
                throw new InvalidOperationException("The saved terms acceptance changed. Open a new review.");
            if (definition.Managed is not null)
                store.EnsureManagedOwner();
            store.EnsureRuntime();
            if (review?.Notice is { } notice)
            {
                string hash = NoticeHash(notice);
                store.RecordAcceptance(new NoticeAcceptance(notice.Version, hash, definition.Version, DateTimeOffset.UtcNow));
                events.Log("Agreement", $"Accepted {notice.Title}, version {notice.Version}, SHA-256 {hash}.");
            }
            if (source is not null)
                events.Log("Install", $"Source game: {source.Directory}. Build: {source.BuildId ?? "manual"}.");

            if (request.Intent == InstallIntent.Upgrade)
                return await UpgradeAsync(request, review!, active!, state, source, stamp, selected, interaction, events, cancellationToken).ConfigureAwait(false);

            InstallerComponent[] jobs = selected.Where(component => component.BackgroundPreparation is not null).ToArray();
            selected = selected.Where(component => component.BackgroundPreparation is null).ToArray();
            Dictionary<string, OwnedFile[]>? retained = request.Intent == InstallIntent.AddComponents
                ? await FindRetainedComponentsAsync(active, stamp, selected, cancellationToken).ConfigureAwait(false) : null;
            if (retained is not null && !review!.RetainedComponents.SequenceEqual(retained.Keys, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException("Installed optional content changed after review. Open a new review.");
            string[] selection = selected.Select(component => component.Id).ToArray();
            SetupSession? previousPending = (request.Intent == InstallIntent.AddComponents || review?.IsResume == true) &&
                store.ReadSession() is { Complete: false } pending ? pending : null;
            string[] installedBefore = active is null ? [] : InstalledComponents(active, state);
            if (PlanSetupSession(request, previousPending, installedBefore, unfinished: true,
                mayPlay: previousPending?.LimitedPlayAccepted == true) is { } started)
                store.WriteSession(started);
            bool reuse = request.Intent != InstallIntent.Reinstall && CanReuse(active, stamp, selection, cancellationToken);
            if (reuse && jobs.Length == 0)
            {
                await ApplySetupIntegrationAsync(active!, request, interaction, cancellationToken).ConfigureAwait(false);
                InstallState completed = store.ReadState() with { BackgroundSelection = [] };
                store.WriteState(completed with { Session = PlanSetupSession(request, previousPending, active!.Components, unfinished: false,
                    mayPlay: previousPending?.LimitedPlayAccepted == true) });
                events.Log("Install", "The requested install is ready.");
                events.Stage("Installation ready", null, total, total);
                return Result(active!);
            }

            if (bundle is not null)
            {
                await bundle.PreparePayloadAsync(package, cancellationToken).ConfigureAwait(false);
                if (definition.Managed is not null)
                    store.WritePreparedPackage(bundle.PreparedPayload());
            }
            else if (retainedPackage is not null)
                await CheckRetainedPackageAsync(retainedPackage, cancellationToken).ConfigureAwait(false);
            state = store.ReadState();
            var assets = new AssetStore(Path.Combine(store.Cache, "Downloads"), package, interaction, events, request.DownloadPolicy, review?.Assets)
            { EmbeddedPackage = bundle, FallbackDirectory = bundle is null && retainedPackage is null ? null : loosePackage, LocalAsset = request.LocalAsset };
            if (reuse)
                return await FinishInstallAsync(active!, source, request, jobs, assets, interaction, events, [], total, cancellationToken,
                    previousActiveId: active!.Id, previousPending: previousPending).ConfigureAwait(false);
            InstallReceipt? baseline = store.ReadReceipt(state.Base);
            if (request.Intent == InstallIntent.Reinstall || !CanReuse(baseline, stamp, [], cancellationToken))
            {
                EnsureFreeForCopy(source, cancellationToken);
                baseline = await BuildAsync(source, stamp, [], assets, events, request.AllowCapabilityChecks, interaction, cancellationToken).ConfigureAwait(false);
                state = state with { Active = active is not null && IsUsable(active) ? active.Id : baseline.Id, Base = baseline.Id };
                store.WriteState(state);
                events.Log("Install", "Base package is ready.");
            }

            if (selected.Length > 0 && (active is null || !IsUsable(active)) && state.Active != baseline!.Id)
            {
                state = state with { Active = baseline.Id };
                store.WriteState(state);
            }
            InstallReceipt next = baseline!;
            List<SkippedComponent> skipped = [];
            List<InstallerComponent> remaining = [.. selected];
            while (remaining.Count > 0)
            {
                try
                {
                    next = await BuildAsync(source, stamp, remaining.ToArray(), assets, events, request.AllowCapabilityChecks,
                        interaction, cancellationToken, baseline, selected, active, retained).ConfigureAwait(false);
                    break;
                }
                catch (OptionalComponentFailed failure)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string reason = InstallerLog.Clean(failure.Message);
                    RemoveSkipped(remaining, failure.Component, reason, skipped, events);
                }
            }
            if (selected.Length > 0 && remaining.Count == 0 && active is not null && IsUsable(active))
                next = active;
            cancellationToken.ThrowIfCancellationRequested();
            events.Stage("Activate installation", "Review the result", total - 1, total);
            return await FinishInstallAsync(next, source, request, jobs, assets, interaction, events, skipped, total, cancellationToken,
                previousActiveId: active?.Id, previousPending: previousPending).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            events.Log("Install", "Setup stopped. Completed installations and verified downloads were kept.");
            throw;
        }
        catch (Exception error)
        {
            events.Log("Install", error.Message, InstallerLogLevel.Error);
            throw;
        }
    }

    public async Task<int> LaunchAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using FileStream operation = store.OpenLock();
        return await LaunchCoreAsync(null, cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> LaunchCoreAsync(string? expectedGeneration, CancellationToken cancellationToken)
    {
        var events = new InstallerEvents(logger, null);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureNoGame();
            if (definition.Managed is not null && store.ReadSession() is { Complete: false, LimitedPlayAccepted: false })
                throw new InvalidOperationException("Resume setup or explicitly continue with the features already installed.");
            InstallState state = store.ReadState();
            InstallReceipt active = store.ReadReceipt(state.Active) ?? throw new InvalidOperationException("Install the game or mod before launching it.");
            if (expectedGeneration is not null && (active.Id != expectedGeneration || definition.Settings.Count > 0 && store.ReadSettings() is null))
                throw new InvalidOperationException("Finish first-launch settings for this installation before playing.");
            InstalledLaunch launch = active.Launch ?? throw new InvalidOperationException("This installer does not have a launch action.");
            LaunchDefinition? hooks = active.Version == definition.Version ? definition.Launch : null;
            string executable = GetLaunchPath(active, launch) ?? throw new InvalidOperationException("The source game folder is unavailable.");
            InstallFiles.CheckNoLinks(executable);
            if (!File.Exists(executable))
                throw new FileNotFoundException("The launch executable is missing. Reinstall the package.", executable);
            string installDirectory = store.Content(active.Id);
            string targetDirectory = launch.Target == LaunchTarget.Installed ? installDirectory : active.SourceDirectory!;
            string workingDirectory = launch.WorkingDirectory is null ? Path.GetDirectoryName(executable)!
                : InstallFiles.Under(targetDirectory, launch.WorkingDirectory);
            InstallFiles.CheckNoLinks(workingDirectory);
            InstallFiles.CheckNoLinks(store.Data);
            Directory.CreateDirectory(store.Data);
            var context = new InstallerLaunchContext(installDirectory, store.Data, active.SourceDirectory, null)
            { SettingsFile = definition.Settings.Count == 0 ? null : store.SettingsFile, PreparedContent = BackgroundPaths(active, state) };
            if (hooks?.BeforeLaunchAsync is { } beforeLaunch)
                await beforeLaunch(context, cancellationToken).ConfigureAwait(false);

            var start = new ProcessStartInfo(executable) { WorkingDirectory = workingDirectory, UseShellExecute = false };
            foreach (string argument in launch.Arguments)
                start.ArgumentList.Add(Expand(argument, context));
            foreach (var pair in launch.Environment)
                start.Environment[pair.Key] = Expand(pair.Value, context);

            cancellationToken.ThrowIfCancellationRequested();
            using Process game = Process.Start(start) ?? throw new InvalidOperationException("Windows could not start the configured executable.");
            int processId = game.Id;
            if (!game.HasExited)
            {
                try { store.WriteRunning(new RunningGame(processId, game.StartTime.ToUniversalTime())); }
                catch (InvalidOperationException) when (game.HasExited) { }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    events.Log("Launch", $"The game launched, but its running state could not be saved: {error.Message}", InstallerLogLevel.Warning);
                }
            }
            events.Log("Launch", $"Started {Path.GetFileName(executable)} (PID {processId}).");
            if (hooks?.AfterLaunchAsync is { } afterLaunch)
            {
                try { await afterLaunch(context with { ProcessId = processId }, cancellationToken).ConfigureAwait(false); }
                catch (Exception error) { events.Log("Launch", $"The game launched, but startup customization stopped: {error.Message}", InstallerLogLevel.Warning); }
            }
            return processId;
        }
        catch (Exception error)
        {
            events.Log("Launch", error.Message, InstallerLogLevel.Error);
            throw;
        }
    }

    public Task<RemoveResult> RemoveAsync(IProgress<InstallerProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (definition.Managed is not null)
            throw new InvalidOperationException("Review and confirm the managed removal first.");
        return RemoveCoreAsync(null, null, progress, cancellationToken);
    }

    private async Task<RemoveResult> RemoveCoreAsync(RemoveReview? review, IInstallerInteraction? interaction,
        IProgress<InstallerProgress>? progress, CancellationToken cancellationToken)
    {
        var events = new InstallerEvents(logger, progress);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using FileStream operation = store.OpenLock();
            EnsureNoGame();
            if (review is not null && review.InstalledIdentity != RemovalIdentity())
                throw new InvalidOperationException("The installation changed after review. Open Uninstall again.");
            if (definition.Managed is not null)
            {
                store.EnsureManagedOwner();
                events.Stage("Shortcuts and firewall rules", "Downloads and settings", 0, 3);
                await RemoveSetupIntegrationAsync(interaction, events, cancellationToken).ConfigureAwait(false);
                events.Stage("Downloads and settings", "Installed files", 1, 3);
                events.Report("Removing setup downloads and settings");
                store.RemoveSetupData(cancellationToken);
                events.Stage("Installed files", null, 2, 3);
            }
            events.Report("Removing installer-owned files");
            string[] generations = store.Generations().ToArray();
            store.WriteState(new InstallState());
            int removed = 0;
            int preserved = 0;
            foreach (string id in generations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                InstallReceipt? receipt = store.ReadReceipt(id);
                if (receipt is null)
                    continue;
                RemoveResult result = await RemoveGenerationAsync(receipt, events, cancellationToken).ConfigureAwait(false);
                removed += result.RemovedFiles;
                preserved += result.PreservedFiles;
                store.FinishRemoval(id);
            }
            if (definition.Managed is not null)
            {
                RemoveResult prepared = await RemovePreparedComponentsAsync(events, cancellationToken).ConfigureAwait(false);
                removed += prepared.RemovedFiles;
                preserved += prepared.PreservedFiles;
                await FinishSetupRemovalAsync(interaction, cancellationToken).ConfigureAwait(false);
            }
            events.Log("Remove", $"Removed {removed:N0} files. Preserved {preserved:N0} modified or untracked files in install folders.");
            events.Report("Removal complete", 1, 1);
            return new RemoveResult(removed, preserved);
        }
        catch (Exception error)
        {
            events.Log("Remove", error.Message, error is OperationCanceledException ? InstallerLogLevel.Info : InstallerLogLevel.Error);
            throw;
        }
    }

    private async Task<InstallReceipt> BuildAsync(ResolvedGame? source, string? stamp, InstallerComponent[] selected, AssetStore assets,
        InstallerEvents events, bool allowChecks, IInstallerInteraction? interaction, CancellationToken token,
        InstallReceipt? baseline = null, InstallerComponent[]? originalSelection = null, InstallReceipt? upgradeSource = null,
        Dictionary<string, OwnedFile[]>? retained = null)
    {
        string id = Guid.NewGuid().ToString("N");
        string stage = store.NewStage(id);
        string content = Path.Combine(stage, "Content");
        try
        {
            var readyAssets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (baseline is null || !await BaselineMatchesAsync(baseline, events, token).ConfigureAwait(false))
            {
                if (definition.Mode == InstallMode.PrivateGameCopy)
                {
                    events.Log("Install", "Copying the stock game into private staging.");
                    events.Report("Copying the source game");
                    await InstallFiles.CopyTreeAsync(source!.Directory, content, token).ConfigureAwait(false);
                }
                await ApplyAsync(definition.Required, "Base package", content, source, stamp, [], assets, readyAssets, events,
                    allowChecks, false, interaction, token).ConfigureAwait(false);
            }
            else
            {
                foreach (InstallerAsset asset in definition.Required.Assets)
                    readyAssets.Add(asset.Id, await assets.ResolveAsync(asset, token).ConfigureAwait(false));
                events.Report("Staging the base package for optional components");
                await CopyBaselineAsync(baseline, content, token).ConfigureAwait(false);
            }
            for (int index = 0; index < selected.Length; index++)
            {
                InstallerComponent component = selected[index];
                InstallerComponent[] plan = originalSelection ?? selected;
                events.Stage(component.Name, NextStage(selected, index + 1), Array.IndexOf(plan, component) + 1, plan.Length + 2);
                if (upgradeSource is not null && retained?.TryGetValue(component.Id, out OwnedFile[]? filesToKeep) == true)
                {
                    await CopyRetainedComponentAsync(upgradeSource, filesToKeep, content, token).ConfigureAwait(false);
                    continue;
                }
                try
                {
                    await ApplyAsync(component.Content, component.Id, content, source, stamp,
                        selected.Take(index + 1).Select(item => item.Id).ToArray(), assets, readyAssets, events, allowChecks,
                        component.AllowSkip, interaction, token).ConfigureAwait(false);
                }
                catch (Exception error) when (component.AllowSkip && error is not OperationCanceledException)
                {
                    throw new OptionalComponentFailed(component, error);
                }
            }

            if (definition.Launch is { Target: LaunchTarget.Installed } launch && !File.Exists(InstallFiles.Under(content, launch.Executable)))
                throw new InvalidDataException("The package did not prepare the configured launch executable.");
            events.Report("Recording installed files");
            (OwnedFile[] files, string[] directories) = await RecordContentAsync(content, token).ConfigureAwait(false);
            InstalledLaunch? installedLaunch = definition.Launch is { } launchSpec
                ? new InstalledLaunch(launchSpec.Executable, launchSpec.Target, launchSpec.WorkingDirectory, launchSpec.Arguments.ToArray(),
                    launchSpec.Environment.ToDictionary(pair => pair.Key, pair => pair.Value)) : null;
            var receipt = new InstallReceipt(id, definition.Id, definition.Version, source?.Directory, stamp,
                selected.Select(component => component.Id).ToArray(), files, directories, installedLaunch);
            token.ThrowIfCancellationRequested();
            store.Promote(stage, receipt);
            return receipt;
        }
        finally
        {
            if (Directory.Exists(stage))
                TryCleanStage(stage, events);
        }
    }

    private static async Task<(OwnedFile[] Files, string[] Directories)> RecordContentAsync(string content, CancellationToken token)
    {
        var files = new List<OwnedFile>();
        var directories = new List<string>();
        foreach (var item in InstallFiles.Tree(content, token))
        {
            string relative = Path.GetRelativePath(content, item.Path);
            if (item.Directory)
                directories.Add(relative);
            else
                files.Add(new OwnedFile(relative, new FileInfo(item.Path).Length, await InstallFiles.HashAsync(item.Path, token).ConfigureAwait(false)));
        }
        return (files.ToArray(), directories.ToArray());
    }

    private async Task<bool> BaselineMatchesAsync(InstallReceipt baseline, InstallerEvents events, CancellationToken token)
    {
        string source = store.Content(baseline.Id);
        events.Report("Checking the installed base package");
        foreach (OwnedFile file in baseline.Files)
        {
            token.ThrowIfCancellationRequested();
            string from = InstallFiles.Under(source, file.Path);
            if (!File.Exists(from) || !await FileMatchesAsync(from, file, token).ConfigureAwait(false))
            {
                events.Log("Install", $"Base file changed. Preparing a fresh candidate: {file.Path}", InstallerLogLevel.Warning);
                return false;
            }
        }
        return true;
    }

    private async Task CopyBaselineAsync(InstallReceipt baseline, string destination, CancellationToken token)
    {
        string source = store.Content(baseline.Id);
        foreach (string directory in baseline.Directories)
            Directory.CreateDirectory(InstallFiles.Under(destination, directory));
        foreach (OwnedFile file in baseline.Files)
            await InstallFiles.CopyFileAsync(InstallFiles.Under(source, file.Path), InstallFiles.Under(destination, file.Path), token).ConfigureAwait(false);
    }

    private async Task ApplyAsync(InstallContent content, string label, string destination, ResolvedGame? source, string? stamp,
        string[] selection, AssetStore assets, Dictionary<string, string> readyAssets, InstallerEvents events, bool allowChecks,
        bool canSkip, IInstallerInteraction? interaction, CancellationToken token, string? playableDirectory = null, string? backgroundVersion = null)
    {
        events.Log("Install", $"Preparing {label}.");
        events.Report($"Preparing {label}");
        if (FreeBytes() is long free && free < content.MinimumFreeBytes)
            throw new IOException($"{label} requires {content.MinimumFreeBytes:N0} free bytes. The destination has {free:N0}.");
        foreach (InstallerAsset asset in content.Assets)
            readyAssets.Add(asset.Id, await assets.ResolveAsync(asset, token, canSkip).ConfigureAwait(false));
        foreach (InstallerPayload payload in content.Payloads)
        {
            token.ThrowIfCancellationRequested();
            string from = payload.AssetId is null ? InstallFiles.Under(package, payload.Source) : readyAssets[payload.AssetId];
            string to = InstallFiles.Under(destination, payload.Destination);
            switch (payload.Kind)
            {
                case PayloadKind.File: await InstallFiles.CopyFileAsync(from, to, token).ConfigureAwait(false); break;
                case PayloadKind.Directory: await InstallFiles.CopyTreeAsync(from, to, token).ConfigureAwait(false); break;
                case PayloadKind.Zip: await InstallFiles.ExtractAsync(from, to, token).ConfigureAwait(false); break;
            }
        }
        string cache = Path.Combine(store.Cache, "Work");
        string? previousRuntime = InstallStore.ReadRuntime(store.Root)?.PreviousDirectory;
        string? previousDownloads = previousRuntime is null ? null : Path.Combine(previousRuntime, "Cache", "Downloads");
        for (int index = 0; index < content.Steps.Count; index++)
        {
            InstallerStep step = content.Steps[index];
            token.ThrowIfCancellationRequested();
            InstallFiles.CheckNoLinks(cache);
            Directory.CreateDirectory(cache);
            events.Report(step.Name);
            events.Log(step.Name, "Starting preparation.");
            using InstallerPhaseRun? phases = events.BeginPhases(step);
            string checkpoint = string.Join('|', definition.Version, bundle?.Fingerprint ?? retainedPackage?.Fingerprint, stamp, label, index, string.Join(',', selection));
            if (backgroundVersion is not null)
                checkpoint += "|background|" + backgroundVersion;
            var context = new InstallerStepContext(package, destination, cache, source, readyAssets, events, step.Name, checkpoint,
                previousDownloads, playableDirectory, phases);
            await RunStepAsync(step, context, readyAssets, assets, allowChecks, canSkip, interaction, token).ConfigureAwait(false);
            phases?.Finish();
            if (phases is not null)
                events.Report("Preparation complete");
            events.Log(step.Name, "Preparation complete.");
        }
    }

    private async Task RunStepAsync(InstallerStep step, InstallerStepContext context, IReadOnlyDictionary<string, string> sharedAssets,
        AssetStore assetStore, bool allowChecks, bool canSkip, IInstallerInteraction? interaction, CancellationToken token)
    {
        InstallerFallbackReason reason = InstallerFallbackReason.None;
        if (step.Preferred is { } preferred)
        {
            reason = await TryPreferredAsync(step, preferred, context, sharedAssets, assetStore, allowChecks, canSkip, interaction, token).ConfigureAwait(false);
            if (reason == InstallerFallbackReason.None)
                return;
            context.Log($"{preferred.Name}: {reason}. Checking the standard route.");
        }

        token.ThrowIfCancellationRequested();
        if (step.StandardConsent is { } consent)
        {
            if (FreeBytes() is long free && free < consent.MinimumFreeBytes)
                throw new IOException($"{step.Name} needs {consent.MinimumFreeBytes:N0} free bytes. The destination has {free:N0}.");
            if (!await ApproveRouteAsync(consent, reason, step.Assets, assetStore, false, canSkip, interaction, token).ConfigureAwait(false))
            {
                if (canSkip)
                    throw new AssetSkippedException($"{step.Name} was skipped because the standard route was not approved.");
                throw new OperationCanceledException($"Setup stopped because {step.Name} needs approval for the standard route.", token);
            }
        }
        var standardContext = await WithRouteAssetsAsync(context, sharedAssets, step.Assets, assetStore, canSkip, token,
            separate: step.StandardConsent is not null).ConfigureAwait(false);
        standardContext.FinishPreparationPhase();
        await RunCheckpointedStepAsync(step, standardContext, "standard", step.RunAsync, token).ConfigureAwait(false);
    }

    private async Task<InstallerFallbackReason> TryPreferredAsync(InstallerStep step, InstallerPreferredStep preferred,
        InstallerStepContext context, IReadOnlyDictionary<string, string> sharedAssets, AssetStore assetStore,
        bool allowChecks, bool canSkip, IInstallerInteraction? interaction, CancellationToken token)
    {
        if (!allowChecks)
            return InstallerFallbackReason.CheckDisabled;
        bool allowsOfflineDownload = assetStore.UseApprovedOfflineRoute && preferred.AllowsOfflineDownloads;
        if (UsesOfflinePackage && !preferred.WorksOffline && !allowsOfflineDownload)
            return InstallerFallbackReason.UnavailableOffline;
        if (!await ProbePreferredAsync(preferred, context, token).ConfigureAwait(false))
            return InstallerFallbackReason.Unsupported;

        long minimum = Math.Max(preferred.MinimumFreeBytes, preferred.Consent?.MinimumFreeBytes ?? 0);
        if (FreeBytes() is long free && free < minimum)
            return InstallerFallbackReason.InsufficientSpace;
        bool separate = preferred.Consent is not null || definition.Managed is not null;
        bool approved = preferred.Consent is { } consent
            ? await ApproveRouteAsync(consent with { MinimumFreeBytes = minimum }, InstallerFallbackReason.None, preferred.Assets,
                assetStore, true, canSkip, interaction, token, allowsOfflineDownload).ConfigureAwait(false)
            : preferred.Assets.Count == 0 || !separate || interaction is IInstallerSetupInteraction setup &&
                await setup.ApproveCapabilityAsync(new InstallerCapabilityQuestion(preferred.Name,
                    preferred.Assets.Select(asset => DescribeAsset(asset, separate: true)).ToArray()), token).ConfigureAwait(false);
        if (!approved)
            return InstallerFallbackReason.Declined;

        try
        {
            var preferredContext = await WithRouteAssetsAsync(context, sharedAssets, preferred.Assets, assetStore, canSkip, token,
                separate: separate, allowsOfflineDownload: allowsOfflineDownload).ConfigureAwait(false);
            preferredContext.FinishPreparationPhase();
            await RunPreferredStepAsync(step, preferredContext, preferred, token).ConfigureAwait(false);
            return InstallerFallbackReason.None;
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is not (OperationCanceledException or RouteRestoreException) &&
            (definition.Managed is not null || preferred.Consent is not null || error is not AssetSkippedException))
        {
            context.Log($"{preferred.Name} failed: {error.Message}", InstallerLogLevel.Warning);
            context.ResetPhases();
            context.ReportProgress("Checking the standard route");
            return InstallerFallbackReason.PreferredFailed;
        }
    }

    private static async Task<bool> ProbePreferredAsync(InstallerPreferredStep preferred, InstallerStepContext context, CancellationToken token)
    {
        context.ReportProgress($"Checking compatibility for {preferred.Name}");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(preferred.ProbeTimeout);
        CancellationToken probeToken = timeout.Token;
        try
        {
            bool supported = await Task.Run(() => preferred.ProbeAsync(probeToken), probeToken).WaitAsync(probeToken).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return supported;
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            string reason = timeout.IsCancellationRequested ? "compatibility check timed out" : error.Message;
            context.Log($"{preferred.Name}: {reason}", InstallerLogLevel.Warning);
            return false;
        }
    }

    private Task<bool> ApproveRouteAsync(InstallerRouteConsent consent, InstallerFallbackReason reason, IReadOnlyList<InstallerAsset> assets,
        AssetStore store, bool preferred, bool canSkip, IInstallerInteraction? interaction, CancellationToken token, bool allowsOfflineDownload = false)
    {
        if (interaction is not IInstallerRouteInteraction host)
            return Task.FromResult(false);
        InstallReviewAsset[] review = assets.Select(asset => DescribeAsset(asset, separate: true)).ToArray();
        long bytes = assets.Where((asset, index) => store.CanDownload(asset, allowsOfflineDownload) && !review[index].IsEmbedded)
            .Sum(asset => asset.Bytes);
        return host.ApproveRouteAsync(new InstallerRouteQuestion(consent, reason, Array.AsReadOnly(review), bytes, preferred, canSkip)
        { AllowsDownloadFromOfflineSetup = allowsOfflineDownload && bytes > 0 }, token);
    }

    private static async Task<InstallerStepContext> WithRouteAssetsAsync(InstallerStepContext context, IReadOnlyDictionary<string, string> sharedAssets,
        IReadOnlyList<InstallerAsset> route, AssetStore store, bool canSkip, CancellationToken token, bool separate = false,
        bool allowsOfflineDownload = false)
    {
        if (route.Count == 0)
            return context;
        var available = new Dictionary<string, string>(sharedAssets, StringComparer.OrdinalIgnoreCase);
        foreach (InstallerAsset asset in route)
            available.Add(asset.Id, await (separate ? store.ResolveApprovedRouteAsync(asset, token, canSkip, allowsOfflineDownload) :
                store.ResolveAsync(asset, token, canSkip))
                .ConfigureAwait(false));
        return context.WithAssets(available);
    }

    private Task<RemoveResult> RemoveGenerationAsync(InstallReceipt receipt, InstallerEvents events, CancellationToken token) =>
        RemoveOwnedContentAsync(store.Content(receipt.Id), receipt.Files, receipt.Directories, events, token);

    private static async Task<RemoveResult> RemoveOwnedContentAsync(string content, IReadOnlyList<OwnedFile> files,
        IReadOnlyList<string> directories, InstallerEvents events, CancellationToken token)
    {
        int removed = 0;
        foreach (OwnedFile file in files)
        {
            token.ThrowIfCancellationRequested();
            string path = InstallFiles.Under(content, file.Path);
            try { InstallFiles.CheckNoLinks(path); }
            catch (InvalidDataException) { continue; }
            if (File.Exists(path) && await FileMatchesAsync(path, file, token).ConfigureAwait(false))
            {
                File.Delete(path);
                removed++;
            }
        }
        foreach (string name in directories.OrderByDescending(path => path.Length).Append(""))
        {
            string directory = InstallFiles.Under(content, name);
            try { InstallFiles.CheckNoLinks(directory); }
            catch (InvalidDataException) { continue; }
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory);
        }
        int preserved = 0;
        if (Directory.Exists(content))
        {
            try { preserved = InstallFiles.Tree(content, token, preserveLinks: true).Count(item => !item.Directory); }
            catch (InvalidDataException) { preserved = 1; }
            events.Log("Remove", $"Preserved user content at {content}.");
        }
        return new RemoveResult(removed, preserved);
    }

    private static async Task<bool> FileMatchesAsync(string path, OwnedFile file, CancellationToken token) =>
        new FileInfo(path).Length == file.Bytes && string.Equals(await InstallFiles.HashAsync(path, token).ConfigureAwait(false),
            file.Sha256, StringComparison.OrdinalIgnoreCase);

    private static void TryCleanStage(string stage, InstallerEvents events)
    {
        try
        {
            InstallFiles.CheckNoLinks(stage);
            Directory.Delete(stage, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            events.Log("Install", $"Incomplete staging was left at {stage}: {error.Message}", InstallerLogLevel.Warning);
        }
    }

    private async Task<ResolvedGame?> FindSourceAsync(string? sourceDirectory, CancellationToken token)
    {
        if (definition.Source is not { } spec)
            return null;
        ResolvedGame game = await SteamDiscovery.ResolveAsync(spec, sourceDirectory, token).ConfigureAwait(false);
        InstallFiles.RequireSeparate(game.Directory, store.Root);
        InstallFiles.RequireSeparate(game.Directory, store.Runtime);
        InstallFiles.RequireSeparate(game.Directory, productDirectory);
        return game;
    }

    private async Task<ResolvedGame?> FindSourceForInstallationAsync(string? selected, string? saved, CancellationToken token)
    {
        if (!string.IsNullOrWhiteSpace(selected))
            return await FindSourceAsync(selected, token).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(saved))
        {
            try { return await FindSourceAsync(saved, token).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { }
        }
        return await FindSourceAsync(null, token).ConfigureAwait(false);
    }

    private bool CanReuse(InstallReceipt? receipt, string? stamp, string[] selection, CancellationToken token)
    {
        if (receipt is null || receipt.Version != definition.Version || receipt.SourceStamp != stamp ||
            !receipt.Components.SequenceEqual(selection, StringComparer.OrdinalIgnoreCase))
            return false;
        string content = store.Content(receipt.Id);
        InstallFiles.CheckNoLinks(content);
        if (!Directory.Exists(content))
            return false;
        foreach (OwnedFile file in receipt.Files)
        {
            token.ThrowIfCancellationRequested();
            string path = InstallFiles.Under(content, file.Path);
            InstallFiles.CheckNoLinks(path);
            if (!File.Exists(path))
                return false;
        }
        return true;
    }

    private InstallerComponent[] SelectComponents(IReadOnlyList<string>? ids)
    {
        var requested = new HashSet<string>(ids ?? [], StringComparer.OrdinalIgnoreCase);
        var components = definition.Components.ToDictionary(item => item.Id, StringComparer.OrdinalIgnoreCase);
        foreach (string id in requested)
            if (!components.ContainsKey(id))
                throw new ArgumentException($"Unknown component: {id}.");
        var selected = new List<InstallerComponent>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (InstallerComponent component in definition.Components.Where(item => requested.Contains(item.Id)))
            Visit(component);
        foreach (InstallerComponentGroup group in definition.ComponentGroups.Where(group => group.Exclusive))
            if (selected.Count(item => item.GroupId == group.Id) > 1)
                throw new ArgumentException($"Select at most one option for {group.Name}.");
        return selected.ToArray();

        void Visit(InstallerComponent component)
        {
            if (visited.Contains(component.Id))
                return;
            if (!visiting.Add(component.Id))
                throw new ArgumentException($"Component dependencies contain a cycle at {component.Name}.");
            foreach (string dependency in component.Requires)
                Visit(components[dependency]);
            visiting.Remove(component.Id);
            visited.Add(component.Id);
            selected.Add(component);
        }
    }

    private void EnsureNoGame()
    {
        if (store.ReadRunning() is { } running && IsRunning(running))
            throw new InvalidOperationException($"Close {definition.Name} before continuing.");
        foreach (string name in definition.BlockingProcessNames)
        {
            Process[] processes = Process.GetProcessesByName(name);
            foreach (Process process in processes)
                process.Dispose();
            if (processes.Length > 0)
                throw new InvalidOperationException($"Close {name} normally before continuing.");
        }
    }

    private static bool IsRunning(RunningGame running)
    {
        try
        {
            using Process process = Process.GetProcessById(running.ProcessId);
            return !process.HasExited && process.StartTime.ToUniversalTime() == running.StartedUtc;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private bool IsUsable(InstallReceipt receipt) => receipt.Launch is { } launch
        ? GetLaunchPath(receipt, launch) is { } path && File.Exists(path) : Directory.Exists(store.Content(receipt.Id));

    private string? GetLaunchPath(InstallReceipt receipt, InstalledLaunch launch)
    {
        string? root = launch.Target == LaunchTarget.Installed ? store.Content(receipt.Id) : receipt.SourceDirectory;
        return root is null ? null : InstallFiles.Under(root, launch.Executable);
    }

    private static string? SourceStamp(ResolvedGame? source)
    {
        if (source is null)
            return null;
        var executable = new FileInfo(source.Executable);
        return string.Create(CultureInfo.InvariantCulture, $"{source.Directory.ToUpperInvariant()}|{source.BuildId}|{executable.Length}|{executable.LastWriteTimeUtc.Ticks}");
    }

    private InstallResult Result(InstallReceipt receipt) => new(store.Content(receipt.Id), receipt.Version, InstalledComponents(receipt, store.ReadState()));

    private string Expand(string value, InstallerLaunchContext context)
    {
        foreach (InstallerComponent component in definition.Components.Where(item => item.BackgroundPreparation is not null))
            value = value.Replace($"{{prepared:{component.Id}}}", context.PreparedContent.GetValueOrDefault(component.Id, ""));
        return value.Replace("{install}", context.InstallDirectory).Replace("{data}", context.DataDirectory)
            .Replace("{source}", context.SourceGameDirectory ?? "").Replace("{settings}", context.SettingsFile ?? "");
    }

    private void DescribeContent(string name, InstallContent content, InstallRequest request, List<InstallReviewAction> actions,
        List<InstallReviewAsset> assets)
    {
        foreach (InstallerAsset asset in content.Assets)
            assets.Add(DescribeAsset(asset));

        if (content.MinimumFreeBytes > 0)
            actions.Add(new(name, $"Check for at least {content.MinimumFreeBytes:N0} free bytes on the destination volume."));
        if (content.Assets.Count > 0)
            actions.Add(new(name, $"Verify the listed files for this step and save accepted copies under {Path.Combine(store.Cache, "Downloads")}."));
        foreach (InstallerPayload payload in content.Payloads)
        {
            string input = payload.AssetId is null ? InstallFiles.Under(package, payload.Source) : $"verified asset {payload.AssetId}";
            string destination = payload.Destination.Length == 0 ? "the candidate root" : payload.Destination;
            string operation = payload.Kind == PayloadKind.Zip ? "Extract" : "Copy";
            actions.Add(new(name, $"{operation} {input} to {destination} inside the staged installation."));
        }
        foreach (InstallerStep step in content.Steps)
        {
            string action = step.Description ?? "Run project-defined preparation in the staged installation.";
            if (step.Preferred is { } preferred)
                action += request.AllowCapabilityChecks
                    ? $" If needed, {preferred.ProbeDescription} Try {preferred.Name} when compatible, with the standard step as fallback."
                    : " Use the standard step with capability detection off.";
            if (step.StandardConsent is { } standard)
                action += $" Setup asks before starting the standard route. {standard.Explanation}";
            if (step.Assets.Count > 0)
                action += $" Standard step inputs: {string.Join(", ", step.Assets.Select(asset => asset.FileName))}.";
            foreach (InstallerAsset asset in step.Assets)
                assets.Add(DescribeAsset(asset, separate: step.StandardConsent is not null));
            if (request.AllowCapabilityChecks && step.Preferred is { } route && (!UsesOfflinePackage || route.WorksOffline ||
                route.AllowsOfflineDownloads && request.DownloadPolicy == InstallDownloadPolicy.OfflineUntilApprovedRoute))
            {
                if (route.Consent is { } consent)
                    action += $" Setup asks before starting {route.Name}. {consent.Explanation}";
                if (route.Assets.Count > 0)
                    action += $" {route.Name} inputs: {string.Join(", ", route.Assets.Select(asset => asset.FileName))}.";
                foreach (InstallerAsset asset in route.Assets)
                    assets.Add(DescribeAsset(asset, separate: route.Consent is not null || definition.Managed is not null) with
                    { AllowsOfflineDownload = route.AllowsOfflineDownloads });
            }
            actions.Add(new(step.Name, action));
        }
    }

    private InstallReviewAsset DescribeAsset(InstallerAsset asset, bool separate = false)
    {
        string cached = AssetStore.CachedPath(Path.Combine(store.Cache, "Downloads"), asset);
        string[] candidates = AssetStore.NearbyCandidates(package, loosePackage, asset)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return new InstallReviewAsset(asset.Id, asset.FileName, asset.Bytes, asset.Sha256, asset.Url,
            Array.AsReadOnly(AssetStore.Hosts(asset)), Array.AsReadOnly(candidates), AssetStore.HasVerifiedCandidate(asset, candidates.Prepend(cached)))
        { IsEmbedded = bundle?.HasAsset(asset) == true, RequiresSeparateApproval = separate, Purpose = asset.Purpose };
    }

    private long? FreeBytes() => FreeBytesAt(store.Runtime);

    private static bool SamePath(string left, string right) => Path.TrimEndingDirectorySeparator(left)
        .Equals(Path.TrimEndingDirectorySeparator(right), StringComparison.OrdinalIgnoreCase);

    private static string NextStage(InstallerComponent[] selected, int index) => index < selected.Length ? selected[index].Name : "Activate installation";

    private InstallRequest NormalizeRequest(InstallRequest request)
    {
        if (!Enum.IsDefined(request.DownloadPolicy) || !Enum.IsDefined(request.Mode) || !Enum.IsDefined(request.Intent) || !Enum.IsDefined(request.Network))
            throw new ArgumentException("The installer download policy is invalid.", nameof(request));
        if (request.Mode == SetupMode.Easy || !HasPrivateNetwork)
            request = request with { Network = InstallerNetworkChoice.Unchanged };
        if (request.LocalAsset is { } imported)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(imported.AssetId);
            ArgumentException.ThrowIfNullOrWhiteSpace(imported.File);
            request = request with { DownloadPolicy = InstallDownloadPolicy.LocalOnly, LocalAsset = imported with { File = Path.GetFullPath(imported.File) } };
        }
        return UsesOfflinePackage && request.DownloadPolicy != InstallDownloadPolicy.OfflineUntilApprovedRoute ?
            request with { DownloadPolicy = InstallDownloadPolicy.LocalOnly } : request;
    }

    private static void ValidateDefinition(InstallerDefinition definition)
    {
        InstallFiles.CheckSegment(definition.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.Version);
        if (definition.Notice is { } notice && (string.IsNullOrWhiteSpace(notice.Version) || string.IsNullOrWhiteSpace(notice.Title) ||
            string.IsNullOrWhiteSpace(notice.Text)))
            throw new ArgumentException("A release notice needs a version, title, and terms.");
        if (!Enum.IsDefined(definition.Mode) || (definition.Mode == InstallMode.Standalone) != (definition.Source is null))
            throw new ArgumentException("The install mode and source game configuration do not match.");
        if (definition.Source is { } source)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(source.Executable);
            if (source.SteamInstallDirectoryName is { } name)
                InstallFiles.CheckSegment(name);
            if (source.FileHashes.Values.Any(hash => !InstallFiles.IsHash(hash)))
                throw new ArgumentException("Source game hashes must use SHA-256.");
        }
        if (definition.Launch is { } launch)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(launch.Executable);
            if (!Enum.IsDefined(launch.Target) || (launch.Target == LaunchTarget.SourceGame && definition.Mode != InstallMode.LauncherOnly))
                throw new ArgumentException("Launching directly from a source game requires launcher-only mode.");
        }

        var componentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var assetIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (InstallerComponent component in definition.Components)
            if (!componentIds.Add(component.Id) || string.IsNullOrWhiteSpace(component.Id))
                throw new ArgumentException("Component IDs must be unique and nonempty.");
        ValidateSetupDefinition(definition, componentIds);
        foreach (InstallContent content in definition.Components.Select(component => component.Content).Prepend(definition.Required))
        {
            if (content.MinimumFreeBytes < 0)
                throw new ArgumentException("The minimum free space must be zero or positive.");
            foreach (InstallerStep step in content.Steps)
            {
                ValidateRouteConsent(step.StandardConsent);
                ValidatePhases(step);
                if (step.Preferred is { } preferred && (string.IsNullOrWhiteSpace(preferred.ProbeDescription) ||
                    preferred.ProbeTimeout <= TimeSpan.Zero || preferred.ProbeTimeout.TotalMilliseconds >= uint.MaxValue || preferred.MinimumFreeBytes < 0))
                    throw new ArgumentException("A preferred step needs a description and a positive, finite probe timeout.");
                ValidateRouteConsent(step.Preferred?.Consent);
                if (step.Preferred is { AllowsOfflineDownloads: true } optional &&
                    (optional.Consent is null || !optional.Assets.Any(asset => asset.Url is not null)))
                    throw new ArgumentException("Optional offline-route downloads require separate consent and pinned online files.");
            }
            var available = definition.Required.Assets.Select(asset => asset.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (InstallerAsset asset in content.Assets)
            {
                ValidateAsset(asset, assetIds);
                available.Add(asset.Id);
            }
            foreach (InstallerStep step in content.Steps)
                foreach (InstallerAsset asset in step.Assets.Concat(step.Preferred?.Assets ?? []))
                    ValidateAsset(asset, assetIds);
            foreach (InstallerPayload payload in content.Payloads)
            {
                if (!Enum.IsDefined(payload.Kind) || (payload.AssetId is not null && (!available.Contains(payload.AssetId) || payload.Kind == PayloadKind.Directory)) ||
                    (payload.Kind == PayloadKind.File && string.IsNullOrWhiteSpace(payload.Destination)) ||
                    (payload.AssetId is null && payload.Kind != PayloadKind.Directory && string.IsNullOrWhiteSpace(payload.Source)))
                    throw new ArgumentException("A payload has an invalid source, destination, or kind.");
            }
        }
        ValidateImportOptions(definition);
    }

    private static void ValidateAsset(InstallerAsset asset, HashSet<string> assetIds)
    {
        if (!assetIds.Add(asset.Id) || string.IsNullOrWhiteSpace(asset.Id))
            throw new ArgumentException("Asset IDs must be unique and nonempty.");
        AssetStore.Validate(asset);
    }

    private static void ValidateRouteConsent(InstallerRouteConsent? consent)
    {
        if (consent is not null && (string.IsNullOrWhiteSpace(consent.Title) || string.IsNullOrWhiteSpace(consent.AcceptLabel) ||
            string.IsNullOrWhiteSpace(consent.Explanation) || consent.MinimumFreeBytes < 0))
            throw new ArgumentException("Route consent needs a title, action label, explanation, and a nonnegative space requirement.");
    }

    private static void ValidatePhases(InstallerStep step)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (InstallerWorkPhase phase in step.Phases)
            if (string.IsNullOrWhiteSpace(phase.Id) || phase.Id.IndexOfAny(['\r', '\n', '\t']) >= 0 ||
                !ids.Add(phase.Id) || string.IsNullOrWhiteSpace(phase.Name))
                throw new ArgumentException("Preparation phase IDs and names must be defined and IDs must be unique.");
        if (step.PreparationPhaseId is { } id && !ids.Contains(id))
            throw new ArgumentException("The preparation phase must be declared on the step.");
    }
}
