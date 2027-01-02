#!/usr/bin/env -S dotnet
#:project ../../src/DrHook.Mcp/DrHook.Mcp.csproj
#:property TargetFramework=net10.0
#:property PublishAot=false

// Probe 187 — what does DrHook say when a program with a window is launched on a machine whose screen is locked?
//
// Why: on 2027-01-02 poc/avalonia-hang-target was launched through drhook_launch while omega's screen was locked. The launch stopped
// with exception:Unhandled in Avalonia.Native.AvaloniaNativeRenderTimer.add_Tick, and the reply did not say which exception: its type
// and text came only with the console, after the program had ended.
//
// Hypothesis: the launch's reply names the exception at the stop, with the text it was made with, read from its fields:
//   System.InvalidOperationException, "Avalonia.Native was not able to start the RenderTimer. Native error code is: -6661".
// Falsified by a stop without currentState.exception, or with another type, or without the text.
// With the screen unlocked the window opens and the launch stops at its breakpoint: the probe says so and the hypothesis is not tested.
//
// Arguments: <tests directory with the built worker> <HangTarget.dll> <its Program.cs>. Run from poc/drhook-engine after building the
// integration suite and poc/avalonia-hang-target. macOS.

using System.Diagnostics;
using System.Text.Json;
using SkyOmega.DrHook.Mcp;

string tests = Path.GetFullPath(args[0]), target = Path.GetFullPath(args[1]), source = Path.GetFullPath(args[2]);
int beat = Array.FindIndex(File.ReadAllLines(source), l => l.Contains("_beat++", StringComparison.Ordinal)) + 1;
string journal = Path.Combine(Path.GetTempPath(), $"drhook-probe-187-{Guid.NewGuid():N}.ndjson");
using var supervisor = new Supervisor(Path.Combine(tests, "DrHook.Engine.IntegrationTests", "bin", "Debug", "net10.0", "worker"), journal);
var tools = new DrHookTools(supervisor);

string launch = await tools.Launch("dotnet", ["exec", target], source, beat, "with the screen locked the window library's start throws, and the stop says what");
JsonElement reply = JsonDocument.Parse(launch).RootElement;
string stopped = reply.TryGetProperty("stoppedReason", out JsonElement reason) ? reason.GetString() ?? "" : "";
Console.WriteLine($"launch stopped: {stopped}");
int odd = 0;
if (stopped == "breakpoint")
{
    Console.WriteLine("The window opened and the program reached its timer tick: the screen is not locked, and the hypothesis is not tested.");
    Console.WriteLine(await tools.Kill("the probe is for a locked screen; the window is closed again"));
    odd = -1;
}
else
{
    if (reply.GetProperty("currentState").TryGetProperty("exception", out JsonElement exception))
    {
        Console.WriteLine($"exception at the stop: {exception}");
        if (exception.GetProperty("type").GetString() != "System.InvalidOperationException") odd++;
        if (exception.GetProperty("message").GetString()?.Contains("RenderTimer", StringComparison.Ordinal) != true) odd++;
    }
    else { Console.WriteLine($"no exception in the reply: {launch}"); odd++; }

    string end = await tools.Continue("nothing catches it: the program ends, and the reply says how");
    JsonElement ended = JsonDocument.Parse(end).RootElement;
    Console.WriteLine($"continue: {ended.GetProperty("stoppedReason").GetString()}, {(ended.TryGetProperty("targetExit", out JsonElement exit) ? exit.GetProperty("description").GetString() : "no targetExit")}");
    if (ended.GetProperty("stoppedReason").GetString() != "processExited") odd++;
}
foreach (string f in new[] { journal, journal + ".1", journal + ".lock" }) try { File.Delete(f); } catch (IOException) { }
Console.WriteLine(odd < 0 ? "RESULT not tested" : $"RESULT {odd} not as expected");
Environment.Exit(0);
