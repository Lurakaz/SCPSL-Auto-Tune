# SL Auto-Tune (slauto-tune)

<p align="left">
  <a href="https://github.com/Lurakaz/SCPSL-Auto-Tune/releases/latest"><img alt="Download" src="https://img.shields.io/github/v/release/Lurakaz/SCPSL-Auto-Tune?label=download&color=7c3aed&style=for-the-badge"></a>
  <img alt="Platform" src="https://img.shields.io/badge/Windows%2010%2F11-x64-0ea5e9?style=for-the-badge&logo=windows&logoColor=white">
  <img alt="Game" src="https://img.shields.io/badge/SCP%3A%20Secret%20Laboratory-14.2-ef4444?style=for-the-badge">
  <img alt=".NET" src="https://img.shields.io/badge/.NET-self--contained-512bd4?style=for-the-badge&logo=dotnet&logoColor=white">
</p>

**SL Auto-Tune finds the settings that make SCP: Secret Laboratory run fastest on *your* PC.**

The game has a hidden settings file called `boot.config` that controls how it uses your CPU threads. The best
settings are different for every PC, so this tool tests them for you: it starts a short, identical benchmark
match over and over with different settings, measures your FPS each time, and keeps whatever is actually faster.

On the PC it was developed on, this gave **+5% FPS**, and switching to Vulkan gave another **+14–16%**.
Your result will differ, which is the whole point: everything is measured on your own PC.

## How to use it

1. **Download** `slauto-tune-x.x.x-win-x64.zip` from [Releases](https://github.com/Lurakaz/SCPSL-Auto-Tune/releases/latest)
   and unzip it anywhere.
2. **Prepare the game:** close SCP:SL, keep Steam open, and turn **VSync and the FPS limiter off** in the game's settings.
3. **Run** `slauto-tune.exe` and accept the admin prompt.
4. Pick **1 — Quick tune** (about 1.25–2 hours).
5. **Don't touch your PC while it runs.** The game opens and closes by itself many times. If you click away,
   that run is just repeated.

When it's done, the fastest settings are applied automatically. Start the game and play.

> The first time, the tool downloads the free SCP:SL dedicated server from Valve to run the benchmark match on.
> It's stored in `%LOCALAPPDATA%\SLAutoTune\server`.

## The menu

| Option | What it does | Time |
|---|---|---|
| **1** Quick tune | Tunes the graphics API you pick, then checks CPU affinity. **Start here.** | ~1.25–2 h |
| **2** Full tune | Tests Vulkan vs DirectX 12 vs DirectX 11, tunes the winner more thoroughly, then checks CPU affinity | ~2.5–3.5 h |
| **R** Resume | Continues a tune that was stopped (only shown when there is one) | |
| **3** Graphics API test | Just finds which graphics API is fastest on your PC | ~25–40 min |
| **4** CPU affinity test | Tests whether the game runs faster kept off your first CPU core, on a few sets of cores | ~30–60 min |
| **5** Shader warm-up | Removes stutter after a GPU driver or game update | ~8 min |
| **6** Match recording | Measures your FPS in a real match on any server | |
| **7** Detect my PC | Shows your hardware and current game settings | seconds |
| **8** Reports | Results of every tune and test you've run | |
| **9** What gets tested | Explains each setting the tool changes | |
| **10** Restore original files | **Undoes everything** the tool changed | seconds |
| **11** Build name | Puts your name in colour on the game's debug info panel | |
| **12** Game crashes | What Windows recorded each time SCP:SL crashed: when, and in which file (a GPU driver, the game, ...) | seconds |

Press **0** on any screen to go back. **Ctrl+C** stops a running task safely; your files are put back.

## Is it safe?

- It only changes a few lines in `boot.config` and the graphics API setting. Nothing else is touched:
  no other game files, no DLLs, no injection, and nothing is ever added to the game's data folder.
- Your original files are backed up before anything changes. **Option 10 puts them back exactly**,
  or use Steam → SCP:SL → Properties → Installed Files → *Verify integrity of game files*.
- If the tool crashes or is closed mid-run, it restores your files the next time it starts.
- It always asks before changing anything you'd see in game, and before anything that affects Windows security.

## Tips and problems

| Problem | Fix |
|---|---|
| "frame rate is pinned" | Turn off VSync and any FPS limit, in the game, in the NVIDIA/AMD control panel and in RivaTuner. |
| Runs keep failing because of focus | Don't click other windows. Turn off notifications and overlays during the tune. |
| The game crashes during runs | Close programs that hook into games (OBS game capture, Discord overlay, RivaTuner, ReShade). The tool names them, and the report says where each crash happened (option **12** lists older crashes too). |
| Runs fail before the benchmark starts ("did not join", "closed while loading the map") | Usually Steam, SCP:SL's login servers or the PC, not the setting. The tool waits and tries again without holding it against the setting, and only drops a setting if the game starts fine without it. The report says where the game stopped and its exit code. |
| "no frames captured" on Vulkan (NVIDIA) | NVIDIA Control Panel → Manage 3D settings → *Vulkan/OpenGL present method* → *Prefer layered on DXGI swapchain*. |
| Vulkan stutters at first | Run option **5** (shader warm-up). |
| DirectX 12 won | It can win benchmarks but feel worse in real matches. Play a few rounds before keeping it. |
| The game won't start after adding the CPU affinity launch option | Clear it: Steam → SCP:SL → Properties → General → *Launch Options*. Clear it too before you change the CPU or turn SMT/Hyper-Threading on or off. |
| "Waiting for the PC to settle" or runs "not counted" | Another program is using the CPU. Close browsers, launchers and downloads during the tune. |
| A tune was interrupted | Option **R** continues it. After a game, driver or SL Auto-Tune update you may need to start a new one (the tool tells you). |
| Weird characters on screen | Use the Consolas or Cascadia font, or run with `--ascii`. |

## Command line

Everything in the menu also works from an admin terminal:

```
slauto-tune tune --quick        quick tune (add --api vulkan, dx11 or dx12 to skip the question)
slauto-tune tune --full         full tune
slauto-tune tune --resume       continue a stopped tune
slauto-tune apitest             graphics API test
slauto-tune affinity            CPU affinity test (or name the CPUs: slauto-tune affinity 2-15 4-15)
slauto-tune record              match recording
slauto-tune crashes             the game's recent crashes and where they happened
slauto-tune restore             undo everything
slauto-tune params --all        every boot.config setting and what the tool does with it
```

## How it works (short version)

Each benchmark run is a 60-second scripted fight in a fixed map with bots, grenades and effects, so every run is
the same. To compare two settings, the tool alternates them (A, B, A, B, A) and only accepts a change if it wins
clearly in every round. If your PC's results vary a lot, it automatically demands a bigger difference before it
believes a win; if they vary very little, smaller differences count. So random noise doesn't get picked as "faster".

Because the scene is identical every time, the frame rate rises and falls the same way second by second in every
run. A run where it suddenly drops (another program, a virus scan or Windows' crash reporting took the CPU) is not
counted and is measured again, and before each run the tool waits until other programs leave the CPU alone.

It tunes job worker threads, the threading mode, graphics job sync, background workers, spin-wait time, job
batching and (on DirectX 11) the flip model. At the end it checks the result against the game's default settings,
and only applies it if it's actually better.

Then, just for information, it checks whether the game runs faster kept off your first CPU core, which Windows uses
most for its own work and for device interrupts: on the rest of one CCD on Ryzens with two, on the rest of the P-cores
on Intel CPUs with E-cores, and on every other core on CPUs with 6 or more cores. `boot.config` can't do that, so if it's
faster the result gives you a Steam launch option that does it. The **CPU affinity test** (option 4) measures several
such sets of cores with more rounds. In the benchmark nothing else runs; in real play Discord, a browser or voice chat
want CPU time too, so match recordings (option 6) with and without the launch option tell you more about your PC (each
recording notes which CPUs the game ran on).

## Building from source

Needs the .NET 10 SDK. On Windows run `build.cmd`; on Linux, `build.sh`. The finished `slauto-tune.exe` ends up in
`artifacts\publish\`. The tests run with `dotnet run --project tests\SLAutoTune.Tests -c Release`.

## Credits

Lunar · sudarik007
