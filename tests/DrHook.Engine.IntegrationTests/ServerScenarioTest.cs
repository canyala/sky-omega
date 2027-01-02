// Layer 1 — INTEGRATION TEST: the scenario "A server or a service" (ADR-016, Debugging scenarios and 6.1), through
// drhook-mcp's supervisor as its tools drive it.
//
// A server has no end of its own: it ends when it is asked to stop, and then by its own shutdown. Two sessions:
//   - launched by DrHook and held at a breakpoint in its service, drhook_stop ends the session, and the server ends by
//     its own shutdown: the host is asked to stop, the service finishes, the host's run returns, the exit code is 0.
//     A program held at a breakpoint cannot shut down, so the stop detaches first and asks then (6.2).
//   - started by its owner and attached to, stopped at the same breakpoint and detached from, it serves on; and when
//     its owner asks it to stop it shuts down the same way. DrHook ended nothing.
//
// The target says what ran in a marker file, one word per line (tests/DrHook.Engine.IntegrationTargets.Server).

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkyOmega.DrHook.Mcp;

namespace DrHook.Engine.IntegrationTests;

[TestClass]
public sealed class ServerScenarioTest
{
    public TestContext TestContext { get; set; } = null!;

    private static readonly string WorkerDirectory = Path.Combine(AppContext.BaseDirectory, "worker");

    private readonly string _journal = Path.Combine(Path.GetTempPath(), $"drhook-server-test-journal-{Guid.NewGuid():N}.ndjson");
    private readonly string _marker = Path.Combine(Path.GetTempPath(), $"drhook-server-test-marker-{Guid.NewGuid():N}.txt");

    [TestCleanup]
    public void DeleteTheFiles()
    {
        foreach (string file in new[] { _journal, _journal + ".1", _journal + ".lock", _marker })
            try { File.Delete(file); } catch (IOException) { /* best effort */ }
    }

    // The marker file's words, read while the server may be writing one. The file is opened so that a writer is let in: on Windows a
    // reader that does not say so keeps the server from writing, its service fails on that, and the host stops by itself.
    private string[] WordsTheServerWrote()
    {
        using var file = new FileStream(_marker, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(file);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    [TestMethod, TestCategory("Proving")]
    public async Task ALaunchedServer_HeldAtABreakpoint_EndsByItsOwnShutdown_WhenTheSessionIsStopped()
    {
        string targetDll = IntegrationTargetPaths.ServerTargetDll();
        string source = IntegrationTargetPaths.ServerTargetSource();
        Assert.IsTrue(File.Exists(targetDll), $"Server target DLL not found at {targetDll} — build dependency missing?");
        int line = Array.FindIndex(File.ReadAllLines(source), l => l.Contains("BEAT_HERE", StringComparison.Ordinal)) + 1;
        Assert.IsTrue(line > 0, $"'BEAT_HERE' marker not found in {source}.");

        using var supervisor = new Supervisor(WorkerDirectory, _journal);
        int pid = 0;
        try
        {
            string launch = (await supervisor.CallAsync("drhook_launch", new JsonObject
            {
                ["program"] = IntegrationTargetPaths.DotnetHost(),
                ["args"] = new JsonArray("exec", targetDll, _marker),
                ["cwd"] = null,
                ["sourceFile"] = source,
                ["line"] = line,
                ["hypothesis"] = "stops in the service's first piece of work",
                ["env"] = null,
            }, CancellationToken.None)).Result!;
            StringAssert.Contains(launch, "\"stoppedReason\": \"breakpoint\"", $"launch: {launch}");
            using (JsonDocument doc = JsonDocument.Parse(launch)) pid = doc.RootElement.GetProperty("pid").GetInt32();

            string stopped = (await supervisor.CallAsync("drhook_stop", new JsonObject { ["hypothesis"] = "the server shuts down by itself" }, CancellationToken.None)).Result!;
            TestContext.WriteLine($"stop: {stopped}");
            StringAssert.Contains(stopped, "\"status\": \"stopped\"", $"stop: {stopped}");
            Assert.IsFalse(stopped.Contains("targetLeftRunning", StringComparison.Ordinal), $"The exit request should have ended the server: {stopped}");

            // Its own shutdown, in its order. A piece of work that was under way may still write its word after "stopping".
            string[] words = WordsTheServerWrote();
            CollectionAssert.AreEqual(new[] { "stopping", "service-stopped", "host-stopped" }, words.Where(w => w != "beat").ToArray(),
                $"The server should have shut down by itself. It wrote: {string.Join(" ", words)}. stop: {stopped}");
            using (JsonDocument doc = JsonDocument.Parse(stopped))
            {
                JsonElement exit = doc.RootElement.GetProperty("targetExit");
                Assert.AreEqual("exited", exit.GetProperty("kind").GetString(), $"stop: {stopped}");
                Assert.AreEqual(0, exit.GetProperty("code").GetInt32(), $"stop: {stopped}");
            }
        }
        finally
        {
            if (pid != 0) { try { Process.GetProcessById(pid).Kill(entireProcessTree: true); } catch { /* already gone */ } }
        }
    }

    [TestMethod, TestCategory("Proving")]
    public async Task AnAttachedServer_AfterADetach_ServesOn_AndShutsDownWhenItsOwnerAsks()
    {
        string targetDll = IntegrationTargetPaths.ServerTargetDll();
        string source = IntegrationTargetPaths.ServerTargetSource();
        Assert.IsTrue(File.Exists(targetDll), $"Server target DLL not found at {targetDll} — build dependency missing?");
        int line = Array.FindIndex(File.ReadAllLines(source), l => l.Contains("BEAT_HERE", StringComparison.Ordinal)) + 1;
        Assert.IsTrue(line > 0, $"'BEAT_HERE' marker not found in {source}.");

        // The owner starts it, and keeps its standard input to ask it to stop.
        using var server = new Process
        {
            StartInfo = new ProcessStartInfo(IntegrationTargetPaths.DotnetHost())
            {
                ArgumentList = { "exec", targetDll, _marker },
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            },
        };
        Assert.IsTrue(server.Start(), "The server should start.");
        server.BeginOutputReadLine();
        server.BeginErrorReadLine();

        using var supervisor = new Supervisor(WorkerDirectory, _journal);
        try
        {
            // It serves: its first piece of work is in the marker file. 60 s is a limit for no answer.
            var waited = Stopwatch.StartNew();
            while (!(File.Exists(_marker) && WordsTheServerWrote().Contains("beat")) && !server.HasExited && waited.Elapsed < TimeSpan.FromSeconds(60))
                await Task.Delay(50); // time: asks again
            Assert.IsTrue(File.Exists(_marker) && WordsTheServerWrote().Contains("beat"),
                $"The server should have done its first piece of work within 60 s{(server.HasExited ? $"; it exited with {server.ExitCode}" : "")}.");

            string attach = (await supervisor.CallAsync("drhook_attach", new JsonObject
            {
                ["pid"] = server.Id,
                ["sourceFile"] = source,
                ["line"] = line,
                ["hypothesis"] = "stops in the service's next piece of work",
            }, CancellationToken.None)).Result!;
            StringAssert.Contains(attach, "\"stoppedReason\": \"breakpoint\"", $"attach: {attach}");

            // Held at the breakpoint it serves nobody. What it had done by then:
            int doneAtTheStop = WordsTheServerWrote().Count(w => w == "beat");

            string detached = (await supervisor.CallAsync("drhook_detach", new JsonObject { ["hypothesis"] = "the server serves on" }, CancellationToken.None)).Result!;
            TestContext.WriteLine($"detach: {detached}");
            StringAssert.Contains(detached, "\"status\": \"detached\"", $"detach: {detached}");

            // It serves on: three more pieces of work after the detach. 30 s is a limit for no answer.
            waited.Restart();
            int done = doneAtTheStop;
            while (done < doneAtTheStop + 3 && !server.HasExited && waited.Elapsed < TimeSpan.FromSeconds(30))
            {
                await Task.Delay(50); // time: asks again
                done = WordsTheServerWrote().Count(w => w == "beat");
            }
            Assert.IsFalse(server.HasExited,
                $"A detach leaves the server running; it exited with {(server.HasExited ? server.ExitCode : 0)}, and wrote: {string.Join(" ", WordsTheServerWrote().Where(w => w != "beat"))}. detach: {detached}");
            Assert.IsTrue(done >= doneAtTheStop + 3,
                $"The server should serve on after the detach: {done - doneAtTheStop} pieces of work in {waited.Elapsed.TotalSeconds:F1} s, {doneAtTheStop} before it. detach: {detached}");

            // Its owner asks it to stop, and it shuts down by itself.
            server.StandardInput.WriteLine("stop");
            server.StandardInput.Flush();
            Assert.IsTrue(server.WaitForExit(TimeSpan.FromSeconds(60)), "The server should shut down when its owner asks it to stop.");
            Assert.AreEqual(0, server.ExitCode, "The server's own shutdown ends with 0.");
            string[] words = WordsTheServerWrote();
            CollectionAssert.AreEqual(new[] { "stopping", "service-stopped", "host-stopped" }, words.Where(w => w != "beat").ToArray(),
                $"The server should have shut down by itself. It wrote: {string.Join(" ", words.Where(w => w != "beat"))}");
        }
        finally
        {
            if (!server.HasExited) { try { server.Kill(entireProcessTree: true); } catch { /* already gone */ } }
        }
    }
}
