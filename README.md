# SCPSL Auto-Tune

<p align="left">
  <a href="https://github.com/Lurakaz/SCPSL-Auto-Tune/releases/latest"><img alt="Download" src="https://img.shields.io/github/v/release/Lurakaz/SCPSL-Auto-Tune?label=download&color=7c3aed&style=for-the-badge"></a>
  <img alt="Platform" src="https://img.shields.io/badge/Windows%2010%2F11-x64-0ea5e9?style=for-the-badge&logo=windows&logoColor=white">
  <img alt="Game" src="https://img.shields.io/badge/SCP%3A%20Secret%20Laboratory-14.2-ef4444?style=for-the-badge">
  <img alt=".NET" src="https://img.shields.io/badge/.NET-self--contained-512bd4?style=for-the-badge&logo=dotnet&logoColor=white">
</p>

**SCPSL Auto-Tune finds the settings that make SCP: Secret Laboratory run fastest on *your* PC.**

> ✅ **Player-tested:** built on 29 tunes from 17 players' PCs. Every starting point and every rule comes from them.

> 🤖 **SCPSL Auto-Tune is vibecoded:** its code was written with AI (Claude).

The game reads a hidden settings file, `boot.config`, that decides how it uses your CPU. The best settings differ from
PC to PC, so the tool measures them: it plays the same short benchmark match again and again with different settings
and keeps only what is clearly faster. It does the same with the graphics API and, if you agree, with borderless full screen
and two game settings that cost a lot of FPS: the hotkey icons and animation quality.

In 25 of the 29 finished tunes users sent in (17 PCs), the result beat the game's default settings by **2.0% to 14.6%**
average FPS. In the other 4 nothing was clearly faster, so the defaults stayed.

<p align="center">
  <img alt="A tune's report: average FPS 167.8 to 189.9, and what every step measured" src="docs/report.png" width="720"><br>
  <sub>The report of a real full tune (Ryzen 7 7800X3D, RX 9070 XT).</sub>
</p>

## How to use it

1. **Download** `scpsl-auto-tune-x.x.x-win-x64.zip` from [Releases](https://github.com/Lurakaz/SCPSL-Auto-Tune/releases/latest) and unzip it.
2. **Close SCP:SL** and keep Steam open.
3. **Run** `scpsl-auto-tune.exe` and accept the admin prompt.
4. Pick **1 Quick tune** (about 20 to 50 minutes). A short **ready check** says if something could spoil the measurements.
5. **Leave the PC alone.** The game opens and closes by itself many times. If you use the PC, that run is simply measured again.

When it finishes, the result is applied. It then offers **Game priority** (high priority each time the game starts) and
**Keep boot.config** (your tuned settings set again after game updates). Both are optional. Press **1** to open the report in your browser:
charts of every step, your FPS before and after, and a picture or text to share. Then start the game and play.

**Game not found, or the wrong copy?** Press **G** in the menu and paste the game's folder (or drag `SCPSL.exe` into the window).

> The benchmark match runs on SCP:SL's free dedicated server, on the same version as your game. If Steam has it
> installed on that version (Library, Tools, *SCP: Secret Laboratory Dedicated Server*), the tool uses Steam's copy.
> Otherwise it installs its own with Valve's SteamCMD into `%LOCALAPPDATA%\SCPSLAutoTune\server`, and updates it when the
> game updates.

## The menu

| Option | What it does | Time |
|---|---|---|
| **1** Quick tune | Tunes the graphics API you choose. **Start here.** | ~20-50 min |
| **2** Full tune | Also compares Vulkan, DirectX 12 and DirectX 11, and tries more job worker counts | ~40-90 min |
| **R** Resume | Continues a stopped tune (shown only when there is one) | |
| **3** Graphics API test | Which graphics API is fastest on your PC | ~12-30 min |
| **4** Game settings test | What an in-game setting (shadows, ambient occlusion, resolution...) costs in FPS on your PC | ~12-17 min |
| **5** CPU affinity & priority | Whether the game is faster on some of your CPU cores, or at high priority | ~45-75 min |
| **6** Shader warm-up | Removes Vulkan stutter after a game or driver update | ~8 min |
| **7** Match recording | Your FPS in a real match on any server | |
| **8** Game priority | High priority (and the faster cores) every time the game starts | |
| **9** Windows fixes | The game on the fast GPU of a PC with two, the power plan, Game DVR and more. Each asks first and can be undone | |
| **10** Detect my PC | Your hardware, game files and the starting settings | |
| **11** Reports | Every tune, test and recording so far, here or in your browser | |
| **12** What gets tested | The settings a tune changes, and how a setting wins | |
| **13** Restore original files | **Undoes everything** the tool changed | |
| **14** Build name | Your name in colour on the game's debug panel | |
| **15** Game crashes | When SCP:SL crashed, and in which file | |
| **G** Game folder | Which SCP:SL folder the tool uses; choose another one here | |

Press **0** to go back. **Ctrl+C** stops safely and puts your files back.

## What a tune tests

| Setting | Quick tune | Full tune |
|---|---|---|
| Screen mode (if your game runs in exclusive full screen; it asks first) | borderless vs exclusive | borderless vs exclusive |
| Hotkey icons on the HUD (it asks first; the hotkeys keep working) | hidden vs shown | hidden vs shown |
| Animation quality (it asks first) | Very low vs yours | Very low vs yours |
| Graphics API | yours (or yours vs DirectX 11) | Vulkan, DirectX 12 and DirectX 11 |
| Job workers (threads for Unity's jobs) | 1 more and 1 fewer | also 2 more and 2 fewer |
| Threading mode (Vulkan and DirectX 12) | 3 vs 6 | 3 vs 6 |

Then a **final check** against the game's defaults (and against your own settings, if you had some), and a quick
check of **high priority**. On CPUs with P- and E-cores or two CCDs it also checks keeping the game on its best cores.

The report also lists **what else would give FPS on your PC**, such as RAM that runs below its rated speed.

## The game settings test

What does *Shadows* or *Ambient occlusion* cost on your PC? Option **4** starts the game: change the settings you want to
measure in its Video settings and quit. The benchmark then runs your old settings (A) and the new ones (B) in turns,
A, B, A, B, A, and shows how much faster or slower B is. Afterwards you choose which settings to keep. The tool only ever
writes values the game itself wrote, so it never guesses what a setting's values mean. VSync and the FPS limiter can't
be tested (they cap the frame rate, so every run has them off), and the graphics API has its own test (option 3).

The benchmark is a busy match, so a setting that mostly costs GPU time can show little difference on a PC whose CPU
sets the frame rate. That is what it costs you in such a match.

## Player-tested: what users' tunes showed

These numbers decide where a tune starts and what it skips (29 finished tunes on 17 PCs; one more is left out,
because VSync was on in it):

- **Exclusive full screen** (the game's default) slows DirectX 11 down: on 3 PCs the game waited 0.7 to 1.1 ms in every frame, while DirectX 12 and Vulkan did not wait. One of them switched to borderless full screen between two tunes and went from 129 to 141 FPS. These PCs have NVIDIA GPUs; the tune measures it on yours.
- **Hotkey icons** cost as much as everything in `boot.config`. A Ryzen 7 7800X3D ran 13 to 15% faster in its next tune after its 6 icons were hidden and no other setting had changed. A Ryzen 7 7700 ran 13% slower with 5 icons shown than without them days before and after. 13 of the 19 PCs that sent in a tune had icons on.
- **Animation quality** decides how often other players' animations update. A Core i7-14700K ran 5 to 10% faster in its next tune after it went from Medium to Very low.
- **DirectX 11** was the fastest or tied in 21 of 25 tunes that compared the APIs, and in all 20 that ran it in borderless full screen. DirectX 12 won the other four, each time against DirectX 11 in exclusive full screen.
- **Vulkan** had worse 1% lows in 12 of 13 tunes on NVIDIA, and was 4 to 6% slower in all 3 that measured it on AMD Radeon. On 5 PCs the game crashed as it started, in a call that went through the capture layer OBS Studio (or Overwolf) loads into every Vulkan game, so the tune now runs Vulkan without those layers.
- **DirectX 12** was slower than DirectX 11 in 16 of 25 tunes.
- **RAM** ran below its rated speed on 3 of the 17 PCs (XMP or EXPO was off). The report says so.
- **High priority** was faster on 3 of the 13 PCs that measured it.
- **Job batching, graphics-jobs sync, the DX11 flip model, background workers and the spin wait** were never faster
  (18 to 45 checks each). A tune leaves them out; `--extras all` still tests them.

Your PC can differ, which is why everything is measured, not assumed.

## Is it safe?

- It changes only a few lines in `boot.config`, the game's graphics API setting and, if you agree, its display mode, hotkey
  icons and animation quality. No DLLs, no injection. It asks before changing anything you would see in game. The game settings test puts your settings back after it and lets
  you choose; Windows fixes ask before each change and can be undone (`scpsl-auto-tune windows undo all`).
- VSync and the game's FPS limiter are off while the benchmark runs (they would hide what a setting gains), and come back
  with your files afterwards.
- Your files are backed up first. **Option 13 puts everything back**, or use Steam's *Verify integrity of game files*.
- Game priority is installed only if you say yes (a scheduled task that only touches `SCPSL.exe`). Option 8 or 13 removes it.
- The results folder is safe to share: IP addresses, SteamIDs, names and your Windows user and PC name are never written into it.
- If the tool is closed mid-run, it restores your files the next time it starts.

## Problems

| Problem | Fix |
|---|---|
| Game not found, or the wrong copy | Menu **G**: paste the game's folder, or drag `SCPSL.exe` into the window. |
| "something outside the game holds it at ... FPS" | Turn off the FPS limit or vertical sync in the NVIDIA app or Control Panel, AMD Software, RivaTuner or MSI Afterburner. The game's own VSync and FPS limiter need nothing: the runs switch them off. |
| "The GPU is the limit on this PC" | The settings a tune changes help the CPU's side, so it can gain little there. Lower graphics settings or resolution gain more: option **4** measures what each costs. |
| Runs "not counted" | Leave the PC alone, and close browsers, launchers and downloads during the tune. |
| The game crashes or freezes | Close programs that hook into games (OBS game capture, Overwolf, Discord overlay, RivaTuner, Medal, ReShade). The tool names them and offers to close them. Option **15** shows where each crash happened. |
| A graphics API keeps crashing | The tune sets it aside after two crashes and goes on with the others. The report says why. |
| Vulkan won, but the game crashes as it starts | OBS Studio and Overwolf load a capture layer into every Vulkan game, also when they are closed. The tool offers to turn it off when it applies a Vulkan result; restart Steam afterwards. Option **13** turns it on again. |
| "no frames captured" with Vulkan | NVIDIA: Control Panel > Manage 3D settings > *Vulkan/OpenGL present method* > *Prefer layered on DXGI swapchain*. Other GPUs: tune DirectX 11 or 12. |
| Lower refresh rate, or no G-SYNC, in borderless full screen | It uses the refresh rate Windows is set to: raise it in Settings > System > Display > Advanced display. G-SYNC: "windowed and full screen mode" in the NVIDIA Control Panel. |
| You want exclusive full screen back | Choose it in the game's Video settings, or option **13** undoes everything. |
| Vulkan stutters at first | Run option **6** (shader warm-up). |
| DirectX 12 won | It can win the benchmark and still feel worse in matches. Play a few rounds before you keep it. |
| The game won't start after a CPU launch option | Clear it: Steam > SCP:SL > Properties > General > *Launch Options*. |
| A tune was stopped | Option **R** continues it. After a game, driver or tool update, start a new one (the tool says so). |
| "SCP:SL ran on ... not on ..." (a laptop) | Windows put the game on the integrated GPU. Option **9** sets SCPSL.exe to *High performance* in Windows' graphics settings. |
| The server can't be downloaded (SteamCMD) | Easiest: install *SCP: Secret Laboratory Dedicated Server* in Steam (Library, Tools) on your game's branch; the tool then uses it. The tool's message and `steamcmd-output.log` say what went wrong. |
| "Your game is on SCP:SL 15.0" | The 15.0 public beta isn't supported yet. In Steam, right-click SCP: Secret Laboratory, Properties, Betas: None. |
| Strange characters on screen | Use the Consolas or Cascadia font, or run with `--ascii`. |

## Questions

**Does it work on the 15.0 public beta?** Not yet. The tool reads your game's version and says so if it is on 15.0,
instead of failing halfway. If Steam's dedicated server is on the 15.0 beta while your game is on 14.2, the tool uses a
14.2 server of its own instead.

## Command line

Everything in the menu also works from an admin terminal:

```
scpsl-auto-tune tune --quick       quick tune (--api vulkan, dx11 or dx12 skips the question)
scpsl-auto-tune tune --full        full tune (--extras all: also the checks a tune leaves out)
                                   (--borderless or --no-borderless answers the question about the screen mode,
                                    --game-settings or --no-game-settings the one about the game settings)
scpsl-auto-tune tune --resume      continue a stopped tune
scpsl-auto-tune apitest            graphics API test
scpsl-auto-tune settingstest       game settings test
scpsl-auto-tune affinity           CPU affinity and priority test (or name the cores: affinity 2-15 4-15)
scpsl-auto-tune priority on        Game priority (status, off; --keep-boot-config)
scpsl-auto-tune gamedir <folder>   use this game folder ('gamedir auto' goes back to Steam's)
scpsl-auto-tune record             match recording
scpsl-auto-tune crashes            the game's recent crashes
scpsl-auto-tune windows            Windows fixes (scan; 'windows apply', 'windows undo all')
scpsl-auto-tune restore            undo everything
scpsl-auto-tune help               every command and option
```

## How it works

Each run is the same 40-second scripted fight on a fixed map, with bots, grenades and effects. Two settings take
turns (A, B, A, B, A), so a PC that warms up or slows down affects both alike. A setting wins only if it is faster in
(nearly) every round, by at least 1.5% average FPS or 4% in the 1% lows. On a PC whose runs vary a lot, the bar is
higher. A smaller gain counts when it is certain: better in every round, by more than chance explains. A setting that is
not faster in its first round is dropped; a close call gets up to six rounds.

A run that another program slowed down is not counted and is measured again. A frame-rate limit would make every setting
look the same, so the runs have the game's own off, and the tool stops if a driver or another program holds the frame
rate. A setting the game keeps crashing with is dropped and never applied.

`boot.config` can't set CPU cores or priority, so **Game priority** (option 8) does that when the game starts. It can also
**keep boot.config**: a game update puts the game's own file back, and the tuned lines are set again within seconds.

## Building from source

Needs the .NET 10 SDK. On Windows run `build.cmd`, on Linux `build.sh`. The exe ends up in `artifacts\publish\`.
Tests: `dotnet run --project tests\SLAutoTune.Tests -c Release`.

## Credits

Lunar · sudarik007
