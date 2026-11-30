# Orphan Sweeper

**A Windows tray app that counts the Git Bash processes your coding agent left behind, and ends them when you say so.**

[![Latest release](https://img.shields.io/github/v/release/raihanworld/OrphanSweeper)](https://github.com/raihanworld/OrphanSweeper/releases/latest)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue)](LICENSE)
![Windows 10 and 11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D6)
![One 66 KB exe](https://img.shields.io/badge/size-66%20KB-2ea44f)

![The Orphan Sweeper window showing 2,184 leftover processes, beside its Details list](docs/images/overview.png)

<sub>The window and its Details list, drawn with the app's built-in sample data.</sub>

AI coding agents such as Claude Code run their shell commands through Git Bash. When a session
ends, a command times out or a background job is forgotten, the `bash.exe`, `tail.exe` and
`sleep.exe` processes behind it are often left running. Nothing tells you they belong to nobody,
so they pile up until the PC drags.

Orphan Sweeper sits in the notification area and shows how many there are. One click removes
them, or it can do that by itself above a count you choose. It only ends a process when it can
show that whatever started it is gone.

## Download

**[OrphanSweeper.exe from the latest release](https://github.com/raihanworld/OrphanSweeper/releases/latest)**:
one 66 KB file. There is no installer, it needs no administrator rights and it never uses the
network.

- Needs Windows 10 or 11 and Git for Windows (or MSYS2). The .NET Framework it uses is part of
  Windows.
- The file is not signed, so SmartScreen warns the first time: choose **More info**, then
  **Run anyway**. If you would rather not run a downloaded exe, [build it yourself](#build-it-yourself)
  in a few seconds with the compiler Windows already has.
- The first run adds it to your startup apps. Untick **Start with Windows** in its window to
  undo that.

## Numbers from the PC it was written for

**The day it was written, 10 November 2026.** Task Manager had become slow to answer. The cause
was about 2,300 leftover Git Bash processes, collected over five days of agent sessions: 2,106
copies of `tail -f /dev/null`, and the rest `until …; do sleep N; done` watch loops with their
shells. Ending them took the PC from 2,704 running processes to 370, and the lag was gone.

**Since then**, from the app's own history file. These are the clean-ups made by hand, whenever
the count in the tray looked high:

| Date (2026) | Removed | What they were |
|---|---:|---|
| 12 Nov | 4 | bash 3, tail 1 |
| 17 Nov | 21 | bash 17, tail 4 |
| 19 Nov | 17 | bash 17 |
| 21 Nov | 15 | bash 14, tail 1 |
| 27 Nov | 9 | bash 7, sleep 1, tail 1 |
| 27 Nov | 25 | bash 15, tail 10 |
| 28 Nov | 116 | bash 116 |
| 28 Nov | 10 | bash 10 |
| 28 Nov | 1 | bash 1 |
| **Total** | **218** | bash 200, tail 17, sleep 1 |

A few days of agent work leave between 4 and 25 behind, and one heavy night left 116. With the
count always in view the pile has stayed under 120, where it had reached 2,300.

**What one leftover holds.** Measured on live Git Bash processes on the same PC: 1.4 to 6.3 MB
of private memory and 94 to 188 handles each. One is nothing. Two thousand is why Task Manager
stops answering.

## What you see

![Tray icons for 0, 7, 42, 356, 2,000 and 15,000 leftovers](docs/images/tray-badges.png)

- **The tray icon is the count.** Green at zero, blue when there are some, red at or above your
  auto-clean limit. Hover for the breakdown (`tail 2,111, bash 73`).
- **Clean now** ends every leftover on the list. **Re-check** counts again straight away; the
  app also counts by itself every 30 seconds.
- **Details** lists each leftover with its PID, its age and what it is running. A Claude Code
  command is shown as the command itself, not the long wrapper around it.
- **History** keeps every clean-up: when, by hand or automatic, how many and what.
- **Auto-clean** is off until you switch it on. It then cleans whenever the count reaches your
  limit (200 unless you change it) and tells you with a notification.

![The clean-up history window](docs/images/history.png)

<sub>Sample data again.</sub>

## How it tells a leftover from a live process

This is the part that is easy to get wrong, and the reason the app exists.

1. **Windows' parent process ID cannot be trusted here.** Git Bash starts programs through a
   short-lived helper, so a perfectly live `sleep` already has a Windows parent that no longer
   exists. A tool that kills "bash processes whose parent is gone" kills your running work.
2. **Git Bash knows the real parents.** Orphan Sweeper runs the install's own `ps.exe` and reads
   the real parent of every Git Bash process from it, then walks up that chain.
3. **At the top of the chain, Windows decides.** If the program that started the chain is gone
   (or its process ID now belongs to something that started later), the whole chain is leftover.
   If it is still running (your terminal, your editor, an agent in the middle of its work), the
   chain is live.
4. **Every "cannot tell" counts as live.** When in doubt, it leaves the process alone.

It looks only at `bash`, `sh`, `tail` and `sleep` that belong to a Git for Windows or MSYS2
install (a folder that holds `msys-2.0.dll`).

## What it will not touch

- Anything younger than 10 minutes (you can set 1 to 1,440 minutes).
- Anything whose owner is still running.
- Interactive Git Bash terminals (`mintty`) and what runs inside them.
- Processes it is not allowed to inspect, such as another user's or an elevated one.
- A process ID that has been reused: the creation time is checked again at the moment of ending
  it, so a new process that happens to get the same number is safe.

## Limits

- **A job you put in the background on purpose looks the same.** If you start `./server &` and
  the shell that started it exits, nothing distinguishes it from a leftover. Check **Details**
  before you press **Clean now**, and think twice about auto-clean if you keep long-running jobs
  in Git Bash.
- **Four program names only.** Leftover `find`, `grep`, `node` or `rg` processes are reported
  upstream as well, and Orphan Sweeper does not handle them yet. On my PC `bash` and `tail`
  were 99.5% of everything removed.
- **Ending is abrupt.** Leftovers are ended with `TerminateProcess`; they get no chance to tidy
  up. For an abandoned `sleep` loop that is what you want.
- **Cygwin is not covered,** only Git for Windows and MSYS2.

## What it stores, and how to remove it

| Where | What |
|---|---|
| `HKCU\Software\OrphanSweeper` | three settings: auto-clean on or off, its limit, the minimum age |
| `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`, value `OrphanSweeper` | the startup entry, while **Start with Windows** is ticked |
| `%LOCALAPPDATA%\OrphanSweeper\history.tsv` | one line per clean-up, kept under 256 KB |
| `%LOCALAPPDATA%\OrphanSweeper\error.log` | unexpected errors, if there ever are any |

To remove it: untick **Start with Windows**, choose **Exit** from the tray icon's menu, then
delete the exe, that registry key and that folder. Nothing else is written anywhere.

## Command line

| Command | What it does |
|---|---|
| `OrphanSweeper.exe` | opens the window; if it is already running, brings that window up |
| `OrphanSweeper.exe --tray` | starts in the notification area without a window (what the startup entry uses) |
| `OrphanSweeper.exe --quit` | asks the running copy to exit |
| `OrphanSweeper.exe --diag <folder>` | writes a scan report (every candidate process, the verdict and the reason) and preview pictures to the folder, without ending anything |

`--diag` is the quickest way to see why a process was or was not counted:

```
count=0 error= minAgeMinutes=10
  53556  bash.exe   age    115s  live     owned by live claude.exe
  48044  bash.exe   age    115s  live     launcher 53556 is live
```

## Why the leftovers exist

Any program that runs commands through Git Bash and does not clean up after itself can leave
these behind. The reports I know of are from Claude Code on Windows, where it has been reported
several times:

- [anthropics/claude-code#62659](https://github.com/anthropics/claude-code/issues/62659): Bash tool children survive the command as orphans (the analysis points at missing job objects)
- [#32183](https://github.com/anthropics/claude-code/issues/32183): `/exit` does not end child `bash.exe` processes
- [#77593](https://github.com/anthropics/claude-code/issues/77593) and [#106483](https://github.com/anthropics/claude-code/issues/106483): background Bash processes orphaned across sessions
- [#76353](https://github.com/anthropics/claude-code/issues/76353) and [#101012](https://github.com/anthropics/claude-code/issues/101012): children left running after a timeout or a stopped task

The last three were still open at the end of November 2026. Orphan Sweeper does not fix the
cause. It makes the result visible and removes it.

## Build it yourself

The whole app is one C# file, [OrphanSweeper.cs](OrphanSweeper.cs), about 2,000 lines. It builds
with the C# compiler that is part of Windows: no Visual Studio, no .NET SDK, no packages.

```powershell
git clone https://github.com/raihanworld/OrphanSweeper.git
cd OrphanSweeper
powershell -ExecutionPolicy Bypass -File build.ps1
```

`build.ps1` closes a running copy first, then writes `OrphanSweeper.exe` next to the source.

## Contributing

Bug reports are most useful with the output of `OrphanSweeper.exe --diag <folder>` attached
(`report.txt` lists process IDs, names and command lines, so read it before you post it).
The obvious next step is covering more program names without ever ending something that was
started on purpose.

## License

[MIT](LICENSE). Not affiliated with Anthropic, Git for Windows or Microsoft.
