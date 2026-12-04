using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;

internal sealed class InstallSession
{
    private readonly List<FileInfo> gameFiles;
    private readonly List<string> results = new List<string>();
    private readonly long gameBytes;
    private readonly string destinationEffects;
    internal string Effects { get; private set; }
    internal SteamGame Steam { get; private set; }
    internal MusicPack Pack { get; private set; }
    internal string GameFolder { get; private set; }
    internal string Network { get; set; }
    internal bool Easy { get; set; }
    internal bool LocalOnly { get; set; }
    internal LocalInstallerFiles LocalFiles { get; } = new LocalInstallerFiles();
    internal bool Ready { get; private set; }
    internal EasyInstallRequest Request { get; set; }
    internal ZipArchive Package { get; set; }
    internal InstallAsset[] ApprovedDownloads { get; set; } = [];
    internal bool IsOfflinePackage => Package?.Entries.Any(entry => entry.FullName.StartsWith(SetupAssets.Prefix,
        StringComparison.Ordinal)) == true;
    internal bool HasIncompleteSelection => Request != null &&
        Request.Libraries.Any(key => !Pack.HasLibrary(key));
    internal bool CanPlay => Ready && (!HasIncompleteSelection || Request.AllowLimited);
    internal string Results { get { return string.Join(Environment.NewLine, results); } }
    internal InstallAsset[] MusicAssets { get; }
    internal string[] InstalledLibraries => MusicPack.Libraries.Where(Pack.HasLibrary).ToArray();

    internal InstallSession(string effects, string selectedFolder, InstallProgress progress, CancellationToken token,
        ZipArchive preview = null, SteamGame verifiedGame = null, string destinationEffects = null)
    {
        Effects = effects;
        this.destinationEffects = destinationEffects ?? effects;
        progress("Checking for an open game, then reading the Steam registry and library manifests.", 0, 0);
        EffectsLauncher.CheckNoGame();
        Steam = verifiedGame ?? SteamGame.Find(effects, selectedFolder, token);
        GameInstaller.InstallFiles.RequireSeparate(Steam.Installed, Path.GetDirectoryName(effects)!);
        token.ThrowIfCancellationRequested();
        progress("Validating the installed Steam build and reading NeonLoop's local manifests.", 0, 0);
        string Read(string name) => preview == null ? File.ReadAllText(Path.Combine(effects, name)) : SetupPackage.ReadEntry(preview, name);
        string[] Lines(string name) => Read(name).ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        Pack = preview == null ? new MusicPack(effects, Steam) :
            new MusicPack(effects, Steam, Lines("bin/MusicPack/Ready.txt"), Lines("bin/MusicPack/Cues.tsv"));
        GameFolder = Path.Combine(effects, "bin", "Game", Steam.BuildId);
        MusicAssets = InstallAsset.Parse(Read("bin/MusicPack/ReleaseAssets.json"));
        if (MusicAssets.Select(asset => asset.key).Distinct().Count() != MusicAssets.Length ||
            MusicAssets.Select(asset => asset.filename).Distinct(StringComparer.OrdinalIgnoreCase).Count() != MusicAssets.Length ||
            MusicAssets.Any(asset => !MusicPack.Libraries.Contains(asset.key) || asset.expandedBytes <= 0 ||
                !InstallAssets.IsMusicDownload(asset)))
            throw new InvalidDataException("The soundtrack release manifest does not match the supported libraries.");
        Network = NetworkPrivacy.ReadChoice(effects) ?? "allow";
        Request = EasyInstallRequest.Read(effects);
        progress("Reading file sizes within the Steam game folder and checking free space on the destination drive.", 0, 0);
        gameFiles = InstallFiles.Tree(Steam.Installed, token).ToList();
        gameBytes = gameFiles.Sum(file => file.Length);
        if (gameBytes == 0 || !gameFiles.Any(file => string.Equals(file.FullName, Path.Combine(Steam.Installed, "ROM.exe"),
            StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The Steam game folder could not be read as a normal installation directory.");
        Ready = preview == null && CurrentCopy && NetworkPrivacy.ReadChoice(effects) != null &&
            File.Exists(Path.Combine(GameFolder, "dxgi.dll")) &&
            Pack.IsStaged(GameFolder);
    }

    private bool CurrentCopy
    {
        get
        {
            string marker = Path.Combine(GameFolder, ".copy-ready");
            return File.Exists(marker) && File.Exists(Path.Combine(GameFolder, "ROM.exe")) &&
                string.Equals(File.ReadAllText(marker).Trim(), Steam.BuildId, StringComparison.Ordinal);
        }
    }

    internal sealed record ReviewSection(string Title)
    {
        internal List<(string Label, string Value)> Rows { get; } = [];
        internal void Add(string label, string value) => Rows.Add((label, value));
    }

    internal List<ReviewSection> Review()
    {
        var game = new ReviewSection("Private game copy");
        game.Add("Steam source (read only)", Steam.Installed);
        game.Add("Private game location", Path.Combine(destinationEffects, "bin", "Game", Steam.BuildId));
        game.Add("Game files", CurrentCopy ? "Reuse the private game copy and stage the current mod files." :
            "Stage " + InstallFiles.Size(gameBytes) + " from the installed game before activating the copy.");
        game.Add("Mod files", "Copy the overlay, settings, shaders, textures and audio helper. Patch the private game assembly locally.");
        game.Add("Free disk space", InstallFiles.Size(InstallFiles.Free(destinationEffects)));
        game.Add("Download cache", Path.Combine(destinationEffects, "bin", "SetupDownloads"));
        if (!Path.GetDirectoryName(Effects)!.Equals(Path.GetDirectoryName(destinationEffects), StringComparison.OrdinalIgnoreCase))
            game.Add("Existing data", "Bring existing NeonLoop data into the selected install folder from " + Path.GetDirectoryName(Effects));
        var privacy = new ReviewSection("Game network privacy");
        if (Easy)
            privacy.Add("Firewall", "Skip the firewall check and keep any existing firewall rules.");
        else
        {
            privacy.Add("Firewall", Network == "block" ? NetworkPrivacy.BlockSummary :
                "Keep normal network access. Remove NeonLoop's private-copy firewall rules if present, with administrator approval if needed.");
            privacy.Add("Saved choice", Path.Combine(destinationEffects, "NetworkChoice.txt"));
        }
        var music = new ReviewSection("Selected soundtracks");
        foreach (var asset in MusicAssets.Where(asset => Request?.Libraries.Contains(asset.key) == true))
            music.Add(asset.label, Pack.HasLibrary(asset.key) ? "Already installed" : InstallFiles.Size(asset.bytes));
        if (music.Rows.Count == 0)
            music.Add("Packs", "No new soundtracks selected.");
        var finish = new ReviewSection("During and after setup");
        finish.Add("Download approval", IsOfflinePackage || LocalOnly ? "Setup uses embedded and verified local files." :
            Easy ? "Install approves the listed soundtrack downloads." :
            "Setup asks for missing downloads in Custom mode.");
        finish.Add("Setup log", Path.Combine(destinationEffects, "Install.log"));
        finish.Add("Play Now", "At the end, choose Play Now to start Steam if needed and open the private game, or close the installer.");
        return [game, privacy, music, finish];
    }

    internal InstallAsset[] ReviewedAssets() => MusicAssets.Where(asset => Request?.Libraries.Contains(asset.key) == true &&
        !Pack.HasLibrary(asset.key)).ToArray();

    internal InstallAsset[] DownloadsNeeded(IEnumerable<InstallAsset> assets) => assets.Where(asset =>
        !SetupAssets.Embedded(Package, asset) && !SetupAssets.HasCandidate(Effects, asset)).ToArray();

    internal const string SoundtrackPurpose = "Each pack adds music chosen for the mood of each scene. NeonLoop varies pitch as cues play and uses effects like reverb and echo to fit the space. At selected story moments it also changes when a cue comes in.";
    internal const string OriginalSoundtrack = "Leave the packs unchecked to keep the original game score and its usual playback. You can switch scores and turn pitch or effects off separately in F10 → Music.";
    internal string DownloadPurpose(string filename) =>
        MusicAssets.FirstOrDefault(asset => asset.filename == filename) is { } soundtrack
            ? soundtrack.label + " adds a selectable soundtrack for gameplay." : "";

    internal void Run(Action<string, string, int, int> step, InstallProgress progress,
        Func<GameInstaller.DownloadQuestion, CancellationToken, GameInstaller.DownloadDecision> ask,
        CancellationToken token, bool preserveNetwork = false)
    {
        results.Clear();
        EffectsLauncher.CheckNoGame();
        GameplayInstallSettings.Ensure(Effects);
        var reviewed = ReviewedAssets();
        var approved = ApprovedDownloads.ToList();
        if (Request != null)
            Request.Save(Effects);
        long baseSpace = (Ready ? 0 : gameBytes) + RequiredAssetSpace(reviewed.Where(asset => asset.key != null));
        InstallFiles.EnsureSpace(Effects, baseSpace, "prepare the game and selected soundtracks");
        bool offline = Request?.Offline == true || IsOfflinePackage;
        var assets = new SetupAssets(Package, Effects, LocalOnly || offline, !Easy, approved, question => ask(question, token), progress);
        InstallFiles.WriteText(Path.Combine(Effects, "GameSource.txt"), Steam.Installed);
        var stages = new List<KeyValuePair<string, Action>>();
        stages.Add(new KeyValuePair<string, Action>("Getting the game ready…", () => PrepareCopy(progress, token)));
        stages.Add(new KeyValuePair<string, Action>("Finishing setup…", () =>
        {
            if (Easy || preserveNetwork)
            {
                if (NetworkPrivacy.ReadChoice(Effects) == null)
                    InstallFiles.WriteText(Path.Combine(Effects, "NetworkChoice.txt"), "allow");
                ResultsLine("Network: firewall check skipped.", progress);
            }
            else
            {
                progress("Applying your private-copy network choice. Windows may ask for administrator approval.", 0, 0);
                NetworkPrivacy.Ensure(Effects, Steam.BuildId, Network);
                InstallFiles.WriteText(Path.Combine(Effects, "NetworkChoice.txt"), Network);
                ResultsLine(Network == "block" ? "Network: private-copy outbound block applied." : "Network: normal access selected.", progress);
            }
            Ready = true;
        }));
        foreach (InstallAsset soundtrack in MusicAssets.Where(asset => Request?.Libraries.Contains(asset.key) == true &&
            !Pack.HasLibrary(asset.key)))
        {
            var asset = soundtrack;
            stages.Add(new KeyValuePair<string, Action>(asset.label, () => InstallPack(assets.Get(asset, token), progress, token)));
        }
        if (Request != null)
            stages.Add(new("Activating your soundtrack…", () => SelectSoundtrack(preserve: true)));
        for (int i = 0; i < stages.Count; ++i)
        {
            token.ThrowIfCancellationRequested();
            step(stages[i].Key, i + 1 < stages.Count ? stages[i + 1].Key : "Review the result", i, stages.Count);
            stages[i].Value();
        }
        foreach (string key in MusicPack.Libraries)
            if (Pack.HasLibrary(key))
                ResultsLine("Available soundtrack: " + MusicPack.Name(key), progress);
        if (Easy && HasIncompleteSelection)
            throw new IOException("Some selected soundtracks still need setup.");
        step("Installation complete", "Review setup storage", stages.Count, stages.Count);
    }

    private long RequiredAssetSpace(IEnumerable<InstallAsset> assets) => assets.Sum(asset =>
        asset.expandedBytes + (SetupAssets.HasCandidate(Effects, asset) ? 0 : asset.bytes));

    internal void SelectSoundtrack(bool preserve)
    {
        string choice = Path.Combine(Effects, "MusicLibrary.txt");
        var installed = Request.Libraries.Where(Pack.HasLibrary).ToArray();
        string current = File.Exists(choice) ? File.ReadLines(choice).FirstOrDefault()?.Trim() : null;
        if (preserve && (current == "original" || !string.IsNullOrEmpty(current) && Pack.HasLibrary(current)))
            return;
        InstallFiles.WriteText(choice, installed.FirstOrDefault() ?? "original");
    }

    internal void InstallPack(string path, InstallProgress progress, CancellationToken token)
    {
        InstallAsset asset = InstallAssets.Import(Pack, MusicAssets, path, progress, token);
        Pack = new MusicPack(Effects, Steam);
        progress("Installed " + asset.label + ". Choose it in F10 > Music when you play.", -1, -1);
    }

    internal void UpgradeBase(InstallProgress progress, CancellationToken token)
    {
        if (NetworkPrivacy.ReadChoice(Effects) == null)
            InstallFiles.WriteText(Path.Combine(Effects, "NetworkChoice.txt"), "allow");
        if (CurrentCopy)
            RefreshPrivateCopy(progress, token);
        else
            PrepareCopy(progress, token);
        Ready = true;
    }

    private void RefreshPrivateCopy(InstallProgress progress, CancellationToken token)
    {
        string work = GameFolder + ".upgrade-" + Guid.NewGuid().ToString("N") + ".installing";
        try
        {
            Directory.CreateDirectory(Path.Combine(work, "ROM_Data", "Managed"));
            StageMod(work, progress, token);
            var files = InstallFiles.Tree(work, token).Select(file =>
                (Source: file, Target: GameInstaller.InstallFiles.Under(GameFolder, Path.GetRelativePath(work, file.FullName)))).ToArray();
            ManagedInstall.WithUpgradeRollback(GameFolder, files.Select(file => file.Target), token, () =>
            {
                foreach (var file in files)
                    InstallFiles.Copy(file.Source, file.Target, null, token);
            });
            ResultsLine("Updated the existing private game copy.", progress);
        }
        finally { InstallFiles.ClearOwnedFolder(work); }
    }

    private void PrepareCopy(InstallProgress progress, CancellationToken token)
    {
        bool reuse = CurrentCopy && Pack.IsStaged(GameFolder);
        if (reuse)
        {
            ResultsLine("Reused the verified private game copy.", progress);
            return;
        }
        string staging = GameFolder + ".installing";
        string work = reuse ? GameFolder : staging;
        if (!reuse)
        {
            progress("Preparing staging folder " + staging, 0, 0);
            InstallFiles.ClearOwnedFolder(staging);
            InstallFiles.EnsureSpace(Effects, gameBytes, "copy the Steam game");
        }
        try
        {
            if (!reuse)
            {
                long copied = 0;
                foreach (FileInfo file in gameFiles)
                {
                    token.ThrowIfCancellationRequested();
                    string relative = file.FullName.Substring(Steam.Installed.TrimEnd(Path.DirectorySeparatorChar).Length + 1);
                    string label = "Copying " + relative + " to " + staging;
                    progress(label, copied, gameBytes);
                    InstallFiles.Copy(file, Path.Combine(work, relative), part => progress(label, copied + part, gameBytes), token);
                    copied += file.Length;
                }
            }
            StageMod(work, progress, token);
            token.ThrowIfCancellationRequested();
            if (!reuse)
            {
                InstallFiles.WriteText(Path.Combine(work, ".copy-ready"), Steam.BuildId);
                progress("Activating the completed private game copy in " + GameFolder, 0, 0);
                InstallFiles.PublishFolder(staging, GameFolder);
            }
            ResultsLine(reuse ? "Reused the private game copy and staged the current mod." : "Installed the private game copy and mod.", progress);
        }
        finally { if (!reuse) InstallFiles.ClearOwnedFolder(staging); }
    }

    private void StageMod(string work, InstallProgress progress, CancellationToken token)
    {
        progress("Staging ReShade, NeonLoop, shaders, and textures in " + work, 0, 0);
        string runtime = Path.Combine(Effects, "bin", "Runtime");
        StageFile(Path.Combine(runtime, "dxgi.dll"), work, progress, token);
        StageFile(Path.Combine(runtime, "ROMEffects.addon64"), work, progress, token);
        StageFile(Path.Combine(Effects, "ReShade.ini"), work, progress, token);
        token.ThrowIfCancellationRequested();
        InstallFiles.WriteText(Path.Combine(work, "steam_appid.txt"), SteamGame.AppId + Environment.NewLine);
        StageFolder(Path.Combine(Effects, "Shaders"), Path.Combine(work, "ROMShaders"), progress, token);
        StageFolder(Path.Combine(runtime, "Shaders"), Path.Combine(work, "ROMShaders"), progress, token);
        StageFolder(Path.Combine(runtime, "Textures"), Path.Combine(work, "ROMTextures"), progress, token);
        progress("Preparing the audio helper and patching only the private managed assembly in " + work, 0, 0);
        Pack.Stage(Steam.Installed, work);
    }
    private static void StageFolder(string from, string to, InstallProgress progress, CancellationToken token)
    {
        foreach (FileInfo file in InstallFiles.Tree(from, token))
        {
            string relative = file.FullName.Substring(from.Length + 1);
            string target = Path.Combine(to, relative);
            progress("Staging " + target, 0, 0);
            InstallFiles.Copy(file, target, null, token);
        }
    }

    private static void StageFile(string from, string to, InstallProgress progress, CancellationToken token)
    {
        string target = Path.Combine(to, Path.GetFileName(from));
        progress("Staging " + target, 0, 0);
        InstallFiles.Copy(new FileInfo(from), target, null, token);
    }

    private void ResultsLine(string line, InstallProgress progress)
    {
        results.Add(line);
        progress(line, -1, -1);
    }
}
