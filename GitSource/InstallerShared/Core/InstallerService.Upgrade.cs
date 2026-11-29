using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GameInstaller;

public sealed partial class InstallerService
{
    public Task<InstallReview> PreviewUpgradeAsync(InstallRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PreviewAsync(request with { Intent = InstallIntent.Upgrade }, cancellationToken);
    }

    public Task<InstallReview> PreviewResumeAsync(string? sourceGameDirectory = null, CancellationToken cancellationToken = default)
    {
        SetupSession session = store.ReadSession() is { Complete: false } pending ? pending :
            throw new InvalidOperationException("There is no unfinished setup to resume.");
        InstallReceipt? active = store.ReadReceipt(store.ReadState().Active);
        if (VersionRelation(active?.Version, definition.Version) == InstallerVersionRelation.UpgradeAvailable)
            throw new InvalidOperationException("Upgrade the installed package before resuming its unfinished setup.");
        string[] components = AvailableComponents(session.Request.Components ?? []);
        InstallerLocalAsset? local = LocalAssetFor(components, session.Request.LocalAsset);
        InstallRequest request = session.Request with
        {
            Components = components,
            SourceGameDirectory = sourceGameDirectory,
            Network = InstallerNetworkChoice.Unchanged,
            AllowCapabilityChecks = false,
            LocalAsset = local
        };
        if (request.Intent == InstallIntent.Upgrade || local is not null)
            request = request with { Intent = InstallIntent.AddComponents };
        return PreviewCoreAsync(request, SessionIdentity(session), cancellationToken, session.Request.SourceGameDirectory ?? active?.SourceDirectory);
    }

    private static string SessionIdentity(SetupSession? session) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(session)));

    private static string NoticeHash(InstallerNotice notice) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(notice.Text)));

    private bool AcceptedNotice(InstallerNotice notice)
    {
        string hash = NoticeHash(notice);
        return store.ReadAcceptance(hash) is { } accepted && accepted.NoticeVersion == notice.Version && accepted.NoticeSha256 == hash;
    }

    private string[] AvailableComponents(IEnumerable<string> ids) => ids.Where(id => definition.Components.Any(component =>
        component.Id.Equals(id, StringComparison.OrdinalIgnoreCase))).ToArray();

    private static InstallerVersionRelation VersionRelation(string? installed, string incoming)
    {
        if (installed is null)
            return InstallerVersionRelation.NoInstallation;
        if (installed.Equals(incoming, StringComparison.OrdinalIgnoreCase))
            return InstallerVersionRelation.SameVersion;

        string[] previous = installed.TrimStart('v', 'V').Split('+', 2)[0].Split('-', 2);
        string[] current = incoming.TrimStart('v', 'V').Split('+', 2)[0].Split('-', 2);
        if (!Version.TryParse(previous[0], out Version? oldVersion) || !Version.TryParse(current[0], out Version? newVersion))
            return InstallerVersionRelation.Unordered;
        oldVersion = CompleteVersion(oldVersion);
        newVersion = CompleteVersion(newVersion);
        int order = newVersion.CompareTo(oldVersion);
        if (order == 0 && previous.Length == current.Length && previous.Length == 2 && previous[1] != current[1])
            return InstallerVersionRelation.Unordered;
        if (order == 0)
            order = previous.Length.CompareTo(current.Length);
        return order switch
        {
            > 0 => InstallerVersionRelation.UpgradeAvailable,
            < 0 => InstallerVersionRelation.InstallerOlder,
            _ => InstallerVersionRelation.SameVersion
        };
    }

    private static Version CompleteVersion(Version value) => new(value.Major, value.Minor, Math.Max(0, value.Build), Math.Max(0, value.Revision));

    private void EnsureInstallVersion(InstallRequest request, InstallReceipt? active)
    {
        InstallerVersionRelation relation = VersionRelation(active?.Version, definition.Version);
        if (relation == InstallerVersionRelation.InstallerOlder)
            throw new InvalidOperationException($"Version {active!.Version} is already installed. Open that version or a newer installer.");
        if (request.Intent == InstallIntent.Upgrade && relation != InstallerVersionRelation.UpgradeAvailable)
            throw new InvalidOperationException("An upgrade requires a newer package and an existing installation.");
        if (request.Intent != InstallIntent.Upgrade && relation == InstallerVersionRelation.UpgradeAvailable)
            throw new InvalidOperationException("Use the upgrade review to update an existing installation to this version.");
    }

    private async Task<Dictionary<string, OwnedFile[]>> FindRetainedComponentsAsync(InstallReceipt? active, string? sourceStamp,
        InstallerComponent[] selected, CancellationToken token)
    {
        var retained = new Dictionary<string, OwnedFile[]>(StringComparer.OrdinalIgnoreCase);
        if (active is null || active.SourceStamp != sourceStamp)
            return retained;
        string content = store.Content(active.Id);
        var files = active.Files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        foreach (InstallerComponent component in selected)
        {
            if (component.CompatibleUpgradeFiles.Count == 0 || !active.Components.Contains(component.Id, StringComparer.OrdinalIgnoreCase) ||
                component.Requires.Any(dependency => !retained.ContainsKey(dependency)))
                continue;
            var owned = new List<OwnedFile>();
            foreach (string relative in component.CompatibleUpgradeFiles)
            {
                token.ThrowIfCancellationRequested();
                string normalized = Path.GetRelativePath(content, InstallFiles.Under(content, relative));
                if (!files.TryGetValue(normalized, out OwnedFile? file))
                    break;
                string path = InstallFiles.Under(content, file.Path);
                if (!File.Exists(path) || !await FileMatchesAsync(path, file, token).ConfigureAwait(false))
                    break;
                owned.Add(file);
            }
            if (owned.Count == component.CompatibleUpgradeFiles.Count)
                retained.Add(component.Id, owned.ToArray());
        }
        return retained;
    }

    private async Task CopyRetainedComponentAsync(InstallReceipt active, IEnumerable<OwnedFile> files, string destination,
        CancellationToken token)
    {
        foreach (OwnedFile file in files)
        {
            string from = InstallFiles.Under(store.Content(active.Id), file.Path);
            string to = InstallFiles.Under(destination, file.Path);
            await InstallFiles.CopyFileAsync(from, to, token).ConfigureAwait(false);
            if (!await FileMatchesAsync(to, file, token).ConfigureAwait(false))
                throw new InvalidDataException($"A retained file changed after review: {file.Path}. Review the upgrade again.");
        }
    }

    private async Task<InstallResult> UpgradeAsync(InstallRequest request, InstallReview review, InstallReceipt active, InstallState state,
        ResolvedGame? source, string? stamp, InstallerComponent[] selected, IInstallerInteraction? interaction,
        InstallerEvents events, CancellationToken token)
    {
        Dictionary<string, OwnedFile[]> retained = await FindRetainedComponentsAsync(active, stamp, selected, token).ConfigureAwait(false);
        if (!review.RetainedComponents.SequenceEqual(retained.Keys, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("The installed content changed after review. Review the upgrade again.");

        PreparedPackage? prepared = state.Package ?? store.ReadPreparedPackage();
        if (bundle is not null)
        {
            await bundle.PreparePayloadAsync(package, token).ConfigureAwait(false);
            prepared = bundle.PreparedPayload();
        }
        var assets = new AssetStore(Path.Combine(store.Cache, "Downloads"), package, interaction, events, request.DownloadPolicy, review.Assets)
        { EmbeddedPackage = bundle, FallbackDirectory = bundle is null ? null : loosePackage };
        InstallerComponent[] jobs = selected.Where(component => component.BackgroundPreparation is not null).ToArray();
        selected = selected.Where(component => component.BackgroundPreparation is null).ToArray();
        EnsureFreeForCopy(source, token);
        InstallReceipt baseline = await BuildAsync(source, stamp, [], assets, events, request.AllowCapabilityChecks, interaction, token)
            .ConfigureAwait(false);
        List<InstallerComponent> remaining = [.. selected];
        List<SkippedComponent> skipped = [];
        InstallReceipt next = baseline;
        while (remaining.Count > 0)
        {
            try
            {
                next = await BuildAsync(source, stamp, remaining.ToArray(), assets, events, request.AllowCapabilityChecks, interaction, token,
                    baseline, selected, active, retained).ConfigureAwait(false);
                break;
            }
            catch (OptionalComponentFailed failure) when (request.Mode == SetupMode.Custom &&
                !active.Components.Contains(failure.Component.Id, StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                RemoveSkipped(remaining, failure.Component, InstallerLog.Clean(failure.Message), skipped, events);
                if (skipped.Any(item => active.Components.Contains(item.Id, StringComparer.OrdinalIgnoreCase)))
                    throw;
            }
        }

        string[] backgroundSelection = jobs.Select(job => job.Id).ToArray();
        var nextState = state with { Active = next.Id, Base = baseline.Id, Package = prepared, BackgroundSelection = backgroundSelection };
        string[] installed = InstalledComponents(next, nextState);
        SetupSession? previousPending = store.ReadSession();
        bool deferOptionalWork = request.Mode == SetupMode.Easy;
        bool unfinished = skipped.Count > 0 || !deferOptionalWork && jobs.Length > 0;
        if (deferOptionalWork)
        {
            foreach (InstallerComponent job in jobs)
            {
                if (installed.Contains(job.Id, StringComparer.OrdinalIgnoreCase) &&
                    await HasVerifiedPreparationAsync(job, next, token).ConfigureAwait(false))
                    continue;
                unfinished = true;
                break;
            }
        }
        events.Stage("Activate the upgrade", null, selected.Length + 1, selected.Length + 2);
        token.ThrowIfCancellationRequested();
        await PublishInstalledGenerationAsync(next, request, interaction, nextState with
        {
            Session = PlanSetupSession(request, previousPending, installed, unfinished,
                mayPlay: skipped.Count == 0 || previousPending?.LimitedPlayAccepted == true)
        }, events, token).ConfigureAwait(false);
        events.Log("Install", $"Upgraded {definition.Name} from {active.Version} to {next.Version}.");
        if (!deferOptionalWork && jobs.Length > 0)
        {
            await CompleteBackgroundAsync(next, source, request, jobs, assets, interaction, events, skipped, selected.Length + 2, token)
                .ConfigureAwait(false);
            WriteFinishedSession(next, request, previousPending, skipped.Count > 0);
        }
        int stageCount = selected.Length + jobs.Length + 2;
        events.Stage("Upgrade complete", null, stageCount, stageCount);
        return Result(next) with { SkippedComponents = skipped.AsReadOnly() };
    }
}
