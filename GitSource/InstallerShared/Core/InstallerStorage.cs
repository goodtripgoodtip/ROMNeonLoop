namespace GameInstaller;

public sealed record InstallerStoragePlan(string ProductDirectory, string RuntimeDirectory, string DataDirectory,
    string CacheDirectory, string SettingsFile, long SourceCopyBytes, long? FreeBytes);

public sealed record InstallerCleanupFolder(string Id, string Name, string Description, string WorkFolder);

public sealed record InstallerCleanupGroup(string Id, string Name, string Description, long Bytes, bool RemoveByDefault);

public sealed record InstallerCleanupResult(long BytesRemoved, int FilesRemoved);

public sealed class InstallerStorageMigrationReview
{
    internal InstallerStorageMigrationReview(InstallerService service, string source, string destination, string generation,
        CleanupSnapshot snapshot, long? freeBytes, bool movesExistingFolder)
    {
        Service = service;
        SourceDirectory = source;
        DestinationDirectory = destination;
        Generation = generation;
        Snapshot = snapshot;
        FreeBytes = freeBytes;
        MovesExistingFolder = movesExistingFolder;
    }

    internal InstallerService Service { get; }
    internal string Generation { get; }
    internal CleanupSnapshot Snapshot { get; }
    public string SourceDirectory { get; }
    public string DestinationDirectory { get; }
    public long BytesToCopy => MovesExistingFolder ? 0 : Snapshot.Group.Bytes;
    public long? FreeBytes { get; }
    public bool MovesExistingFolder { get; }
}

internal sealed record CleanupFile(string Path, long Bytes, DateTime LastWriteUtc);

internal sealed record CleanupSnapshot(InstallerCleanupGroup Group, string[] Roots, string[] Directories, CleanupFile[] Files);

public sealed class InstallerCleanupReview
{
    internal InstallerCleanupReview(InstallerService service, string? active, bool unfinished, CleanupSnapshot[] snapshots)
    {
        Service = service;
        Active = active;
        HasUnfinishedSetup = unfinished;
        Snapshots = snapshots;
        Groups = Array.AsReadOnly(snapshots.Select(snapshot => snapshot.Group).ToArray());
    }

    internal InstallerService Service { get; }
    internal string? Active { get; }
    internal CleanupSnapshot[] Snapshots { get; }
    public bool HasUnfinishedSetup { get; }
    public IReadOnlyList<InstallerCleanupGroup> Groups { get; }
}
