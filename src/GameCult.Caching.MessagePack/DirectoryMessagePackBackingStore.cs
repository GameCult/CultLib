using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MessagePack;

namespace GameCult.Caching.MessagePack;

// A small hot manifest indexes the store; each record lives in one cold content-addressed page.
public sealed class DirectoryMessagePackBackingStore : CacheBackingStore
{
    private const string OwnerMarkerFileName = ".store-owner";
    private static readonly StringComparison ManifestPathComparison =
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    // The two manifest headers; the shared header decision names them.
    private static readonly string IndexedFormatVersion = HeaderFor(holdsIds: false, existingHeader: null, wholeStore: true, directoryStore: true);
    private static readonly string IndexedFormatVersionWithIds = HeaderFor(holdsIds: true, existingHeader: null, wholeStore: true, directoryStore: true);
    // An unleased load that has not settled after this many attempts throws.
    private const int UnleasedLoadAttempts = 5;
    private readonly FileInfo _manifestFile;
    private readonly DirectoryInfo _recordDirectory;
    private readonly bool _hasCustomRecordDirectory;
    private readonly ConcurrentDictionary<string, bool> _dirtyKeys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _deletedKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _hydratedKeys = new(StringComparer.Ordinal);

    public DirectoryMessagePackBackingStore(string manifestPath, string? recordDirectoryPath = null, bool readOnly = false)
        : base(readOnly)
    {
        if (string.IsNullOrWhiteSpace(manifestPath))
        {
            throw new ArgumentException("Manifest path must be non-empty.", nameof(manifestPath));
        }

        _manifestFile = new FileInfo(manifestPath);
        var defaultRecordDirectory = Path.GetFullPath(DefaultRecordDirectoryPath(manifestPath));
        var resolvedRecordDirectory = Path.GetFullPath(recordDirectoryPath ?? defaultRecordDirectory);
        _recordDirectory = new DirectoryInfo(resolvedRecordDirectory);
        _hasCustomRecordDirectory = !string.Equals(resolvedRecordDirectory, defaultRecordDirectory, ManifestPathComparison);
    }

    public static string DefaultRecordDirectoryPath(string manifestPath) => manifestPath + ".records";

    // Test seam: runs between an unleased load's manifest read and its page reads.
    internal Action? UnleasedManifestRead { get; set; }

    public override string ToString() => _manifestFile.FullName;

    public override void PullAll() => Held(PullAllCore);

    private void PullAllCore()
    {
        var traceStartup = string.Equals(
            Environment.GetEnvironmentVariable("CULTCACHE_TRACE_STARTUP_PHASES"),
            "1",
            StringComparison.Ordinal);
        var startupPhase = Stopwatch.StartNew();
        void Trace(string phase)
        {
            if (traceStartup)
                Console.WriteLine($"CultCache directory-pull phase {phase} took {startupPhase.Elapsed.TotalMilliseconds:0.###}ms.");
            startupPhase.Restart();
        }

        var reports = new List<CultSchemaMigrationReport>();
        var loaded = new Dictionary<string, CultStoredDocument>(StringComparer.Ordinal);
        var foreign = new List<CultForeignRecord>();
        var versions = new Dictionary<string, string>(StringComparer.Ordinal);
        LoadManifestPages(null, loaded, reports, foreign, Trace, versions);

        bool Staged(string key) => _dirtyKeys.ContainsKey(key) || _deletedKeys.ContainsKey(key);
        var arrived = loaded
            .Where(pair => !Staged(pair.Key) &&
                           (!Entries.TryGetValue(pair.Key, out var existing) ||
                            !SameStoredIdentity(existing.StoredVersion, pair.Value.StoredVersion)))
            .Select(pair => pair.Value)
            .ToArray();
        var departed = _hydratedKeys
            .Where(key => !loaded.ContainsKey(key) && !Staged(key) && Entries.ContainsKey(key))
            .Select(key => Entries[key])
            .ToArray();
        if (arrived.Length > 0 || departed.Length > 0)
            Loaded?.Invoke(arrived, departed);

        // Adopted only once the cache admitted the load; a refused load leaves the store's durable view untouched.
        foreach (var stored in departed)
            Entries.TryRemove(stored.Key.Value, out _);
        _hydratedKeys.RemoveWhere(key => !loaded.ContainsKey(key) && !Staged(key));
        foreach (var stored in arrived)
            Entries[stored.Key.Value] = stored;
        foreach (var key in loaded.Keys)
            _hydratedKeys.Add(key);
        ReadAllVersions(versions);

        SetLastSchemaMigrationReports(reports);
        SetForeignRecords(foreign);
        IsDirty = !_dirtyKeys.IsEmpty || !_deletedKeys.IsEmpty;
        Trace("publish");
    }

    // The one load of manifest pages, for the whole store (key null) or one record: under the lease, with the moved-manifest retry.
    // It reads only; adopting what it loaded is the caller's. A whole-store load (key null) also fills versions with every manifest
    // record's version, claimed and foreign: what the store held when it was read.
    private void LoadManifestPages(
        string? key,
        Dictionary<string, CultStoredDocument> loaded,
        List<CultSchemaMigrationReport> reports,
        List<CultForeignRecord> foreign,
        Action<string> trace,
        Dictionary<string, string>? versions = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            loaded.Clear();
            reports.Clear();
            foreign.Clear();
            versions?.Clear();
            // Only pages named by the manifest read under the lease are loaded; orphaned pages are never loaded. With no
            // lock to lease (none created yet, or a store copied without it) a writer may commit mid-load, so an unleased
            // load stands only if its manifest is still current; if the manifest moved it reloads, under the lease the
            // writer created. A page that fails under an unmoved manifest is corruption, not a race.
            using var lease = AcquireCommitLease(wait: true, create: false);
            var manifestBytes = ReadManifestBytes();
            var (manifest, _) = ParseManifest(manifestBytes);
            trace($"manifest records={manifest.Records.Length}");
            if (key == null)
            {
                foreach (var record in manifest.Records)
                    versions?.TryAdd(record.Key, VersionOf(record.Payload));
            }

            try
            {
                if (lease == null)
                    UnleasedManifestRead?.Invoke();
                LoadRecordPages(
                    manifest.Records.Where(record => key == null || string.Equals(record.Key, key, StringComparison.Ordinal))
                        .OrderBy(record => record.Key, StringComparer.Ordinal).ToArray(),
                    manifest.SchemaCatalog,
                    loaded,
                    reports,
                    foreign);
                if (lease != null || !ManifestMoved(manifestBytes))
                {
                    trace($"indexed-pages loaded={loaded.Count}");
                    break;
                }
            }
            catch (Exception exception) when (lease == null && IsTornGeneration(exception))
            {
                // The re-read stays out of the filter: an exception thrown inside a filter is swallowed as false.
                if (!ManifestMoved(manifestBytes))
                    throw;
                if (attempt == UnleasedLoadAttempts)
                    throw Unsettled(exception);
                continue;
            }

            if (attempt == UnleasedLoadAttempts)
                throw Unsettled(null);
        }
    }

    // The record at a key as its page holds it now, decoded fresh and stamped with VersionOf its manifest payload, the version
    // CommitBatch compares. Null when none is there or it is foreign. Touches no entry, hydration, report or foreign list of the
    // store, and raises nothing.
    internal override CultStoredDocument? ReadDurable(string key) => Held(() =>
    {
        var loaded = new Dictionary<string, CultStoredDocument>(StringComparer.Ordinal);
        LoadManifestPages(key, loaded, new List<CultSchemaMigrationReport>(), new List<CultForeignRecord>(), _ => { });
        return loaded.TryGetValue(key, out var stored) ? stored : null;
    });

    // Variants wait for the directory store's own cut; until then it refuses one rather than persist a resolved view as a plain page.
    private static void RefuseVariant(CultStoredDocument entry)
    {
        if (entry.Variant != null)
            throw new NotSupportedException(
                $"Record '{entry.Key.Value}' is a variant of '{entry.Variant.BaseKey}'; the directory store does not hold document variants yet.");
    }

    public override void Push(CultStoredDocument entry)
    {
        ThrowIfReadOnly();
        RefuseVariant(entry);
        Held(() =>
        {
            Entries[entry.Key.Value] = entry;
            _dirtyKeys[entry.Key.Value] = true;
            _deletedKeys.TryRemove(entry.Key.Value, out _);
            IsDirty = true;
        });
    }

    public override void Delete(CultStoredDocument entry)
    {
        ThrowIfReadOnly();
        Held(() =>
        {
            Entries.TryRemove(entry.Key.Value, out _);
            _dirtyKeys.TryRemove(entry.Key.Value, out _);
            _deletedKeys[entry.Key.Value] = true;
            IsDirty = true;
        });
    }

    public override CultCommitOutcome CommitBatch(CultCommitRequest request, bool wait)
    {
        ThrowIfReadOnly();
        foreach (var entry in request.Upserts)
            RefuseVariant(entry);
        return Held(() =>
        {
            Directory.CreateDirectory(_manifestFile.DirectoryName!);
            using var commitLease = AcquireCommitLease(wait, create: true);
            if (commitLease == null)
                return CultCommitOutcome.Contended;
            var (manifest, catalogBytes) = ReadManifest();
            if (request.HasConditions && !request.ConditionsHold(
                    manifest.Records.ToDictionary(record => record.Key, record => VersionOf(record.Payload), StringComparer.Ordinal), Entries.Values, ForeignRecords))
                return CultCommitOutcome.Mismatch;

            RefuseUndeclaredOnDisk(
                manifest,
                request.Upserts.Concat(request.Deletes).Select(entry => entry.Key.Value).Concat(request.Checks).Concat(StagedKeys),
                request.Upserts,
                request.Deletes,
                request.Checks);
            if (request.Upserts.Count == 0 && request.Deletes.Count == 0 && !IsDirty)
            {
                // Nothing to write: the batch only judged keys it does not hold.
                MarkFlushSucceeded();
                return CultCommitOutcome.Committed;
            }

            RefuseWriteIntoMovedManifest(
                manifest,
                request.Upserts,
                StagedKeys.Concat(request.Upserts.Select(entry => entry.Key.Value)).Concat(request.Deletes.Select(entry => entry.Key.Value)));

            var previousEntries = Entries.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            var previousDirtyKeys = _dirtyKeys.Keys.ToArray();
            var previousDeletedKeys = _deletedKeys.Keys.ToArray();
            var wasDirty = IsDirty;
            CultPersistedRecord[] durableRecords;
            try
            {
                foreach (var entry in request.Deletes)
                {
                    Entries.TryRemove(entry.Key.Value, out _);
                    _dirtyKeys.TryRemove(entry.Key.Value, out _);
                    _deletedKeys[entry.Key.Value] = true;
                }
                foreach (var entry in request.Upserts)
                {
                    Entries[entry.Key.Value] = entry;
                    _dirtyKeys[entry.Key.Value] = true;
                    _deletedKeys.TryRemove(entry.Key.Value, out _);
                }
                IsDirty = true;
                durableRecords = WriteGeneration(manifest, catalogBytes);
            }
            catch
            {
                Entries.Clear();
                foreach (var pair in previousEntries)
                    Entries[pair.Key] = pair.Value;
                _dirtyKeys.Clear();
                foreach (var key in previousDirtyKeys)
                    _dirtyKeys[key] = true;
                _deletedKeys.Clear();
                foreach (var key in previousDeletedKeys)
                    _deletedKeys[key] = true;
                IsDirty = wasDirty;
                throw;
            }

            DeleteUnreferencedRecordPages(durableRecords);
            return CultCommitOutcome.Committed;
        });
    }

    public override void PushAll(bool soft)
    {
        ThrowIfReadOnly();
        Held(() =>
        {
            if (!IsDirty && StagedChecks.Count == 0)
                return;

            Directory.CreateDirectory(_manifestFile.DirectoryName!);
            using var commitLease = AcquireCommitLease(wait: true, create: true);
            var manifestBytes = ReadManifestBytes();
            var (manifest, catalogBytes) = ParseManifest(manifestBytes);
            // A soft flush writes only where no manifest is: the reader's answer (null is absent), not a second look at the path.
            // A manifest it read stays as it is, its staged writes staged.
            if (soft && manifestBytes != null)
                return;
            RefuseUndeclaredOnDisk(manifest, StagedKeys, Array.Empty<CultStoredDocument>(), Array.Empty<CultStoredDocument>(), Array.Empty<string>());
            if (IsDirty)
            {
                RefuseWriteIntoMovedManifest(manifest, Array.Empty<CultStoredDocument>(), StagedKeys);
                var durableRecords = WriteGeneration(manifest, catalogBytes);
                DeleteUnreferencedRecordPages(durableRecords);
            }
            else
                MarkFlushSucceeded();
        });
    }

    // Every key the next flush or commit judges: the staged writes and removals, and the staged checks.
    private IEnumerable<string> StagedKeys => _deletedKeys.Keys.Concat(_dirtyKeys.Keys).Concat(StagedChecks);

    // A writable store judges a removal of a key its cache does not hold at its next flush or commit, under the commit lease
    // (StageChecks); a read-only store has neither, so it answers from its view and never creates the lease.
    protected internal override void RefuseRemovalOfUndeclared(IReadOnlyCollection<string> keys)
    {
        if (IsReadOnly)
            base.RefuseRemovalOfUndeclared(keys);
        else
            StageChecks(keys);
    }

    // A read-only store answers a batch's checks from its view and never creates the lease; a writable one reads the manifest
    // under the commit lease.
    protected internal override CultCommitOutcome JudgeChecks(IReadOnlyCollection<string> keys, bool wait)
    {
        if (IsReadOnly)
            return base.JudgeChecks(keys, wait);
        return Held(() =>
        {
            using var commitLease = AcquireCommitLease(wait, create: true);
            if (commitLease == null)
                return CultCommitOutcome.Contended;
            RefuseUndeclaredOnDisk(ReadManifest().Snapshot, keys, Array.Empty<CultStoredDocument>(), Array.Empty<CultStoredDocument>(), Array.Empty<string>());
            return CultCommitOutcome.Committed;
        });
    }

    // A manifest record no registered type claims, listed at the version its index record names.
    private CultForeignRecord? ForeignAt(CultPersistedRecord record, IReadOnlyCollection<CultSchemaCatalogEntry> catalog) =>
        Foreign(record, catalog, VersionOf(record.Payload));

    // The manifest's other records stay as they are, foreign and read-only ones included; a write that would replace or remove a
    // record the manifest holds that the writer does not own is refused before any page is written, by the one rule every
    // store shares (CacheBackingStore.UndeclaredAt, CacheBackingStore.RefuseUndeclaredOnDisk). The refused records reload as a
    // pull loads them. A key is owned by the entry the write puts there: the batch's upsert, or the staged document. A key it
    // removes (the batch's deletes, the staged deletes) or only checks goes to the registry's removal rule.
    private void RefuseUndeclaredOnDisk(CultPersistedStoreSnapshot currentManifest, IEnumerable<string> written, IReadOnlyList<CultStoredDocument> upserts, IReadOnlyList<CultStoredDocument> deletes, IEnumerable<string> checks)
    {
        CultPersistedRecord? HeldAt(string key) =>
            currentManifest.Records.FirstOrDefault(record => string.Equals(record.Key, key, StringComparison.Ordinal));
        var batch = upserts.ToDictionary(entry => entry.Key.Value, entry => entry.Descriptor, StringComparer.Ordinal);
        CultSchemaCatalogEntry? WrittenAt(string key) =>
            batch.TryGetValue(key, out var descriptor) ? descriptor.ToCatalogEntry()
            : _dirtyKeys.ContainsKey(key) && Entries.TryGetValue(key, out var staged) ? staged.Descriptor.ToCatalogEntry()
            : null;
        RefuseUndeclaredOnDisk(
            written,
            currentManifest.SchemaCatalog,
            HeldAt,
            WrittenAt,
            deletes.Select(entry => entry.Key.Value).Concat(checks),
            key => DurableAt(currentManifest, key),
            key => ForeignAt(currentManifest, key),
            key =>
            {
                Unstage(key);
                if (HeldAt(key) is { } held)
                    Wrote(key, VersionOf(held.Payload));
                else
                    Forgot(key);
            });
    }

    // The record at a key as the manifest holds it, decoded as a load would; null when none, or when no registered type claims it.
    private CultStoredDocument? DurableAt(CultPersistedStoreSnapshot manifest, string key) =>
        manifest.Records.FirstOrDefault(record => string.Equals(record.Key, key, StringComparison.Ordinal)) is { } held &&
        Foreign(held, manifest.SchemaCatalog, VersionOf(held.Payload)) == null
            ? LoadPage(held, manifest.SchemaCatalog, out _, out _)
            : null;

    private CultForeignRecord? ForeignAt(CultPersistedStoreSnapshot manifest, string key) =>
        manifest.Records.FirstOrDefault(record => string.Equals(record.Key, key, StringComparison.Ordinal)) is { } held
            ? ForeignAt(held, manifest.SchemaCatalog)
            : null;

    private void Unstage(string key)
    {
        _dirtyKeys.TryRemove(key, out _);
        _deletedKeys.TryRemove(key, out _);
        IsDirty = !_dirtyKeys.IsEmpty || !_deletedKeys.IsEmpty;
    }

    // A write that lands a record of a type with a unique index, in the batch or already staged, lands only while the manifest it
    // read under the commit lease is the one this store last read or wrote, whichever record moved (the one rule every store
    // shares, CacheBackingStore.RefuseWriteIntoMovedStore). Variants are refused earlier, so only the unique-index arm applies.
    private void RefuseWriteIntoMovedManifest(CultPersistedStoreSnapshot manifest, IEnumerable<CultStoredDocument> upserts, IEnumerable<string> writeKeys) =>
        RefuseWriteIntoMovedStore(
            () => manifest.Records.ToDictionary(record => record.Key, record => VersionOf(record.Payload), StringComparer.Ordinal),
            gated: WritesUniqueIndex(
                upserts.Select(entry => entry.Descriptor.SchemaId)
                    .Concat(_dirtyKeys.Keys.Select(key => Entries.TryGetValue(key, out var staged) ? staged.Descriptor.SchemaId : null).OfType<string>())),
            writeKeys,
            key => DurableAt(manifest, key),
            key => ForeignAt(manifest, key),
            Unstage);

    // Runs under the commit lease: pages first, then the manifest that names them.
    private CultPersistedRecord[] WriteGeneration(CultPersistedStoreSnapshot currentManifest, IReadOnlyDictionary<CultSchemaCatalogEntry, byte[]> catalogBytes)
    {
        CultStoreLinks.Refuse(_recordDirectory.FullName);
        Directory.CreateDirectory(_recordDirectory.FullName);
        EnsureRecordDirectoryOwnership();
        var currentIndex = currentManifest.Records.ToDictionary(record => record.Key, record => record, StringComparer.Ordinal);
        var replaced = currentManifest.Records.ToDictionary(record => record.Key, record => record.StoredAt, StringComparer.Ordinal);
        foreach (var key in _deletedKeys.Keys)
            currentIndex.Remove(key);
        foreach (var key in _dirtyKeys.Keys)
        {
            if (Entries.TryGetValue(key, out var stored))
                currentIndex[key] = ToIndexRecord(stored);
        }

        var keysToWrite = _dirtyKeys.Keys
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
        var pendingUpdates = new List<(CultStoredDocument Stored, string StoredAt, string StoredVersion, string StoredSchemaId)>(keysToWrite.Length);
        foreach (var key in keysToWrite)
        {
            if (!Entries.TryGetValue(key, out var stored))
            {
                continue;
            }

            // A record this write replaces is stored later than it: the one re-mint every store kind shares (StoredAtOver).
            // Compute target metadata on a snapshot first and apply to Entries only after WriteManifest succeeds.
            var targetStoredAt = replaced.TryGetValue(key, out var replacedAt)
                ? StoredAtOver(stored.StoredAt, replacedAt)
                : stored.StoredAt;
            var record = ToPersistedRecord(stored, document =>
                CultDocumentMessagePackSerialization.SerializeUntyped(
                    document,
                    stored.Descriptor.DocumentType,
                    Registry));
            record.StoredAt = targetStoredAt;
            var pagePayload = CultDocumentMessagePackSerialization.SerializePersistedRecord(record);
            var indexRecord = ToContentAddressedIndexRecord(record, pagePayload);
            var targetVersion = VersionOf(indexRecord.Payload);
            var targetSchemaId = stored.Descriptor.SchemaId;
            currentIndex[key] = indexRecord;
            WriteFileAtomically(
                ContentAddressedRecordPath(indexRecord),
                pagePayload);
            pendingUpdates.Add((stored, targetStoredAt, targetVersion, targetSchemaId));
        }

        // The catalog and the header follow the shared write rules: the registered entry publishes only the ids this write put a record
        // under, every other record and entry stays as the manifest holds it.
        var written = keysToWrite.Where(key => Entries.ContainsKey(key)).ToHashSet(StringComparer.Ordinal);
        var targetCatalog = CultSchemaCatalogEntry.Derive(
                currentIndex.Values,
                written.Select(key => Entries[key].Descriptor).Distinct().Select(descriptor => descriptor.ToCatalogEntry()).ToArray(),
                currentManifest.SchemaCatalog)
            .OrderBy(entry => entry.SchemaName, StringComparer.Ordinal)
            .ThenBy(entry => entry.SchemaId, StringComparer.Ordinal)
            .ToArray();

        var holdsIds = written.ToDictionary(key => key, key => Entries[key].HoldsIds, StringComparer.Ordinal);
        var header = HeaderForWrite(
            currentManifest.FormatVersion,
            holdsIds.Values.Select(holds => (bool?)holds).ToArray(),
            copiesAny: currentIndex.Values.Any(record => !written.Contains(record.Key)),
            copiedHoldIds: false, // only C# writes a directory store, and it marks by content
            directoryStore: true,
            holdsVariants: false);
        var indexRecords = currentIndex.Values
            .OrderBy(record => record.Key, StringComparer.Ordinal)
            .ToArray();
        WriteManifest(targetCatalog, catalogBytes, indexRecords, header);

        // The manifest now holds the new generation; apply in-memory metadata updates only after it landed.
        foreach (var (stored, targetStoredAt, targetVersion, targetSchemaId) in pendingUpdates)
        {
            stored.StoredAt = targetStoredAt;
            stored.StoredVersion = targetVersion;
            stored.StoredSchemaId = targetSchemaId;
            Wrote(stored.Key.Value, targetVersion);
        }
        foreach (var key in _deletedKeys.Keys)
            Forgot(key);
        _dirtyKeys.Clear();
        _deletedKeys.Clear();
        MarkFlushSucceeded();

        return indexRecords;
    }

    // The index records are this store's own and are encoded from their fields; a catalog entry the manifest already held is written
    // as the slice it held, one the writer built is encoded.
    private void WriteManifest(
        CultSchemaCatalogEntry[] catalog,
        IReadOnlyDictionary<CultSchemaCatalogEntry, byte[]> catalogBytes,
        CultPersistedRecord[] index,
        string header) =>
        WriteFileAtomically(
            _manifestFile.FullName,
            CultDocumentMessagePackSerialization.SerializeStore(
                header,
                catalog.Select(entry => catalogBytes.TryGetValue(entry, out var held) ? held : CultDocumentMessagePackSerialization.SerializeCatalogEntry(entry)).ToArray(),
                index.Select(CultDocumentMessagePackSerialization.SerializePersistedRecord).ToArray()));

    private void LoadRecordPages(
        CultPersistedRecord[] records,
        IReadOnlyCollection<CultSchemaCatalogEntry> catalogEntries,
        Dictionary<string, CultStoredDocument> loaded,
        List<CultSchemaMigrationReport> reports,
        List<CultForeignRecord> foreign)
    {
        // A record no registered type claims stays as the manifest names it: its page is never read, and a commit keeps it.
        var claimed = new List<CultPersistedRecord>(records.Length);
        foreach (var metadata in records)
        {
            if (ForeignAt(metadata, catalogEntries) is { } carried)
                foreign.Add(carried);
            else
                claimed.Add(metadata);
        }

        records = claimed.ToArray();
        var tracePages = string.Equals(
            Environment.GetEnvironmentVariable("CULTCACHE_TRACE_STARTUP_PHASES"),
            "1",
            StringComparison.Ordinal);
        var recordReports = new CultSchemaMigrationReport[records.Length];
        var storedRecords = new CultStoredDocument?[records.Length];
        var pageBytes = tracePages ? new long[records.Length] : Array.Empty<long>();
        var pageElapsedTicks = tracePages ? new long[records.Length] : Array.Empty<long>();
        try
        {
            ReadPages();
        }
        catch (AggregateException aggregate)
        {
            // The page's own failure propagates, not Parallel.For's wrapper.
            ExceptionDispatchInfo.Capture(aggregate.Flatten().InnerExceptions[0]).Throw();
        }

        void ReadPages() => Parallel.For(
            0,
            records.Length,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8) },
            index =>
            {
                var started = tracePages ? Stopwatch.GetTimestamp() : 0L;
                storedRecords[index] = LoadPage(records[index], catalogEntries, out recordReports[index], out var pageLength);
                if (tracePages)
                {
                    pageBytes[index] = pageLength;
                    pageElapsedTicks[index] = Stopwatch.GetTimestamp() - started;
                }
            });

        if (tracePages)
        {
            var schemaNames = catalogEntries.ToDictionary(entry => entry.SchemaId, entry => entry.SchemaName, StringComparer.Ordinal);
            foreach (var group in records
                         .Select((record, index) => new { record.SchemaId, Index = index })
                         .Where(item => pageElapsedTicks[item.Index] > 0)
                         .GroupBy(item => item.SchemaId, StringComparer.Ordinal)
                         .Select(group => new
                         {
                             SchemaId = group.Key,
                             Count = group.Count(),
                             Bytes = group.Sum(item => pageBytes[item.Index]),
                             TotalMs = group.Sum(item => pageElapsedTicks[item.Index]) * 1000d / Stopwatch.Frequency,
                             MaxMs = group.Max(item => pageElapsedTicks[item.Index]) * 1000d / Stopwatch.Frequency
                         })
                         .OrderByDescending(group => group.TotalMs)
                         .Take(10))
            {
                var schemaName = schemaNames.TryGetValue(group.SchemaId, out var name) ? name : group.SchemaId;
                Console.WriteLine(
                    $"CultCache directory-page schema={schemaName} count={group.Count} bytes={group.Bytes} " +
                    $"cumulative={group.TotalMs:0.###}ms max={group.MaxMs:0.###}ms.");
            }
        }

        for (var index = 0; index < storedRecords.Length; index++)
        {
            var stored = storedRecords[index];
            if (stored == null)
                continue;
            reports.Add(recordReports[index]);
            loaded[stored.Key.Value] = stored;
        }
    }

    private static CultPersistedRecord ToIndexRecord(CultStoredDocument stored) => new()
    {
        Key = stored.Key.Value,
        SchemaId = stored.Descriptor.SchemaId,
        StoredAt = stored.StoredAt,
        Payload = Array.Empty<byte>()
    };

    private static CultPersistedRecord ToContentAddressedIndexRecord(
        CultPersistedRecord record,
        byte[] pagePayload) => new()
    {
        Key = record.Key,
        SchemaId = record.SchemaId,
        StoredAt = record.StoredAt,
        Payload = HashPayload(pagePayload)
    };

    private (CultPersistedStoreSnapshot Snapshot, Dictionary<CultSchemaCatalogEntry, byte[]> CatalogBytes) ReadManifest() => ParseManifest(ReadManifestBytes());

    private byte[]? ReadManifestBytes()
    {
        _manifestFile.Refresh();
        var attributes = _manifestFile.Attributes;
        if ((int)attributes == -1)
        {
            if (CultStoreLinks.IsLink(_manifestFile.FullName))
                throw new IOException("The store path is a link whose target cannot be reached.");
            return null;
        }
        if ((attributes & FileAttributes.Directory) != 0 && Directory.Exists(_manifestFile.FullName))
            throw new IOException("The store path is a directory, not a store file.");
        try
        {
            return ReadAllBytesShared(_manifestFile.FullName);
        }
        catch (FileNotFoundException ex) when (CultStoreLinks.IsLink(_manifestFile.FullName))
        {
            throw new IOException("The store path is a link whose target cannot be reached.", ex);
        }
        catch (UnauthorizedAccessException ex) when (CultStoreLinks.IsLink(_manifestFile.FullName) && (_manifestFile.Attributes & FileAttributes.Directory) != 0)
        {
            throw new IOException("The store path is a link whose target cannot be reached.", ex);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    // A manifest that cannot be re-read (a writer mid-replace) has moved.
    private bool ManifestMoved(byte[]? read)
    {
        try
        {
            var current = ReadManifestBytes();
            return read == null ? current != null : current == null || !read.SequenceEqual(current);
        }
        catch (Exception)
        {
            return true;
        }
    }

    // A page the manifest named that vanished or was replaced. It is a writer committing mid-load only when the manifest
    // moved too; under an unchanged manifest the same failure is corruption and is thrown as it is.
    private static bool IsTornGeneration(Exception exception) =>
        exception is InvalidDataException or FileNotFoundException or DirectoryNotFoundException;

    private InvalidOperationException Unsettled(Exception? last) => new(
        $"Directory store {_manifestFile.FullName} changed under every one of {UnleasedLoadAttempts} unlocked loads; it did not settle.", last);

    // A missing manifest is an empty store. An existing manifest in any other format is refused. Beside the snapshot, the bytes the
    // manifest held for each catalog entry, by the entry this read produced: the slices a write carries forward.
    private (CultPersistedStoreSnapshot Snapshot, Dictionary<CultSchemaCatalogEntry, byte[]> CatalogBytes) ParseManifest(byte[]? manifestBytes)
    {
        if (manifestBytes == null)
        {
            return (new CultPersistedStoreSnapshot
            {
                FormatVersion = IndexedFormatVersion,
                SchemaCatalog = Array.Empty<CultSchemaCatalogEntry>(),
                Records = Array.Empty<CultPersistedRecord>()
            }, new Dictionary<CultSchemaCatalogEntry, byte[]>());
        }

        // The stamp is judged before the manifest body is parsed, so a store stamped newer is refused whatever its body. Every
        // write path parses the manifest under its commit lease before it writes a page or the manifest, so a store another
        // process has since stamped newer is refused there too, untouched.
        (CultPersistedStoreSnapshot Snapshot, byte[][] CatalogBytes, byte[][] RecordBytes) read;
        try
        {
            read = CultDocumentMessagePackSerialization.ReadStore(manifestBytes, RequireReadableStamp);
        }
        catch (CultStoreUnreadableException ex) when (ex.Path == null)
        {
            throw new CultStoreUnreadableException(ex.Message, _manifestFile.FullName, ex.InnerException);
        }

        var snapshot = read.Snapshot;
        // An array with no stamp claims no directory format: it parses to the default v1 without the callback above ever seeing a stamp.
        RequireReadableStamp(snapshot.FormatVersion);
        var catalogBytes = new Dictionary<CultSchemaCatalogEntry, byte[]>();
        for (var index = 0; index < snapshot.SchemaCatalog.Length; index++)
            catalogBytes[snapshot.SchemaCatalog[index]] = read.CatalogBytes[index];
        return (snapshot, catalogBytes);
    }

    // The one verdict on a directory manifest's stamp: this runtime reads v4 and v5.
    private void RequireReadableStamp(string stamp)
    {
        if (!string.Equals(stamp, IndexedFormatVersion, StringComparison.Ordinal) &&
            !string.Equals(stamp, IndexedFormatVersionWithIds, StringComparison.Ordinal))
        {
            throw new CultStoreUnreadableException(
                $"Directory store {_manifestFile.FullName} is {CultDocumentMessagePackSerialization.DescribeHeader(stamp)}; only {IndexedFormatVersion} and {IndexedFormatVersionWithIds} are readable.",
                _manifestFile.FullName);
        }
    }

    private string ContentAddressedRecordPath(CultPersistedRecord metadata)
    {
        if (metadata.Payload == null || metadata.Payload.Length != 32)
            throw new InvalidDataException($"Record '{metadata.Key}' has no committed SHA-256 page identity.");
        var hash = BitConverter.ToString(metadata.Payload).Replace("-", string.Empty).ToLowerInvariant();
        return Path.Combine(_recordDirectory.FullName, $"{hash}.msgpack");
    }

    private static byte[] HashPayload(byte[] payload)
    {
        using var sha256 = SHA256.Create();
        return sha256.ComputeHash(payload);
    }

    private void EnsureRecordDirectoryOwnership()
    {
        var ownerPath = Path.Combine(_recordDirectory.FullName, OwnerMarkerFileName);
        CultStoreLinks.Refuse(ownerPath);
        if (File.Exists(ownerPath))
        {
            var owner = File.ReadAllText(ownerPath, Encoding.UTF8).Trim();
            if (!string.Equals(owner, _manifestFile.FullName, ManifestPathComparison))
            {
                throw new InvalidOperationException(
                    $"Directory store '{_manifestFile.FullName}' cannot use record directory '{_recordDirectory.FullName}' because it is owned by '{owner}'.");
            }
            return;
        }

        if (_hasCustomRecordDirectory)
        {
            WriteFileAtomically(ownerPath, Encoding.UTF8.GetBytes(_manifestFile.FullName));
        }
    }

    private void DeleteUnreferencedRecordPages(IEnumerable<CultPersistedRecord> durableRecords)
    {
        CultStoreLinks.Refuse(_recordDirectory.FullName);
        var ownerPath = Path.Combine(_recordDirectory.FullName, OwnerMarkerFileName);
        CultStoreLinks.Refuse(ownerPath);
        if (File.Exists(ownerPath))
        {
            try
            {
                var owner = File.ReadAllText(ownerPath, Encoding.UTF8).Trim();
                if (!string.IsNullOrEmpty(owner) &&
                    !string.Equals(owner, _manifestFile.FullName, ManifestPathComparison))
                {
                    // Foreign manifest owns this .records directory; refuse to delete its pages.
                    return;
                }
            }
            catch (CultStoreLinkedException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return;
            }
        }

        var referenced = durableRecords
            .Select(ContentAddressedRecordPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        IEnumerable<FileInfo> files;
        try
        {
            files = _recordDirectory.EnumerateFiles("*.msgpack");
        }
        catch (CultStoreLinkedException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cleanup is best effort and never changes the committed generation.
            return;
        }

        try
        {
            foreach (var file in files)
            {
                if (referenced.Contains(file.FullName))
                    continue;
                CultStoreLinks.Refuse(file.FullName);
                try
                {
                    File.Delete(file.FullName);
                }
                catch (CultStoreLinkedException)
                {
                    throw;
                }
                catch (IOException)
                {
                    // An orphan is harmless: no committed manifest references it.
                }
                catch (UnauthorizedAccessException)
                {
                    // Cleanup is best effort and never changes the committed generation.
                }
            }
        }
        catch (CultStoreLinkedException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Enumeration may also throw mid-iteration; never roll back a committed manifest.
        }
    }

    // One record as a load decodes it, from the page its manifest record names: a pull's pages and a refusal's reload.
    private CultStoredDocument LoadPage(
        CultPersistedRecord metadata,
        IReadOnlyCollection<CultSchemaCatalogEntry> catalog,
        out CultSchemaMigrationReport report,
        out long pageLength)
    {
        var record = ReadPersistedRecordPage(metadata, out var pagePayload);
        pageLength = pagePayload.LongLength;
        var stored = ToStoredDocument(
            record,
            VersionOf(metadata.Payload),
            catalog,
            (type, payload) => CultDocumentMessagePackSerialization.DeserializeMarked(type, payload, Registry),
            out report);
        // The manifest is this store's record of what is on disk: the stored id and the version a commit condition compares with.
        stored.StoredSchemaId = metadata.SchemaId;
        return stored;
    }

    private CultPersistedRecord ReadPersistedRecordPage(CultPersistedRecord metadata, out byte[] pagePayload)
    {
        var path = ContentAddressedRecordPath(metadata);
        if (!File.Exists(path))
            throw new InvalidDataException($"Committed record page '{path}' is missing from the selected manifest generation.");
        pagePayload = ReadAllBytesShared(path);
        if (!HashPayload(pagePayload).SequenceEqual(metadata.Payload))
            throw new InvalidDataException($"Record page '{path}' does not match its committed content hash.");
        var record = CultDocumentMessagePackSerialization.DeserializePersistedRecord(pagePayload);
        if (!string.Equals(record.Key, metadata.Key, StringComparison.Ordinal))
            throw new InvalidDataException($"Record page '{path}' contains key '{record.Key}', expected '{metadata.Key}'.");
        // The shared decoder reads a variant page; this store does not hold variants, so a load refuses it as a write does.
        if (record.Variant != null)
            throw new NotSupportedException(
                $"Record '{record.Key}' is a variant of '{record.Variant.BaseKey}'; the directory store does not hold document variants yet.");
        return record;
    }

    private static void WriteFileAtomically(string path, byte[] payload)
    {
        var directory = Path.GetDirectoryName(path)!;
        CultStoreLinks.Refuse(directory);
        CultStoreLinks.Refuse(path);
        Directory.CreateDirectory(directory);
        var tempPath = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");

        try
        {
            using (var stream = new FileStream(
                       tempPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 4096,
                       FileOptions.WriteThrough))
            {
                stream.Write(payload, 0, payload.Length);
                stream.Flush(true);
            }

            CultStoreLinks.Refuse(path);
            StoreReplace.Replace(tempPath, path);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    private static byte[] ReadAllBytesShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    // Only a writer creates the records folder and the lock, so opening the store creates nothing. A reader opens an
    // existing lock and returns null when there is none; that does not mean no writer committed (a store may be copied
    // without its lock, and a first writer may create it mid-load), so an unleased load checks that it settled.
    // A writer's lease is also where a link at the manifest path is refused (a commit would replace the link with a file): before
    // the records folder or the lock is made, and again once the lease is held, because a link can be put there while it waited.
    private FileStream? AcquireCommitLease(bool wait, bool create)
    {
        if (create)
        {
            CultStoreLinks.Refuse(_manifestFile.FullName);
            CultStoreLinks.Refuse(_recordDirectory.FullName);
            Directory.CreateDirectory(_recordDirectory.FullName);
        }
        var lockPath = Path.Combine(_recordDirectory.FullName, ".commit.lock");
        CultStoreLinks.Refuse(lockPath);
        var started = Stopwatch.StartNew();
        while (true)
        {
            CultStoreLinks.Refuse(lockPath);
            FileStream held;
            try
            {
                held = create
                    ? CultStoreLinks.OpenLockStream(
                        lockPath,
                        FileMode.OpenOrCreate,
                        FileAccess.ReadWrite,
                        FileShare.None,
                        bufferSize: 1,
                        FileOptions.WriteThrough)
                    : CultStoreLinks.OpenLockStream(
                        lockPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete,
                        bufferSize: 1,
                        FileOptions.None);
            }
            catch (FileNotFoundException) when (!create)
            {
                return null;
            }
            catch (DirectoryNotFoundException) when (!create)
            {
                return null;
            }
            catch (UnauthorizedAccessException) when (!create)
            {
                return null;
            }
            catch (CultStoreLinkedException)
            {
                throw;
            }
            catch (IOException ex) when (!wait && CultStoreLinks.IsLockContention(ex))
            {
                return null;
            }
            catch (IOException ex) when (CultStoreLinks.IsLockContention(ex) && started.Elapsed < TimeSpan.FromSeconds(30))
            {
                Thread.Sleep(10);
                continue;
            }

            try
            {
                CultStoreLinks.Refuse(lockPath);
                if (create)
                {
                    CultStoreLinks.Refuse(_manifestFile.FullName);
                    CultStoreLinks.Refuse(_recordDirectory.FullName);
                    EnsureRecordDirectoryOwnership();
                }
            }
            catch
            {
                held.Dispose();
                throw;
            }

            return held;
        }
    }
}
