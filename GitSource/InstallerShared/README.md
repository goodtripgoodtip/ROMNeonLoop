# Installer source

[Player guide](https://github.com/goodtripgoodtip/ROMNeonLoop) · [Setup help](https://github.com/goodtripgoodtip/ROMNeonLoop#setup-help) · [Build guide](../BUILD.md) · [Packaging](../BUILD.md#package-the-windows-installer) · [Component notices](../Effects/Vendor/Notices/Components.md)

If you want to play, [download the Windows installer](https://github.com/goodtripgoodtip/ROMNeonLoop#start-playing).

<details>
<summary>How to update the shared installer code</summary>

NeonLoop compiles a local Game Setup Kit snapshot based on 0.8.2. The launcher uses the shared Steam discovery, verified downloads, current-action ETA, diagnostic redaction, and common setup controls. NeonLoop owns its [wizard](../Effects/InstallWizard.cs), [game preparation](../Effects/InstallSession.cs), package format, and installed-file records. See the [installer packaging script](../Package-Setup.ps1).

The published [0.8.2 source archive](https://github.com/goodtripgoodtip/GameSetupKit/releases/download/v0.8.2/GameSetupKit-Source-v0.8.2.zip) has SHA-256 `b4b6376baa0099bd09b768b7031ba78011e1785d66653f7134a8416aacd664de`. Compare future updates with this vendored tree and merge changes file by file.

- `AssetStore.cs` retains NeonLoop’s retry for incomplete HTTP responses. `InstallFiles.cs` can skip the data directory while enumerating files for an upgrade.
- `InstallerChoices.cs`, `InstallerPathPicker.cs`, `InstallerText.cs`, and `InstallerWindow.cs` retain wrapped choices, bold path labels, nested text wrapping, and work-area sizing.
- NeonLoop owns its upgrade, resume, uninstall, and Play Now flows.

Keep the [kit’s MIT license](LICENSE) with the source and the installer. Keep NeonLoop’s [hobby terms](HOBBY-TERMS.txt) embedded as `GameInstaller.HobbyTerms.txt`. Those product terms also name the [GPL-covered DSP](../Effects/Vendor/Notices/DSP-SOURCE.md) and preserve the [separate music licenses](../Effects/Vendor/Notices/Soundtracks.md).

</details>
