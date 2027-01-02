# ADR-067: Every Confirmed Write Survives a Power Loss — A Commit Flushes the Log, and the Store's Files Change Only at a Checkpoint

## Status

**Status:** Proposed — 2026-11-21

Drafted from the measurement of why Mercury.Tests takes up to 15 times longer on the Windows CI runners. Rewritten
2027-01-02 as a proposal, once the promise below was chosen (the former Q1, answered by Martin). Tried in a scratch
build on zbook; nothing in Mercury is changed.

## The promise

**Every write Mercury has confirmed survives a power loss, and the store opens whole.**

- *Confirmed* means that the call returned: an insert, a delete, a batch's commit, a SPARQL Update.
- *Whole* means that the indexes agree, the text search finds every literal it should, and the store takes writes.
- A write that was not confirmed is there whole or not at all.

The promise holds for Cognitive, Graph and Minimal stores. A bulk load keeps its own rule: one that is interrupted is
done again. It rests on two things that the disk must give: a flush that returns has reached permanent storage, and a
sector of 512 bytes is written whole or not at all.

## Why

Mercury does not keep the promise today, and pays for it all the same.

- **It is not kept.** In a simulated power loss (below), today's version was whole after 951 of 2,045 losses. In the
  others the indexes disagreed, an index held entries twice, or the text search missed literals. ADR-058 D8 protects a
  page from a killed process, not from a power loss: the page and its before-image go to the disk in the same flush.
- **It is paid for.** Every change of an index page flushes that index's whole file. A batch of N quads waits for
  4N + 4 flushes, and a single insert for 8.

## Context

### What a session write flushes (measured on zbook, 2026-11-21)

- `BTreeFile` opens an index file with `FileOptions.WriteThrough` (`BTreeFile.cs`, the constructor) and maps it.
  `FlushPage` flushes every extent of the mapping, the whole file, unless `DeferMsync` is set; the index classes call it
  after each page write (`TemporalQuadIndex`: insert, end, continue and remove a period; the Graph, Minimal and
  Reference indexes likewise).
- `CommitBatch` writes the log's commit and `fsync`s it, then applies the batch to the four indexes, one quad at a
  time: each quad's insert into each index flushes that index's file.
- The atom store is made durable before the commit that refers to it (ADR-058 D6): three flushes per commit.
- Counted with strace on ext4: a batch of 100 quads made 403 more `msync` calls than an empty batch, about 1.1 ms each,
  and the batch took 540 ms; 100 single inserts made 700 `msync` and 99 `fsync`. An `msync` with `MS_SYNC` is a
  device flush, as an `fsync` is.

| A write | Log `fsync` | Index flushes | Atom-store flushes | In all |
|---|---|---|---|---|
| One insert | 1 | 4 | 3 | 8 |
| A batch of N quads | 1 | 4N | 3 | 4N + 4 |

### What it costs (a micro-benchmark of store operations, medians: [`tools/probes/runner-flush-cost`](../../../tools/probes/runner-flush-cost/README.md))

| | zbook, tmpfs | omega-windows, VM disk | zbook, ext4 |
|---|---|---|---|
| One flush to disk | 0.00 ms | 0.16 ms | 1.9 ms |
| One insert | 0.05 ms | 0.9 ms | 9.1 ms |
| A batch of 100 inserts | 3.7 ms | 38 ms | 538 ms |
| Create a store | 0.5 ms | 4.6 ms | 26 ms |
| Reopen a store | 0.4 ms | 35 ms | 11 ms |

On ext4 over 99% of a batch's time is spent waiting on flushes: about 190 quads a second, where the page cache alone
allows over 25,000. Not measured: whether one flush of a large production index file costs more than one of a 64 MB
test file.

### What it does to the tests

- Mercury.Tests on zbook, the same commit (`c088d2d8`): 208 s with the temporary directory on tmpfs, 1,117 s on ext4.
  Twelve test classes carry 83% of the increase; `PruningTests` alone 38% (3.7 s to 347 s).
- On omega-windows, whose virtual disk flushes cheaply, the suite takes 3 min 35 s. On the CI runners: Linux x64 9 to
  13 min, Windows arm64 39 to 85 min, Windows x64 up to its 90-minute limit.
- The step in CI's Linux durations on 2026-11-14 (5 to 10 min) is `33e7701c`, ADR-061 P1. It did not make a write
  dearer (one insert 9.0 ms before and after, a batch of 100 421 and 519 ms); it added 48 tests that write and replay
  logs, 38 s on tmpfs and 108 s on ext4.

### History

- **April 2026, bulk load and rebuild** (1.7.9, 1.7.15, 1.7.20; `docs/validations/bulk-load-gradient-2026-04-17.md`,
  `full-pipeline-gradient-2026-04-19.md`). The same finding, that a flush covers the whole mapping and not a page. Bulk
  load and rebuild defer their flushes to one at the end (`DeferMsync`). Session writes kept a flush per page write on
  purpose: "cognitive-mode writes keep it false" (`BTreeFile.DeferMsync`). This ADR revisits that choice.
- **ADR-031** found that a 14-minute Dispose blamed on `msync` was the predicate statistics; flushing a mapping with no
  dirty pages is cheap.
- **ADR-058** (2026-11-04) made the log, `fsync`ed at each commit, and the checkpoint the durable record: the checkpoint
  persists the indexes and the atom store before it truncates the log (D1, D2), and an open replays the log (D4).
  Durability does not depend on shutdown (D5). The atoms are durable before the commit that refers to them (D6).

### What the flush per page write protects

- **A killed process** (SIGKILL, the out-of-memory killer, a crash): nothing. The page cache keeps every write to a
  mapped page, and the operating system writes it back. ADR-058's replay restores what the log committed.
- **A power loss or a kernel hang** (elite hung on 2026-10-31): pages that were written and not flushed may or may not
  be on disk, in any order. With a flush after each page write, an index on disk holds every operation up to the one in
  flight; that one may be torn, a split half written, for instance. The log's records name quads, not pages, so
  replaying them does not repair a torn page.
- **No test loses the power.** ADR-058's recovery tests kill a process; none discards the page cache or tears a write.
- **On macOS and Windows a flush of a mapping does not reach the disk itself.** .NET's `Flush(true)` on a file asks the
  drive to empty its cache (`F_FULLFSYNC`, `FlushFileBuffers`); its flush of a mapped view is `msync` and
  `FlushViewOfFile` alone (read in .NET 10's source). There, a commit can be on the disk before the text it names.

### What the field does

The established design writes the log at a commit, writes the data pages back lazily, flushes them at a checkpoint, and
has a way to repair a page that a power loss tore (not measured in Mercury; each is the system's documented design):

- **PostgreSQL:** the log holds a whole page image the first time a page changes after a checkpoint
  (`full_page_writes`). Recovery starts every torn page from that image.
- **SQLite in WAL mode:** the log holds whole page frames; a checkpoint copies them into the database.
- **InnoDB:** the doublewrite buffer, a second copy of each page written before the page itself.
- **LMDB:** copy-on-write pages, never overwritten while live, and two meta pages; a commit flushes the new pages and
  then a meta page. There is no torn tree to repair.

Mercury has the first half of that design: a commit flushes the log, and a checkpoint persists the pages. It lacks the
second, a repair for a torn page.

## Decision (proposed)

**D1. The files change only at a checkpoint.** An index page that is changed is copied into memory first, and the copy
is changed. Reads look for a page among the copies, then in the mapped file. So between two checkpoints the index files
stay as the last checkpoint left them, and nothing the operating system writes back early can tear them.

**D2. A commit is one flush, of the log.** An insert waits for one flush, and so does a batch, whatever its size.

**D3. The log holds the text.** The text of a new atom is logged in the transaction that first uses it, before the
first record that names it. ADR-058 D6 is replaced: the atom files need no flush at a commit. Atoms are only added,
never changed, so replaying them puts each where it was, with the same number.

**D4. The log ends at the first record that is not whole.** Three rules follow:
- An all-zero record is not whole. Today it counts as valid, and a batch whose opening record was lost is then read as
  single confirmed writes.
- A commit record says how many records its transaction has. A transaction with another number did not happen.
- What an unfinished transaction left in the log is removed when the store opens. Today it can stay, and the next
  transaction gets the same number.

The checksum of a record is today an exclusive-or of its fields, which two equal changes cancel. It becomes a CRC.

**D5. A checkpoint writes a second copy first.** In this order, each step flushed before the next:
1. the atoms, and after them the header that says how many there are;
2. one file, `checkpoint.pages`, with every changed page and a checksum over the whole;
3. the pages, in their places;
4. the log's checkpoint mark, and the log is cut.

At an open, a second copy that is whole is put in place again, and then the log is replayed. One that is not whole is
ignored: no page had been written yet. Doing either twice changes nothing, so a second power loss during the open does
no harm.

**D6. The search index follows the same rule.** Its additions are held in memory until the checkpoint. New lists go
where nothing points yet, and the few bytes that make them count go through the second copy.

**D7. Files are flushed through their handles.** A checkpoint writes pages with ordinary file writes and `Flush(true)`.
The files that stay mapped for writing, the atoms and the search index, get the same flush after the mapping's own.

**D8. A checkpoint is also made when 4,096 pages are held** (64 MB), besides today's 60 seconds and 16 MB of log. One
batch that holds more writes its pages out midway, through the second copy, and leaves the log uncut.

**D9. A killed process and a power loss become one case.** ADR-058 D8's before-images are no longer written. A store
that still holds some from an older Mercury gets them put back at its first open. The flush of a file after each page
write goes, and with it `DeferMsync` in session writes.

## What was tried

A scratch build at `d6cc5be1` has D1 to D6 for Cognitive and Graph stores.

### The power loss

The test loses the power at any flush, or just after a confirmed write. Each sector changed since its file was last
flushed is then old or new, by chance. The store is opened from that, compared with every confirmed write, written to
and opened again. In about four of ten losses the power is lost a second time, while the store recovers.

| | Losses | Store whole |
|---|---|---|
| Today's version | 2,045 | 951 |
| The trial | 2,629 | 2,629 |
| The trial without the second copy (Graph) | 238 | 230 |
| The trial without the count in D4 | 413 | 413 |

The last row means that the test has not met the case the count is for: the log is cut, the power is lost before the cut
reaches the disk, and the rest of an unfinished batch is back after the gap. The build needs a test that makes that case
by hand. In an earlier run, today's version ended the process with an access violation.

The order in D3 and D4's rule on all-zero records were failures in the trial first. D4's rule on what is left in the log
comes from reading the code.

### The cost (zbook, ext4 on NVMe, a store of 20,000 quads; medians, batches and checkpoints once)

| | Cognitive, today | Cognitive, trial | Graph, today | Graph, trial |
|---|---|---|---|---|
| One insert | 6.9 ms | 2.0 ms | 4.8 ms | 1.9 ms |
| A batch of 100 | 350 ms | 22 ms | 203 ms | 23 ms |
| A batch of 10,000 | 34.0 s | 1.5 s | 23.7 s | 1.6 s |
| The checkpoint after it | 19 ms | 97 ms | 32 ms | 70 ms |
| Pages held after it | | 551 (9 MB) | | 266 (4 MB) |

- **Open after a kill:** 0.9 s with the log of a batch of 10,000, both versions, on Cognitive. The log is three times
  as large (2.3 MB for 0.8 MB), since it holds the text. By that measure a full log of 16 MB is replayed in about 6 s
  (reckoned, not measured). A clean open takes 3 ms.
- **Reading:** on Cognitive the same within the spread between runs. On Graph, lookups were up to a fifth slower.
- **Most of what is left of a batch** is the work on the search index, not the disk.

### Not tried

Minimal stores; `Clear`, rebuild and pruning; the atoms' table growing under a power loss; a batch beyond 4,096 pages;
macOS and Windows; a large store; a real power cut. Mercury's own test suites were not run on the trial.

## How it is tested

The simulated power loss becomes part of Mercury.Tests. It needs one seam, a notice before and after each flush, and no
special disk or rights, so it runs on every platform in the ordinary suite. Each protection is taken away once, and the
test must then fail. It can only show what its model of a disk allows. A real cut, a virtual machine stopped while it
writes, is done by hand before the release that carries this.

## Not chosen

- **As now, or one flush of each index per commit:** neither repairs a torn page, so neither keeps the promise.
- **Page images in the log** (PostgreSQL, SQLite): every page needs its image on the disk before its first change,
  because a mapped page can be written back at any moment. That is a flush per page again.
- **Pages never overwritten** (LMDB): no second copy, but each insert rewrites the path to the root, and the leaves'
  links to each other would go. It is another tree, not a change to this one.
- **The operating system's private mapping:** Windows reserves memory for the whole file, and Linux can refuse a mapping
  larger than memory.

## What it costs

- A checkpoint writes each changed page twice, and takes longer than today.
- Changed pages take memory: up to about 64 MB, and the search index's additions come on top of that.
- A machine that loses power replays up to 60 seconds of writes at the next open, as after a killed process today.
- It touches the core of the store: the page file, the log, the atoms, the search index and the checkpoint.

## Open

- **Q1. Older versions.** A Mercury without this does not know the second copy. Proposed: a store that this Mercury has
  written to says so in its schema file, and an older Mercury refuses it. To be checked against what 1.13.0 does.
- **Q2. A new file's name.** On Linux a new file's entry in its directory needs a flush of the directory, which .NET
  does not offer. It concerns creating a store, and the atoms' table when it grows.
- **Q3. Readers.** A held page is freed at a checkpoint, which waits for the readers as today. That no cursor keeps a
  page past its lock (ADR-066) is to be shown, not assumed.
- **Q4. The statistics.** Every checkpoint reads a whole index for the query planner. On a large store that outweighs
  everything above; it is not part of this decision.

Measured before (the former Q5 and Q6): a new page's view flush costs about 1.5 times as much with
`FileOptions.WriteThrough`, and the Windows runners' slow C: is what makes the suite slow there, not Defender (run
45013340358, [`tools/probes/runner-flush-cost`](../../../tools/probes/runner-flush-cost/README.md)).

## Steps

1. The simulated power loss, written first and seen to fail on today's code.
2. The log: the three rules of D4, the CRC and the text (D3).
3. Held pages and the second copy, for all three profiles (D1, D5, D7, D8).
4. The search index (D6).
5. `Clear`, rebuild, pruning and the growth of the files, each under the simulated loss.
6. The before-images and the flushes that are no longer needed are removed (D9).
7. All platforms, the cost measured again, a run on copies of real stores, and the real cut.

## References

- [ADR-058](ADR-058-wal-replay-restores-consistent-store.md): the log replayed at an open; the checkpoint persists.
- [ADR-031](ADR-031-read-only-session-fast-path.md): the Dispose that was not `msync`.
- [ADR-063](ADR-063-an-index-file-grows-by-extents.md) D3: a flush covers every extent.
- [ADR-029](ADR-029-store-profiles.md): the profiles, bulk mode and `SetDeferMsync`.
- `docs/validations/bulk-load-gradient-2026-04-17.md`, `docs/validations/full-pipeline-gradient-2026-04-19.md`.
- [Limit: Mercury.Tests on the Windows runners](../../limits/mercury-tests-windows-duration.md).
