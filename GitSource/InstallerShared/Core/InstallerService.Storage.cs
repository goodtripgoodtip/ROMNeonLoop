namespace GameInstaller;

public sealed partial class InstallerService
{
    public Task<InstallerCleanupReview> PreviewCleanupAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureOwnedStorage();
        bool unfinished = store.ReadSession() is { Complete: false };
        var snapshots = CleanupGroups(unfinished).Select(group => InspectCleanup(group.Info, group.Folders, cancellationToken))
            .Where(group => group.Roots.Length > 0).ToList();
        if (PreviousStorage() is { } previous && RuntimeSnapshot(previous, cancellationToken) is { Roots.Length: > 0 } old)
            snapshots.Add(old);
        return Task.FromResult(new InstallerCleanupReview(this, store.ReadState().Active, unfinished, snapshots.ToArray()));
    }

    public Task<InstallerCleanupResult> CleanupReviewedAsync(InstallerCleanupReview review, IReadOnlyCollection<string> selectedGroupIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(selectedGroupIds);
        cancellationToken.ThrowIfCancellationRequested();
        if (review.Service != this)
            throw new ArgumentException("Open a cleanup review for this installation first.", nameof(review));
        if (selectedGroupIds.Count == 0)
            return Task.FromResult(new InstallerCleanupResult(0, 0));

        EnsureOwnedStorage();
        using FileStream operation = store.OpenLock();
        EnsureNoGame();
        if (review.Active != store.ReadState().Active || review.HasUnfinishedSetup != (store.ReadSession() is { Complete: false }))
            throw new InvalidOperationException("Setup changed after review. Review the remaining files again.");

        var selected = new HashSet<string>(selectedGroupIds, StringComparer.OrdinalIgnoreCase);
        CleanupSnapshot[] groups = review.Snapshots.Where(group => selected.Contains(group.Group.Id)).ToArray();
        if (groups.Length != selected.Count)
            throw new ArgumentException("Select only groups listed in the cleanup review.", nameof(selectedGroupIds));
        foreach (CleanupSnapshot group in groups)
        {
            CleanupSnapshot current = group.Group.Id == "previous-storage" ? RuntimeSnapshot(PreviousStorage() ??
                throw new InvalidOperationException("Setup couldn’t verify the previous storage location."), cancellationToken) :
                InspectCleanup(group.Group, group.Group.Id == "older-packages" ? OlderPackageFolders() : group.Roots, cancellationToken);
            if (!group.Files.SequenceEqual(current.Files) || !group.Directories.SequenceEqual(current.Directories))
                throw new InvalidOperationException("Setup files changed after review. Review the remaining files again.");
        }

        long bytes = 0;
        int files = 0;
        foreach (CleanupSnapshot group in groups)
        {
            foreach (CleanupFile file in group.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                InstallFiles.CheckNoLinks(file.Path);
                var info = new FileInfo(file.Path);
                if (!info.Exists || info.Length != file.Bytes || info.LastWriteTimeUtc != file.LastWriteUtc)
                    throw new InvalidOperationException("A setup file changed during cleanup. Review the remaining files again.");
                File.Delete(file.Path);
                bytes += file.Bytes;
                files++;
            }
            foreach (string folder in group.Directories.OrderByDescending(path => path.Length))
            {
                cancellationToken.ThrowIfCancellationRequested();
                InstallFiles.CheckNoLinks(folder);
                if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                    Directory.Delete(folder);
            }
        }
        new InstallerEvents(logger, null).Log("Cleanup", $"Removed {files:N0} reviewed setup files ({bytes:N0} bytes).");
        return Task.FromResult(new InstallerCleanupResult(bytes, files));
    }

    private void EnsureOwnedStorage()
    {
        if (definition.Managed is null || !store.IsManagedOwner())
            throw new InvalidOperationException("Setup couldn’t verify this installation’s storage.");
        RuntimeLocation? location = InstallStore.ReadRuntime(store.Root);
        if (location is not null)
        {
            if (!SamePath(location.Directory, store.Runtime))
                throw new InvalidOperationException("The runtime location changed. Reopen the installation.");
            store.ValidateRuntimeOwner();
        }
    }

    private IEnumerable<(InstallerCleanupGroup Info, string[] Folders)> CleanupGroups(bool unfinished)
    {
        string work = Path.Combine(store.Cache, "Work");
        yield return (new("downloads", "Download archives", "Setup can reacquire these archives from verified sources if needed.", 0, !unfinished),
            [Path.Combine(store.Cache, "Downloads")]);
        yield return (new("checkpoints", "Preparation checkpoints", "Remove temporary work files and reusable checkpoints. Installed results stay.", 0, !unfinished),
            [Path.Combine(work, "Checkpoints"), Path.Combine(work, "RouteBackups"), store.Staging]);
        yield return (new("older-packages", "Older setup packages", "Remove previous or replaced setup files. The package used to resume this installation stays.", 0, false),
            OlderPackageFolders());
        foreach (InstallerCleanupFolder group in definition.Managed!.CleanupFolders)
            yield return (new(group.Id, group.Name, group.Description, 0, !unfinished), [InstallFiles.Under(work, group.WorkFolder)]);
    }

    private string[] OlderPackageFolders()
    {
        string root = Path.Combine(store.Cache, "Package");
        InstallFiles.CheckNoLinks(root);
        if (!Directory.Exists(root))
            return [];
        string? current = store.ReadPreparedPackage()?.Fingerprint;
        return Directory.EnumerateDirectories(root).Where(path =>
        {
            string name = Path.GetFileName(path);
            if (InstallFiles.IsHash(name))
                return !name.Equals(current, StringComparison.OrdinalIgnoreCase) && !SamePath(path, package);
            string[] parts = name.Split(".previous-", 2, StringSplitOptions.None);
            return parts.Length == 2 && InstallFiles.IsHash(parts[0]) && Guid.TryParseExact(parts[1], "N", out _);
        }).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private InstallStore? PreviousStorage()
    {
        string? previous = InstallStore.ReadRuntime(store.Root)?.PreviousDirectory;
        if (previous is null || SamePath(previous, store.Runtime))
            return null;
        InstallFiles.CheckNoLinks(previous);
        var old = new InstallStore(store.Root, definition.Id, previous);
        if (SamePath(previous, store.Root) && store.IsManagedOwner())
            return old;
        InstallFiles.RequireSeparate(previous, store.Root);
        return Directory.Exists(previous) && store.OwnsRuntime(previous) ? old : null;
    }

    private static CleanupSnapshot InspectCleanup(InstallerCleanupGroup group, string[] roots, CancellationToken token)
    {
        var present = new List<string>();
        var directories = new List<string>();
        var files = new List<CleanupFile>();
        foreach (string root in roots)
        {
            token.ThrowIfCancellationRequested();
            InstallFiles.CheckNoLinks(root);
            if (!Directory.Exists(root))
                continue;
            present.Add(root);
            directories.Add(root);
            foreach (var entry in InstallFiles.Tree(root, token))
            {
                if (entry.Directory)
                    directories.Add(entry.Path);
                else
                {
                    var info = new FileInfo(entry.Path);
                    files.Add(new CleanupFile(entry.Path, info.Length, info.LastWriteTimeUtc));
                }
            }
        }
        return new CleanupSnapshot(group with { Bytes = files.Sum(file => file.Bytes) }, present.ToArray(),
            directories.Order(StringComparer.OrdinalIgnoreCase).ToArray(), files.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private static void ValidateCleanupFolders(IReadOnlyList<InstallerCleanupFolder> groups)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "downloads", "checkpoints", "older-packages", "previous-storage" };
        string work = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? Path.GetTempPath(), "Work");
        var paths = new List<string> { Path.Combine(work, "Checkpoints"), Path.Combine(work, "RouteBackups") };
        foreach (InstallerCleanupFolder group in groups)
        {
            if (string.IsNullOrWhiteSpace(group.Id) || !ids.Add(group.Id) || string.IsNullOrWhiteSpace(group.Name) ||
                string.IsNullOrWhiteSpace(group.Description) || string.IsNullOrWhiteSpace(group.WorkFolder))
                throw new ArgumentException("A cleanup folder needs a unique ID, a name, a description, and a work folder.");
            string path = InstallFiles.Under(work, group.WorkFolder);
            if (paths.Any(previous => SamePath(previous, path) || InstallFiles.IsInside(path, previous) || InstallFiles.IsInside(previous, path)))
                throw new ArgumentException("Cleanup folders must be separate from other groups and installer checkpoints.");
            paths.Add(path);
        }
    }
}
