using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using GameCult.Caching;
using GameCult.Networking;
using MessagePack;

namespace GameCult.Mesh
{
    public static class CultMeshContentTransferSchemaVersions
    {
        public const string State = "gamecult.mesh.content_transfer_state.v1";
    }

    [MessagePackObject]
    [CultDocument("gamecult.mesh.content_transfer_state", CultMeshContentTransferSchemaVersions.State)]
    public sealed class CultMeshContentTransferStateDocument
    {
        [Key(0), CultName] public string ContentHash { get; set; } = string.Empty;
        [Key(1)] public string ManifestFingerprint { get; set; } = string.Empty;
        [Key(2)] public long SizeBytes { get; set; }
        [Key(3)] public int[] VerifiedChunkIndexes { get; set; } = Array.Empty<int>();
        [Key(4)] public string UpdatedAtUtc { get; set; } = string.Empty;
    }

    public interface ICultMeshContentProvider
    {
        string ProviderId { get; }
        Task CopyChunkToAsync(
            CultMeshCdnChunkRef chunk,
            Stream destination,
            CancellationToken cancellationToken = default);
    }

    public sealed class CultMeshDatabaseContentProvider : ICultMeshContentProvider
    {
        private readonly CultNetDatabase _database;

        public CultMeshDatabaseContentProvider(string providerId, CultNetDatabase database)
        {
            ProviderId = string.IsNullOrWhiteSpace(providerId) ? throw new ArgumentException("Provider id must be non-empty.", nameof(providerId)) : providerId;
            _database = database ?? throw new ArgumentNullException(nameof(database));
        }

        public string ProviderId { get; }

        public async Task CopyChunkToAsync(
            CultMeshCdnChunkRef chunk,
            Stream destination,
            CancellationToken cancellationToken = default)
        {
            if (chunk == null) throw new ArgumentNullException(nameof(chunk));
            if (destination == null) throw new ArgumentNullException(nameof(destination));
            cancellationToken.ThrowIfCancellationRequested();
            var key = string.IsNullOrWhiteSpace(chunk.RecordKey)
                ? CultMeshCdnArtifactChunk.CreateRecordKey(chunk.ChunkHash)
                : new CultRecordKey(chunk.RecordKey);
            var result = await _database.GetAsync<CultMeshCdnArtifactChunk>(key).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (result == null)
                throw new FileNotFoundException("CDN artifact chunk is missing from the provider.", key.Value);
            CultMeshCdn.ValidateChunkPayload(chunk, result);
            await destination.WriteAsync(result.Payload, 0, result.Payload.Length, cancellationToken).ConfigureAwait(false);
        }
    }

    public sealed class CultMeshContentTransferOptions
    {
        public const int DefaultMaxConcurrentChunkRequests = 4;
        public const int MaximumConcurrentChunkRequests = 32;

        public CultMeshContentTransferOptions(string cacheDirectory)
        {
            CacheDirectory = string.IsNullOrWhiteSpace(cacheDirectory)
                ? throw new ArgumentException("Cache directory must be non-empty.", nameof(cacheDirectory))
                : Path.GetFullPath(cacheDirectory);
        }

        public string CacheDirectory { get; }

        /// <summary>
        /// Gets or sets the bounded number of chunk requests that may be in flight per
        /// content hash while the transfer owner writes and checkpoints in manifest order.
        /// </summary>
        public int MaxConcurrentChunkRequests { get; set; } = DefaultMaxConcurrentChunkRequests;
    }

    /// <summary>
    /// Binds the transfer owner's atomically committed file to an ephemeral read-only
    /// mapped-body descriptor for the same logical generation.
    /// </summary>
    public sealed class CultMeshMappedContent
    {
        internal CultMeshMappedContent(string verifiedPath, CultMeshBodyDescriptor descriptor)
        {
            VerifiedPath = string.IsNullOrWhiteSpace(verifiedPath)
                ? throw new ArgumentException("Verified content path is required.", nameof(verifiedPath))
                : Path.GetFullPath(verifiedPath);
            Descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        }

        /// <summary>Gets the immutable file promoted by the content transfer owner.</summary>
        public string VerifiedPath { get; }

        /// <summary>Gets the opaque mapped-body capability for the same verified file.</summary>
        public CultMeshBodyDescriptor Descriptor { get; }
    }

    public sealed class CultMeshContentTransferService
    {
        private readonly CultCache _stateCache;
        private readonly ICultMeshContentProvider[] _providers;
        private readonly string _cacheDirectory;
        private readonly int _maxConcurrentChunkRequests;
        private readonly CultMeshVerifiedBodyMappingBroker? _mappedBodies;
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _contentLocks = new(StringComparer.Ordinal);

        public CultMeshContentTransferService(
            CultCache stateCache,
            IEnumerable<ICultMeshContentProvider> providers,
            CultMeshContentTransferOptions options,
            CultMeshVerifiedBodyMappingBroker? mappedBodies = null)
        {
            _stateCache = stateCache ?? throw new ArgumentNullException(nameof(stateCache));
            _providers = providers?.ToArray() ?? throw new ArgumentNullException(nameof(providers));
            if (_providers.Length == 0) throw new ArgumentException("At least one content provider is required.", nameof(providers));
            if (_providers.Any(provider => provider == null)) throw new ArgumentException("Content providers cannot contain null entries.", nameof(providers));
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (options.MaxConcurrentChunkRequests <= 0 ||
                options.MaxConcurrentChunkRequests > CultMeshContentTransferOptions.MaximumConcurrentChunkRequests)
                throw new ArgumentOutOfRangeException(nameof(options),
                    $"Concurrent chunk request bound must be between 1 and {CultMeshContentTransferOptions.MaximumConcurrentChunkRequests}.");
            _cacheDirectory = options.CacheDirectory;
            _maxConcurrentChunkRequests = options.MaxConcurrentChunkRequests;
            _mappedBodies = mappedBodies;
        }

        public async Task<CultMeshBodyDescriptor> FetchMappedBodyAsync(
            CultMeshCdnArtifactManifest manifest,
            CultMeshBodyDescriptor networkDescriptor,
            DateTimeOffset nowUtc,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken = default)
        {
            var mapped = await FetchMappedContentAsync(
                manifest,
                networkDescriptor,
                nowUtc,
                leaseDuration,
                cancellationToken).ConfigureAwait(false);
            return mapped.Descriptor;
        }

        /// <summary>
        /// Fetches and atomically verifies one artifact, then grants a mapped read-only
        /// representation without making the consumer infer the transfer cache path.
        /// </summary>
        public async Task<CultMeshMappedContent> FetchMappedContentAsync(
            CultMeshCdnArtifactManifest manifest,
            CultMeshBodyDescriptor networkDescriptor,
            DateTimeOffset nowUtc,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken = default)
        {
            if (_mappedBodies == null)
                throw new InvalidOperationException("Verified body mapping is not configured for this transfer service.");
            if (networkDescriptor == null) throw new ArgumentNullException(nameof(networkDescriptor));
            if (networkDescriptor.TransportKind != CultMeshBodyTransportKind.Network)
                throw new ArgumentException("The fallback descriptor must use the network body transport.", nameof(networkDescriptor));
            if (leaseDuration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(leaseDuration));
            CultMeshCdn.ValidateManifest(manifest);
            if (networkDescriptor.ByteSize != manifest.SizeBytes)
                throw new InvalidDataException("CDN manifest size does not match its network body descriptor.");

            var path = await FetchAsync(manifest, cancellationToken).ConfigureAwait(false);
            var contentHash = CultMeshCdn.ParseSha256Hex(manifest.ContentHash, nameof(manifest.ContentHash));
            var requestedExpiry = nowUtc.Add(leaseDuration);
            var networkExpiry = DateTimeOffset.FromUnixTimeMilliseconds(networkDescriptor.LeaseExpiresAtUnixMs);
            var expiry = requestedExpiry <= networkExpiry ? requestedExpiry : networkExpiry;
            if (expiry <= nowUtc) throw new InvalidOperationException("Network body lease has expired.");
            var descriptor = _mappedBodies.GrantVerified(contentHash, path, networkDescriptor, expiry);
            return new CultMeshMappedContent(path, descriptor);
        }

        public async Task<string> FetchAsync(
            CultMeshCdnArtifactManifest manifest,
            CancellationToken cancellationToken = default)
        {
            if (manifest == null) throw new ArgumentNullException(nameof(manifest));
            CultMeshCdn.ValidateManifest(manifest);

            var contentHash = CultMeshCdn.ParseSha256Hex(manifest.ContentHash, nameof(manifest.ContentHash));
            foreach (var chunk in manifest.Chunks)
            {
                CultMeshCdn.ParseSha256Hex(chunk.ChunkHash, nameof(chunk.ChunkHash));
            }
            var contentLock = _contentLocks.GetOrAdd(contentHash, _ => new SemaphoreSlim(1, 1));
            await contentLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await FetchOwnedAsync(manifest, contentHash, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                contentLock.Release();
            }
        }

        private async Task<string> FetchOwnedAsync(
            CultMeshCdnArtifactManifest manifest,
            string contentHash,
            CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(_cacheDirectory);
            var finalPath = Path.Combine(_cacheDirectory, contentHash + ".body");
            var partialPath = Path.Combine(_cacheDirectory, "." + contentHash + ".partial");
            var stateKey = StateKey(contentHash);

            if (File.Exists(finalPath))
            {
                if (await HashFileAsync(finalPath, cancellationToken).ConfigureAwait(false) == contentHash)
                    return finalPath;
                File.Delete(finalPath);
            }

            var fingerprint = ManifestFingerprint(manifest);
            var state = _stateCache.Get<CultMeshContentTransferStateDocument>(stateKey);
            var verified = RestoreVerifiedState(state, manifest, fingerprint, partialPath);

            using (var stream = new FileStream(
                       partialPath,
                       FileMode.OpenOrCreate,
                       FileAccess.ReadWrite,
                       FileShare.ReadWrite,
                       81920,
                       FileOptions.Asynchronous))
            {
                stream.SetLength(manifest.SizeBytes);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            var ordered = manifest.Chunks
                .Select((chunk, index) => new { Chunk = chunk, Index = index })
                .OrderBy(item => item.Chunk.Offset)
                .ToArray();
            var remaining = ordered.Where(item => !verified.Contains(item.Index)).ToArray();
            for (var windowStart = 0; windowStart < remaining.Length; windowStart += _maxConcurrentChunkRequests)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var window = remaining
                    .Skip(windowStart)
                    .Take(_maxConcurrentChunkRequests)
                    .Select(item => (Item: item, Copy: CopyVerifiedChunkToPartialAsync(
                        item.Chunk,
                        partialPath,
                        cancellationToken)))
                    .ToArray();
                try
                {
                    foreach (var pending in window)
                    {
                        await pending.Copy.ConfigureAwait(false);
                        verified.Add(pending.Item.Index);
                        await SaveStateAsync(
                            contentHash,
                            fingerprint,
                            manifest.SizeBytes,
                            verified,
                            stateKey,
                            flush: false).ConfigureAwait(false);
                    }
                    await _stateCache.FlushAsync().ConfigureAwait(false);
                }
                catch
                {
                    foreach (var pending in window)
                    {
                        try
                        {
                            await pending.Copy.ConfigureAwait(false);
                            if (verified.Add(pending.Item.Index))
                            {
                                await SaveStateAsync(
                                    contentHash,
                                    fingerprint,
                                    manifest.SizeBytes,
                                    verified,
                                    stateKey,
                                    flush: false).ConfigureAwait(false);
                            }
                        }
                        catch { }
                    }
                    await _stateCache.FlushAsync().ConfigureAwait(false);
                    throw;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            var actualHash = await HashFileAsync(partialPath, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(actualHash, contentHash, StringComparison.Ordinal))
            {
                File.Delete(partialPath);
                _stateCache.Remove(stateKey);
                await _stateCache.FlushAsync().ConfigureAwait(false);
                throw new InvalidDataException("CDN artifact content hash does not match its manifest.");
            }

            PromoteAtomically(partialPath, finalPath);
            _stateCache.Remove(stateKey);
            await _stateCache.FlushAsync().ConfigureAwait(false);
            return finalPath;
        }

        private HashSet<int> RestoreVerifiedState(
            CultMeshContentTransferStateDocument? state,
            CultMeshCdnArtifactManifest manifest,
            string fingerprint,
            string partialPath)
        {
            if (state == null || !File.Exists(partialPath) ||
                state.SizeBytes != manifest.SizeBytes ||
                !string.Equals(state.ManifestFingerprint, fingerprint, StringComparison.Ordinal) ||
                new FileInfo(partialPath).Length != manifest.SizeBytes)
            {
                if (File.Exists(partialPath)) File.Delete(partialPath);
                return new HashSet<int>();
            }

            var verified = new HashSet<int>();
            using var stream = new FileStream(partialPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            foreach (var index in state.VerifiedChunkIndexes.Distinct().Where(index => index >= 0 && index < manifest.Chunks.Length))
            {
                var reference = manifest.Chunks[index];
                var bytes = new byte[reference.SizeBytes];
                stream.Position = reference.Offset;
                if (stream.Read(bytes, 0, bytes.Length) == bytes.Length &&
                    string.Equals(CultMeshCdn.HashBytes(bytes), CultMeshCdn.ParseSha256Hex(reference.ChunkHash, nameof(reference.ChunkHash)), StringComparison.Ordinal))
                {
                    verified.Add(index);
                }
            }

            return verified;
        }

        private async Task CopyVerifiedChunkToPartialAsync(
            CultMeshCdnChunkRef reference,
            string partialPath,
            CancellationToken cancellationToken)
        {
            var failures = new List<Exception>();
            foreach (var provider in _providers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var partial = new FileStream(
                        partialPath,
                        FileMode.Open,
                        FileAccess.Write,
                        FileShare.ReadWrite,
                        81920,
                        FileOptions.Asynchronous | FileOptions.RandomAccess);
                    partial.Position = reference.Offset;
                    using var destination = new BoundedHashingWriteStream(partial, reference.SizeBytes);
                    await provider.CopyChunkToAsync(reference, destination, cancellationToken).ConfigureAwait(false);
                    await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                    var actualHash = destination.CompleteHash();
                    var expectedHash = CultMeshCdn.ParseSha256Hex(reference.ChunkHash, nameof(reference.ChunkHash));
                    if (!string.Equals(actualHash, expectedHash, StringComparison.Ordinal))
                        throw new InvalidDataException("CDN artifact chunk hash does not match its manifest.");
                    return;
                }
                catch (Exception error) when (!(error is OperationCanceledException && cancellationToken.IsCancellationRequested))
                {
                    failures.Add(new InvalidDataException("Content provider '" + provider.ProviderId + "' could not supply a valid chunk.", error));
                }
            }

            throw new AggregateException("No content provider supplied a valid CDN chunk.", failures);
        }

        private sealed class BoundedHashingWriteStream : Stream
        {
            private readonly Stream _destination;
            private readonly long _expectedBytes;
            private readonly SHA256 _sha = SHA256.Create();
            private long _written;
            private bool _completed;

            public BoundedHashingWriteStream(Stream destination, long expectedBytes)
            {
                _destination = destination ?? throw new ArgumentNullException(nameof(destination));
                if (!destination.CanWrite) throw new ArgumentException("Content destination must be writable.", nameof(destination));
                if (expectedBytes < 0) throw new ArgumentOutOfRangeException(nameof(expectedBytes));
                _expectedBytes = expectedBytes;
            }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => _written;
                set => throw new NotSupportedException();
            }

            public override void Flush() => _destination.Flush();
            public override Task FlushAsync(CancellationToken cancellationToken) =>
                _destination.FlushAsync(cancellationToken);

            public override void Write(byte[] buffer, int offset, int count)
            {
                ValidateWrite(buffer, offset, count);
                _destination.Write(buffer, offset, count);
                _sha.TransformBlock(buffer, offset, count, null, 0);
                _written += count;
            }

            public override async Task WriteAsync(
                byte[] buffer,
                int offset,
                int count,
                CancellationToken cancellationToken)
            {
                ValidateWrite(buffer, offset, count);
                await _destination.WriteAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
                _sha.TransformBlock(buffer, offset, count, null, 0);
                _written += count;
            }

            public string CompleteHash()
            {
                if (_completed) throw new InvalidOperationException("Content destination hash is already complete.");
                if (_written != _expectedBytes)
                    throw new EndOfStreamException(
                        $"Content transport wrote {_written} bytes; expected {_expectedBytes} bytes.");
                _sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                _completed = true;
                return string.Concat(_sha.Hash!.Select(value => value.ToString("x2", CultureInfo.InvariantCulture)));
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) _sha.Dispose();
                base.Dispose(disposing);
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            private void ValidateWrite(byte[] buffer, int offset, int count)
            {
                if (_completed) throw new InvalidOperationException("Content destination is already complete.");
                if (buffer == null) throw new ArgumentNullException(nameof(buffer));
                if (offset < 0 || count < 0 || offset > buffer.Length - count)
                    throw new ArgumentOutOfRangeException(nameof(offset));
                if (_written + count > _expectedBytes)
                    throw new InvalidDataException(
                        $"Content transport exceeded its advertised {_expectedBytes}-byte chunk boundary.");
            }
        }

        private async Task SaveStateAsync(
            string contentHash,
            string fingerprint,
            long sizeBytes,
            HashSet<int> verified,
            CultRecordKey stateKey,
            bool flush)
        {
            var state = new CultMeshContentTransferStateDocument
            {
                ContentHash = contentHash,
                ManifestFingerprint = fingerprint,
                SizeBytes = sizeBytes,
                VerifiedChunkIndexes = verified.OrderBy(value => value).ToArray(),
                UpdatedAtUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)
            };
            await _stateCache.UpsertAsync(typeof(CultMeshContentTransferStateDocument), state, stateKey).ConfigureAwait(false);
            if (flush) await _stateCache.FlushAsync().ConfigureAwait(false);
        }

        private static CultRecordKey StateKey(string contentHash) => new CultRecordKey("mesh:content-transfer:" + contentHash);

        private static string ManifestFingerprint(CultMeshCdnArtifactManifest manifest)
        {
            var shape = string.Join("|", manifest.Chunks.Select(chunk =>
                chunk.Offset.ToString(CultureInfo.InvariantCulture) + ":" +
                chunk.SizeBytes.ToString(CultureInfo.InvariantCulture) + ":" +
                CultMeshCdn.ParseSha256Hex(chunk.ChunkHash, nameof(chunk.ChunkHash))));
            return CultMeshCdn.HashBytes(System.Text.Encoding.UTF8.GetBytes(manifest.SizeBytes.ToString(CultureInfo.InvariantCulture) + "|" + shape));
        }

        private static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var sha = SHA256.Create();
            var buffer = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
                sha.TransformBlock(buffer, 0, read, null, 0);
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return string.Concat(sha.Hash!.Select(value => value.ToString("x2", CultureInfo.InvariantCulture)));
        }

        private static void PromoteAtomically(string partialPath, string finalPath)
        {
            if (File.Exists(finalPath)) File.Replace(partialPath, finalPath, null);
            else File.Move(partialPath, finalPath);
        }
    }
}
