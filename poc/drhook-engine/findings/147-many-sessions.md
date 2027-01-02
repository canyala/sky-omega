# Finding 147 — a thousand sessions in a row: drhook-mcp levels off, and every program it ended left its runtime's files behind

**Status:** measured 2026-12-23 on omega (macOS 27.0.1 arm64), omega-ubuntu (Ubuntu 26.04.1 arm64) and omega-windows (Windows 11 arm64), drhook-mcp and its
workers on .NET 11.0.1, the debugged programs on 10.0.16. The files are removed since the same day.

## Why

ADR-016's production gate "Resource stability": long sequences of sessions stay within the thread, memory, handle and temporary-file budgets. Nothing
had measured it.

## The probe

[`147-many-sessions.cs`](../147-many-sessions.cs) drives drhook-mcp's own tools and supervisor. Its sessions end in turn by `drhook_stop`, by the program's own end,
by `drhook_kill`, and, for programs the probe starts and DrHook attaches to, by `drhook_detach` and by a snapshot followed by a `drhook_stop`.

## What drhook-mcp keeps

All 3,000 sessions ended as expected, with no anomaly and no worker left.

| After sessions | omega: threads, descriptors, RSS, heap | omega-ubuntu | omega-windows (handles) |
|---|---|---|---|
| 0 | 10, 41, 68 MB, 7.7 MB | 7, 41, 60 MB, 4.1 MB | 8, 226, 33 MB, 0.4 MB |
| 100 | 19, 93, 151 MB, 12.9 MB | 15, 94, 137 MB, 6.5 MB | 14, 292, 69 MB, 0.9 MB |
| 400 | 18, 105, 162 MB, 13.0 MB | 15, 104, 169 MB, 6.8 MB | 12, 295, 71 MB, 1.0 MB |
| 1,000 | 18, 105, 172 MB, 12.9 MB | 14, 104, 161 MB, 7.3 MB | 12, 294, 75 MB, 0.9 MB |

Threads and handles level off by 400 sessions at the latest. The managed heap does on omega and omega-windows. On omega-ubuntu it grew by 0.8 MB over the last 900
sessions; whether that levels off is not known. The resident memory varies by 20 MB from one reading to the next, and shows no trend beyond that.

## What the programs left

On Linux and macOS a running .NET program has three files in the temporary directory: its diagnostic socket and the debugger's two pipes.

| Ended by | Files left, each | |
|---|---|---|
| itself | 0 | the runtime deletes them |
| `drhook_stop`: SIGTERM, with no handler for it | 3 | |
| `drhook_kill`: SIGKILL while attached | 1 | the socket; the debugger deletes the pipes |

So about 2,000 files in 1,000 sessions, 800 of them of programs that DrHook ended and the rest of the probe's own. omega held 22,383 of them on 2026-12-23, of every .NET
program that a signal had ended there, the oldest from November 4: macOS does not clear them. They do little harm: the search for running .NET programs, which goes through
10,035 such sockets on omega, takes 15 ms.

## What changed

Once the end of a program that DrHook launched has been read, its three files are deleted (`ProcessLifetime.DeleteRuntimeFilesOf`): after a stop, a kill, a failed
launch, and the end of a discarded worker's target. The names carry the PID and the start time, so no other process's file is meant: 524 PIDs occurred more than once among
omega's. Nothing of an attached program is touched. In 250 sessions afterwards the stopped and the killed programs left none.

**2026-12-26, the worker's own.** drhook-worker is a .NET program too, and the change above left it out: one that drhook-mcp discarded left its own three files. They are
now deleted when drhook-mcp lets go of a worker that has ended, however it ended. `WorkerTest.AWorkerThatStopsAnswering_…` asserts it, and failed before the change.

The integration suite left 65 files in a run on omega: 9 of three discarded workers, the rest of targets that the tests themselves kill. The run now deletes at its end the
runtime files that came during it and whose program no longer runs. The same run then left none.

## 2027-01-02: measured again on four systems, and the budgets

Three runs of 1,000 sessions on each of omega (macOS 27.0.1 arm64), omega-ubuntu (Ubuntu 26.04.1 arm64), zbook (Linux x64) and omega-windows (Windows 11 arm64),
at `fa1e038e`, drhook-mcp on .NET 11.0.1. What drhook-mcp's process had, lowest to highest over the three runs:

| After sessions | omega: threads, descriptors, RSS MB, heap MB | omega-ubuntu | omega-windows (handles) |
|---|---|---|---|
| 0 | 10; 40 to 41; 57; 3.1 to 3.3 | 6; 41; 58 to 59; 4.1 to 4.3 | 8; 228; 33; 0.5 |
| 100 | 18; 92 to 93; 113 to 114; 3.9 | 14; 94; 127 to 132; 6.7 to 6.9 | 14; 294; 70 to 71; 1.0 |
| 400 | 17; 104 to 105; 135 to 138; 4.0 | 14; 94; 141 to 143; 6.8 to 6.9 | 11 to 12; 294 to 296; 74; 1.0 |
| 1,000 | 17; 104 to 105; 137 to 139; 4.2 | 14; 94; 131 to 142; 6.8 to 6.9 | 12 to 13; 296 to 299; 75; 1.0 |

zbook, from session 400 to 1,000 in its three runs: 14 or 15 threads, 104 descriptors at every reading, 124.9 to 137.5 MB resident, 7.21 to 7.78 MB of heap.

No run left a worker or a file of DrHook's, and no program that DrHook launched left a runtime file. The heap on Linux arm64, which rose by 0.8 MB over the last 900
sessions on 2026-12-23, did not rise in any of the three runs. omega's levels are lower than on 2026-12-23 (heap 4.2 MB against 13.0, resident 139 MB against 172);
what changed between the two was not looked for.

Of the 12,000 sessions four were not as expected, all the same: a detach of an attached program on Linux answered 0x80131301 and DrHook reported `GoneTargetAlive`
([finding 170](170-a-detach-that-says-gone-of-a-running-target.md)), once on omega-ubuntu and three times on zbook, in runs with other work beside.

**The budgets.** For each operating system the highest level read after the first 100 sessions, in this measurement or the one of 2026-12-23, plus a quarter, rounded up:

| | threads | handles or descriptors | resident MB | managed heap MB | the highest read |
|---|---|---|---|---|---|
| macOS | 24 | 135 | 215 | 17 | 19, 105, 172, 13.0 |
| Linux | 20 | 130 | 215 | 10 | 15, 104, 171, 7.8 |
| Windows | 20 | 375 | 100 | 1.5 | 15, 299, 76.3, 1.02 |

From session 400 to the last reading a level may rise by 4 threads, 10 handles, 30 MB resident and 1 MB of heap: about twice the most seen (2, 5, 13 and 0.6). No
worker and no file of DrHook's may be left at any reading, and no runtime file by a program that DrHook launched.

The probe checks them at its end, and a budget passed is counted in its result. With budgets set too low on purpose it reported each one, and
files left on purpose too. With the check it ran 1,000 sessions once more on omega, omega-ubuntu and omega-windows, and on each nothing was not as
expected (omega `~/diag/p147-budget/omega-checked-4.txt`, omega-ubuntu `~/diag/p147-budget/checked-3.txt`, omega-windows
`diag\p147-budget\checked-2.txt`). In the runs before those a detach on omega-ubuntu answered 0x80131301 once more, and resident memory there reached 171 MB.

Nothing else may debug beside the probe: it counts every drhook-worker on the machine. Other .NET programs may run: the runtime files are counted by
the launched programs' PIDs, and only those that came during the run, since macOS keeps the files of programs killed days ago and a PID comes again.

The runs' outputs: omega `~/diag/p147-budget/omega-{1,2,3}.txt`, omega-ubuntu `~/diag/p147/budget-{1,2,3}.txt`, omega-windows `diag\p147-budget\windows-{1,2,3}.txt`,
zbook `/home/bemafred/diag/probe147-zbook-fa1e038e/run{1,2,3}.txt`.

## Not closed

- A program that DrHook launched and left running, and that a signal ends after its worker is gone, leaves them.
- The files from before are still there.
- The budgets are levels read on four machines plus a margin. They say when drhook-mcp has changed, not what a machine can bear.
