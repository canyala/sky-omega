// Layer 1 — INTEGRATION TEST: a stop at an exception says which exception it is.
//
// Seen live on 2027-01-02: a program with a window was launched with omega's screen locked, and the launch stopped with
// exception:Unhandled in the window library's start. The reply had the stack and neither the exception's type nor its text; those
// came only with the console, after the program had ended. The engine held the exception all along, and gave its type to the views.
//
// The reply's currentState now has it: the type, the text the exception was made with, and its inner exceptions, each read from
// the exception's fields. Message is a property, so reading it would run the target's code, and looking runs none: an exception
// whose type computes its text has no text in the reply, and the reply says so.

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkyOmega.DrHook.Mcp;

namespace DrHook.Engine.IntegrationTests;

[TestClass]
public sealed class ExceptionToldTest
{
    [TestMethod, TestCategory("Proving")]
    public async Task AStopAtAnException_SaysItsType_TheTextItWasMadeWith_AndItsInnerException_AndRunsNoCodeToLook()
    {
        string source = IntegrationTargetPaths.SnapshotTargetSource();
        int from = Array.FindIndex(File.ReadAllLines(source), l => l.Contains("// TELL_FROM_HERE", StringComparison.Ordinal)) + 1;
        using var supervisor = new Supervisor(Path.Combine(AppContext.BaseDirectory, "worker"), Path.Combine(Path.GetTempPath(), $"drhook-test-{Guid.NewGuid():N}.ndjson"));
        var tools = new DrHookTools(supervisor);
        string launch = await tools.Launch(IntegrationTargetPaths.DotnetHost(), new[] { "exec", IntegrationTargetPaths.SnapshotTargetDll(), "throws-to-tell" }, source, from, "stops before the first throw");
        StringAssert.Contains(launch, "\"stoppedReason\": \"breakpoint\"", $"launch: {launch}");
        int pid = JsonDocument.Parse(launch).RootElement.GetProperty("pid").GetInt32();
        try
        {
            Assert.IsFalse(JsonDocument.Parse(launch).RootElement.GetProperty("currentState").TryGetProperty("exception", out _), $"A stop at a breakpoint has no exception to tell: {launch}");
            await tools.BreakException("System.Exception", "first-chance");

            string made = await tools.Continue("stops at the throw of the exception made with a text and an inner one");

            StringAssert.Contains(made, "\"stoppedReason\": \"exception:FirstChance\"", made);
            JsonElement outer = JsonDocument.Parse(made).RootElement.GetProperty("currentState").GetProperty("exception");
            Assert.AreEqual("System.InvalidOperationException", outer.GetProperty("type").GetString(), made);
            Assert.AreEqual("the order was not placed", outer.GetProperty("message").GetString(), made);
            Assert.AreEqual("System.ArgumentException", outer.GetProperty("inner").GetProperty("type").GetString(), made);
            Assert.AreEqual("no such customer", outer.GetProperty("inner").GetProperty("message").GetString(), made);
            Assert.IsFalse(outer.GetProperty("inner").TryGetProperty("inner", out _), $"The inner exception has none of its own: {made}");

            string computed = await tools.Continue("stops at the throw of the exception that computes its text");

            StringAssert.Contains(computed, "\"stoppedReason\": \"exception:FirstChance\"", computed);
            JsonElement asked = JsonDocument.Parse(computed).RootElement.GetProperty("currentState").GetProperty("exception");
            Assert.AreEqual("ComputedTextException", asked.GetProperty("type").GetString(), computed);
            Assert.AreEqual(JsonValueKind.Null, asked.GetProperty("message").ValueKind, $"The exception holds no text, and none was computed for the reply: {computed}");
            Assert.IsTrue(asked.TryGetProperty("messageNotStored", out _), $"The reply says why there is no text: {computed}");

            string thrown = await tools.Continue("stops at the throw of the exception that nothing catches");

            StringAssert.Contains(thrown, "\"stoppedReason\": \"exception:FirstChance\"", thrown);
            Assert.AreEqual("System.FormatException", JsonDocument.Parse(thrown).RootElement.GetProperty("currentState").GetProperty("exception").GetProperty("type").GetString(), thrown);

            string unhandled = await tools.Continue("stops once more, at the same exception, now unhandled");

            StringAssert.Contains(unhandled, "\"stoppedReason\": \"exception:Unhandled\"", unhandled);
            JsonElement last = JsonDocument.Parse(unhandled).RootElement.GetProperty("currentState").GetProperty("exception");
            Assert.AreEqual("System.FormatException", last.GetProperty("type").GetString(), unhandled);
            Assert.AreEqual("nothing catches this", last.GetProperty("message").GetString(), unhandled);

            string console = string.Concat(JsonDocument.Parse(supervisor.DrainConsoleAsJson()).RootElement.GetProperty("output").EnumerateArray().Select(chunk => chunk.GetProperty("text").GetString()));
            StringAssert.Contains(console, "computed 0 times", $"Four stops at exceptions ran none of the target's code to read them; its console: {console}");
        }
        finally
        {
            // Killed at its stop, wherever the test left it. Let go, the target would go on to its crash, and macOS puts up a window
            // and writes a report for each (as on 2027-01-02, for every run of this test before it did so).
            await tools.Kill("the target is held before an exception that nothing catches, and is not to go on to its crash");
            supervisor.Dispose();
            try { Process.GetProcessById(pid).Kill(entireProcessTree: true); } catch { /* already gone */ }
        }
    }
}
