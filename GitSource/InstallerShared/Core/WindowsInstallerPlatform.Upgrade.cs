using System.Text.Json;
using Microsoft.Win32;

namespace GameInstaller;

public sealed partial class WindowsInstallerPlatform
{
    private const string UpgradeBackupPrefix = ".launcher-upgrade-";
    private const string UpgradeBackupReceipt = "backup.json";
    private static readonly string[] RegistrationValues =
    ["GameInstallerOwner", "InstallLocation", "DisplayName", "DisplayVersion", "Publisher", "DisplayIcon", "UninstallString", "NoModify", "NoRepair"];

    private sealed record RegistrationValue(string Name, object? Value, RegistryValueKind Kind);
    private sealed record ShortcutBackup(string Path, byte[]? Contents);
    private sealed record LauncherBackup(string ProductId, string Publisher, string? LauncherHash, string? OwnerHash,
        bool RestoreUninstallShortcut, string? UninstallShortcutHash);

    public async Task RegisterUpgradeAsync(InstallerRegistration registration, Func<CancellationToken, Task> publish,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(publish);
        ValidateRegistration(registration);
        RegistrationValue[]? registry = ReadRegistrationBackup(registration);
        ShortcutBackup[] shortcuts = [.. new[]
        {
            ReadShortcutBackup(registration, Environment.SpecialFolder.DesktopDirectory, registration.Shortcuts.Desktop),
            ReadShortcutBackup(registration, Environment.SpecialFolder.Programs, registration.Shortcuts.StartMenu)
        }.OfType<ShortcutBackup>()];
        bool protectedLocation = !Same(registration.Directory, registration.StateDirectory!);
        Guid id = Guid.NewGuid();
        string backup = UpgradeBackupPath(registration.Directory, id);
        bool launcherReadyToRestore = false;
        bool windowsChanged = false;
        bool restoredOrPublished = false;
        try
        {
            if (protectedLocation)
            {
                await RunElevatedAsync(["deploy-upgrade", id.ToString("N")], cancellationToken).ConfigureAwait(false);
                launcherReadyToRestore = true;
            }
            else
            {
                await CaptureLauncherAsync(registration.Directory, backup, cancellationToken).ConfigureAwait(false);
                launcherReadyToRestore = true;
                await DeployLauncherAsync(registration.Directory, launcherExecutable, package, cancellationToken).ConfigureAwait(false);
            }
            windowsChanged = true;
            WriteRegistration(registration);
            await publish(cancellationToken).ConfigureAwait(false);
            restoredOrPublished = true;
        }
        catch (Exception error)
        {
            List<Exception> failures = [error];
            if (windowsChanged)
            {
                try { RestoreRegistration(registration, registry); }
                catch (Exception restore) { failures.Add(restore); }
                foreach (ShortcutBackup shortcut in shortcuts)
                {
                    try { await RestoreShortcutAsync(registration, shortcut).ConfigureAwait(false); }
                    catch (Exception restore) { failures.Add(restore); }
                }
            }
            if (launcherReadyToRestore)
            {
                try
                {
                    if (protectedLocation)
                        await RunElevatedAsync(["rollback-upgrade", id.ToString("N")], CancellationToken.None).ConfigureAwait(false);
                    else
                        await RestoreLauncherAsync(registration.Directory, backup).ConfigureAwait(false);
                }
                catch (Exception restore) { failures.Add(restore); }
            }
            if (failures.Count > 1)
                throw new AggregateException($"Windows setup could not completely roll back. The launcher backup is at {backup}.", failures);
            restoredOrPublished = true;
            throw;
        }
        finally
        {
            if (!protectedLocation && (restoredOrPublished || !launcherReadyToRestore))
                DeleteLauncherBackup(backup);
        }
    }

    private async Task RunProtectedUpgradeAsync(string directory, Guid id, bool rollback, CancellationToken token)
    {
        string backup = UpgradeBackupPath(directory, id);
        if (rollback)
        {
            await RestoreLauncherAsync(directory, backup).ConfigureAwait(false);
            DeleteLauncherBackup(backup);
            return;
        }

        await CaptureLauncherAsync(directory, backup, token).ConfigureAwait(false);
        try
        {
            string executable = Environment.ProcessPath ?? throw new InvalidOperationException("The setup executable is unavailable.");
            await DeployLauncherAsync(directory, null, InstallerPackage.Open(executable), token).ConfigureAwait(false);
        }
        catch
        {
            await RestoreLauncherAsync(directory, backup).ConfigureAwait(false);
            DeleteLauncherBackup(backup);
            throw;
        }
    }

    private RegistrationValue[]? ReadRegistrationBackup(InstallerRegistration registration)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(Key(definition));
        if (key is null)
            return null;
        if (!OwnsRegistry(key, registration))
            throw new IOException("This product already has a Windows entry for a different install location.");
        return RegistrationValues.Where(name => key.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase))
            .Select(name => new RegistrationValue(name, key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames), key.GetValueKind(name)))
            .ToArray();
    }

    private void RestoreRegistration(InstallerRegistration registration, RegistrationValue[]? previous)
    {
        string path = Key(definition);
        using RegistryKey? current = Registry.CurrentUser.OpenSubKey(path, writable: true);
        if (current is not null && current.GetValue("GameInstallerOwner") is { } owner && !Equals(owner, Identity(definition)))
            throw new IOException("The Windows Apps entry now belongs to another product.");
        if (current?.GetValue("InstallLocation") is string location && !Same(location, registration.Directory))
            throw new IOException("The Windows Apps entry now belongs to another folder.");
        if (previous is null)
        {
            if (current is null)
                return;
            foreach (string name in RegistrationValues)
                current.DeleteValue(name, throwOnMissingValue: false);
            if (current.ValueCount == 0 && current.SubKeyCount == 0)
                Registry.CurrentUser.DeleteSubKey(path, throwOnMissingSubKey: false);
            return;
        }

        using RegistryKey key = Registry.CurrentUser.CreateSubKey(path);
        foreach (string name in RegistrationValues)
            key.DeleteValue(name, throwOnMissingValue: false);
        foreach (RegistrationValue value in previous)
            key.SetValue(value.Name, value.Value!, value.Kind);
    }

    private static ShortcutBackup? ReadShortcutBackup(InstallerRegistration registration, Environment.SpecialFolder folder, bool enabled)
    {
        string path = ShortcutPath(registration, folder);
        InstallFiles.CheckNoLinks(path);
        if (!File.Exists(path))
            return new ShortcutBackup(path, null);
        if (!ShortcutBelongsTo(path, registration))
        {
            if (enabled)
                throw new IOException($"Another shortcut already uses {Path.GetFileName(path)}.");
            return null;
        }
        return new ShortcutBackup(path, File.ReadAllBytes(path));
    }

    private static bool ShortcutBelongsTo(string path, InstallerRegistration registration)
    {
        dynamic shell = CreateCom("WScript.Shell");
        return OwnsShortcut(shell.CreateShortcut(path), registration);
    }

    private static async Task RestoreShortcutAsync(InstallerRegistration registration, ShortcutBackup shortcut)
    {
        InstallFiles.CheckNoLinks(shortcut.Path);
        if (File.Exists(shortcut.Path) && !ShortcutBelongsTo(shortcut.Path, registration))
            throw new IOException($"A different shortcut now uses {Path.GetFileName(shortcut.Path)}.");
        if (shortcut.Contents is null)
        {
            File.Delete(shortcut.Path);
            return;
        }
        string staged = shortcut.Path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(staged, shortcut.Contents).ConfigureAwait(false);
            File.Move(staged, shortcut.Path, overwrite: true);
        }
        finally { InstallFiles.TryDeleteFile(staged); }
    }

    private async Task CaptureLauncherAsync(string directory, string backup, CancellationToken token)
    {
        InstallFiles.CheckNoLinks(backup);
        if (Path.Exists(backup))
            throw new IOException("A launcher backup already exists for this upgrade.");
        string launcher = Launcher(directory);
        string marker = Path.Combine(directory, OwnerFile);
        LauncherOwner? owner = ReadOwner(directory);
        if (owner is not null && !OwnedBy(definition, owner) || File.Exists(launcher) && owner is null)
            throw new IOException("The install folder contains a launcher from another product.");
        string? launcherHash = File.Exists(launcher) ? await InstallFiles.HashAsync(launcher, token).ConfigureAwait(false) : null;
        if (launcherHash is not null && !launcherHash.Equals(owner!.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The installed launcher has changed. Keep it and use a fresh install location or restore the original launcher first.");
        Directory.CreateDirectory(backup);
        try
        {
            if (launcherHash is not null)
            {
                await InstallFiles.CopyFileAsync(launcher, Launcher(backup), token).ConfigureAwait(false);
                if (!await MatchesBackupFileAsync(Launcher(backup), launcherHash, token).ConfigureAwait(false))
                    throw new IOException("The launcher changed while setup was saving a backup.");
            }
            string? ownerHash = null;
            if (File.Exists(marker))
            {
                string copied = Path.Combine(backup, OwnerFile);
                await InstallFiles.CopyFileAsync(marker, copied, token).ConfigureAwait(false);
                ownerHash = await InstallFiles.HashAsync(copied, token).ConfigureAwait(false);
            }
            string uninstall = Path.Combine(directory, UninstallShortcutName);
            InstallFiles.CheckNoLinks(uninstall);
            bool restoreUninstall = !Path.Exists(uninstall) || UninstallShortcutBelongsTo(directory, uninstall);
            string? uninstallHash = null;
            if (restoreUninstall && File.Exists(uninstall))
            {
                string copied = Path.Combine(backup, UninstallShortcutName);
                await InstallFiles.CopyFileAsync(uninstall, copied, token).ConfigureAwait(false);
                uninstallHash = await InstallFiles.HashAsync(copied, token).ConfigureAwait(false);
            }
            await File.WriteAllTextAsync(Path.Combine(backup, UpgradeBackupReceipt), JsonSerializer.Serialize(
                new LauncherBackup(definition.Id, definition.Managed!.Publisher, launcherHash, ownerHash, restoreUninstall, uninstallHash)), token)
                .ConfigureAwait(false);
        }
        catch
        {
            DeleteLauncherBackup(backup);
            throw;
        }
    }

    private async Task RestoreLauncherAsync(string directory, string backup)
    {
        LauncherBackup receipt = ReadLauncherBackup(backup) ?? throw new InvalidDataException("The launcher backup could not be verified.");
        LauncherOwner? owner = ReadOwner(directory);
        if (owner is not null && !OwnedBy(definition, owner))
            throw new IOException("The current launcher belongs to another product.");
        await RestoreLauncherFileAsync(Launcher(backup), Launcher(directory), receipt.LauncherHash).ConfigureAwait(false);
        await RestoreLauncherFileAsync(Path.Combine(backup, OwnerFile), Path.Combine(directory, OwnerFile), receipt.OwnerHash).ConfigureAwait(false);
        if (receipt.RestoreUninstallShortcut)
        {
            string shortcut = Path.Combine(directory, UninstallShortcutName);
            InstallFiles.CheckNoLinks(shortcut);
            if (Path.Exists(shortcut) && !UninstallShortcutBelongsTo(directory, shortcut))
                throw new IOException("The in-folder uninstall shortcut now belongs to another product.");
            await RestoreLauncherFileAsync(Path.Combine(backup, UninstallShortcutName), shortcut, receipt.UninstallShortcutHash).ConfigureAwait(false);
        }
    }

    private static async Task RestoreLauncherFileAsync(string source, string target, string? hash)
    {
        InstallFiles.CheckNoLinks(target);
        if (hash is null)
        {
            File.Delete(target);
            return;
        }
        if (!hash.Equals(await InstallFiles.HashAsync(source, CancellationToken.None).ConfigureAwait(false), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A launcher backup file did not match its recorded checksum.");
        if (!File.Exists(target) || !hash.Equals(await InstallFiles.HashAsync(target, CancellationToken.None).ConfigureAwait(false), StringComparison.OrdinalIgnoreCase))
            await InstallFiles.CopyFileAsync(source, target, CancellationToken.None).ConfigureAwait(false);
    }

    private LauncherBackup? ReadLauncherBackup(string backup)
    {
        string path = Path.Combine(backup, UpgradeBackupReceipt);
        InstallFiles.CheckNoLinks(path);
        if (!File.Exists(path))
            return null;
        LauncherBackup? receipt;
        try { receipt = JsonSerializer.Deserialize<LauncherBackup>(File.ReadAllText(path)); }
        catch (JsonException) { return null; }
        return receipt is not null && receipt.ProductId == definition.Id && receipt.Publisher == definition.Managed?.Publisher &&
            (receipt.LauncherHash is null || InstallFiles.IsHash(receipt.LauncherHash)) && (receipt.OwnerHash is null || InstallFiles.IsHash(receipt.OwnerHash)) &&
            (receipt.UninstallShortcutHash is null || receipt.RestoreUninstallShortcut && InstallFiles.IsHash(receipt.UninstallShortcutHash)) ? receipt : null;
    }

    private static string UpgradeBackupPath(string directory, Guid id) => InstallFiles.Under(directory, UpgradeBackupPrefix + id.ToString("N"));

    private async Task RemoveOwnedLauncherBackupsAsync(string directory, CancellationToken token)
    {
        foreach (string backup in Directory.EnumerateDirectories(directory, UpgradeBackupPrefix + "*").ToArray())
        {
            token.ThrowIfCancellationRequested();
            string name = Path.GetFileName(backup);
            if (!name.StartsWith(UpgradeBackupPrefix, StringComparison.Ordinal) ||
                !Guid.TryParseExact(name[UpgradeBackupPrefix.Length..], "N", out _) ||
                (File.GetAttributes(backup) & FileAttributes.ReparsePoint) != 0 || ReadLauncherBackup(backup) is not { } receipt)
                continue;
            if (await MatchesBackupFileAsync(Launcher(backup), receipt.LauncherHash, token).ConfigureAwait(false) &&
                await MatchesBackupFileAsync(Path.Combine(backup, OwnerFile), receipt.OwnerHash, token).ConfigureAwait(false) &&
                await MatchesBackupFileAsync(Path.Combine(backup, UninstallShortcutName), receipt.UninstallShortcutHash, token).ConfigureAwait(false))
                DeleteLauncherBackup(backup);
        }
    }

    private static async Task<bool> MatchesBackupFileAsync(string path, string? hash, CancellationToken token)
    {
        InstallFiles.CheckNoLinks(path);
        return hash is null ? !Path.Exists(path) : File.Exists(path) &&
            hash.Equals(await InstallFiles.HashAsync(path, token).ConfigureAwait(false), StringComparison.OrdinalIgnoreCase);
    }

    private static void DeleteLauncherBackup(string backup)
    {
        if (!Directory.Exists(backup))
            return;
        foreach (string name in new[] { LauncherName, OwnerFile, UninstallShortcutName, UpgradeBackupReceipt })
        {
            string path = InstallFiles.Under(backup, name);
            InstallFiles.CheckNoLinks(path);
            InstallFiles.TryDeleteFile(path);
        }
        try
        {
            if (!Directory.EnumerateFileSystemEntries(backup).Any())
                Directory.Delete(backup);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
