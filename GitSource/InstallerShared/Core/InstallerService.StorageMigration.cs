namespace GameInstaller;

public sealed partial class InstallerService
{
    private static readonly string[] RuntimeEntries = ["Installs", "Cache", "Staging", "Prepared", "owner.json"];

    public async Task<InstallerStorageMigrationReview> PreviewStorageMigrationAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureOwnedStorage();
        InstallReceipt active = CheckMigration();
        await FindSourceAsync(active.SourceDirectory, cancellationToken).ConfigureAwait(false);
        string destination = InstallStore.CentralRuntime(store.Root);
        CheckMigrationDestination(destination);
        CleanupSnapshot snapshot = RuntimeSnapshot(store, cancellationToken);
        return new InstallerStorageMigrationReview(this, store.Runtime, destination, active.Id, snapshot, FreeBytesAt(destination),
            CanMoveRuntimeFolder(destination));
    }

    public async Task MigrateReviewedStorageAsync(InstallerStorageMigrationReview review, IProgress<InstallerProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(review);
        cancellationToken.ThrowIfCancellationRequested();
        if (review.Service != this)
            throw new ArgumentException("Open a storage migration review for this installation first.", nameof(review));
        using FileStream operation = store.OpenLock();
        EnsureOwnedStorage();
        EnsureNoGame();
        InstallReceipt active = CheckMigration();
        if (active.Id != review.Generation)
            throw new InvalidOperationException("The installed version changed. Review storage again.");
        await FindSourceAsync(active.SourceDirectory, cancellationToken).ConfigureAwait(false);
        string destination = review.DestinationDirectory;
        CheckMigrationDestination(destination);
        CleanupSnapshot snapshot = RuntimeSnapshot(store, cancellationToken);
        if (!snapshot.Files.SequenceEqual(review.Snapshot.Files) || !snapshot.Directories.SequenceEqual(review.Snapshot.Directories))
            throw new InvalidOperationException("Setup files changed. Review storage again.");

        var events = new InstallerEvents(logger, progress);
        if (review.MovesExistingFolder)
        {
            if (!CanMoveRuntimeFolder(destination))
                throw new InvalidOperationException("A same-drive move is no longer available. Review the storage plan again.");
            MoveRuntimeFolder(destination, events, cancellationToken);
            return;
        }
        events.Stage("Copy setup storage", "Activate the new storage location", 0, 2);
        if (!await CanReuseMigrationCopyAsync(destination, snapshot, events, cancellationToken).ConfigureAwait(false))
            await StageMigrationAsync(destination, snapshot, events, cancellationToken).ConfigureAwait(false);

        events.Stage("Activate the new storage location", null, 1, 2);
        store.WriteRuntime(new RuntimeLocation(destination, store.Runtime));
        events.Log("Storage", $"Moved active storage to {destination}. A previous copy is available for review.");
        events.Stage("Storage is ready", null, 2, 2);
    }

    private bool CanMoveRuntimeFolder(string destination) => !SamePath(store.Runtime, store.Root) && !Path.Exists(destination) &&
        string.Equals(Path.GetPathRoot(store.Runtime), Path.GetPathRoot(destination), StringComparison.OrdinalIgnoreCase) &&
        store.OwnsRuntime(store.Runtime) && Directory.EnumerateFileSystemEntries(store.Runtime)
            .All(path => RuntimeEntries.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase));

    private void MoveRuntimeFolder(string destination, InstallerEvents events, CancellationToken token)
    {
        InstallFiles.RequireSeparate(store.Runtime, store.Root);
        events.Stage("Move setup storage on this drive", null, 0, 1);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        token.ThrowIfCancellationRequested();
        var location = new RuntimeLocation(destination, store.Runtime, MovePending: true);
        store.WriteRuntime(location);
        Directory.Move(store.Runtime, destination);
        try { store.WriteRuntime(location with { MovePending = false }); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (InstallStore.ReadRuntime(store.Root) is not { } recovered || !SamePath(recovered.Directory, destination))
                throw;
            events.Log("Storage", $"The storage move is recoverable from the saved location: {error.Message}", InstallerLogLevel.Warning);
        }
        events.Log("Storage", $"Moved setup storage to {destination} on the same drive.");
        events.Stage("Storage is ready", null, 1, 1);
    }

    private async Task<bool> CanReuseMigrationCopyAsync(string destination, CleanupSnapshot snapshot, InstallerEvents events, CancellationToken token)
    {
        if (!Directory.Exists(destination))
            return false;
        try
        {
            await VerifyMigrationCopyAsync(destination, snapshot, token).ConfigureAwait(false);
            return true;
        }
        catch (InvalidOperationException error)
        {
            events.Log("Storage", $"The unactivated copy needs to be refreshed: {error.Message}", InstallerLogLevel.Warning);
            return false;
        }
    }

    private async Task StageMigrationAsync(string destination, CleanupSnapshot snapshot, InstallerEvents events, CancellationToken token)
    {
        if (FreeBytesAt(destination) is long available && available < snapshot.Group.Bytes)
            throw new IOException($"The destination drive needs {snapshot.Group.Bytes:N0} free bytes. It has {available:N0}.");
        string data = Path.GetDirectoryName(destination)!;
        string staged = InstallFiles.Under(data, $".setup-moving-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staged);
        try
        {
            foreach (string folder in snapshot.Directories)
                Directory.CreateDirectory(MigrationPath(store.Runtime, staged, folder));
            long copied = 0;
            foreach (CleanupFile file in snapshot.Files)
            {
                await InstallFiles.CopyFileAsync(file.Path, MigrationPath(store.Runtime, staged, file.Path), token).ConfigureAwait(false);
                copied += file.Bytes;
                events.Report("Copying setup storage", copied, snapshot.Group.Bytes);
            }
            await VerifyMigrationCopyAsync(staged, snapshot, token).ConfigureAwait(false);
            store.MarkRuntime(staged);
            token.ThrowIfCancellationRequested();
            PromoteMigrationCopy(staged, destination, events);
        }
        finally
        {
            if (Directory.Exists(staged))
                TryCleanStage(staged, events);
        }
    }

    private void PromoteMigrationCopy(string staged, string destination, InstallerEvents events)
    {
        CheckMigrationDestination(destination);
        string? previous = null;
        if (Directory.Exists(destination))
        {
            if (Directory.EnumerateFileSystemEntries(destination).Any(path => !RuntimeEntries.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)))
                throw new InvalidOperationException("The unactivated copy has other files. Move those files before retrying setup storage.");
            previous = staged + ".previous";
            Directory.Move(destination, previous);
        }
        try
        {
            Directory.Move(staged, destination);
        }
        catch
        {
            if (previous is not null && !Path.Exists(destination))
                Directory.Move(previous, destination);
            throw;
        }
        if (previous is not null)
            TryCleanStage(previous, events);
    }

    private bool CanMigrateStorage(InstallReceipt? active, WindowsInstallState? windows) =>
        active is not null && definition.Managed?.ConsolidateStorage == true && SamePath(productDirectory, store.Root) &&
        !SamePath(store.Runtime, InstallStore.CentralRuntime(store.Root)) && windows?.Network != InstallerNetworkChoice.BlockOutbound &&
        store.IsManagedOwner();

    private InstallReceipt CheckMigration()
    {
        InstallReceipt? active = store.ReadReceipt(store.ReadState().Active);
        if (!CanMigrateStorage(active, store.ReadWindows()) || !IsUsable(active!))
            throw new InvalidOperationException("Storage can move only for a verified installation without active private-copy outbound blocks.");
        return active!;
    }

    private void CheckMigrationDestination(string destination)
    {
        InstallFiles.CheckNoLinks(destination);
        if (File.Exists(destination) || Directory.Exists(destination) && !store.OwnsRuntime(destination))
            throw new InvalidDataException("The Data folder already contains a setup location this installer doesn’t own.");
    }

    private async Task VerifyMigrationCopyAsync(string destination, CleanupSnapshot snapshot, CancellationToken token)
    {
        var target = new InstallStore(store.Root, definition.Id, destination);
        CleanupSnapshot actual = RuntimeSnapshot(target, token);
        if (!snapshot.Directories.Select(path => MigrationPath(store.Runtime, destination, path)).SequenceEqual(actual.Directories, StringComparer.OrdinalIgnoreCase) ||
            !snapshot.Files.Select(file => MigrationPath(store.Runtime, destination, file.Path)).SequenceEqual(actual.Files.Select(file => file.Path), StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("The copied setup folders differ from the reviewed storage plan.");
        foreach (CleanupFile file in snapshot.Files)
        {
            token.ThrowIfCancellationRequested();
            var original = new FileInfo(file.Path);
            string copied = MigrationPath(store.Runtime, destination, file.Path);
            if (!original.Exists || original.Length != file.Bytes || original.LastWriteTimeUtc != file.LastWriteUtc)
                throw new InvalidOperationException("A setup file changed while copying storage. Review storage again.");
            string hash = await InstallFiles.HashAsync(file.Path, token).ConfigureAwait(false);
            if (!await FileMatchesAsync(copied, new OwnedFile("", file.Bytes, hash), token).ConfigureAwait(false))
                throw new InvalidOperationException("A copied setup file could not be verified. Review storage again.");
        }
    }

    private static string MigrationPath(string source, string destination, string path) =>
        InstallFiles.Under(destination, Path.GetRelativePath(source, path));

    private static CleanupSnapshot RuntimeSnapshot(InstallStore location, CancellationToken token) =>
        InspectCleanup(new InstallerCleanupGroup("previous-storage", "Previous setup storage",
            "Remove the older copies of installer files after moving storage into the install folder.", 0, false),
            [location.Installs, location.Cache, location.Staging, location.Prepared], token);

    private static long? FreeBytesAt(string location)
    {
        try { return new DriveInfo(Path.GetPathRoot(location)!).AvailableFreeSpace; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }
}
