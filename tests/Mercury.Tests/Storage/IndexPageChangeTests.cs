using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Canyala.Mercury.Abstractions;
using Canyala.Mercury.CrashTarget;
using Canyala.Mercury.Storage;
using Xunit;
using static Canyala.Mercury.CrashTarget.IndexOperation.Change;

namespace Canyala.Mercury.Tests.Storage;

/// <summary>
/// ADR-058 D8: an index page is changed whole or not at all. For each kind of change and each profile with a log, a
/// separate process is killed at the first write to each part of the file that the change writes to. An index opened
/// after that holds what it held before the change, and the change can be made again, as the log's replay does.
/// </summary>
public class IndexPageChangeTests : IDisposable
{
    private readonly string _root;

    public IndexPageChangeTests()
    {
        var tempPath = TempPath.Test("index-page-change");
        tempPath.MarkOwnership();
        _root = tempPath;
        Directory.CreateDirectory(_root);
    }

    public void Dispose() => TempPath.SafeCleanup(_root);

    [Theory]
    [InlineData(StoreProfile.Cognitive, IntoALeaf, 0)]
    [InlineData(StoreProfile.Cognitive, OutOfALeaf, 0)]
    [InlineData(StoreProfile.Cognitive, SplitsTheRoot, 2)]        // the new leaf and the new root
    [InlineData(StoreProfile.Cognitive, SplitsALeaf, 1)]
    [InlineData(StoreProfile.Cognitive, SplitsAnInnerPage, 3)]    // the new leaf, the new inner page and the new root
    [InlineData(StoreProfile.Graph, IntoALeaf, 0)]
    [InlineData(StoreProfile.Graph, SplitsTheRoot, 2)]
    [InlineData(StoreProfile.Graph, SplitsALeaf, 1)]
    [InlineData(StoreProfile.Graph, SplitsAnInnerPage, 3)]
    [InlineData(StoreProfile.Minimal, IntoALeaf, 0)]
    [InlineData(StoreProfile.Minimal, SplitsTheRoot, 2)]
    [InlineData(StoreProfile.Minimal, SplitsALeaf, 1)]
    [InlineData(StoreProfile.Minimal, SplitsAnInnerPage, 3)]
    public async Task KilledAtAnyWriteOfAChange_TheIndexIsAsItWas_AndTheChangeCanBeMadeAgain(
        StoreProfile profile, IndexOperation.Change change, int newPages)
    {
        // The file before the change, and the same file when the change is done and the index still open.
        var before = Path.Combine(_root, "before");
        List<long> held, heldAfter;
        byte[] beforeBytes, afterBytes;
        using (var index = new IndexOperation(before, profile, change))
        {
            index.Fill(change);
            held = index.Scan();
        }
        beforeBytes = File.ReadAllBytes(before);
        var after = Path.Combine(_root, "after");
        File.Copy(before, after);
        using (var index = new IndexOperation(after, profile, change))
        {
            index.Do(change);
            heldAfter = index.Scan();
            afterBytes = index.Content(beforeBytes.Length);
        }
        Assert.Equal(change == OutOfALeaf ? held.Count - 1 : held.Count + 1, heldAfter.Count);

        // The change is the kind it is meant to be: it took so many new pages, beside the 16 for before-images.
        const int nextPageId = 8, operationNumber = 48, imageCount = 56;
        var nextPage = BitConverter.ToInt64(beforeBytes, nextPageId);
        Assert.Equal(nextPage + 16 + newPages, BitConverter.ToInt64(afterBytes, nextPageId));

        // Killed when the change is done: it stays done.
        var done = Path.Combine(_root, "done");
        File.WriteAllBytes(done, afterBytes);
        using (var index = new IndexOperation(done, profile, change)) Assert.Equal(heldAfter, index.Scan());

        // Killed when every page is changed and the change does not count as done yet: the images count still, the leaf's
        // and, when the leaf was split and had a parent, the parent's. The root and the next page are as they were too.
        var images = change is SplitsALeaf or SplitsAnInnerPage ? 2L : 1L;
        var almostDone = Path.Combine(_root, "almost-done");
        var almostDoneBytes = afterBytes.ToArray();
        BitConverter.TryWriteBytes(almostDoneBytes.AsSpan(imageCount), images);
        BitConverter.TryWriteBytes(almostDoneBytes.AsSpan(operationNumber), BitConverter.ToInt64(afterBytes, operationNumber) - 1);
        File.WriteAllBytes(almostDone, almostDoneBytes);
        using (var index = new IndexOperation(almostDone, profile, change))
        {
            Assert.Equal(held, index.Scan());
            Assert.Equal(nextPage + 16, BitConverter.ToInt64(index.Content(beforeBytes.Length), nextPageId));
            index.Do(change);
            Assert.Equal(heldAfter, index.Scan());
        }

        // Killed at the first write to each part of the file that the change writes to.
        var partBytes = Environment.SystemPageSize;
        var written = Enumerable.Range(0, beforeBytes.Length / partBytes)
            .Where(part => !beforeBytes.AsSpan(part * partBytes, partBytes).SequenceEqual(afterBytes.AsSpan(part * partBytes, partBytes)))
            .ToList();
        Assert.NotEmpty(written);

        await Parallel.ForEachAsync(written, TestContext.Current.CancellationToken, (part, _) =>
        {
            var directory = Directory.CreateDirectory(Path.Combine(_root, $"killed-{part}")).FullName;
            var killed = Path.Combine(directory, "index");
            File.Copy(before, killed);
            var run = CrashTarget.Run("index-change", directory, $"{profile}:{change}", part);
            run.AssertKilledAfter("opened");
            Assert.DoesNotContain("changed", run.Steps);

            using var index = new IndexOperation(killed, profile, change);
            Assert.Equal(held, index.Scan());
            index.Do(change);
            Assert.Equal(heldAfter, index.Scan());
            foreach (var entry in heldAfter) Assert.Equal([entry], index.Lookup(entry));
            return ValueTask.CompletedTask;
        });
    }

    [Theory]
    [InlineData(StoreProfile.Cognitive)]
    [InlineData(StoreProfile.Graph)]
    [InlineData(StoreProfile.Minimal)]
    public async Task KilledAgainWhilePagesArePutBack_TheIndexIsStillAsItWas(StoreProfile profile)
    {
        var before = Path.Combine(_root, "before");
        List<long> held;
        using (var index = new IndexOperation(before, profile, SplitsALeaf))
        {
            index.Fill(SplitsALeaf);
            held = index.Scan();
        }

        // Killed at the last part of the change: the first write to the leaf's parent, when the leaf has been split.
        // The parent is page 3, after the two leaves the filling made.
        var killed = Directory.CreateDirectory(Path.Combine(_root, "killed")).FullName;
        File.Copy(before, Path.Combine(killed, "index"));
        const int pageBytes = 16384, parentPage = 3, imageCount = 56;
        var partBytes = Environment.SystemPageSize;
        CrashTarget.Run("index-change", killed, $"{profile}:{SplitsALeaf}", parentPage * pageBytes / partBytes).AssertKilledAfter("opened");
        var killedBytes = File.ReadAllBytes(Path.Combine(killed, "index"));
        Assert.Equal(2, BitConverter.ToInt64(killedBytes, imageCount));         // the leaf's image and the parent's

        // The parts of the file an open writes to when it puts them back.
        var opened = Path.Combine(_root, "opened");
        File.Copy(Path.Combine(killed, "index"), opened);
        new IndexOperation(opened, profile, SplitsALeaf).Dispose();
        var openedBytes = File.ReadAllBytes(opened);
        var written = Enumerable.Range(0, killedBytes.Length / partBytes)
            .Where(part => !killedBytes.AsSpan(part * partBytes, partBytes).SequenceEqual(openedBytes.AsSpan(part * partBytes, partBytes)))
            .ToList();
        Assert.True(written.Count >= 2, $"an open wrote to {written.Count} parts");  // the header and the leaf

        await Parallel.ForEachAsync(written, TestContext.Current.CancellationToken, (part, _) =>
        {
            var directory = Directory.CreateDirectory(Path.Combine(_root, $"killed-again-{part}")).FullName;
            File.Copy(Path.Combine(killed, "index"), Path.Combine(directory, "index"));
            var run = CrashTarget.Run("index-put-back", directory, $"{profile}:{SplitsALeaf}", part);
            run.AssertKilledAfter("opened");
            Assert.DoesNotContain("changed", run.Steps);

            using var index = new IndexOperation(Path.Combine(directory, "index"), profile, SplitsALeaf);
            Assert.Equal(held, index.Scan());
            foreach (var entry in held) Assert.Equal([entry], index.Lookup(entry));
            return ValueTask.CompletedTask;
        });
    }
}
