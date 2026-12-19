# NeonLoop audio processor source

[Player guide](https://github.com/goodtripgoodtip/ROMNeonLoop) · [Build guide](https://github.com/goodtripgoodtip/ROMNeonLoop/blob/main/GitSource/BUILD.md) · [Component notices](https://github.com/goodtripgoodtip/ROMNeonLoop/blob/main/GitSource/Effects/Vendor/Notices/Components.md) · [Soundtrack credits](https://github.com/goodtripgoodtip/ROMNeonLoop/blob/main/GitSource/Effects/Vendor/Notices/Soundtracks.md)

`RomScoreDSP.dll` contains Rubber Band 4.0.0 and is distributed under the GNU General Public License, version 2 or later. Its complete corresponding source is in **DSP Source** beside this notice in the installed package. On GitHub, see the [DSP wrapper](https://github.com/goodtripgoodtip/ROMNeonLoop/blob/main/GitSource/Effects/Music/ScoreDsp.cpp), [MP3 decoder wrapper](https://github.com/goodtripgoodtip/ROMNeonLoop/blob/main/GitSource/Effects/Music/Mp3Score.cpp), and [Rubber Band source](https://github.com/goodtripgoodtip/ROMNeonLoop/tree/main/GitSource/Effects/Vendor/rubberband-4.0.0). Copyright and upstream notices are retained. The installation terms place no additional restrictions on use and redistribution under that license.

NeonLoop modifies `src/finer/R3LiveShifter.cpp` in Rubber Band 4.0.0 (2026-12-19). When lowering pitch, the output resampler can need one more frame as its phase changes. The shifter keeps that frame available and carries unused audio into the next block.

To rebuild just this DLL, open an x64 Native Tools Command Prompt for Visual Studio, change to the `DSP Source` folder, and run:

```bat
cl /nologo /std:c++17 /EHsc /LD /MT /O2 /DNOMINMAX /IEffects\Vendor\rubberband-4.0.0 /IEffects\Vendor\minimp3 Effects\Music\ScoreDsp.cpp Effects\Music\Mp3Score.cpp Effects\Vendor\rubberband-4.0.0\single\RubberBandSingle.cpp /link /OUT:RomScoreDSP.dll
```

The copy of the GPL is at `DSP Source/Effects/Vendor/rubberband-4.0.0/COPYING`. NeonLoop’s original DSP wrapper retains its MIT grant in `LICENSE`. [Rubber Band licensing](https://breakfastquay.com/rubberband/license.html)
