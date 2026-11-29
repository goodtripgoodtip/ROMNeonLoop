namespace GameInstaller;

public sealed partial class InstallerService
{
    public async Task<InstallReview> PreviewImportAsync(string file, string? sourceGameDirectory = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        cancellationToken.ThrowIfCancellationRequested();
        store.EnsureCurrentRuntime();
        if (store.ReadReceipt(store.ReadState().Active) is null)
            throw new InvalidOperationException("Install the base package before adding an optional pack.");
        string path = Path.GetFullPath(file);
        InstallFiles.CheckNoLinks(path);
        long bytes = new FileInfo(path).Length;
        var candidates = definition.Components.Where(component => ImportAsset(component)?.Bytes == bytes).ToArray();
        if (candidates.Length == 0)
            throw new InvalidDataException("This file does not match an optional pack for this product.");
        string hash = await InstallFiles.HashAsync(path, cancellationToken).ConfigureAwait(false);
        InstallerComponent component = candidates.FirstOrDefault(item => ImportAsset(item)!.Sha256.Equals(hash, StringComparison.OrdinalIgnoreCase)) ??
            throw new InvalidDataException("This file did not pass verification for an optional pack.");
        return await PreviewAsync(new InstallRequest(sourceGameDirectory, [component.Id])
        {
            Intent = InstallIntent.AddComponents,
            Mode = SetupMode.Custom,
            DownloadPolicy = InstallDownloadPolicy.LocalOnly,
            LocalAsset = new InstallerLocalAsset(component.ImportAssetId!, path)
        }, cancellationToken).ConfigureAwait(false);
    }

    private static InstallerAsset? ImportAsset(InstallerComponent component) => component.ImportAssetId is { } id ?
        component.Content.Assets.FirstOrDefault(asset => asset.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) : null;

    private static void ValidateImportOptions(InstallerDefinition definition)
    {
        var pins = new HashSet<(long Bytes, string Hash)>();
        foreach (InstallerComponent component in definition.Components.Where(item => item.ImportAssetId is not null))
        {
            InstallerAsset asset = ImportAsset(component) ?? throw new ArgumentException($"{component.Name} must name one of its assets for local import.");
            if (!pins.Add((asset.Bytes, asset.Sha256.ToUpperInvariant())))
                throw new ArgumentException("A local pack pin can match only one component.");
        }
    }
}
