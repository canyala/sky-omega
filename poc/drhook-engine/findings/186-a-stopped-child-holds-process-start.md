# Finding 186 — on macOS, .NET 10 starts and closes no process while a child of its own is stopped

**Status:** seen 2027-01-02 on omega (macOS 27.0.1 arm64), .NET 10.0.16. Not so on .NET 11.0.1, and Linux does not give the answer it
starts from. .NET's, and macOS's; not reported. DrHook is not affected: it stops no child of its own. A test of DrHook's was, and was changed.

## What was seen

A new test holds drhook-mcp's debugger worker with SIGSTOP, to stand in for a worker that hangs, and then asks something of it
(`WorkerTest.ACallToAWorkerThatStoppedAnswering_IsAnsweredWithTheDiscard_AndAFreshSessionWorks`). With the test host on .NET 11 it passed.
With the host on .NET 10 (`DOTNET_ROLL_FORWARD=Minor`) it never got past the stop: each case ran into the suite's 240 s limit, and the host
used one processor fully.

DrHook was attached to the hanging host (`drhook_attach` without a breakpoint, then `drhook_threads`). It showed:

- the runtime's SIGCHLD thread in `Process.OnSigChild` < `ProcessWaitState.CheckChildren` < `Sys.WaitIdAnyExitedNoHangNoWait`;
- the test's thread in `Process.Dispose` < `ProcessWaitState.ReleaseRef` < `Monitor.Enter`, waiting for a lock held by that thread: it was
  closing the `kill -STOP` program it had just run;
- the two later cases' threads in `Process.Start` < `ForkAndExecProcess` < `ReaderWriterLockSlim.EnterReadLock`, waiting to start their workers.

## Why

`CheckChildren` asks the operating system for a child that has exited and is not yet collected, collects it, and asks again until there is
none. It asks with `waitid(P_ALL, WEXITED | WNOHANG | WNOWAIT)`. On macOS that call names a child that is **stopped** too
(`si_code` 5, `CLD_STOPPED`, `si_status` 17), though only exited children were asked for, and names it again at every call. .NET 10 takes the
child for an exited one, finds that it cannot be collected (`waitpid` says it still runs), and asks again, without end, holding the two locks
that every `Process.Start` and every `Process.Dispose` needs. When the stopped child ends or runs on, the loop ends.

`186-waitid-of-a-stopped-child.c` asks the operating system alone:

| | a child that runs | a stopped child | a killed child |
|---|---|---|---|
| macOS 27.0.1 arm64 | none | **the child, `CLD_STOPPED`** | the child, `CLD_KILLED` |
| Ubuntu 26.04, kernel 7.0 arm64 | none | none | the child, `CLD_KILLED` |

`186-a-stopped-child-holds-process-start.cs` asks .NET: it starts a child, stops it with `kill(2)`, and starts a second program from
another thread.

| On omega | The second program, while the child is stopped | After the child's end |
|---|---|---|
| .NET 11.0.1 | started, and had ended after 12 ms | |
| .NET 10.0.16 | **not started within 5 s** | started at once (5,034 ms on the clock) |

dotnet/runtime issue [133736](https://github.com/dotnet/runtime/issues/133736) is a relative on Linux: a child in a ptrace stop is taken for
an exited one by the same wait helpers. Why .NET 11 is not affected was not read from its source.

## What it means for DrHook

- **drhook-mcp** starts its workers with `Process.Start`, and never stops one. A worker that really hangs is not stopped: its threads wait,
  and no signal tells the parent anything. So this is not met in use.
- **A debug target** DrHook launches is started by `posix_spawn`, not by `Process.Start`; .NET's loop leaves a child it does not know.
- **The tests** that hold the worker now send SIGSTOP by `kill(2)` itself, so that no process is started or closed while the worker is
  stopped. On a host on .NET 10 the loop still runs for the up to 10 s until the supervisor has discarded and killed the worker, as it did
  in `AWorkerThatStopsAnswering` since November; the kill itself needs none of the two locks.

## Not shown

- Other versions of macOS, and .NET 10 patches before 10.0.16.
- Whether a child stopped from a terminal (job control) does the same to a program that started it with `Process.Start`. The C program
  says that it should.
