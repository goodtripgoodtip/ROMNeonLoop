# Build NeonLoop

If you just want to play, use the [Windows installer](https://github.com/goodtripgoodtip/ROMNeonLoop#start-playing).

You need 64-bit Windows, the .NET 10 SDK, PowerShell, and Visual Studio with **Desktop development with C++** and a Windows SDK. A full build also needs the Steam Windows version of **2064: Read Only Memories** (build 23592892). The launcher publishes as a self-contained Windows x64 app. The in-game assemblies still use their original compiler and game references.

Extract the source ZIP, open PowerShell 7 in the GitSource folder and run the following command. Change the path if your Steam library is on another drive.

~~~powershell
.\Build.ps1 -SteamGame 'C:\Program Files (x86)\Steam\steamapps\common\Read Only Memories'
~~~

Run **out/Play with Effects.exe**. The launcher copies the Steam game privately and applies its assembly patch with the bundled .NET runtime. Easy Install preselects Dark Synthwave. After installation, the Gameplay options page applies the recommended settings to a fresh install. Returning players keep their existing settings.

To update an older managed installation, select its folder in setup and choose **Upgrade in place**. Setup refreshes NeonLoop and the private game patch. Installed soundtracks and player settings carry forward. For a rebuild with the same public version, increment the fourth component of both AssemblyVersion and FileVersion in NeonLoop.Launcher.csproj. Setup compares that revision with the installed launcher to offer the upgrade once.

For Steam build 23592892, [PrivateGameServices](Effects/PrivateGameServices.cs) disables Unity Connect, analytics initialization, core stats and ads initialization, and removes the analytics registration callback from the private copy. [SteamNetworkingStartup](Effects/SteamNetworkingStartup.cs) skips creation of the SteamNetworkingSockets and SteamNetworkingMessages interfaces in the copied Steamworks.NET wrapper. The game does not use either interface. Steam initialization, ownership checks, language selection, callbacks and achievements remain in place.

Setup verifies the original and patched hashes for all three files. Before supporting another Steam build, check UnityConnectSettings, the startup manifest and the game's Steamworks references again. Verify the private copy can load the Steam language and check both UDP and TCP through startup and at least five minutes of play. A blocked UDP request can occur without a DNS lookup or a TCP connection.

The bundled [ReShade 6.8.0](https://github.com/crosire/reshade/tree/18deaa52de0c425a78b329e9cb3c497281cd00ec) runtime omits the background version request. To rebuild, use that revision with its submodules, replace the NDEBUG conditional in source/runtime_update_check.cpp with #if 0, then build ReShade in Release x64 with the bundled Khronos specifications. Verify that ReShade64.dll has no InternetOpenUrlW import or GitHub tags URL before replacing Effects/Runtime/dxgi.dll and refreshing its PackagePayload.tsv hash.

The build includes the launcher, effects add-on, shaders, audio processor, and score patcher.

For a manual output path, pass **-Output** pointing to a new folder. The build never needs a copy of the original mod's dist folder.

For a launcher-only refresh, run `.\Build.ps1 -LauncherOnly -Output '<new folder>'`. It produces the launcher, release terms, and runtime notices. Overlay those files on the matching NeonLoop release. When pointed at an existing clean payload, this command also refreshes its soundtrack download links. If the runtime is already cached, pass `-NuGetConfig .\NuGet.Offline.Config` to build without contacting package sources. Use `-LauncherRuntimeVersion` if you need to select a specific cached runtime version.

The launcher compiles the vendored [Game Setup Kit 0.8.2 source](InstallerShared/README.md) directly. A separate kit installation is unnecessary.

The soundtrack provenance records the original cue-generation order, source URLs, local input checksums, and cue credits. [Soundtrack rebuild reference](Provenance/README.md)

For approved network downloads, [AssetStore](InstallerShared/Core/AssetStore.cs) allows up to five attempts for transient failures, with a seven-second delay between attempts. [DownloadPrompt](InstallerShared/WinForms/DownloadPrompt.cs) offers another batch through Retry download or lets the user select a verified local file. Local-only mode does not send download requests.

## Package the Windows installer

Build to a clean folder that has never been used to play NeonLoop. On PowerShell 7, run:

```powershell
.\Package-Setup.ps1 -Build .\out -Output .\NeonLoop-Setup.exe -Version v0.6.0106
```

The standard EXE contains the base mod and DSP source. Add cleared soundtrack ZIPs as separate release assets. Each ZIP contains `Effects/bin/MusicPack/<key>/CueCredits.tsv` and one MP3 per cue under `Cues/`. Update `Effects/Music/ReleaseAssets.json` with the release URL, ZIP byte size, total expanded file size, and SHA-256 before building. The launcher uses this list for verified downloads and imports.

Build in a fresh folder and package only the files in [PackagePayload.tsv](PackagePayload.tsv). Update dependency pins from the reviewed upstream files when upgrading them. The installer generates the patched assembly locally from the supported Steam installation. Keep generated files and gameplay captures outside the installer and source archives.

For the separate offline installer, put the three soundtrack ZIPs in a staging folder. Run the same packaging command with `-Output .\NeonLoop-Setup-Offline.exe -OfflineAssets '<staging folder>'`. Packaging validates the byte sizes and checksums. Setup extracts only the selected packs.
