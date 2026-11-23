# chaos audio distortions

the chaos engine audio distortion dialog offers eighteen selectable effects. current support is the us and jp n64 audio engine. other regions produce an explicit compilation error. the alien family requires the original ido interpreter instruction patterns. the existing ten ids and preset selections remain stable; the eight additions use ids 10 through 17.

1. alien sounds: the actual instruction-byte corruption from `A031C1AF DDDD`, relocated into the rebuilt interpreter.
2. robot pitch steps: coarse frequency quantization.
3. broken radio: amplitude steps and brief dropouts.
4. pulsing tremolo: amplitude modulation.
5. vibrato overload: triangular frequency modulation.
6. stereo scrambler: seeded stereo positions.
7. long notes: reduces the gate silent tail to one quarter.
8. cavern reverb: increases the send into the current room reverb.
9. submerged audio: lowers pitch and volume.
10. octave roulette: seeded octave assignment per voice slot.
11. alien note fold: replaces decoded-note subtraction with a mask into 32 note values.
12. alien gate leak: reads the portamento target byte as note gate length.
13. alien velocity crosswire: multiplies velocity by the command register instead of squaring velocity.
14. alien rhythm key: reads note delay as layer transposition, tying pitches to rhythm.
15. alien instrument key: reads the instrument selector as channel transposition.
16. alien portamento crosswire: takes the low six command-register bits as the portamento target pitch.
17. alien sample collapse: forces the low sample threshold to zero, redirecting low notes to the normal sample.
18. alien gate squared: squares the gate byte instead of multiplying it by note delay.

the eight additions mutate actual instructions in `seq_channel_layer_process_script`, using the same relocation and cache-maintenance mechanism as alien sounds. these are new custom effects, not claimed reproductions of published gameshark codes. they alter decoded note state rather than applying a generic distortion filter to mixed audio. their audible character depends on the sequence: portamento needs slides, sample collapse needs instruments with low samples, and velocity crosswire targets explicit note velocities. combinations intentionally compound their effects.

the instruction matcher validates the expected number of occurrences for each selected variant (2, 1, 1, 3, 3, 2, 2, 1 respectively) before writing anything. it accepts already-patched instructions and rejects missing, extra, or overlapping sites without partial writes. it preserves branch destinations, script pointers, and store addresses. the portamento crosswire masks its result into 0 through 63; sample collapse retains the existing normal sample rather than selecting a possibly absent low sample.

the verified retail us base rom has sha-1 `9bef1128717f958171a4afac3ed78ee2bb4e86ce`. its main segment maps rom `0x1000` to ram `0x80246000`. the cheat therefore writes rom-equivalent offset `0xD71AF`, the final byte of the instruction at `0x8031C1AC`, inside `seq_channel_layer_process_script`. the original word is `0x00802825`, copying the command from register a0 to a1. the [mupen64plus cheat implementation](https://github.com/mupen64plus/mupen64plus-core/blob/master/src/main/cheat.c) treats the a0 code type as an eight-bit write, so `DDDD` writes `DD` and changes that word to `0x008028DD`. the corrupted instruction no longer performs the command copy. this register corruption affects script dispatch and note decoding, rather than adding pitch modulation.

the new implementation locates that instruction using its surrounding command-decoder instructions, then writes the exact corrupted word during audio initialization. it writes back the data cache and invalidates the instruction cache. it accepts a previously applied patch, rejects ambiguous matches, and never writes the old absolute retail address into a rebuilt rom. `gChaosAlienPatchStatus` is 1 after successful installation and -1 if the compiled interpreter has no supported signature. unsupported signatures log a diagnostic and leave the interpreter unchanged. the old seeded pitch approximation and its active-note helper call are removed when upgrading an existing patch. the alien-only mode has no added dsp modulation and does not depend on the chaos seed.

the other mix effects operate on local note mixing inputs after the normal envelope and pitch calculations, using the chaos seed for variation. long notes separately changes the gate threshold. old presets migrate their working patch zero to long notes, while newly saved presets use version two. native regression checks compare the actual retail byte and relocated us/jp ido instruction, both alone and combined with all other effects. they exercise all 256 combinations of the eight additions against real compiled interpreter words, distinct changes, repeat application, signature rejection, cache-maintenance calls, upgrades, and the absence of alien dsp modulation. this is source and offline validation, without emulator listening validation.

validation:

```powershell
dotnet run --project .\Tests\ModuleBoundaries\ModuleBoundaries.csproj -c Release -- --audio-distortions '\\wsl.localhost\Ubuntu-20.04\root\sm64' '.tools-validation\audio-distortions-exact'
wsl -d Ubuntu-20.04 -- python3 '/mnt/c/Users/Intel/Downloads/SM64DecompLevelViewer-main/SM64DecompLevelViewer-main/Tests/ModuleBoundaries/AudioDistortionNativeChecks.py' '/mnt/c/Users/Intel/Downloads/SM64DecompLevelViewer-main/SM64DecompLevelViewer-main/.tools-validation/audio-distortions-exact'
dotnet run --project .\Tests\AudioPlayback\AudioPlayback.csproj -c Release
dotnet run --project .\Tests\AudioPlayback\AudioPlayback.csproj -c Release -- '\\wsl.localhost\Ubuntu-20.04\root\sm64'
dotnet build .\Randm64.csproj -c Release
```
