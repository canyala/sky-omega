using System.Reflection;
using Canyala.Mercury.Abstractions;
using Canyala.Mercury.Storage;

namespace Canyala.Mercury.CrashTarget;

/// <summary>
/// One index file, filled so that the next operation on it changes its pages in a known way (ADR-058 D8). The crash
/// target does the operation and is killed in it; IndexPageChangeTests, which compiles this file too, makes the files
/// and reads what is left.
/// </summary>
public sealed class IndexOperation : IDisposable
{
    public enum Change
    {
        /// <summary>An entry goes into a leaf with room, before all the others, which move.</summary>
        IntoALeaf,
        /// <summary>The root is a full leaf: it is split, and the tree gets a new root.</summary>
        SplitsTheRoot,
        /// <summary>A full leaf is split, and its parent has room.</summary>
        SplitsALeaf,
        /// <summary>A full leaf is split, so is its full parent, and the tree gets a new root.</summary>
        SplitsAnInnerPage,
        /// <summary>The first entry of a leaf is removed, and the others move. Cognitive only.</summary>
        OutOfALeaf,
    }

    private readonly StoreProfile _profile;
    private readonly HashAtomStore _atoms;
    private readonly TemporalQuadIndex? _cognitive;
    private readonly VersionedQuadIndex? _graph;
    private readonly MinimalQuadIndex? _minimal;

    public IndexOperation(string path, StoreProfile profile, Change change)
    {
        _profile = profile;
        // No term is read: the entries are numbers. The index asks for a store of atoms all the same.
        _atoms = new HashAtomStore(path + ".terms", bufferManager: null, HashAtomStore.DefaultMaxAtomSize,
            initialDataSize: 1L << 16, initialOffsetCapacity: 1L << 10, hashTableInitialCapacity: 1L << 10, bulkMode: false);
        // The whole file is mapped as one part, so that a page's address follows from its number.
        var size = change == Change.SplitsAnInnerPage ? 12L << 20 : 1L << 20;
        switch (profile)
        {
            case StoreProfile.Cognitive: _cognitive = new TemporalQuadIndex(path, _atoms, size); break;
            case StoreProfile.Graph: _graph = new VersionedQuadIndex(path, _atoms, size); break;
            default: _minimal = new MinimalQuadIndex(path, _atoms, size); break;
        }
    }

    // How many entries a full leaf and a full inner page hold.
    private int Leaf => _profile switch { StoreProfile.Cognitive => 185, StoreProfile.Graph => 371, _ => 584 };
    private int Inner => _profile switch { StoreProfile.Cognitive => 185, StoreProfile.Graph => 371, _ => 511 };

    /// <summary>
    /// How many entries, inserted in order, leave the file ready for the change. The first leaf splits at entry
    /// Leaf + 1, and the last leaf after that at each Leaf / 2 entries; each split puts one entry in the parent.
    /// </summary>
    private int Entries(Change change) => change switch
    {
        Change.IntoALeaf or Change.OutOfALeaf => Leaf * 3 / 4,
        Change.SplitsTheRoot => Leaf,
        Change.SplitsALeaf => Leaf + Leaf / 2,
        _ => Leaf + Inner * (Leaf / 2),
    };

    /// <summary>Fill a new file with entries 2, 4, 6 and so on. Nothing is flushed for each, as in a bulk load.</summary>
    public void Fill(Change change)
    {
        SetBulk(true);
        for (var i = 1; i <= Entries(change); i++) Insert(2 * i);
        SetBulk(false);
    }

    public void Do(Change change)
    {
        if (change == Change.OutOfALeaf) _cognitive!.RemovePeriod(0, 5, 7, 2, memorizedAt: 1);
        else if (change == Change.IntoALeaf) Insert(1);
        else Insert(2 * (Entries(change) - Leaf / 4) + 1);     // between two entries of the last leaf, which is full
    }

    private void Insert(long entry)
    {
        _cognitive?.BeginPeriod(0, 5, 7, entry, memorizedAt: 1);
        _graph?.NextVersion(0, 5, 7, entry, fromVersion: 0);
        _minimal?.NextVersion(5, 7, entry, fromVersion: 0);
    }

    private void SetBulk(bool on)
    {
        _cognitive?.SetDeferMsync(on);
        _graph?.SetDeferMsync(on);
        _minimal?.SetDeferMsync(on);
    }

    /// <summary>Every entry a scan gives, in the order it gives them.</summary>
    public List<long> Scan() => Read(-1);

    /// <summary>What a lookup of one entry gives: the entry, once, when the index holds it and can find it.</summary>
    public List<long> Lookup(long entry) => Read(entry);

    private List<long> Read(long tertiary)
    {
        var cursor = _cognitive?.Query(0, 5, 7, tertiary, TemporalQuery.Remembered)
            ?? _graph?.Query(0, 5, 7, tertiary)
            ?? _minimal!.Query(5, 7, tertiary);
        var found = new List<long>();
        while (cursor.MoveNext()) found.Add(cursor.Tertiary);
        return found;
    }

    private BTreeFile IndexFile
    {
        get
        {
            var index = (object?)_cognitive ?? (object?)_graph ?? _minimal!;
            return (BTreeFile)index.GetType().GetField("_file", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(index)!;
        }
    }

    /// <summary>Where the file begins in memory.</summary>
    public unsafe byte* Start => IndexFile.GetPagePointer<byte>(0);

    /// <summary>The file as a kill at this moment would leave it.</summary>
    public unsafe byte[] Content(int length) => new Span<byte>(Start, length).ToArray();

    public unsafe void Overwrite(byte[] content) => content.CopyTo(new Span<byte>(Start, content.Length));

    /// <summary>What an open does with the file's header: an unfinished change is taken back.</summary>
    public void ReadHeaderAgain() =>
        typeof(BTreeFile).GetMethod("LoadMetadata", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(IndexFile, [null]);

    public void Dispose()
    {
        _cognitive?.Dispose();
        _graph?.Dispose();
        _minimal?.Dispose();
        _atoms.Dispose();
    }
}
