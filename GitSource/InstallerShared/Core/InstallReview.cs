namespace GameInstaller;

public sealed record InstallReviewAction(string Name, string Description);

public sealed record InstallReviewAsset(string Id, string FileName, long Bytes, string Sha256, Uri? Url, IReadOnlyList<string> Hosts,
    IReadOnlyList<string> LocalFiles, bool HasCachedCandidate)
{
    public bool IsEmbedded { get; init; }
    public string? Purpose { get; init; }
    public bool RequiresSeparateApproval { get; init; }
    public bool AllowsOfflineDownload { get; init; }
}

public sealed class InstallReview
{
    internal InstallReview(InstallerDefinition definition, string packageDirectory, InstallRequest request, string productDirectory,
        ResolvedGame? source, string? sourceStamp, InstallReviewAction[] actions, InstallReviewAsset[] assets, InstallerStoragePlan storage,
        InstallReceipt? active, string[] retainedComponents, string? resumeIdentity)
    {
        Definition = definition;
        PackageDirectory = packageDirectory;
        Request = request;
        ProductDirectory = productDirectory;
        Source = source;
        SourceStamp = sourceStamp;
        Actions = Array.AsReadOnly(actions);
        Assets = Array.AsReadOnly(assets);
        Storage = storage;
        ActiveGeneration = active?.Id;
        InstalledVersion = active?.Version;
        RetainedComponents = Array.AsReadOnly(retainedComponents);
        ResumeIdentity = resumeIdentity;
    }

    internal InstallerDefinition Definition { get; }
    internal string PackageDirectory { get; }
    internal string? SourceStamp { get; }
    internal InstallRequest Request { get; }
    internal string? ActiveGeneration { get; }
    internal string? ResumeIdentity { get; }

    public string ProductDirectory { get; }
    public ResolvedGame? Source { get; }
    public IReadOnlyList<InstallReviewAction> Actions { get; }
    public IReadOnlyList<InstallReviewAsset> Assets { get; }
    public long? FreeBytes => Storage.FreeBytes;
    public InstallerStoragePlan Storage { get; }
    public string? InstalledVersion { get; }
    public string PackageVersion => Definition.Version;
    public InstallIntent Intent => Request.Intent;
    public bool IsResume => ResumeIdentity is not null;
    public InstallerLocalAsset? LocalAsset => Request.LocalAsset;
    public bool PreservesOutboundBlocks { get; internal init; }
    public bool NoticePreviouslyAccepted { get; internal init; }
    public IReadOnlyList<string> RetainedComponents { get; }
    public InstallDownloadPolicy DownloadPolicy => Request.DownloadPolicy;
    public string? NetworkDisclosure => Definition.NetworkDisclosure;
    public InstallerNotice? Notice => Definition.Notice;
    public IReadOnlyList<string> Components => Request.Components ?? [];
}
