using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace GameInstaller;

public sealed partial class WindowsInstallerPlatform : IInstallerUpgradePlatform
{
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string OwnerFile = ".gameinstaller-launcher.json";
    private const string LauncherName = "ProductLauncher.exe";
    private const string UninstallShortcutName = "Uninstall.lnk";
    private const string Worker = "--gameinstaller-elevated";
    private const string Handoff = "--gameinstaller-uninstall-worker";
    public const string OpenArgument = "--gameinstaller-open";
    public const string UninstallArgument = "--gameinstaller-uninstall";
    private readonly InstallerDefinition definition;
    private readonly string? launcherExecutable;
    private readonly InstallerPackage? package;
    private sealed record LauncherOwner(string ProductId, string Publisher, string Sha256);

    public WindowsInstallerPlatform(InstallerDefinition definition, string? launcherExecutable = null, InstallerPackage? package = null)
    {
        this.definition = definition;
        this.launcherExecutable = launcherExecutable;
        this.package = package;
    }

    public string? FindInstallation(InstallerDefinition product)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(Key(product));
        if (key?.GetValue("InstallLocation") is not string directory ||
            key.GetValue("GameInstallerOwner") as string != Identity(product))
            return null;
        return ReadOwner(directory) is { } owner && OwnedBy(product, owner) ? directory : null;
    }

    public async Task RegisterAsync(InstallerRegistration registration, CancellationToken cancellationToken)
    {
        ValidateRegistration(registration);
        using (RegistryKey? previous = Registry.CurrentUser.OpenSubKey(Key(definition)))
            if (previous is not null && !OwnsRegistry(previous, registration))
                throw new IOException("This product already has a Windows entry for a different install location.");

        string launcher = Launcher(registration.Directory);
        if (!Same(registration.Directory, registration.StateDirectory!))
        {
            if (ReadOwner(registration.Directory) is not { } owner || !OwnedBy(definition, owner) || !File.Exists(launcher) ||
                !MatchesRequestedLauncher(owner, launcher) || UninstallShortcutNeedsUpdate(registration.Directory))
                await RunElevatedAsync(["deploy"], cancellationToken).ConfigureAwait(false);
        }
        else
            await DeployLauncherAsync(registration.Directory, launcherExecutable, package, cancellationToken).ConfigureAwait(false);

        WriteRegistration(registration);
    }

    private void WriteRegistration(InstallerRegistration registration)
    {
        string launcher = Launcher(registration.Directory);
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(Key(definition));
        key.SetValue("GameInstallerOwner", Identity(definition));
        key.SetValue("InstallLocation", registration.Directory);
        key.SetValue("DisplayName", registration.Name);
        key.SetValue("DisplayVersion", registration.Version);
        key.SetValue("Publisher", registration.Publisher);
        key.SetValue("DisplayIcon", $"{launcher},0");
        key.SetValue("UninstallString", $"\"{launcher}\" {UninstallArgument} \"{registration.Directory}\" \"{definition.Id}\"");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        SetShortcut(registration, Environment.SpecialFolder.DesktopDirectory, registration.Shortcuts.Desktop);
        SetShortcut(registration, Environment.SpecialFolder.Programs, registration.Shortcuts.StartMenu);
    }

    public void RemoveShortcuts(InstallerRegistration registration)
    {
        ValidateRegistration(registration);
        SetShortcut(registration, Environment.SpecialFolder.DesktopDirectory, false);
        SetShortcut(registration, Environment.SpecialFolder.Programs, false);
    }

    public async Task RemoveRegistrationAsync(InstallerRegistration registration, CancellationToken cancellationToken)
    {
        ValidateRegistration(registration);
        if (!Same(registration.Directory, registration.StateDirectory!) && ReadOwner(registration.Directory) is not null)
            await RunElevatedAsync(["remove"], cancellationToken).ConfigureAwait(false);
        else
            await DeleteLauncherAsync(registration.Directory, cancellationToken).ConfigureAwait(false);
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(Key(definition));
        if (key is not null && OwnsRegistry(key, registration))
            Registry.CurrentUser.DeleteSubKey(Key(definition), throwOnMissingSubKey: false);
    }

    public static async Task<int?> RunWorkerAsync(InstallerDefinition definition, string[] args, CancellationToken cancellationToken = default)
    {
        if (args.Length < 3 || args[0] != Worker)
            return null;
        if (args[1] != definition.Id)
            return 2;
        args = args[1..];
        try
        {
            var platform = new WindowsInstallerPlatform(definition);
            if (args.Length == 2 && args[1] is "deploy" or "remove" && definition.Managed?.AllowProgramFiles == true)
            {
                string destination = InstallerService.GetManagedProductDirectory(definition, programFiles: true);
                if (args[1] == "deploy")
                {
                    string app = Environment.ProcessPath ?? throw new InvalidOperationException("The setup executable is unavailable.");
                    await platform.DeployLauncherAsync(destination, null, InstallerPackage.Open(app), cancellationToken).ConfigureAwait(false);
                }
                else
                    await platform.DeleteLauncherAsync(destination, cancellationToken).ConfigureAwait(false);
                return 0;
            }
            if (args.Length == 3 && args[1] is "deploy-upgrade" or "rollback-upgrade" && definition.Managed?.AllowProgramFiles == true &&
                Guid.TryParseExact(args[2], "N", out Guid upgradeId))
            {
                string destination = InstallerService.GetManagedProductDirectory(definition, programFiles: true);
                await platform.RunProtectedUpgradeAsync(destination, upgradeId, args[1] == "rollback-upgrade", cancellationToken).ConfigureAwait(false);
                return 0;
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return error is UnauthorizedAccessException ? 5 : 1;
        }
        return 2;
    }

    public static async Task<bool> PrepareUninstallHostAsync(string[] args, CancellationToken cancellationToken = default)
    {
        if (args is [Handoff, _, _, string parent] && int.TryParse(parent, out int processId))
        {
            try
            {
                using Process process = Process.GetProcessById(processId);
                if (Same(process.MainModule?.FileName ?? "", Launcher(args[1])))
                    await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
            }
            catch (ArgumentException) { }
            return false;
        }
        if (args is not [UninstallArgument, string directory, string productId] || Environment.ProcessPath is not { } executable || !Same(executable, Launcher(directory)))
            return false;
        string temporary = Path.Combine(Path.GetTempPath(), "GameInstaller", $"uninstall-{Guid.NewGuid():N}", LauncherName);
        await InstallFiles.CopyFileAsync(executable, temporary, cancellationToken).ConfigureAwait(false);
        var start = new ProcessStartInfo(temporary) { UseShellExecute = false };
        start.ArgumentList.Add(Handoff);
        start.ArgumentList.Add(directory);
        start.ArgumentList.Add(productId);
        start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using Process? child = Process.Start(start);
        return child is not null;
    }

    public static bool TryGetLaunchDirectory(string[] args, out string? directory, out bool uninstall)
    {
        uninstall = args.Length >= 2 && args[0] is UninstallArgument or Handoff;
        directory = args.Length >= 2 && (uninstall || args[0] == OpenArgument) ? args[1] : null;
        return directory is not null;
    }

    public static string? GetCommandProductId(string[] args) => args switch
    {
        [OpenArgument or UninstallArgument or Handoff, _, string id, ..] => id,
        [Worker, string id, ..] => id,
        _ => null
    };

    public static void CleanupUninstallHost()
    {
        string? executable = Environment.ProcessPath;
        string? folder = Path.GetDirectoryName(executable);
        if (executable is null || folder is null || !Same(Path.GetDirectoryName(folder)!, Path.Combine(Path.GetTempPath(), "GameInstaller")) ||
            Path.GetFileName(executable) != LauncherName || !Path.GetFileName(folder).StartsWith("uninstall-", StringComparison.Ordinal))
            return;
        string literal = executable.Replace("'", "''");
        string script = $"Wait-Process -Id {Environment.ProcessId} -Timeout 20 -ErrorAction SilentlyContinue\nRemove-Item -LiteralPath '{literal}' -ErrorAction SilentlyContinue\nif ((Get-ChildItem -LiteralPath ('{literal}' | Split-Path) -Force | Measure-Object).Count -eq 0) {{ Remove-Item -LiteralPath ('{literal}' | Split-Path) -ErrorAction SilentlyContinue }}";
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        { CreateNoWindow = true, UseShellExecute = false };
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
            start.ArgumentList.Add(argument);
        using Process? cleanup = Process.Start(start);
    }

    private async Task DeployLauncherAsync(string directory, string? source, InstallerPackage? bundled, CancellationToken token)
    {
        string target = Launcher(directory);
        InstallFiles.CheckNoLinks(target);
        LauncherOwner? owner = ReadOwner(directory);
        if ((owner is not null && !OwnedBy(definition, owner)) || (File.Exists(target) && owner is null))
            throw new IOException("The destination already contains an unrelated launcher.");
        string executable = source ?? Environment.ProcessPath ?? throw new InvalidOperationException("The setup executable is unavailable.");
        if (source is null && bundled?.HasLauncher != true && File.Exists(Path.ChangeExtension(executable, ".dll")))
            throw new InvalidOperationException("Publish a self-contained launcher before registering it with Windows.");
        if (Same(executable, target) || (bundled?.HasLauncher != true && owner is not null && File.Exists(target) &&
            owner.Sha256 == await InstallFiles.HashAsync(executable, token).ConfigureAwait(false) && owner.Sha256 == await InstallFiles.HashAsync(target, token).ConfigureAwait(false)))
        {
            SetUninstallShortcut(directory, definition.Managed!.InstallUninstallShortcut);
            return;
        }
        Directory.CreateDirectory(directory);
        string temporary = target + $".{Guid.NewGuid():N}.tmp";
        string marker = Path.Combine(directory, OwnerFile);
        string stagedOwner = temporary + ".owner";
        try
        {
            if (bundled?.HasLauncher == true)
                await bundled.ExtractLauncherAsync(temporary, token).ConfigureAwait(false);
            else
                await InstallFiles.CopyFileAsync(executable, temporary, token).ConfigureAwait(false);
            string hash = await InstallFiles.HashAsync(temporary, token).ConfigureAwait(false);
            await File.WriteAllTextAsync(stagedOwner,
                JsonSerializer.Serialize(new LauncherOwner(definition.Id, definition.Managed!.Publisher, hash)), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!File.Exists(target) || hash != await InstallFiles.HashAsync(target, token).ConfigureAwait(false))
                File.Move(temporary, target, overwrite: true);
            File.Move(stagedOwner, marker, overwrite: true);
            SetUninstallShortcut(directory, definition.Managed!.InstallUninstallShortcut);
        }
        finally
        {
            InstallFiles.TryDeleteFile(temporary);
            InstallFiles.TryDeleteFile(stagedOwner);
        }
    }

    private async Task DeleteLauncherAsync(string directory, CancellationToken token)
    {
        string target = Launcher(directory);
        InstallFiles.CheckNoLinks(target);
        if (ReadOwner(directory) is not { } owner || !OwnedBy(definition, owner))
            return;
        SetUninstallShortcut(directory, enabled: false);
        if (File.Exists(target) && owner.Sha256 == await InstallFiles.HashAsync(target, token).ConfigureAwait(false))
            File.Delete(target);
        await RemoveOwnedLauncherBackupsAsync(directory, token).ConfigureAwait(false);
        File.Delete(Path.Combine(directory, OwnerFile));
        if (!Directory.EnumerateFileSystemEntries(directory).Any())
            Directory.Delete(directory);
    }

    private bool MatchesRequestedLauncher(LauncherOwner owner, string launcher) =>
        package?.HasLauncher == true ? package.MatchesLauncher(owner.Sha256) : Same(Environment.ProcessPath ?? "", launcher);

    private static void SetShortcut(InstallerRegistration registration, Environment.SpecialFolder location, bool enabled)
    {
        string path = ShortcutPath(registration, location);
        string display = Path.GetFileNameWithoutExtension(path);
        InstallFiles.CheckNoLinks(path);
        if (!enabled && !File.Exists(path))
            return;
        dynamic shell = CreateCom("WScript.Shell");
        dynamic shortcut = shell.CreateShortcut(path);
        string launcher = Launcher(registration.Directory);
        string arguments = ShortcutArguments(registration);
        if (File.Exists(path) && !OwnsShortcut(shortcut, registration))
        {
            if (enabled)
                throw new IOException($"Another shortcut already uses {display}.");
            return;
        }
        if (!enabled)
        {
            File.Delete(path);
            return;
        }
        shortcut.TargetPath = launcher;
        shortcut.Arguments = arguments;
        shortcut.WorkingDirectory = registration.Directory;
        shortcut.Description = registration.Name;
        shortcut.IconLocation = $"{launcher},0";
        shortcut.Save();
    }

    private static string ShortcutPath(InstallerRegistration registration, Environment.SpecialFolder location)
    {
        string folder = Environment.GetFolderPath(location);
        if (folder.Length == 0)
            throw new IOException("Windows did not provide the requested shortcut folder.");
        string display = string.Concat(registration.Name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch)).TrimEnd(' ', '.');
        return InstallFiles.Under(folder, display + ".lnk");
    }

    private static string ShortcutArguments(InstallerRegistration registration) => $"{OpenArgument} \"{registration.Directory}\" \"{registration.ProductId}\"";

    private static bool OwnsShortcut(dynamic shortcut, InstallerRegistration registration) =>
        Same((string)shortcut.TargetPath, Launcher(registration.Directory)) && (string)shortcut.Arguments == ShortcutArguments(registration);

    private string UninstallArguments(string directory) => $"{UninstallArgument} \"{directory}\" \"{definition.Id}\"";

    private bool UninstallShortcutBelongsTo(string directory, string path)
    {
        InstallFiles.CheckNoLinks(path);
        if (!File.Exists(path))
            return false;
        dynamic shell = CreateCom("WScript.Shell");
        dynamic shortcut = shell.CreateShortcut(path);
        return Same((string)shortcut.TargetPath, Launcher(directory)) && (string)shortcut.Arguments == UninstallArguments(directory);
    }

    private bool UninstallShortcutNeedsUpdate(string directory)
    {
        string path = Path.Combine(directory, UninstallShortcutName);
        InstallFiles.CheckNoLinks(path);
        if (definition.Managed!.InstallUninstallShortcut)
            return !Path.Exists(path);
        return UninstallShortcutBelongsTo(directory, path);
    }

    private void SetUninstallShortcut(string directory, bool enabled)
    {
        string path = Path.Combine(directory, UninstallShortcutName);
        InstallFiles.CheckNoLinks(path);
        if (Path.Exists(path) && !UninstallShortcutBelongsTo(directory, path))
            return;
        if (!enabled)
        {
            if (File.Exists(path))
                File.Delete(path);
            return;
        }
        dynamic shell = CreateCom("WScript.Shell");
        dynamic shortcut = shell.CreateShortcut(path);
        string launcher = Launcher(directory);
        shortcut.TargetPath = launcher;
        shortcut.Arguments = UninstallArguments(directory);
        shortcut.WorkingDirectory = directory;
        shortcut.Description = $"Uninstall {definition.Name}";
        shortcut.IconLocation = $"{launcher},0";
        shortcut.Save();
    }

    private async Task RunElevatedAsync(string[] arguments, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("The installer executable is unavailable."))
        { UseShellExecute = true, Verb = "runas", WorkingDirectory = Environment.SystemDirectory };
        start.ArgumentList.Add(Worker);
        start.ArgumentList.Add(definition.Id);
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        try
        {
            using Process process = Process.Start(start) ?? throw new InvalidOperationException("Windows could not start the setup helper.");
            await process.WaitForExitAsync().ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new IOException($"The Windows setup helper stopped with code {process.ExitCode}. Retry after checking permissions and setup details.");
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("Windows permission was declined. Setup can retry.", error, token);
        }
    }

    private void ValidateRegistration(InstallerRegistration registration)
    {
        if (registration.ProductId != definition.Id || registration.Publisher != definition.Managed?.Publisher ||
            registration.StateDirectory is null || registration.RuntimeDirectory is null || !Path.IsPathFullyQualified(registration.Directory))
            throw new InvalidDataException("This Windows operation belongs to a different installation.");
        InstallFiles.CheckNoLinks(registration.Directory);
    }

    private bool OwnsRegistry(RegistryKey key, InstallerRegistration registration) =>
        key.GetValue("GameInstallerOwner") as string == Identity(definition) && key.GetValue("InstallLocation") is string path && Same(path, registration.Directory);

    private static string Key(InstallerDefinition product) => $@"{UninstallKey}\GameInstaller-{Identity(product)}";

    private static string Identity(InstallerDefinition product) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{product.Managed?.Publisher}|{product.Id}")))[..24];

    private static bool OwnedBy(InstallerDefinition product, LauncherOwner owner) => owner.ProductId == product.Id && owner.Publisher == product.Managed?.Publisher;

    private static LauncherOwner? ReadOwner(string directory)
    {
        string marker = Path.Combine(directory, OwnerFile);
        InstallFiles.CheckNoLinks(marker);
        return File.Exists(marker) ? JsonSerializer.Deserialize<LauncherOwner>(File.ReadAllText(marker)) : null;
    }

    private static string Launcher(string directory) => Path.Combine(directory, LauncherName);

    private static bool Same(string first, string second) => Path.TrimEndingDirectorySeparator(first).Equals(Path.TrimEndingDirectorySeparator(second), StringComparison.OrdinalIgnoreCase);

    private static object CreateCom(string programId) => Activator.CreateInstance(Type.GetTypeFromProgID(programId, throwOnError: true)!)!;
}
