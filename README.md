# SCPSL Auto-Tune

<p align="left">
  <a href="https://github.com/Lurakaz/SCPSL-Auto-Tune/releases/latest"><img alt="Download" src="https://img.shields.io/github/v/release/Lurakaz/SCPSL-Auto-Tune?label=download&color=7c3aed&style=for-the-badge"></a>
  <img alt="Platform" src="https://img.shields.io/badge/Windows%2010%2F11-x64-0ea5e9?style=for-the-badge&logo=windows&logoColor=white">
  <img alt="Game" src="https://img.shields.io/badge/SCP%3A%20Secret%20Laboratory-14.2-ef4444?style=for-the-badge">
  <img alt=".NET" src="https://img.shields.io/badge/.NET-self--contained-512bd4?style=for-the-badge&logo=dotnet&logoColor=white">
</p>

**SCPSL Auto-Tune finds the settings that make SCP: Secret Laboratory run fastest on *your* PC.**

> ✅ **Player-tested:** built on 23 tunes from 15 players' PCs. Every starting point and every rule comes from them.

The game reads a hidden settings file, `boot.config`, that decides how it uses your CPU. The best settings differ from
PC to PC, so the tool measures them: it plays the same short benchmark match again and again with different settings
and keeps only what is clearly faster.

In 19 of the 23 finished tunes users sent in (15 PCs), the result beat the game's default settings by **1.7% to 14.6%**
average FPS. In the other 4 nothing was clearly faster, so the defaults stayed.

## How to use it

1. **Download** `scpsl-auto-tune-x.x.x-win-x64.zip` from [Releases](https://github.com/Lurakaz/SCPSL-Auto-Tune/releases/latest) and unzip it.
2. **Close SCP:SL**, keep Steam open, and turn **VSync and the FPS limit off** in the game's settings.
3. **Run** `scpsl-auto-tune.exe` and accept the admin prompt.
4. Pick **1 Quick tune** (about 30 to 60 minutes).
5. **Leave the PC alone.** The game opens and closes by itself many times. If you use the PC, that run is simply measured again.

When it finishes, the result is applied. It then offers **Game priority** (high priority each time the game starts) and
**Keep boot.config** (your tuned settings set again after game updates). Both are optional. Start the game and play.

**Game not found, or the wrong copy?** Press **G** in the menu and paste the game's folder (or drag `SCPSL.exe` into the window).

> The benchmark match runs on SCP:SL's free dedicated server, on the same version as your game. If Steam has it
> installed on that version (Library, Tools, *SCP: Secret Laboratory Dedicated Server*), the tool uses Steam's copy.
> Otherwise it installs its own with Valve's SteamCMD into `%LOCALAPPDATA%\SCPSLAutoTune\server`, and updates it when the
> game updates.

## The menu

| Option | What it does | Time |
|---|---|---|
| **1** Quick tune | Tunes the graphics API you choose. **Start here.** | ~30-60 min |
| **2** Full tune | Also compares Vulkan, DirectX 12 and DirectX 11, and tries more job worker counts | ~1-1.5 h |
| **R** Resume | Continues a stopped tune (shown only when there is one) | |
| **3** Graphics API test | Which graphics API is fastest on your PC | ~15-40 min |
| **4** Game settings test | What an in-game setting (shadows, ambient occlusion, resolution...) costs in FPS on your PC | ~15-20 min |
| **5** CPU affinity & priority | Whether the game is faster on some of your CPU cores, or at high priority | ~1-1.5 h |
| **6** Shader warm-up | Removes Vulkan stutter after a game or driver update | ~8 min |
| **7** Match recording | Your FPS in a real match on any server | |
| **8** Game priority | High priority (and the faster cores) every time the game starts | |
| **9** Windows fixes | The game on the fast GPU of a PC with two, the power plan, Game DVR and more. Each asks first and can be undone | |
| **10** Detect my PC | Your hardware, game files and the starting settings | |
| **11** Reports | Every tune, test and recording so far | |
| **12** What gets tested | The settings a tune changes, and how a setting wins | |
| **13** Restore original files | **Undoes everything** the tool changed | |
| **14** Build name | Your name in colour on the game's debug panel | |
| **15** Game crashes | When SCP:SL crashed, and in which file | |
| **G** Game folder | Which SCP:SL folder the tool uses; choose another one here | |

Press **0** to go back. **Ctrl+C** stops safely and puts your files back.

## What a tune tests

| Setting | Quick tune | Full tune |
|---|---|---|
| Graphics API | yours (or yours vs DirectX 11) | Vulkan, DirectX 12 and DirectX 11 |
| Job workers (threads for Unity's jobs) | 1 more and 1 fewer | also 2 more and 2 fewer |
| Threading mode (Vulkan and DirectX 12) | 3 vs 6 | 3, 6 and 2 |

Then a **final check** against the game's defaults (and against your own settings, if you had some), and a quick
check of **high priority**. On CPUs with P- and E-cores or two CCDs it also checks keeping the game on its best cores.

## The game settings test

What does *Shadows* or *Ambient occlusion* cost on your PC? Option **4** starts the game: change the settings you want to
measure in its Video settings and quit. The benchmark then runs your old settings (A) and the new ones (B) in turns,
A, B, A, B, A, and shows how much faster or slower B is. Afterwards you choose which settings to keep. The tool only ever
writes values the game itself wrote, so it never guesses what a setting's values mean. VSync and the FPS limiter can't
be tested (they cap the frame rate), and the graphics API has its own test (option 3).

The benchmark is a busy match, so a setting that mostly costs GPU time can show little difference on a PC whose CPU
sets the frame rate. That is what it costs you in such a match.

## Player-tested: what users' tunes showed

These numbers decide where a tune starts and what it skips (23 finished tunes on 15 PCs):

- **DirectX 11** was the fastest or tied in 17 of 20 tunes that compared the APIs. Vulkan won on one PC (and on the PC the tool was first built on, so it can still win on a few), DirectX 12 on another.
- **Vulkan on NVIDIA** had worse 1% lows in 12 of 14 tunes. **Vulkan on AMD Radeon** crashed as the game started in 2 of 4 tunes.
- **DirectX 12** was slower than DirectX 11 in 13 of 19 tunes.
- **High priority** was faster on 2 of the 10 PCs that measured it.
- **Job batching, graphics-jobs sync, the DX11 flip model, background workers and the spin wait** were never faster
  (18 to 45 checks each). A tune leaves them out; `--extras all` still tests them.

Your PC can differ, which is why everything is measured, not assumed.

## Is it safe?

- It changes only a few lines in `boot.config` and the game's graphics API setting. No DLLs, no injection. It asks
  before changing anything you would see in game. The game settings test puts your settings back after it and lets
  you choose; Windows fixes ask before each change and can be undone (`scpsl-auto-tune windows undo all`).
- Your files are backed up first. **Option 13 puts everything back**, or use Steam's *Verify integrity of game files*.
- Game priority is installed only if you say yes (a scheduled task that only touches `SCPSL.exe`). Option 8 or 13 removes it.
- The results folder is safe to share: IP addresses, SteamIDs, names and your Windows user and PC name are never written into it.
- If the tool is closed mid-run, it restores your files the next time it starts.

## Problems

| Problem | Fix |
|---|---|
| Game not found, or the wrong copy | Menu **G**: paste the game's folder, or drag `SCPSL.exe` into the window. |
| "frame rate is pinned" | Turn off VSync and every FPS limit: in the game, the NVIDIA/AMD control panel and RivaTuner. |
| Runs "not counted" | Leave the PC alone, and close browsers, launchers and downloads during the tune. |
| The game crashes or freezes | Close programs that hook into games (OBS game capture, Overwolf, Discord overlay, RivaTuner, Medal, ReShade). The tool names them and offers to close them. Option **15** shows where each crash happened. |
| A graphics API keeps crashing | The tune sets it aside after two crashes and goes on with the others. The report says why. |
| "no frames captured" with Vulkan | NVIDIA: Control Panel > Manage 3D settings > *Vulkan/OpenGL present method* > *Prefer layered on DXGI swapchain*. Other GPUs: tune DirectX 11 or 12. |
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

Each run is the same 60-second scripted fight on a fixed map, with bots, grenades and effects. Two settings take
turns (A, B, A, B, A), so a PC that warms up or slows down affects both alike. A setting wins only if it is faster in
(nearly) every round, by at least 1.5% average FPS or 4% in the 1% lows. On a PC whose runs vary a lot, the bar is
higher. Clearly slower settings stop after one round; close calls get more rounds.

A run that another program slowed down is not counted and is measured again. A setting the game keeps crashing with is
dropped and never applied.

`boot.config` can't set CPU cores or priority, so **Game priority** (option 8) does that when the game starts. It can also
**keep boot.config**: a game update puts the game's own file back, and the tuned lines are set again within seconds.

## Building from source

Needs the .NET 10 SDK. On Windows run `build.cmd`, on Linux `build.sh`. The exe ends up in `artifacts\publish\`.
Tests: `dotnet run --project tests\SLAutoTune.Tests -c Release`.

## Credits

Lunar · sudarik007
