# SCPSL Auto-Tune

<p align="left">
  <a href="https://github.com/Lurakaz/SCPSL-Auto-Tune/releases/latest"><img alt="Download" src="https://img.shields.io/github/v/release/Lurakaz/SCPSL-Auto-Tune?label=download&color=7c3aed&style=for-the-badge"></a>
  <img alt="Platform" src="https://img.shields.io/badge/Windows%2010%2F11-x64-0ea5e9?style=for-the-badge&logo=windows&logoColor=white">
  <img alt="Game" src="https://img.shields.io/badge/SCP%3A%20Secret%20Laboratory-14.2-ef4444?style=for-the-badge">
  <img alt=".NET" src="https://img.shields.io/badge/.NET-self--contained-512bd4?style=for-the-badge&logo=dotnet&logoColor=white">
</p>

**SCPSL Auto-Tune finds the settings that make SCP: Secret Laboratory run fastest on *your* PC.**

The game has a hidden settings file called `boot.config` that controls how it uses your CPU threads. The best
settings are different for every PC, so this tool tests them for you: it starts a short, identical benchmark
match over and over with different settings, measures your FPS each time, and keeps whatever is actually faster.

On the PC it was developed on, this gave **+5% FPS**, and switching to Vulkan gave another **+14–16%**. In 11 of the 15
finished tunes users sent in, the tuned settings beat the game's defaults by **2–10% FPS**; in the other four nothing
beat the defaults, and then the tool keeps them. Settings of your own (an earlier tune, a guide's) are only replaced
when the result is clearly faster than them too. Your result will differ, which is the whole point: everything is
measured on your own PC.

## How to use it

1. **Download** `scpsl-auto-tune-x.x.x-win-x64.zip` from [Releases](https://github.com/Lurakaz/SCPSL-Auto-Tune/releases/latest)
   and unzip it anywhere.
2. **Prepare the game:** close SCP:SL, keep Steam open, and turn **VSync and the FPS limiter off** in the game's settings.
3. **Run** `scpsl-auto-tune.exe` and accept the admin prompt.
4. Pick **1 — Quick tune** (about an hour: 45–105 minutes).
5. **Don't touch your PC while it runs.** The game opens and closes by itself many times. If you use the PC anyway,
   that run is measured again once you leave it alone; it never counts against a setting.

When it's done, the fastest settings are applied automatically, and it offers **Game priority** (high priority, and
the CPU cores that measured faster, each time the game starts) and **Keep boot.config** (your tuned settings set again
after every game update). Start the game and play.

> The first time, the tool downloads the free SCP:SL dedicated server from Valve to run the benchmark match on.
> It's stored in `%LOCALAPPDATA%\SCPSLAutoTune\server` (versions before 1.6, called SL Auto-Tune, used
> `%LOCALAPPDATA%\SLAutoTune`: that folder is moved there the first time, so nothing is downloaded again).

## The menu

| Option | What it does | Time |
|---|---|---|
| **1** Quick tune | Tunes the graphics API you pick, or whichever of yours and DirectX 11 is faster, then checks high priority (and CPU affinity on CPUs with two kinds of cores). **Start here.** | ~45–105 min |
| **2** Full tune | Tests Vulkan vs DirectX 12 vs DirectX 11, tunes the winner in finer steps, then checks CPU affinity and high priority | ~1.5–2.5 h |
| **R** Resume | Continues a tune that was stopped (only shown when there is one) | |
| **3** Graphics API test | Just finds which graphics API is fastest on your PC | ~15–40 min |
| **4** CPU affinity & priority test | Tests whether the game runs faster on some of your CPU cores: on the P-cores or the V-Cache CCD, off the first core, on one thread of each core, or on only 3 or 4 cores; then at high priority | ~1–1.5 h |
| **5** Shader warm-up | Removes stutter after a GPU driver or game update | ~8 min |
| **6** Match recording | Measures your FPS in a real match on any server | |
| **7** Game priority | Runs the game at high CPU, GPU and I/O priority (and on the cores that measured faster) each time it starts, and keeps your tuned `boot.config` after game updates | seconds |
| **8** Detect my PC | Shows your hardware, its kinds of CPU cores and current game settings | seconds |
| **9** Reports | Results of every tune and test you've run | |
| **10** What gets tested | Explains each setting the tool changes | |
| **11** Restore original files | **Undoes everything** the tool changed, Game priority included | seconds |
| **12** Build name | Puts your name in colour on the game's debug info panel | |
| **13** Game crashes | What Windows recorded each time SCP:SL crashed: when, and in which file (a GPU driver, the game, ...) | seconds |

Press **0** on any screen to go back. **Ctrl+C** stops a running task safely; your files are put back.

## Is it safe?

- It only changes a few lines in `boot.config` and the graphics API setting. Nothing else is touched:
  no other game files, no DLLs, no injection, and nothing is ever added to the game's data folder.
- Your original files are backed up before anything changes. **Option 11 puts them back exactly**,
  or use Steam → SCP:SL → Properties → Installed Files → *Verify integrity of game files* (with Keep boot.config on, use
  option 11: it turns Keep boot.config off first).
- Game priority is only installed when you say yes. It is a scheduled task (`SCPSLAutoTune-GamePriority`) that runs a copy
  of the tool from `C:\Program Files\SCPSL Auto-Tune` (a folder only administrators can change) and only touches the
  game's own `SCPSL.exe`. Option 7 or 11 removes it.
- The results folder is safe to share: your IP addresses (IPv4 and IPv6) and those of the servers you've joined, SteamID
  and other account IDs, Steam and in-game names, a build name (option 12), Windows user name and PC name are never
  written into it; its files show `[ip]`, `[steamid]`, `[name]`, `[user]` and `[pc]` instead. Folders from older versions
  are cleaned the next time you run the tool.
- Keep boot.config (part of Game priority, only when you say yes) changes only the lines the tune set in the game's own
  `boot.config`, never another file (it refuses links), never while the tool runs a benchmark, and stops after an update
  to a new Unity version (your old settings were measured on the old one: tune again).
- If the tool crashes or is closed mid-run, it restores your files the next time it starts.
- It always asks before changing anything you'd see in game, and before anything that affects Windows security.

## Tips and problems

| Problem | Fix |
|---|---|
| "frame rate is pinned" | Turn off VSync and any FPS limit, in the game, in the NVIDIA/AMD control panel and in RivaTuner. |
| Runs "not counted" because the game lost focus | Leave the PC alone and turn off notifications and pop-ups during the tune. The tool waits until nobody has touched the keyboard or mouse for 10 seconds before it measures again, never holds it against the setting, and stops the tune (continue with **R**) if it keeps happening. |
| The game crashes or freezes during runs | Close programs that hook into games (OBS game capture, Overwolf, Discord overlay, RivaTuner, Medal, ReShade). Right before each session the tool names the ones running and offers to close them. When a run crashes or freezes with one of them loaded in the game, it names it (and says when the crash went through it), offers to close it and measures that run again. On Vulkan, OBS's game capture (and Overwolf's) loads into every game as a Vulkan layer even when the program is closed: the report then names the environment variable that turns it off (`DISABLE_VULKAN_OBS_CAPTURE=1` for OBS). The report says where each crash happened (option **13** lists older crashes too). |
| A graphics API can't run at all | The tune carries on with one that runs (DirectX 11 first) and the report says why the other failed; if none runs, it stops and says why for each. |
| "running as another Windows user" | Windows asked for another account's password when the tool started, so the game would read that account's settings. Make your own account an administrator, or sign in as the other one. `--other-account` goes on anyway. |
| Runs fail before the benchmark starts ("did not join", "closed while loading the map") | Usually Steam, SCP:SL's login servers or the PC, not the setting. The tool waits and tries again without holding it against the setting, and only drops a setting if the game starts fine without it. The report says where the game stopped and its exit code. |
| "no frames captured" on Vulkan (NVIDIA) | NVIDIA Control Panel → Manage 3D settings → *Vulkan/OpenGL present method* → *Prefer layered on DXGI swapchain*. |
| Vulkan stutters at first | Run option **5** (shader warm-up). |
| Another program sets the game's priority or cores (Process Lasso, a launch option) | During a tune, a program that keeps setting the priority is left to it, so every run measures the game the way you play it; the report says so and skips the high priority check. Game priority shows it and asks before it overrides it; its status (option **7**) shows whether its settings held at the last game start. |
| DirectX 12 won | It can win benchmarks but feel worse in real matches. Play a few rounds before keeping it. |
| The game won't start after adding the CPU affinity launch option | Clear it: Steam → SCP:SL → Properties → General → *Launch Options*. Clear it too before you change the CPU or turn SMT/Hyper-Threading on or off. Game priority (option **7**) does the same without a launch option. |
| "Waiting for the PC to settle" or runs "not counted" | Another program is using the CPU. Close browsers, launchers and downloads during the tune. |
| A tune was interrupted | Option **R** continues it. After a game, driver or SCPSL Auto-Tune update you may need to start a new one (the tool tells you). |
| Weird characters on screen | Use the Consolas or Cascadia font, or run with `--ascii`. |

## Command line

Everything in the menu also works from an admin terminal:

```
scpsl-auto-tune tune --quick        quick tune (add --api vulkan, dx11 or dx12 to skip the question)
scpsl-auto-tune tune --full         full tune (add --extras all to also measure the DX11 flip model,
                                background workers and spin wait)
scpsl-auto-tune tune --resume       continue a stopped tune
scpsl-auto-tune apitest             graphics API test
scpsl-auto-tune affinity            CPU affinity and priority test (or name the CPUs: scpsl-auto-tune affinity 2-15 4-15)
scpsl-auto-tune priority on         Game priority on (status, off; --cpus 2-15 to choose the cores,
                                --keep-boot-config to keep your tuned boot.config after game updates)
scpsl-auto-tune record              match recording
scpsl-auto-tune crashes             the game's recent crashes and where they happened
scpsl-auto-tune restore             undo everything
scpsl-auto-tune params --all        every boot.config setting and what the tool does with it
```

## How it works (short version)

Each benchmark run is a 60-second scripted fight in a fixed map with bots, grenades and effects, so every run is the
same. To compare two settings, the tool alternates them (A, B, A, B, A) and only accepts a change if it wins clearly
in every round. If your PC's results vary a lot, it automatically demands a bigger difference before it believes a
win; if they vary very little, smaller differences count. So random noise doesn't get picked as "faster". A job worker
count (or graphics API, threading mode or fine-tuning check) that is faster in every round but just short of the bar
gets two more rounds instead of being dropped, so a real 1-2% gain doesn't depend on where the search started. One
that is clearly slower after its first round (at least 3% and three times what your runs vary, or 1% lows at least 10%
worse) gets no more rounds: replayed on the tunes users sent in, that never stopped a setting that went on to win.

Because the scene is identical every time, the frame rate rises and falls the same way second by second in every
run. A run where it suddenly drops (another program, a virus scan or Windows' crash reporting took the CPU) is not
counted and is measured again, and before each run the tool waits until other programs leave the CPU alone.

It tunes job worker threads and the threading mode, then checks job batching and graphics-jobs sync with one quick
round each, and a full comparison only when one looks faster. Background workers and the spin wait are left out (in the
14 tunes users sent in that measured them, on 9 PCs, no other value was faster), and so is DirectX 11's flip model
(never faster in the 12 DirectX 11 tunes that checked it); `--extras all` measures them. At the end it measures the
result against the game's default settings, and against your own settings before the tune if your `boot.config` had
some (from an earlier tune or a guide): your settings are only replaced by something clearly faster than them, and
without settings of your own, a result that isn't clearly faster than the defaults gives way to a safer config.

Then, just for information, on CPUs with two kinds of cores it checks whether the game runs faster kept on its best
cores, all of them: the P-cores on Intel CPUs with E-cores, the full-size cores on AMD chips with compact Zen c cores,
the whole V-Cache CCD (or the first CCD) on Ryzens with two, the way AMD's own driver keeps games on it. Keeping the
game off the first core (which Windows uses most for its own work and for device interrupts) never measured faster on
any PC users sent in, and was about 3% slower twice on a 7800X3D, so only option 4 (or `--affinity-check`) measures
it.

Every tune also checks the game at **high priority**, one quick round and a full comparison only when it looks faster:
CPU, GPU and I/O priority High and Windows' priority boost on, so Windows runs the game before other programs, its
disk reads go first and its graphics work goes first on a busy GPU (the benchmark's local server gets the same
priority in those runs, since a real match's server isn't on your PC). It was faster on 2 of the 5 PCs that could
measure it (+3% and +4%, both AMD APUs) and made no difference on the rest. Every run keeps the priority it measures:
if another program changes the game's priority (Process Lasso, Windows' Image File Execution Options), the run sets it
back within a second and the report names it. A program that keeps setting it again is left to it for the rest of the
tune instead (otherwise every run would measure a mix of both), and the high priority check is skipped.

The **CPU affinity & priority test** (option 4) measures several sets of cores with more rounds: the P-cores or the
V-Cache CCD, every core but the first, one thread of each core (like SMT/Hyper-Threading off for the game alone), and
only 4 or only 3 cores with fewer job workers to match. Those job workers are also measured on every CPU, so a smaller
set only counts when the cores themselves make it faster. A quick round first; anything that looks faster gets 3
rounds, and a winner is measured again before it counts.

`boot.config` can't do either, so **Game priority** (option 7, offered at the end of every tune and test) does it: a
small scheduled task sets them each time the game starts (about a second after it starts), checks that they held, and
asks before it overrides another program that sets them (Process Lasso, a Steam launch option, Windows' Image File
Execution Options). The same task can **keep your tuned boot.config**: every game update (and Steam's file check) puts
the game's own `boot.config` back, and the task sets the tuned lines again within seconds. In the benchmark nothing
else runs; in real play Discord, a browser or voice chat want CPU time too, so match recordings (option 6) with and
without it tell you more about your PC (each recording notes the game's CPUs and priority).

**E-cores and AMD.** Intel's E-cores are slower cores a game's threads can land on, so keeping the game on the P-cores
avoids them (on 8 P-cores with Hyper-Threading off: CPUs 0-7). Windows' Thread Director usually keeps games on the
P-cores by itself, which is why it is measured, not assumed. Desktop Ryzen CPUs (7800X3D, 7700, 9700X...) have no
E-cores: all cores are the same, so option 4 tests keeping the game off the first core or on one thread of each core.
Ryzens with two CCDs (7900X, 7950X3D, 9950X3D...) have a second CCD that is slower to share data with (and, on X3D
models, has no 3D V-Cache); Ryzen AI and some Ryzen 8000 chips have compact Zen 4c/5c cores, the closest thing to
E-cores. Option 8 shows which kinds of cores your CPU has, and option 4 tests them.

Each run also records the CPU's clock while its cores work. If your runs vary a lot and the clock moves with the frame
rate, the report says so: the CPU boosts less when it's hot or at its power limit, and better cooling makes the results
steadier. The game's CPU use is counted in CPU cycles, which also catch the short bursts Windows' own CPU times miss (on
one laptop those showed a 25th of the real figure).

## Building from source

Needs the .NET 10 SDK. On Windows run `build.cmd`; on Linux, `build.sh`. The finished `scpsl-auto-tune.exe` ends up in
`artifacts\publish\`. The tests run with `dotnet run --project tests\SLAutoTune.Tests -c Release`.

## Credits

Lunar · sudarik007
