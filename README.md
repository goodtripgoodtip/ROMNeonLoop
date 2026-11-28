# NeonLoop

A free Windows mod for **2064: Read Only Memories** on Steam. Explore with clearer hotspot hints, see which actions you’ve already tried, and read dialogue in a cleaner font. You can also change the look and play with a soundtrack that responds to the scene.

NeonLoop is an unofficial fan mod built with custom mod code. The downloads contain zero original game assets or code. Setup requires your Steam copy of 2064: Read Only Memories and applies the mod locally.

**[Download NeonLoop Setup](https://github.com/goodtripgoodtip/ROMNeonLoop/releases/download/v0.6.11/NeonLoop-Setup.exe)** · [Optional music packs](https://github.com/goodtripgoodtip/ROMNeonLoop/releases/tag/v0.6.11)

[Start playing](#start-playing) · [Gameplay and accessibility](#gameplay-and-accessibility) · [Graphics and window controls](#graphics-and-window-controls) · [Soundtracks](#a-soundtrack-that-follows-the-story) · [Setup help](#setup-help)

![NeonLoop presents the apartment with vivid magenta lighting.](Screenshots/Showcase-NeonLoop.png)

## Start playing

1. Install **2064: Read Only Memories** on Steam and close the game.
2. Open **NeonLoop-Setup.exe** and follow the wizard. When setup is ready, choose **Play Now**, review the preselected gameplay options, and choose **Save and Play**.
3. Press **F10** in the game to open the NeonLoop menu. Press it again to return to the game.

## Gameplay and accessibility

![F8 hotspot hints and action icons show what you can interact with in the apartment.](Screenshots/Showcase-Gameplay.png)

Press **F8** to show or hide hotspot hints. Hover over an object to see its available actions. A hollow diamond means you haven’t tried that action. An amber replay arrow marks an action you’ve tried. A mint check marks an action whose known branches you’ve covered. You can still repeat any available action.

![In-game dialogue and the F10 accessibility and conversation controls.](Screenshots/Showcase-Dialogue.png)

![The F10 Gameplay tab with exploration and puzzle assists.](Screenshots/Showcase-Assists.png)

Review conversation history, track dialogue choices, and get optional help with puzzles. Use F10 to choose which changes you want.

## Graphics and window controls

![The original pixel art beside Midnight Noir in black and white, Magenta Afterglow in pink, and Amber Film in sepia.](Screenshots/Showcase-Looks-Color.png)

![The same room with Arcade Tube scanlines, Electric Bloom, Ink and Paper shading, and Etched Relief.](Screenshots/Showcase-Looks-Style.png)

![The F10 Effects tab shows presets and sliders. Combine filters and save your favorite look.](Screenshots/Showcase-Effects.png)

![NeonLoop in a resizable window and in borderless fullscreen. Press Alt+Enter to switch.](Screenshots/Showcase-Window.png)

<details>
<summary>See all 54 filters, from light to full strength</summary>

These are real game captures. Each row shows one filter by itself at 25% and 100%, with the original image alongside it. The example looks above combine several filters.

![Six edge filters at two strengths.](Screenshots/Showcase-Filters-Edges.png)

![Six detail filters at two strengths.](Screenshots/Showcase-Filters-Detail.png)

![Six lighting filters at two strengths.](Screenshots/Showcase-Filters-Lighting.png)

![Six tone filters at two strengths.](Screenshots/Showcase-Filters-Tone.png)

![Six color filters at two strengths.](Screenshots/Showcase-Filters-Color.png)

![Six film filters at two strengths.](Screenshots/Showcase-Filters-Film.png)

![Six lens filters at two strengths.](Screenshots/Showcase-Filters-Lens.png)

![Six display filters at two strengths.](Screenshots/Showcase-Filters-Display.png)

![Six style filters at two strengths.](Screenshots/Showcase-Filters-Style.png)

</details>

## A soundtrack that follows the story

Choose **Dark Synthwave**, **Cinematic Sci-Fi**, or **Noir Jazz**. Each pack maps replacement cues to the moods of the game’s locations and story beats, so a quiet conversation, a club, and a chase each have their own sound.

- **Gameplay cues change as they play.** Each cue has its own pitch range and effects profile. Pitch can shift slightly as a cue starts and drifts through a loop. Reverb, echo, filtering, and stereo width help it fit the scene. At selected dialogue moments, NeonLoop also adjusts when a cue starts or briefly changes its pitch and space.
- **Optional cutscene remixes carry your chosen score into the videos.** Setup builds the mixes locally from your Steam copy, preserving dialogue and sound effects. It prepares plain, pitch-only, effects-only, and combined versions so your F10 music settings also apply to the converted clips.
- **Choose how much changes.** Switch packs or return to the original soundtrack in **F10 → Music**. Music pitch and effects have separate toggles.

![The F10 Music tab shows the original soundtrack, three optional packs, pitch, and music effects.](Screenshots/Showcase-Music.png)

### Setup help

<details>
<summary>Music pack downloads and troubleshooting</summary>

After you approve a download, setup retries connection problems up to five attempts with seven seconds between tries. If the connection still fails, allow the request if your firewall asks, then select **Retry download**. You can also use a verified local copy.

Easy Install preselects Dark Synthwave. See the [soundtrack overview](#a-soundtrack-that-follows-the-story) and [track-by-track credits](GitSource/Effects/Vendor/Notices/Soundtracks.md). Clear that selection to keep the original music. To add a downloaded music pack later, leave it zipped and choose **Get music packs → Add a downloaded pack** in the launcher.

- [Dark Synthwave](https://github.com/goodtripgoodtip/ROMNeonLoop/releases/download/v0.6.11/neonloop_dark_synthwave.zip) · Karl Casey @ [White Bat Audio](https://whitebataudio.com/)
- [Cinematic Sci-Fi](https://github.com/goodtripgoodtip/ROMNeonLoop/releases/download/v0.6.11/neonloop_cinematic_sci_fi.zip) · [Scott Buckley](https://www.scottbuckley.com.au/library/)
- [Noir Jazz](https://github.com/goodtripgoodtip/ROMNeonLoop/releases/download/v0.6.11/neonloop_noir_jazz.zip) · Kevin MacLeod, [Incompetech music catalog](https://www.incompetech.com/music/royalty-free/music.html)

Cutscene conversion is optional and off by default. A compatible NVIDIA GPU can speed up audio separation with CUDA. If you choose CPU processing, it can take several hours. Once the game and soundtrack are ready, you can play during conversion, skip it, or resume it later.

- If setup can’t find the game, use **Manage → Browse local files** in Steam to find the folder, then choose it in NeonLoop’s **Find game** screen.
- **Manage downloads and tools** in Setup options shows which setup files you can remove to free space. For new installs, those files and the private game copy are in the **Data** folder inside NeonLoop.
- Run **Uninstall NeonLoop** from the install folder or use **Setup options** in the launcher. Your Steam copy and saves stay in place.
- Windows may flag the unsigned installer as unfamiliar. Use the official release link. [SHA-256 checksums](https://github.com/goodtripgoodtip/ROMNeonLoop/releases/download/v0.6.11/SHA256SUMS.txt)

</details>

[Track credits](GitSource/Effects/Vendor/Notices/Soundtracks.md) · [Third-party notices](GitSource/Effects/Vendor/Notices/Components.md) · [Source and build guide](GitSource/BUILD.md) · [Installer source](GitSource/InstallerShared/README.md) · [Audio processor and license](GitSource/Effects/Vendor/Notices/DSP-SOURCE.md)

An unofficial hobby mod by [Good Trip Good Tip](https://github.com/goodtripgoodtip), an ex game dev with 30 years in the industry, with [OpenAI Codex](https://github.com/openai/codex) as an AI co-developer. [OpenAI](https://github.com/openai) · [@GoodTripGoodTip on X](https://x.com/GoodTripGoodTip)

Setup uses [Game Setup Kit](https://github.com/goodtripgoodtip/GameSetupKit) under the [MIT License](GitSource/InstallerShared/LICENSE).
