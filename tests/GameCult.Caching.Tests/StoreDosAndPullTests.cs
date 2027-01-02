#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using GameCult.Caching.MessagePack;
using GameCult.Logging;
using MessagePack;
using Microsoft.Win32.SafeHandles;
using NUnit.Framework;

namespace GameCult.Caching.Tests
{
    public class StoreDosAndPullTests
    {
        private string _directory = string.Empty;

        [SetUp]
        public void SetUp()
        {
            _directory = Path.Combine(Path.GetTempPath(), "cultcache-dos-pull-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
        }

        [TearDown]
        public void TearDown()
        {
            if (!Directory.Exists(_directory))
                return;
            foreach (var entry in Directory.EnumerateFileSystemEntries(_directory))
            {
                var info = new FileInfo(entry);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    if ((info.Attributes & FileAttributes.Directory) != 0)
                        Directory.Delete(entry, false);
                    else
                        File.Delete(entry);
                }
            }
            Directory.Delete(_directory, true);
        }

        [Test]
        public void HugeArray32HeaderCountsAreRejectedCleanlyWithoutOom()
        {
            // Crafted 10-byte store payloads declaring array32(0x7fffffff) in catalogCount or recordCount.
            // array(3) -> "cultcache.store.v1" (or "v1") -> array32(0x7fffffff) -> array(0)
            var hugeHeader = new byte[] { 0xdd, 0x7f, 0xff, 0xff, 0xff };

            // [ "v1", array32(0x7fffffff), [] ]
            var hugeCatalog = new List<byte> { 0x93, 0xa2, (byte)'v', (byte)'1' };
            hugeCatalog.AddRange(hugeHeader);
            hugeCatalog.Add(0x90);

            var catalogError = Assert.Throws<CultStoreUnreadableException>(() =>
                CultDocumentMessagePackSerialization.DeserializeSnapshot(hugeCatalog.ToArray()))!;
            Assert.That(catalogError.InnerException, Is.InstanceOf<InvalidDataException>().Or.InstanceOf<EndOfStreamException>());

            // [ "v1", [], array32(0x7fffffff) ]
            var hugeRecords = new List<byte> { 0x93, 0xa2, (byte)'v', (byte)'1', 0x90 };
            hugeRecords.AddRange(hugeHeader);

            var recordsError = Assert.Throws<CultStoreUnreadableException>(() =>
                CultDocumentMessagePackSerialization.DeserializeSnapshot(hugeRecords.ToArray()))!;
            Assert.That(recordsError.InnerException, Is.InstanceOf<InvalidDataException>().Or.InstanceOf<EndOfStreamException>());

            // Persisted variant record declaring array32(0x7fffffff) overrides: [ "k", "s", "t", bin(0), [ "base", array32(0x7fffffff) ] ]
            var hugeVariant = new List<byte>
            {
                0x95,
                0xa1, (byte)'k',
                0xa1, (byte)'s',
                0xa1, (byte)'t',
                0xc4, 0x00,
                0x92, 0xa4, (byte)'b', (byte)'a', (byte)'s', (byte)'e',
            };
            hugeVariant.AddRange(hugeHeader);

            Assert.Throws(
                Is.InstanceOf<InvalidDataException>().Or.InstanceOf<EndOfStreamException>(),
                () => CultDocumentMessagePackSerialization.DeserializePersistedRecord(hugeVariant.ToArray()));

            // OverlaySlots declaring array32(0x7fffffff)
            Assert.Throws(
                Is.InstanceOf<InvalidDataException>().Or.InstanceOf<EndOfStreamException>(),
                () => CultDocumentMessagePackSerialization.OverlaySlots(hugeHeader, Array.Empty<KeyValuePair<int, byte[]>>()));
        }

        [Test]
        public void DeeplyNestedStoreEnvelopeAbove256IsRejectedCleanlyWithoutStackOverflow()
        {
            const int depth = 300;
            var payload = new byte[depth + 1];
            Array.Fill(payload, (byte)0x91, 0, depth);
            payload[depth] = 0xc0; // nil leaf at depth 300

            var ex = Assert.Throws<CultStoreUnreadableException>(() =>
                CultDocumentMessagePackSerialization.DeserializeSnapshot(payload))!;
            Assert.That(ex.InnerException, Is.InstanceOf<MessagePackSerializationException>());
            Assert.That(ex.Message, Does.Contain("256"));

            Assert.Throws<MessagePackSerializationException>(() =>
                CultDocumentMessagePackSerialization.DeserializePersistedRecord(payload));
        }

        [Test]
        public void PullAllCoreClearsEntriesWhenStoreFileDisappears()
        {
            var path = Path.Combine(_directory, "vanishing.cc");
            var registry = CultDocumentRegistry.ForTypes(new[] { typeof(Doc) });

            using (var seed = CultCacheMessagePack.Create(path, new CultCacheOpenOptions { Registry = registry }))
            {
                seed.Commit(batch => batch.Upsert(typeof(Doc), new Doc { Name = "alpha" }, new CultRecordKey("a")));
            }

            using var cache = CultCacheMessagePack.Create(path, new CultCacheOpenOptions
            {
                Registry = registry,
                FlushOnDispose = false,
                StoreFlushOnDispose = false
            });

            Assert.That(cache.Get<Doc>(new CultRecordKey("a"))?.Name, Is.EqualTo("alpha"));
            Assert.That(cache.AllStoredDocuments.Count, Is.EqualTo(1));

            File.Delete(path);
            cache.PullAllBackingStoresAsync().GetAwaiter().GetResult();

            Assert.That(cache.Get<Doc>(new CultRecordKey("a")), Is.Null);
            Assert.That(cache.AllStoredDocuments, Is.Empty);

            // Also verify directly on SingleFileMessagePackBackingStore that Entries is cleared on the first PullAll after deletion,
            // so Loaded receives the dropped item once and not on a subsequent PullAll.
            var storePath = Path.Combine(_directory, "vanishing-store.cc");
            using (var seed = CultCacheMessagePack.Create(storePath, new CultCacheOpenOptions { Registry = registry }))
            {
                seed.Commit(batch => batch.Upsert(typeof(Doc), new Doc { Name = "beta" }, new CultRecordKey("b")));
            }

            using var store = new SingleFileMessagePackBackingStore(storePath);
            store.UseRegistry(registry);
            var droppedHistory = new List<string[]>();
            store.Loaded = (_, dropped) => droppedHistory.Add(dropped.Select(d => d.Key.Value).ToArray());
            store.PullAll();
            Assert.That(droppedHistory.Last(), Is.Empty);

            File.Delete(storePath);
            store.PullAll();
            Assert.That(droppedHistory.Count, Is.EqualTo(2));
            Assert.That(droppedHistory.Last(), Is.EqualTo(new[] { "b" }));

            store.PullAll();
            Assert.That(droppedHistory.Count, Is.EqualTo(2));
        }

        [Test]
        public void DirectoryStoreRejectsDanglingManifestLinkAsIoErrorNotEmptyStore()
        {
            var path = Path.Combine(_directory, "dangling-dir-manifest.cc");
            var missingTarget = Path.Combine(_directory, "missing-target");
            CreateDanglingLink(path, missingTarget);

            var store = new DirectoryMessagePackBackingStore(path);
            Assert.That(() => store.PullAll(), Throws.TypeOf<IOException>());
        }

        [Test]
        public void PullAllDoesNotSleepWhenLeftoverLockIsUncontended()
        {
            var path = Path.Combine(_directory, "leftover-lock.cc");
            var lockPath = path + ".lock";
            var registry = CultDocumentRegistry.ForTypes(new[] { typeof(Doc) });
            File.WriteAllBytes(lockPath, Array.Empty<byte>());

            var store = new SingleFileMessagePackBackingStore(path);
            store.UseRegistry(registry);

            var sw = Stopwatch.StartNew();
            for (var i = 0; i < 10; i++)
                store.PullAll();
            sw.Stop();

            Assert.That(sw.ElapsedMilliseconds, Is.LessThan(200), "uncontended leftover .lock must not incur 50 ms sleeps per pull");
        }

        [Test]
        public void FileLoggerSynchronizesAcrossMultipleInstancesTargetingSamePath()
        {
            var logPath = Path.Combine(_directory, "nested", "dir", "shared.log");
            var loggerA = new FileLogger(logPath, enableDebug: false);
            var loggerB = new FileLogger(logPath, enableDebug: true);

            loggerA.LogDebug("suppressed");
            Parallel.For(0, 100, i =>
            {
                if ((i & 1) == 0)
                    loggerA.LogInfo($"msg-{i}");
                else
                    loggerB.LogDebug($"msg-{i}");
            });

            var lines = File.ReadAllLines(logPath);
            Assert.That(lines.Length, Is.EqualTo(100));
            Assert.That(lines, Has.None.Contains("suppressed"));
            Assert.That(lines[0], Does.Match(@"^\[\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d+(\+00:00|Z)\] \[(INFO|DEBUG)\] msg-\d+$"));
        }

        [Test]
        public void FileLoggerWritesToFrozenPathAfterCurrentDirectoryChangesAndAllowsSharedAccess()
        {
            var originalCwd = Environment.CurrentDirectory;
            var dirA = Path.Combine(_directory, "cwd-a");
            var dirB = Path.Combine(_directory, "cwd-b");
            Directory.CreateDirectory(dirA);
            Directory.CreateDirectory(dirB);
            try
            {
                Environment.CurrentDirectory = dirA;
                var logger = new FileLogger("relative.log", enableDebug: true);

                Environment.CurrentDirectory = dirB;
                logger.LogInfo("after-cwd-change");

                // Concurrent reader/writer holding FileShare.ReadWrite must not crash FileLogger on Windows.
                var expectedLog = Path.Combine(dirA, "relative.log");
                using (new FileStream(expectedLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    logger.LogDebug("while-shared-handle-open");
                }

                Assert.That(File.Exists(Path.Combine(dirB, "relative.log")), Is.False);
                var lines = File.ReadAllLines(expectedLog);
                Assert.That(lines.Length, Is.EqualTo(2));
                Assert.That(lines[0], Does.Contain("after-cwd-change"));
                Assert.That(lines[1], Does.Contain("while-shared-handle-open"));
            }
            finally
            {
                Environment.CurrentDirectory = originalCwd;
            }
        }

        [Test]
        public void ReadOnlyStoresAndReadOnlyLockFilesDoNotFailPullWithUnauthorizedAccess()
        {
            var registry = CultDocumentRegistry.ForTypes(new[] { typeof(Doc) });

            // 1. DirectoryMessagePackBackingStore(readOnly: true) with read-only .commit.lock
            var dirManifest = Path.Combine(_directory, "ro-dir.cc");
            var recordsDir = DirectoryMessagePackBackingStore.DefaultRecordDirectoryPath(dirManifest);
            using (var seed = new CultCache(registry, CultCacheMessagePack.CreateCodec(registry)))
            {
                seed.AddBackingStore(new DirectoryMessagePackBackingStore(dirManifest, recordsDir));
                seed.UpsertAsync(new Doc { Name = "dir-item" }, new CultRecordHandle<Doc>(new CultRecordKey("d1"))).GetAwaiter().GetResult();
                seed.FlushAsync().GetAwaiter().GetResult();
            }

            var commitLock = Path.Combine(recordsDir, ".commit.lock");
            File.SetAttributes(commitLock, File.GetAttributes(commitLock) | FileAttributes.ReadOnly);
            try
            {
                using var roStore = new DirectoryMessagePackBackingStore(dirManifest, recordsDir, readOnly: true);
                using var roCache = new CultCache(registry, CultCacheMessagePack.CreateCodec(registry));
                roCache.AddBackingStore(roStore);
                roCache.PullAllBackingStoresAsync().GetAwaiter().GetResult();
                Assert.That(roCache.Get<Doc>(new CultRecordKey("d1"))?.Name, Is.EqualTo("dir-item"));
            }
            finally
            {
                File.SetAttributes(commitLock, File.GetAttributes(commitLock) & ~FileAttributes.ReadOnly);
            }

            // 2. SingleFileMessagePackBackingStore pull when file is temporarily absent and .lock is read-only
            var singlePath = Path.Combine(_directory, "ro-single.cc");
            var singleLock = singlePath + ".lock";
            File.WriteAllBytes(singlePath, Array.Empty<byte>());
            File.WriteAllBytes(singleLock, Array.Empty<byte>());
            File.Delete(singlePath);
            File.SetAttributes(singleLock, File.GetAttributes(singleLock) | FileAttributes.ReadOnly);
            try
            {
                using var singleStore = new SingleFileMessagePackBackingStore(singlePath, readOnly: true);
                singleStore.UseRegistry(registry);
                Assert.That(() => singleStore.PullAll(), Throws.Nothing);
            }
            finally
            {
                File.SetAttributes(singleLock, File.GetAttributes(singleLock) & ~FileAttributes.ReadOnly);
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool LockFileEx(
            Microsoft.Win32.SafeHandles.SafeFileHandle hFile,
            uint dwFlags,
            uint dwReserved,
            uint nNumberOfBytesToLockLow,
            uint nNumberOfBytesToLockHigh,
            ref System.Threading.NativeOverlapped lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnlockFileEx(
            Microsoft.Win32.SafeHandles.SafeFileHandle hFile,
            uint dwReserved,
            uint nNumberOfBytesToUnlockLow,
            uint nNumberOfBytesToUnlockHigh,
            ref System.Threading.NativeOverlapped lpOverlapped);

        [Test]
        public void IsLockHeldDoesNotAcquireExclusiveLockAndDetectsContendedWriter()
        {
            var isLockHeld = typeof(SingleFileMessagePackBackingStore).BaseType!.GetMethod(
                "IsLockHeld",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            Assert.That(isLockHeld, Is.Not.Null);

            var lockPath = Path.Combine(_directory, "shared-probe.cc.lock");
            Assert.That((bool)isLockHeld!.Invoke(null, new object[] { lockPath })!, Is.False);

            // An un-locked FileShare.ReadWrite handle (as Rust/TS/Py hold before LockFileEx) is NOT contended
            // and must NOT collide with IsLockHeld (which never opens with FileShare.None).
            using (var uncontended = new FileStream(lockPath, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            {
                Assert.That((bool)isLockHeld.Invoke(null, new object[] { lockPath })!, Is.False);

                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    // Exclusive LockFileEx (LOCKFILE_EXCLUSIVE_LOCK | LOCKFILE_FAIL_IMMEDIATELY = 0x3) as Rust/TS/Py hold:
                    // IsLockHeld must detect contention via ERROR_LOCK_VIOLATION.
                    var overlapped = new System.Threading.NativeOverlapped();
                    Assert.That(LockFileEx(uncontended.SafeFileHandle, 0x3, 0, uint.MaxValue, uint.MaxValue, ref overlapped), Is.True);
                    try
                    {
                        Assert.That((bool)isLockHeld.Invoke(null, new object[] { lockPath })!, Is.True);
                    }
                    finally
                    {
                        UnlockFileEx(uncontended.SafeFileHandle, 0, uint.MaxValue, uint.MaxValue, ref overlapped);
                    }

                    // Shared LockFileEx (LOCKFILE_FAIL_IMMEDIATELY = 0x1): IsLockHeld must NOT contend and returns false.
                    var sharedOverlapped = new System.Threading.NativeOverlapped();
                    Assert.That(LockFileEx(uncontended.SafeFileHandle, 0x1, 0, uint.MaxValue, uint.MaxValue, ref sharedOverlapped), Is.True);
                    try
                    {
                        Assert.That((bool)isLockHeld.Invoke(null, new object[] { lockPath })!, Is.False);
                    }
                    finally
                    {
                        UnlockFileEx(uncontended.SafeFileHandle, 0, uint.MaxValue, uint.MaxValue, ref sharedOverlapped);
                    }
                }
            }

            // A C# writer holding FileShare.None IS detected as held.
            using (var exclusiveWriter = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.That((bool)isLockHeld.Invoke(null, new object[] { lockPath })!, Is.True);
            }

            Assert.That((bool)isLockHeld.Invoke(null, new object[] { lockPath })!, Is.False);

            File.SetAttributes(lockPath, File.GetAttributes(lockPath) | FileAttributes.ReadOnly);
            try
            {
                Assert.That((bool)isLockHeld.Invoke(null, new object[] { lockPath })!, Is.False);
            }
            finally
            {
                File.SetAttributes(lockPath, File.GetAttributes(lockPath) & ~FileAttributes.ReadOnly);
            }
        }

        [Test]
        public void LinkedLockAndCommitLockAreRefused()
        {
            var registry = CultDocumentRegistry.ForTypes(new[] { typeof(Doc) });

            var singlePath = Path.Combine(_directory, "linked-lock.cc");
            var singleLock = singlePath + ".lock";
            var lockTarget = Path.Combine(_directory, "lock-target");
            Directory.CreateDirectory(lockTarget);
            CreateDanglingLink(singleLock, lockTarget);

            using (var store = new SingleFileMessagePackBackingStore(singlePath))
            {
                store.UseRegistry(registry);
                Assert.That(() => store.PullAll(), Throws.TypeOf<CultStoreLinkedException>());
                Assert.That(
                    () => store.WriteDocument(new CultRecordKey("k"), new Doc { Name = "x" }, registry: registry),
                    Throws.TypeOf<CultStoreLinkedException>());
            }

            var dirManifest = Path.Combine(_directory, "linked-commit.cc");
            var recordsDir = DirectoryMessagePackBackingStore.DefaultRecordDirectoryPath(dirManifest);
            Directory.CreateDirectory(recordsDir);
            var commitLock = Path.Combine(recordsDir, ".commit.lock");
            CreateDanglingLink(commitLock, lockTarget);
            try
            {
                using var dirStore = new DirectoryMessagePackBackingStore(dirManifest, recordsDir);
                dirStore.UseRegistry(registry);
                Assert.That(() => dirStore.PullAll(), Throws.TypeOf<CultStoreLinkedException>());
                dirStore.Push(new CultStoredDocument(
                    new CultRecordKey("k"),
                    "2026-01-01T00:00:00.0000000+00:00",
                    registry.GetRequired<Doc>(),
                    new Doc { Name = "x" }));
                Assert.That(() => dirStore.PushAll(soft: false), Throws.TypeOf<CultStoreLinkedException>());
            }
            finally
            {
                if (Directory.Exists(commitLock))
                    Directory.Delete(commitLock, false);
                else if (File.Exists(commitLock))
                    File.Delete(commitLock);
            }
        }

        [Test]
        public void WindowsLockStreamChecksReparseHandleAndLongPaths()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                Assert.Ignore("Windows only");

            var deep = _directory;
            for (var i = 0; i < 8; i++)
                deep = Path.Combine(deep, $"segment_{i}_0123456789abcdef0123456789");
            var extDeep = @"\\?\" + Path.GetFullPath(deep);
            Directory.CreateDirectory(extDeep);
            var longLockPath = Path.Combine(deep, "store.cc.lock");
            Assert.That(longLockPath.Length, Is.GreaterThanOrEqualTo(260));
            try
            {
                using (var stream = CultStoreLinks.OpenLockStream(longLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1, FileOptions.None))
                {
                    Assert.That(stream.SafeFileHandle.IsInvalid, Is.False);
                }

                // Direct handle-level reparse-point check against an opened NTFS junction SafeFileHandle.
                var targetDir = Path.Combine(_directory, "handle-target");
                Directory.CreateDirectory(targetDir);
                var juncPath = Path.Combine(_directory, "handle-junc.lock");
                CreateDanglingLink(juncPath, targetDir);
                const uint GenericRead = 0x80000000;
                const uint ShareAll = 0x7;
                const uint OpenExisting = 3;
                const uint FileFlagOpenReparsePoint = 0x00200000;
                const uint FileFlagBackupSemantics = 0x02000000;
                var rawHandle = CreateFileW(@"\\?\" + Path.GetFullPath(juncPath), GenericRead, ShareAll, IntPtr.Zero, OpenExisting, FileFlagOpenReparsePoint | FileFlagBackupSemantics, IntPtr.Zero);
                Assert.That(rawHandle, Is.Not.EqualTo(new IntPtr(-1)));
                using var safeHandle = new SafeFileHandle(rawHandle, ownsHandle: true);
                Assert.That(() => CultStoreLinks.RefuseHandle(safeHandle, juncPath), Throws.TypeOf<CultStoreLinkedException>());

                // Long-path (>=260 chars) junction must be caught by CultStoreLinks.Refuse / IsLink / OpenLockStream
                // and CultStoreLinkedException must propagate out of IsLockHeld, AcquireLock, and AcquireCommitLease.
                var longJuncPath = Path.Combine(deep, "junc.cc.lock");
                CreateDanglingLink(longJuncPath, targetDir);
                try
                {
                    Assert.That(CultStoreLinks.IsLink(longJuncPath), Is.True);
                    Assert.That(() => CultStoreLinks.Refuse(longJuncPath), Throws.TypeOf<CultStoreLinkedException>());
                    Assert.That(
                        () => CultStoreLinks.OpenLockStream(longJuncPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1, FileOptions.None),
                        Throws.TypeOf<CultStoreLinkedException>());
                }
                finally
                {
                    var extJunc = @"\\?\" + Path.GetFullPath(longJuncPath);
                    if (Directory.Exists(extJunc))
                        Directory.Delete(extJunc, false);
                }

                var isLockHeld = typeof(SingleFileMessagePackBackingStore).BaseType!.GetMethod("IsLockHeld", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                var heldEx = Assert.Throws<System.Reflection.TargetInvocationException>(() => isLockHeld.Invoke(null, new object[] { juncPath }))!;
                Assert.That(heldEx.InnerException, Is.TypeOf<CultStoreLinkedException>());

                var singleStorePath = Path.Combine(_directory, "junc-caller.cc");
                CreateDanglingLink(singleStorePath + ".lock", targetDir);
                using (var sfStore = new SingleFileMessagePackBackingStore(singleStorePath))
                {
                    var acquireLock = typeof(SingleFileMessagePackBackingStore).BaseType!.GetMethod("AcquireLock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
                    var acqEx = Assert.Throws<System.Reflection.TargetInvocationException>(() => acquireLock.Invoke(sfStore, new object[] { false }))!;
                    Assert.That(acqEx.InnerException, Is.TypeOf<CultStoreLinkedException>());
                }

                var dirManifest = Path.Combine(_directory, "junc-dir-caller.cc");
                var recordsDir = DirectoryMessagePackBackingStore.DefaultRecordDirectoryPath(dirManifest);
                Directory.CreateDirectory(recordsDir);
                var commitLockPath = Path.Combine(recordsDir, ".commit.lock");
                CreateDanglingLink(commitLockPath, targetDir);
                try
                {
                    using var dirStore = new DirectoryMessagePackBackingStore(dirManifest, recordsDir);
                    var acquireLease = typeof(DirectoryMessagePackBackingStore).GetMethod("AcquireCommitLease", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
                    var leaseEx = Assert.Throws<System.Reflection.TargetInvocationException>(() => acquireLease.Invoke(dirStore, new object[] { false, false }))!;
                    Assert.That(leaseEx.InnerException, Is.TypeOf<CultStoreLinkedException>());
                }
                finally
                {
                    if (Directory.Exists(commitLockPath))
                        Directory.Delete(commitLockPath, false);
                }
            }
            finally
            {
                if (Directory.Exists(extDeep))
                    Directory.Delete(extDeep, recursive: true);
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFileW(string fileName, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

        [Test]
        public void ReadPersistedRecordRejectsShortSlotsAndNilRequiredFields()
        {
            // 3 slots (missing payload) -> refused
            var shortRecord = MessagePackSerializer.Serialize(new object?[] { "k", "s", "t" });
            var shortStore = MessagePackSerializer.Serialize(new object?[]
            {
                "cultcache.store.v1",
                Array.Empty<object>(),
                new object[] { MessagePackSerializer.Deserialize<object>(shortRecord) }
            });
            Assert.That(
                () => CultDocumentMessagePackSerialization.ReadStore(shortStore),
                Throws.TypeOf<CultStoreUnreadableException>());

            // 4 slots with nil key, schemaId, storedAt, or payload -> refused
            foreach (var bad in new object?[][]
            {
                new object?[] { null, "s", "t", Array.Empty<byte>() },
                new object?[] { "k", null, "t", Array.Empty<byte>() },
                new object?[] { "k", "s", null, Array.Empty<byte>() },
                new object?[] { "k", "s", "t", null },
            })
            {
                var reader = new MessagePackReader(MessagePackSerializer.Serialize(bad));
                var thrown = false;
                try
                {
                    CultDocumentMessagePackSerialization.ReadPersistedRecord(ref reader);
                }
                catch (InvalidDataException)
                {
                    thrown = true;
                }
                Assert.That(thrown, Is.True, "Expected InvalidDataException for nil slot in ReadPersistedRecord");
            }
        }

        [Test]
        public void FileLoggerPrunesDeadPathGates()
        {
            var pathGatesField = typeof(FileLogger).GetField("PathGates", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
            var lockField = typeof(FileLogger).GetField("PathGatesLock", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
            var gateLock = lockField.GetValue(null)!;

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            void CreateAndLogBatch(int start, int count)
            {
                for (var i = 0; i < count; i++)
                {
                    var logger = new FileLogger(Path.Combine(_directory, "prune", $"dyn-{start + i}-{Guid.NewGuid():N}.log"));
                    logger.LogInfo("line");
                }
            }

            CreateAndLogBatch(0, 150);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            // Cross the doubled prune threshold (256) with fresh loggers so dead entries from batch 1 are pruned.
            CreateAndLogBatch(150, 130);

            lock (gateLock)
            {
                var count = ((System.Collections.ICollection)pathGatesField.GetValue(null)!).Count;
                Assert.That(count, Is.LessThan(150));
            }
        }

        [Test]
        public void ConsoleLoggerRespectsNoDevEnvironmentVariable()
        {
            var previous = Environment.GetEnvironmentVariable("NODEV");
            var originalOut = Console.Out;
            try
            {
                using var sw1 = new StringWriter();
                Console.SetOut(sw1);
                Environment.SetEnvironmentVariable("NODEV", null);
                new ConsoleLogger().LogDebug("visible-in-dev");
                Assert.That(sw1.ToString(), Does.Contain("[DEBUG] visible-in-dev"));

                using var sw2 = new StringWriter();
                Console.SetOut(sw2);
                Environment.SetEnvironmentVariable("NODEV", "1");
                new ConsoleLogger().LogDebug("hidden-when-nodev");
                Assert.That(sw2.ToString(), Is.Empty);
            }
            finally
            {
                Console.SetOut(originalOut);
                Environment.SetEnvironmentVariable("NODEV", previous);
            }
        }

        private static void CreateDanglingLink(string linkPath, string targetPath)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                })!;
                process.WaitForExit();
                if (process.ExitCode != 0)
                    Assert.Ignore("Unable to create directory junction in this environment.");
            }
            else
            {
                File.CreateSymbolicLink(linkPath, targetPath);
            }
        }

        [CultDocument("dos.pull.doc", "dos.pull.doc.v1")]
        [MessagePackObject]
        public sealed class Doc
        {
            [Key(0)]
            public string Name { get; set; } = string.Empty;
        }
    }
}
