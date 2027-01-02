#!/usr/bin/env -S dotnet
#:property TargetFramework=net10.0
#:property PublishAot=false
#:property AllowUnsafeBlocks=true

// Probe 186 — does a stopped child of this process keep System.Diagnostics.Process from starting another?
//
// Why: a test held drhook-mcp's debugger worker with SIGSTOP, to stand in for a worker that hangs, and then could start nothing: with the test
// host on .NET 10 on macOS, every Process.Start and Process.Dispose in it waited for good. DrHook, attached to that host, showed the runtime's
// SIGCHLD thread in Process.OnSigChild < ProcessWaitState.CheckChildren < Sys.WaitIdAnyExitedNoHangNoWait, holding the lock the others waited for,
// and the process at full use of one processor.
//
// What: start a child with Process.Start, stop it with kill(2) (no second child is needed for that), and start another program from a second
// thread. Say whether that start returned within 5 s. Then end the stopped child, and say whether the start returned after that.
// 186-waitid-of-a-stopped-child.c asks the operating system the question under it: what waitid(P_ALL, WEXITED | WNOHANG | WNOWAIT) says
// of a stopped child.
//
// Hypothesis: on macOS waitid names a stopped child though only exited ones were asked for; .NET 10 takes it for an exited one, cannot reap it,
// and asks again without end, under the lock that Process.Start needs. Falsified by a start that returns while the child is stopped.
//
// Run on each .NET:  dotnet run --no-cache 186-a-stopped-child-holds-process-start.cs        (the newest installed)
//                    DOTNET_ROLL_FORWARD=Minor dotnet run --no-cache 186-a-stopped-child-holds-process-start.cs   (.NET 10)
// Prints RESULT(0) when the start returned while the child was stopped, RESULT(1) when it returned only after the child's end.

using System.Diagnostics;
using System.Runtime.InteropServices;

if (OperatingSystem.IsWindows()) { Console.WriteLine("Windows has no SIGSTOP."); return 2; }
Console.WriteLine($"{RuntimeInformation.OSDescription} {RuntimeInformation.ProcessArchitecture}, .NET {Environment.Version}");

using Process child = Process.Start(new ProcessStartInfo("/bin/sleep", ["60"]))!;
int stopSignal = OperatingSystem.IsMacOS() ? 17 : 19;
if (kill(child.Id, stopSignal) != 0) { Console.WriteLine($"kill({child.Id}, SIGSTOP) failed, errno {Marshal.GetLastPInvokeError()}"); return 2; }
Console.WriteLine($"child {child.Id} is stopped");

var clock = Stopwatch.StartNew();
Task<long> started = Task.Run(() =>
{
    using Process other = Process.Start(new ProcessStartInfo("/usr/bin/true"))!;
    other.WaitForExit();
    return clock.ElapsedMilliseconds;
});
bool whileStopped = started.Wait(TimeSpan.FromSeconds(5));
Console.WriteLine(whileStopped
    ? $"a second program was started and had ended after {started.Result} ms, the child still stopped"
    : "a second program was not started within 5 s of the child's stop");

kill(child.Id, 9);
bool afterTheEnd = started.Wait(TimeSpan.FromSeconds(10));
Console.WriteLine(afterTheEnd
    ? $"after the child's end: the second program had been started and had ended at {started.Result} ms"
    : "after the child's end: still not started within 10 s");
Console.WriteLine($"RESULT({(whileStopped ? 0 : 1)})");
return whileStopped ? 0 : 1;

[DllImport("libc", SetLastError = true)]
static extern int kill(int pid, int signal);
