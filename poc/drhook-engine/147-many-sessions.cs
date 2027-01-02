#!/usr/bin/env -S dotnet
#:project ../../src/DrHook.Mcp/DrHook.Mcp.csproj
#:property TargetFramework=net10.0
#:property PublishAot=false

// Probe 147 — what does a long run of sessions leave behind, in drhook-mcp's process and on the machine?
//
// Why: ADR-016's production gate "Resource stability": long sequences of sessions stay within the thread, memory, handle and temporary-file
// budgets. Nothing had measured it. A worker per session gives the debugger's own leaks back to the operating system (finding 125 saw two pipe
// descriptors per session in one process), so what counts is what drhook-mcp keeps, and what the ended processes leave as files.
//
// What: drhook-mcp's own tool class and supervisor, as an MCP client uses them. Sessions follow one another, in turn ended in one of five ways:
//   stop      launch, stop at the breakpoint, drhook_stop
//   exit      launch, clear the breakpoint, and continue to the program's own end
//   kill      launch, drhook_kill
//   detach    attach to a program that runs, stop, drhook_detach; the program is then ended by this probe
//   snapshot  drhook_snapshot of a program that runs, then an attach and a drhook_stop that leaves it; ended by this probe
// After every <every> sessions, and at the start: this process's threads, handles or descriptors, memory and managed heap after a full collection;
// the processes left; the runtime's files in the temporary directory whose process has ended; DrHook's own files there.
//
// Hypothesis: threads, handles and memory level off after the first sessions. The runtime's files are left by programs that were killed, and by no others.
// Falsified by a count that goes on growing with the sessions. (The second half was falsified: a program with no handler for SIGTERM leaves three.)
//
// The budgets (ADR-016, the gate "Resource stability") are checked at the end, and a budget passed is counted as not expected:
//   - a ceiling for drhook-mcp's threads, handles or descriptors, resident memory and managed heap at every reading after the first;
//   - no level at the last reading above the one at 400 sessions by more than the readings vary;
//   - no worker and no file of DrHook's left at any reading, and at the end no runtime file of a program that DrHook launched.
// Where the numbers come from is said where they stand, below.
//
// Arguments: <tests directory with the built targets> [sessions] [every]. Run from poc/drhook-engine after building the integration suite.

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SkyOmega.DrHook.Mcp;

CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture; // one way to write a number on every machine
string tests = Path.GetFullPath(args[0]);
int sessions = args.Length > 1 ? int.Parse(args[1]) : 1000, every = args.Length > 2 ? int.Parse(args[2]) : 100;
string dotnetHost = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(RuntimeEnvironment.GetRuntimeDirectory()))))!, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
string dll = Path.Combine(tests, "DrHook.Engine.IntegrationTargets.Snapshot", "bin", "Debug", "net10.0", "DrHookSnapshotTarget.dll");
string source = Path.Combine(tests, "DrHook.Engine.IntegrationTargets.Snapshot", "Program.cs");
string[] lines = File.ReadAllLines(source);
int beat = Array.FindIndex(lines, l => l.Contains("SNAPSHOT_HERE", StringComparison.Ordinal)) + 1;
int exitLine = Array.FindIndex(lines, l => l.Contains("EXIT_HERE", StringComparison.Ordinal)) + 1;
string temp = Path.GetTempPath();
string journal = Path.Combine(temp, $"probe147-{Environment.ProcessId}.ndjson");
using var supervisor = new Supervisor(Path.Combine(tests, "DrHook.Engine.IntegrationTests", "bin", "Debug", "net10.0", "worker"), journal);
var tools = new DrHookTools(supervisor);
string[] ends = ["stop", "exit", "kill", "detach", "snapshot"];
var took = ends.ToDictionary(e => e, _ => new List<double>());
var left = ends.ToDictionary(e => e, _ => 0);
var odd = new List<string>();
var attached = new HashSet<string>(); // the PIDs of the programs this probe starts and ends itself
var launched = new HashSet<string>(); // the PIDs of the programs DrHook launched
string[] RuntimeFiles() => OperatingSystem.IsWindows() ? [] : [.. Directory.GetFiles(temp).Where(f => Path.GetFileName(f) is var n && (n.StartsWith("clr-debug-pipe-", StringComparison.Ordinal) || n.StartsWith("dotnet-diagnostic-", StringComparison.Ordinal)))];
HashSet<string> before = [.. RuntimeFiles()];
int drhookFilesBefore = Directory.GetFiles(temp, "drhook*").Length;

Console.WriteLine($"{RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}, this process on .NET {Environment.Version}, DOTNET_ROLL_FORWARD={Environment.GetEnvironmentVariable("DOTNET_ROLL_FORWARD") ?? "unset"}, {sessions} sessions");
Console.WriteLine($"{"sessions",8} {"threads",8} {"handles",8} {"RSS MB",8} {"heap MB",8} {"workers",8} {"runtime files",14} {"DrHook files",13}");
// What drhook-mcp's process had at each reading after the first sessions, for the budgets at the end.
var readings = new List<(int Sessions, int Threads, int Handles, double RssMb, double HeapMb, int Workers, int DrHookFiles)>();
void Measure(int done)
{
    for (int i = 0; i < 2; i++) { GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true); GC.WaitForPendingFinalizers(); }
    using Process self = Process.GetCurrentProcess();
    int handles = OperatingSystem.IsWindows() ? self.HandleCount : Directory.GetFileSystemEntries(OperatingSystem.IsLinux() ? "/proc/self/fd" : "/dev/fd").Length;
    int workers = Process.GetProcesses().Count(p => { try { return p.ProcessName.Contains("drhook-worker", StringComparison.Ordinal) && p.StartTime > self.StartTime; } catch (Exception) { return false; } });
    int drhookFiles = Directory.GetFiles(temp, "drhook*").Length - drhookFilesBefore;
    // Each level is read once, so that what is checked is what is printed: listing the runtime's files allocates some megabytes.
    var read = (Sessions: done, Threads: self.Threads.Count, Handles: handles, RssMb: self.WorkingSet64 / 1e6, HeapMb: GC.GetTotalMemory(false) / 1e6, Workers: workers, DrHookFiles: drhookFiles);
    Console.WriteLine($"{done,8} {read.Threads,8} {read.Handles,8} {read.RssMb,8:F1} {read.HeapMb,8:F2} {workers,8} {RuntimeFiles().Count(f => !before.Contains(f)),14} {drhookFiles,13}");
    if (done > 0) readings.Add(read);
}
Measure(0);
for (int n = 1; n <= sessions; n++)
{
    string end = ends[(n - 1) % ends.Length];
    int files = RuntimeFiles().Length;
    var clock = Stopwatch.StartNew();
    string said = "";
    if (end is "stop" or "exit" or "kill")
    {
        said = await tools.Launch(dotnetHost, end == "exit" ? ["exec", dll, "exit-with", "3"] : ["exec", dll], source, end == "exit" ? exitLine : beat, "stops");
        if (!said.Contains("\"stoppedReason\": \"breakpoint\"")) { odd.Add($"{n} {end} launch: {said.ReplaceLineEndings(" ")}"); continue; }
        launched.Add(((int)JsonNode.Parse(said)!["pid"]!).ToString());
        if (end == "stop") said = await tools.Stop("ends");
        else if (end == "kill") said = await tools.Kill("ends");
        else said = await tools.Continue("runs to its end");
        if (!said.Contains(end switch { "stop" => "\"status\": \"stopped\"", "kill" => "\"status\": \"killed\"", _ => "\"stoppedReason\": \"processExited\"" })) odd.Add($"{n} {end}: {said.ReplaceLineEndings(" ")}");
    }
    else
    {
        using Process target = Process.Start(new ProcessStartInfo(dotnetHost, ["exec", dll]) { RedirectStandardOutput = true })!;
        target.OutputDataReceived += (_, _) => { };
        target.BeginOutputReadLine();
        attached.Add(target.Id.ToString());
        await Task.Delay(400);
        if (end == "snapshot" && (JsonNode.Parse(await tools.Snapshot(target.Id, "runs", 200, CancellationToken.None))!["message"] is { } trouble)) odd.Add($"{n} snapshot: {trouble}");
        said = await tools.Attach(target.Id, "stops", source, beat);
        if (!said.Contains("\"stoppedReason\": \"breakpoint\"")) odd.Add($"{n} {end} attach: {said.ReplaceLineEndings(" ")}");
        else said = end == "detach" ? await tools.Detach("runs on") : await tools.Stop("runs on");
        await Task.Delay(100);
        if (target.HasExited) odd.Add($"{n} {end}: the attached program had ended: {said.ReplaceLineEndings(" ")}");
        else if (OperatingSystem.IsWindows()) target.Kill();
        else using (Process ask = Process.Start("kill", ["-TERM", target.Id.ToString()])) ask.WaitForExit();
        target.WaitForExit();
    }
    took[end].Add(clock.Elapsed.TotalSeconds);
    left[end] += RuntimeFiles().Length - files;
    JsonNode anomalies = JsonNode.Parse(supervisor.DrainAnomaliesAsJson())!;
    if ((int)anomalies["count"]! != 0) odd.Add($"{n} {end}: anomaly {string.Join("; ", anomalies["anomalies"]!.AsArray().Select(a => $"{a!["kind"]}: {a["observed"]}"))}");
    if (n % every == 0) Measure(n);
}
foreach (string end in ends)
    if (took[end].Count > 0) Console.WriteLine($"{end,-9} {took[end].Count} sessions, median {took[end].Order().ElementAt(took[end].Count / 2):F2} s, longest {took[end].Max():F2} s; runtime files left: {left[end]}");

// The budgets. Each ceiling is the highest level read in the measurements of 2026-12-23 and 2027-01-02 (finding 147: three runs of 1,000 sessions
// on each of macOS arm64, Linux arm64, Linux x64 and Windows arm64), plus a quarter, rounded up:
//            threads  handles  RSS MB  heap MB     the highest read
//   macOS         24      135     215       17     19, 105, 172, 13.0
//   Linux         20      130     215       10     15, 104, 171, 7.8
//   Windows       20      375     100      1.5     15, 299, 76.3, 1.02
// The growth allowed from 400 sessions to the last reading is about twice the most seen in those runs (2 threads, 5 handles, 13 MB, 0.6 MB).
(int Threads, int Handles, double RssMb, double HeapMb) ceiling = OperatingSystem.IsWindows() ? (20, 375, 100, 1.5) : OperatingSystem.IsMacOS() ? (24, 135, 215, 17) : (20, 130, 215, 10);
(int Threads, int Handles, double RssMb, double HeapMb) growth = (4, 10, 30, 1);
foreach (var read in readings)
{
    if (read.Threads > ceiling.Threads) odd.Add($"budget: {read.Threads} threads at {read.Sessions} sessions, over {ceiling.Threads}");
    if (read.Handles > ceiling.Handles) odd.Add($"budget: {read.Handles} handles at {read.Sessions} sessions, over {ceiling.Handles}");
    if (read.RssMb > ceiling.RssMb) odd.Add($"budget: {read.RssMb:F1} MB resident at {read.Sessions} sessions, over {ceiling.RssMb}");
    if (read.HeapMb > ceiling.HeapMb) odd.Add($"budget: {read.HeapMb:F2} MB of managed heap at {read.Sessions} sessions, over {ceiling.HeapMb}");
    if (read.Workers != 0) odd.Add($"budget: {read.Workers} workers left at {read.Sessions} sessions");
    if (read.DrHookFiles != 0) odd.Add($"budget: {read.DrHookFiles} files of DrHook's left at {read.Sessions} sessions");
}
if (readings.Find(read => read.Sessions == 400) is { Sessions: 400 } early && readings[^1] is { Sessions: >= 1000 } last)
{
    if (last.Threads - early.Threads > growth.Threads) odd.Add($"budget: threads grew from {early.Threads} at 400 sessions to {last.Threads} at {last.Sessions}");
    if (last.Handles - early.Handles > growth.Handles) odd.Add($"budget: handles grew from {early.Handles} at 400 sessions to {last.Handles} at {last.Sessions}");
    if (last.RssMb - early.RssMb > growth.RssMb) odd.Add($"budget: resident memory grew from {early.RssMb:F1} MB at 400 sessions to {last.RssMb:F1} at {last.Sessions}");
    if (last.HeapMb - early.HeapMb > growth.HeapMb) odd.Add($"budget: the managed heap grew from {early.HeapMb:F2} MB at 400 sessions to {last.HeapMb:F2} at {last.Sessions}");
}
else Console.WriteLine("The growth from 400 sessions is not checked: it needs a reading at 400 and one at 1,000 or later.");
// By the PID in the file's name: the counts per kind of end above take in every .NET program that started or ended on the machine meanwhile.
// And only files that came during the run: macOS keeps the files of programs killed days ago, and a PID comes again.
string[] ofLaunched = [.. RuntimeFiles().Where(f => !before.Contains(f) && Path.GetFileName(f).Split('-') is var part && launched.Contains(part[^3]))];
if (ofLaunched.Length > 0) odd.Add($"budget: {ofLaunched.Length} runtime files left by programs that DrHook launched: {string.Join(", ", ofLaunched.Take(6).Select(Path.GetFileName))}");

foreach (string f in RuntimeFiles().Where(f => !before.Contains(f) && Path.GetFileName(f).Split('-') is var part && attached.Contains(part[^3]))) File.Delete(f); // its own programs'
Console.WriteLine($"budgets: threads {ceiling.Threads}, handles {ceiling.Handles}, resident {ceiling.RssMb} MB, managed heap {ceiling.HeapMb} MB");
Console.WriteLine($"RESULT {odd.Count} not as expected");
foreach (string o in odd.Take(40)) Console.WriteLine($"  {(o.Length > 400 ? o[..400] : o)}");
foreach (string f in new[] { journal, journal + ".1", journal + ".lock" }) try { File.Delete(f); } catch (IOException) { }
Environment.Exit(0);
