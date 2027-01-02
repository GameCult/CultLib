using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using GameCult.Caching;
using GameCult.Logging;
using R3;

namespace GameCult.Networking
{
    /// <summary>
    /// Routes CultNet schema-v0 document messages through a <see cref="CultNetDatabase"/>.
    /// </summary>
    public sealed class CultNetDatabaseServer : IDisposable
    {
        private static readonly ILogger DefaultLogger = new NullLogger();
        private static readonly ConditionalWeakTable<ICultNetSchemaServerPeer, StrongBox<long>> FallbackPeerIds = new();
        private static long s_nextFallbackPeerId;
        private readonly ICultNetSchemaServer _server;
        private readonly ICultNetSchemaServerPeerLifecycle? _lifecycle;
        private readonly CultNetDatabase _database;
        private readonly CultNetDatabaseServerOptions _options;
        private readonly ILogger? _loggerOverride;
        private readonly Func<CultNetSnapshotRequestMessage, ICultNetSchemaServerPeer, Task> _snapshotHandler;
        private readonly Func<CultNetSnapshotRequestV1Message, ICultNetSchemaServerPeer, Task> _snapshotHandlerV1;
        private readonly Func<CultNetDocumentPutRawMessage, ICultNetSchemaServerPeer, Task> _putHandler;
        private readonly Func<CultNetDocumentDeleteMessage, ICultNetSchemaServerPeer, Task> _deleteHandler;
        private readonly Func<CultNetHelloMessage, ICultNetSchemaServerPeer, Task> _helloHandler;
        private readonly Func<CultNetShardCatalogRequestMessage, ICultNetSchemaServerPeer, Task> _shardCatalogHandler;
        private readonly Func<CultNetShardLogRequestMessage, ICultNetSchemaServerPeer, Task> _shardLogHandler;
        private readonly Func<CultNetDatabaseSubscribeMessage, ICultNetSchemaServerPeer, Task> _subscribeHandler;
        private readonly Func<CultNetDatabaseSubscribeV1Message, ICultNetSchemaServerPeer, Task> _subscribeHandlerV1;
        private readonly Func<CultNetDatabaseUnsubscribeMessage, ICultNetSchemaServerPeer, Task> _unsubscribeHandler;
        private readonly ConcurrentDictionary<string, IDisposable> _subscriptions = new(StringComparer.Ordinal);
        private readonly object _subscriptionGate = new();
        private bool _disposed;

        /// <summary>
        /// Creates and attaches a database message bridge to a server.
        /// </summary>
        public CultNetDatabaseServer(
            ICultNetSchemaServer server,
            CultNetDatabase database,
            CultNetDatabaseServerOptions? options = null,
            ILogger? logger = null)
        {
            _server = server ?? throw new ArgumentNullException(nameof(server));
            _lifecycle = server as ICultNetSchemaServerPeerLifecycle;
            _database = database ?? throw new ArgumentNullException(nameof(database));
            _options = options ?? new CultNetDatabaseServerOptions();
            _loggerOverride = logger;
            if (_options.MaxSubscriptionsPerPeer <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options),
                    "MaxSubscriptionsPerPeer must be greater than zero.");
            }
            if (_options.MaxShardLogEntriesPerResponse <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options),
                    "MaxShardLogEntriesPerResponse must be greater than zero.");
            }
            _snapshotHandler = HandleSnapshotRequestAsync;
            _snapshotHandlerV1 = HandleSnapshotRequestV1Async;
            _putHandler = HandlePutAsync;
            _deleteHandler = HandleDeleteAsync;
            _helloHandler = HandleHelloAsync;
            _shardCatalogHandler = HandleShardCatalogRequestAsync;
            _shardLogHandler = HandleShardLogRequestAsync;
            _subscribeHandler = HandleSubscribeAsync;
            _subscribeHandlerV1 = HandleSubscribeV1Async;
            _unsubscribeHandler = HandleUnsubscribeAsync;

            _server.OnCultNet(_snapshotHandler);
            _server.OnCultNet(_snapshotHandlerV1);
            _server.OnCultNet(_putHandler);
            _server.OnCultNet(_deleteHandler);
            _server.OnCultNet(_helloHandler);
            _server.OnCultNet(_shardCatalogHandler);
            _server.OnCultNet(_shardLogHandler);
            _server.OnCultNet(_subscribeHandler);
            _server.OnCultNet(_subscribeHandlerV1);
            _server.OnCultNet(_unsubscribeHandler);
            if (_lifecycle != null)
            {
                _lifecycle.PeerDisconnected += OnPeerDisconnected;
            }
        }

        private ILogger Logger => _loggerOverride
            ?? _options.Logger
            ?? (_server as ICultNetSchemaServerLogger)?.Logger
            ?? DefaultLogger;

        /// <summary>
        /// Gets the database used by this bridge.
        /// </summary>
        public CultNetDatabase Database => _database;

        /// <summary>
        /// Creates a raw snapshot response from the database cache.
        /// </summary>
        public CultNetSnapshotResponseRawMessage CreateSnapshotResponse(CultNetSnapshotRequestMessage request) =>
            CreateSnapshotResponse(request, peer: null);

        private CultNetSnapshotResponseRawMessage CreateSnapshotResponse(
            CultNetSnapshotRequestMessage request,
            ICultNetSchemaServerPeer? peer)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (!string.IsNullOrWhiteSpace(request.ShardId))
            {
                var shard = _database.Shards.FirstOrDefault(candidate =>
                    string.Equals(candidate.ShardId, request.ShardId, StringComparison.Ordinal));
                if (shard == null)
                {
                    throw new InvalidOperationException($"Shard '{request.ShardId}' is not known by this database.");
                }

                if (request.ShardEpoch.HasValue && request.ShardEpoch.Value != shard.Epoch)
                {
                    throw new CultNetShardAuthorityException(
                        shard,
                        $"Shard '{shard.ShardId}' is at epoch {shard.Epoch}, not request epoch {request.ShardEpoch.Value}.",
                        "stale_epoch");
                }

                return _database.CreateShardSnapshotResponse(
                    shard,
                    string.IsNullOrWhiteSpace(request.MessageId) ? Guid.NewGuid().ToString("N") : request.MessageId,
                    request,
                    rowFilter: (descriptor, key) => CanReadDescriptor(
                        peer,
                        CultNetDatabaseReadOperation.Snapshot,
                        descriptor,
                        key,
                        shard.ShardId,
                        shard.Epoch));
            }

            // A database serves only what its shards own and what the read authority admits.
            return _database.Documents.CreateRawSnapshotResponse(
                _database.Cache,
                string.IsNullOrWhiteSpace(request.MessageId) ? Guid.NewGuid().ToString("N") : request.MessageId,
                request,
                options: null,
                rowFilter: (descriptor, key) =>
                    _database.Owns(descriptor, key) &&
                    CanReadDescriptor(
                        peer,
                        CultNetDatabaseReadOperation.Snapshot,
                        descriptor,
                        key,
                        shardId: null,
                        shardEpoch: null));
        }

        /// <summary>
        /// Answers a typed-selection snapshot request (R-A, docs/cultnet-selection-cut.md): the door,
        /// then one evaluation over the database's rows in last-write order, through
        /// <see cref="CultNetDocumentRegistry.CreateSelectionResponse"/>.
        /// </summary>
        public CultNetSnapshotResponseRawV1Message CreateSelectionResponse(CultNetSnapshotRequestV1Message request) =>
            CreateSelectionResponse(request, peer: null);

        private CultNetSnapshotResponseRawV1Message CreateSelectionResponse(
            CultNetSnapshotRequestV1Message request,
            ICultNetSchemaServerPeer? peer)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            return _database.Documents.CreateSelectionResponse(
                _database.Cache,
                string.IsNullOrWhiteSpace(request.MessageId) ? Guid.NewGuid().ToString("N") : request.MessageId,
                request.Selection,
                ordinalOf: (schemaId, key) => _database.LastWriteSequence(schemaId, key) ?? 0,
                asOf: _database.CurrentAsOf(),
                // R-Q: asOf is one shard-log watermark, so a selection whose matched rows span more than
                // one shard's log is refused rather than answered against a watermark that is not
                // exact for all of them.
                // A row whose schema no shard owns or whose read is denied is left out before evaluation.
                options: null,
                rowFilter: (descriptor, key) =>
                    _database.Owns(descriptor, key) &&
                    CanReadDescriptor(
                        peer,
                        CultNetDatabaseReadOperation.Selection,
                        descriptor,
                        key,
                        shardId: null,
                        shardEpoch: null),
                shardIdOf: (schemaId, key) => _database.ResolveShard(schemaId, key).ShardId,
                cursorKey: _database.CursorKey,
                // S-9: once the matched rows resolve to one shard, asOf is that shard's own watermark,
                // not CurrentAsOf()'s database-wide maximum across every shard.
                asOfForShard: _database.CurrentAsOf);
        }

        /// <summary>
        /// Creates a shard catalog response from the database shard map.
        /// </summary>
        public CultNetShardCatalogResponseMessage CreateShardCatalogResponse(CultNetShardCatalogRequestMessage request) =>
            CreateShardCatalogResponse(request, peer: null);

        private CultNetShardCatalogResponseMessage CreateShardCatalogResponse(
            CultNetShardCatalogRequestMessage request,
            ICultNetSchemaServerPeer? peer)
        {
            var response = _database.CreateShardCatalogResponse(request);
            if (response.Shards.Length == 0)
            {
                return response;
            }

            var filteredShards = new List<CultNetShardDescriptorMessage>(response.Shards.Length);
            foreach (var shard in response.Shards)
            {
                if (shard.SchemaIds.Length == 0)
                {
                    if (CanRead(peer, CultNetDatabaseReadOperation.ShardCatalog, string.Empty, default, shard.ShardId, shard.Epoch))
                    {
                        filteredShards.Add(shard);
                    }
                    continue;
                }

                var allowedSchemas = shard.SchemaIds
                    .Where(schemaId => CanRead(peer, CultNetDatabaseReadOperation.ShardCatalog, schemaId, default, shard.ShardId, shard.Epoch))
                    .ToArray();
                if (allowedSchemas.Length == 0)
                {
                    continue;
                }

                filteredShards.Add(new CultNetShardDescriptorMessage
                {
                    ShardId = shard.ShardId,
                    OwnerRuntimeId = shard.OwnerRuntimeId,
                    Epoch = shard.Epoch,
                    IsPrimary = shard.IsPrimary,
                    SchemaIds = allowedSchemas,
                    KeyPrefix = shard.KeyPrefix,
                    PrimaryEndpoints = shard.PrimaryEndpoints,
                    ReplicaEndpoints = shard.ReplicaEndpoints,
                    ReadReplicaEndpoints = shard.ReadReplicaEndpoints,
                    Region = shard.Region
                });
            }

            return new CultNetShardCatalogResponseMessage
            {
                MessageId = response.MessageId,
                Shards = filteredShards.ToArray()
            };
        }

        /// <summary>
        /// Creates a shard mutation-log response from the database log.
        /// </summary>
        public CultNetShardLogResponseMessage CreateShardLogResponse(CultNetShardLogRequestMessage request) =>
            CreateShardLogResponse(request, peer: null);

        private CultNetShardLogResponseMessage CreateShardLogResponse(
            CultNetShardLogRequestMessage request,
            ICultNetSchemaServerPeer? peer)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (string.IsNullOrWhiteSpace(request.ShardId))
            {
                throw new ArgumentException("Shard log request requires a shardId.", nameof(request));
            }

            var shard = _database.Shards.FirstOrDefault(candidate =>
                string.Equals(candidate.ShardId, request.ShardId, StringComparison.Ordinal));
            if (shard == null)
            {
                if (!CanRead(peer, CultNetDatabaseReadOperation.ShardLog, string.Empty, default, request.ShardId, request.ShardEpoch))
                {
                    return new CultNetShardLogResponseMessage
                    {
                        MessageId = RequestMessageId(request.MessageId),
                        ShardId = request.ShardId,
                        Entries = Array.Empty<CultNetShardLogEntryMessage>()
                    };
                }

                return new CultNetShardLogResponseMessage
                {
                    MessageId = RequestMessageId(request.MessageId),
                    ShardId = request.ShardId,
                    ResyncRequired = true,
                    Reason = "unknown_shard"
                };
            }

            var shardAuthorized = shard.SchemaIds.Count == 0
                ? CanRead(peer, CultNetDatabaseReadOperation.ShardLog, string.Empty, default, shard.ShardId, shard.Epoch)
                : shard.SchemaIds.Any(schemaId => CanRead(peer, CultNetDatabaseReadOperation.ShardLog, schemaId, default, shard.ShardId, shard.Epoch));
            if (!shardAuthorized)
            {
                return new CultNetShardLogResponseMessage
                {
                    MessageId = RequestMessageId(request.MessageId),
                    ShardId = request.ShardId,
                    Entries = Array.Empty<CultNetShardLogEntryMessage>()
                };
            }

            if (request.ShardEpoch.HasValue && request.ShardEpoch.Value != shard.Epoch)
            {
                return new CultNetShardLogResponseMessage
                {
                    MessageId = RequestMessageId(request.MessageId),
                    ShardId = request.ShardId,
                    ShardEpoch = shard.Epoch,
                    ResyncRequired = true,
                    Reason = "stale_epoch"
                };
            }

            var compactedThrough = _database.GetCompactedMutationLogSequence(request.ShardId);
            if (request.AfterSequence < compactedThrough)
            {
                return new CultNetShardLogResponseMessage
                {
                    MessageId = RequestMessageId(request.MessageId),
                    ShardId = request.ShardId,
                    ShardEpoch = shard.Epoch,
                    ResyncRequired = true,
                    Reason = "compacted_history",
                    CompactedThrough = compactedThrough
                };
            }

            var effectiveLimit = Math.Clamp(
                request.Limit ?? _options.MaxShardLogEntriesPerResponse,
                0,
                _options.MaxShardLogEntriesPerResponse);
            if (effectiveLimit == 0)
            {
                return new CultNetShardLogResponseMessage
                {
                    MessageId = RequestMessageId(request.MessageId),
                    ShardId = request.ShardId,
                    ShardEpoch = shard.Epoch,
                    Entries = Array.Empty<CultNetShardLogEntryMessage>()
                };
            }

            var filteredEntries = new List<CultNetShardLogEntryMessage>(effectiveLimit);
            var cursor = request.AfterSequence;
            var scanned = 0;
            var maxScan = _options.MaxShardLogEntriesPerResponse * 8;
            while (filteredEntries.Count < effectiveLimit && scanned < maxScan)
            {
                var batch = _database.GetMutationLogMessages(request.ShardId, cursor, effectiveLimit);
                if (batch.Count == 0)
                {
                    break;
                }

                var previousCursor = cursor;
                foreach (var entry in batch)
                {
                    scanned++;
                    if (entry.Sequence > cursor)
                    {
                        cursor = entry.Sequence;
                    }

                    if (CanReadLogEntry(peer, shard, entry))
                    {
                        filteredEntries.Add(entry);
                        if (filteredEntries.Count >= effectiveLimit)
                        {
                            break;
                        }
                    }
                }

                if (batch.Count < effectiveLimit || cursor <= previousCursor)
                {
                    break;
                }
            }

            return new CultNetShardLogResponseMessage
            {
                MessageId = RequestMessageId(request.MessageId),
                ShardId = request.ShardId,
                ShardEpoch = shard.Epoch,
                Entries = filteredEntries.ToArray()
            };
        }

        /// <summary>
        /// Detaches handlers from the server.
        /// </summary>
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_lifecycle != null)
            {
                _lifecycle.PeerDisconnected -= OnPeerDisconnected;
            }
            _server.RemoveCultNetMessageListener<CultNetSnapshotRequestMessage>(_snapshotHandler);
            _server.RemoveCultNetMessageListener<CultNetSnapshotRequestV1Message>(_snapshotHandlerV1);
            _server.RemoveCultNetMessageListener<CultNetDocumentPutRawMessage>(_putHandler);
            _server.RemoveCultNetMessageListener<CultNetDocumentDeleteMessage>(_deleteHandler);
            _server.RemoveCultNetMessageListener<CultNetHelloMessage>(_helloHandler);
            _server.RemoveCultNetMessageListener<CultNetShardCatalogRequestMessage>(_shardCatalogHandler);
            _server.RemoveCultNetMessageListener<CultNetShardLogRequestMessage>(_shardLogHandler);
            _server.RemoveCultNetMessageListener<CultNetDatabaseSubscribeMessage>(_subscribeHandler);
            _server.RemoveCultNetMessageListener<CultNetDatabaseSubscribeV1Message>(_subscribeHandlerV1);
            _server.RemoveCultNetMessageListener<CultNetDatabaseUnsubscribeMessage>(_unsubscribeHandler);
            lock (_subscriptionGate)
            {
                foreach (var subscription in _subscriptions.Values)
                {
                    subscription.Dispose();
                }

                _subscriptions.Clear();
            }
        }

        private void OnPeerDisconnected(ICultNetSchemaServerPeer disconnectedPeer)
        {
            var peerKey = PeerKey(disconnectedPeer);
            List<IDisposable> removed;
            lock (_subscriptionGate)
            {
                var keys = _subscriptions
                    .Where(entry => entry.Value is SubscriptionEntry sub && string.Equals(sub.PeerKey, peerKey, StringComparison.Ordinal))
                    .Select(entry => entry.Key)
                    .ToArray();
                if (keys.Length == 0)
                {
                    return;
                }

                removed = new List<IDisposable>(keys.Length);
                foreach (var key in keys)
                {
                    if (_subscriptions.TryRemove(key, out var subscription))
                    {
                        removed.Add(subscription);
                    }
                }
            }

            foreach (var subscription in removed)
            {
                subscription.Dispose();
            }
        }

        private Task HandleSnapshotRequestAsync(CultNetSnapshotRequestMessage request, ICultNetSchemaServerPeer peer)
        {
            peer.SendCultNet(CreateSnapshotResponse(request, peer));
            return Task.CompletedTask;
        }

        private Task HandleSnapshotRequestV1Async(CultNetSnapshotRequestV1Message request, ICultNetSchemaServerPeer peer)
        {
            try
            {
                peer.SendCultNet(CreateSelectionResponse(request, peer));
            }
            catch (CultNetSelectionInvalidException ex)
            {
                peer.SendCultNet(CultNetErrorMessage.ForSelectionInvalid(ex));
            }
            catch (CultNetSelectionCursorException ex)
            {
                peer.SendCultNet(CultNetErrorMessage.ForCursor(ex));
            }
            catch (CultNetSelectionReferenceOutsideTargetException ex)
            {
                peer.SendCultNet(CultNetErrorMessage.ForReferenceOutsideTarget(ex));
            }
            // R-AM: an untyped fault answers like HandleShardLogRequestAsync/HandlePutAsync's own
            // catch (Exception) - a CultNetErrorMessage on the wire, not silence. Before this, only
            // the three typed selection exceptions were caught here; anything else propagated up into
            // the dispatch backstop (CultNetRudpSchemaServer.cs), which swallowed it with no log and
            // hid SM-6's ArgumentNullException regression for a whole batch.
            catch (Exception ex)
            {
                Logger.LogError($"CultNet snapshot v1 request failed: {ex.Message}");
                peer.SendCultNet(new CultNetErrorMessage { Error = "the snapshot request could not be answered" });
            }

            return Task.CompletedTask;
        }

        private Task HandleShardCatalogRequestAsync(CultNetShardCatalogRequestMessage request, ICultNetSchemaServerPeer peer)
        {
            peer.SendCultNet(CreateShardCatalogResponse(request, peer));
            return Task.CompletedTask;
        }

        private Task HandleShardLogRequestAsync(CultNetShardLogRequestMessage request, ICultNetSchemaServerPeer peer)
        {
            try
            {
                peer.SendCultNet(CreateShardLogResponse(request, peer));
            }
            catch (Exception ex)
            {
                Logger.LogError($"CultNet shard log request failed: {ex.Message}");
                peer.SendCultNet(new CultNetErrorMessage { Error = "the shard log request could not be answered" });
            }

            return Task.CompletedTask;
        }

        // The one question asked of the write authority per received write. None configured refuses; an authority that throws
        // refuses too (fail closed) and the fault is logged as an error.
        private Action<string, CultRecordKey> Authorize(
            ICultNetSchemaServerPeer peer,
            CultNetRemoteWriteOperation operation,
            string? shardId,
            long? shardEpoch)
        {
            return (schemaId, key) =>
            {
                var request = new CultNetRemoteWriteRequest(peer, operation, schemaId, key, shardId, shardEpoch);
                var authority = _options.RemoteWriteAuthority;
                if (authority == null)
                {
                    throw new CultNetRemoteWriteRefusedException(request, "no remote write authority is configured");
                }

                CultNetRemoteWriteDecision decision;
                try
                {
                    decision = authority.Decide(request);
                }
                catch (Exception ex)
                {
                    Logger.LogError($"CultNet remote write authority failed: {ex.Message}");
                    throw new CultNetRemoteWriteRefusedException(request, "the write authority failed");
                }

                if (decision == null || !decision.IsGranted)
                {
                    throw new CultNetRemoteWriteRefusedException(request, decision?.Reason);
                }
            };
        }

        // A hello decides the connection's write framing if it is the first thing to (write-receipt.md, "Capability"). The
        // server answers a receipt-capable hello with its own, so the client can tell a receipt server from a legacy one.
        private Task HandleHelloAsync(CultNetHelloMessage hello, ICultNetSchemaServerPeer peer)
        {
            var receiptChannel = (peer as ICultNetReceiptAwarePeer)?.WriteReceiptChannel;
            if (receiptChannel != null && receiptChannel.SettleWriteFraming(hello))
            {
                Answer(peer, new CultNetHelloMessage
                {
                    RuntimeId = "gamecult-networking-database-server",
                    RuntimeKind = "dotnet",
                    SupportedMessageVersions = [CultNetSchemaVersions.WriteAdmitted, CultNetSchemaVersions.ErrorV1]
                });
            }

            return Task.CompletedTask;
        }

        // The write's receipt state, or null when its connection did not opt in (it is then answered exactly as before).
        private CultNetReceiptedWrite? BeginReceipted(
            ICultNetSchemaServerPeer peer,
            string operation,
            string? messageId,
            string? schemaId,
            string? recordKey,
            byte[]? payload)
        {
            var receiptChannel = (peer as ICultNetReceiptAwarePeer)?.WriteReceiptChannel;
            if (receiptChannel == null) return null;
            receiptChannel.SettleWriteFraming(null);
            var session = receiptChannel.WriteReceipts;
            return session == null
                ? null
                : new CultNetReceiptedWrite(session, message => Answer(peer, message), operation, messageId, schemaId, recordKey, payload);
        }

        // Every frame a write can be answered with. Mock point for tests: the answer leaves through the peer's transport. An
        // answer that cannot be queued ends the connection: the peer settles its write as session_ended, never as silence.
        private void Answer(ICultNetSchemaServerPeer peer, ICultNetSchemaMessage message)
        {
            try
            {
                Send(peer, message);
            }
            catch (Exception ex)
            {
                Logger.LogWarning($"CultNet write answer could not be sent; ending the connection: {ex.Message}");
                EndPeer(peer);
            }
        }

        private static void Send(ICultNetSchemaServerPeer peer, ICultNetSchemaMessage message)
        {
            switch (message)
            {
                case CultNetWriteAdmittedMessage admitted: peer.SendCultNet(admitted); break;
                case CultNetErrorV1Message error: peer.SendCultNet(error); break;
                case CultNetErrorMessage error: peer.SendCultNet(error); break;
                case CultNetHelloMessage hello: peer.SendCultNet(hello); break;
                default: throw new ArgumentException($"{message.GetType().Name} is not a write answer.", nameof(message));
            }
        }

        // A write that names nothing is refused as a frame that does not read, exactly as the Rust server's decoder refuses it
        // (write-receipt.md, "Required fields"), never handed to the store: a blank schemaId, recordKey or storedAt, an empty
        // payload, and a source id or tag that is present but blank.
        private static bool IsUnreadableWriteTarget(string? schemaId, string? recordKey) =>
            IsBlank(schemaId) || IsBlank(recordKey);

        private static bool IsUnreadableDocument(CultNetRawDocumentRecord document) =>
            IsUnreadableWriteTarget(document.SchemaId, document.RecordKey)
            || IsBlank(document.StoredAt)
            || document.Payload == null || document.Payload.Length == 0
            || IsPresentButBlank(document.SourceRuntimeId)
            || IsPresentButBlank(document.SourceAgentId)
            || IsPresentButBlank(document.SourceRole)
            || document.Tags != null && document.Tags.Any(IsBlank);

        private static bool IsPresentButBlank(string? value) => value != null && IsBlank(value);

        // Blank is the Unicode White_Space property, listed here and in write-receipt.md, not char.IsWhiteSpace: the platform's
        // own test follows its Unicode tables (and has put U+180E in the set), the spec's does not move. A null is not text.
        private static bool IsBlank(string? value) => value == null || value.All(IsWhiteSpaceCodePoint);

        private static bool IsWhiteSpaceCodePoint(char c) =>
            c is (>= '\u0009' and <= '\u000D') or '\u0020' or '\u0085' or '\u00A0' or '\u1680'
                or (>= '\u2000' and <= '\u200A') or '\u2028' or '\u2029' or '\u202F' or '\u205F' or '\u3000';

        // A refusal: error.v1 carrying the write's id for a receipt-capable connection, the v0 error for any other.
        private static void Refuse(ICultNetSchemaServerPeer peer, CultNetReceiptedWrite? write, CultNetErrorMessage error)
        {
            if (write != null) write.Refused(error);
            else peer.SendCultNet(error);
        }

        // Rule 6: a forward is answered with what the primary answered, under the original id. A refusal the primary sent is
        // relayed; silence or any other failure relays nothing, so the client settles it unconfirmed.
        private void RelayForwardFailure(CultNetReceiptedWrite write, Exception failure)
        {
            if (failure is CultNetWriteRefusedException refused)
            {
                write.Refused(refused.Refusal);
                return;
            }

            Logger.LogWarning($"CultNet forwarded write was not answered by its primary: {failure.Message}");
            // Only a forward that provably never left (not sent) may be forwarded again. Every other failure, silence or not, is
            // unconfirmed: the primary may have applied it, so the id is never forwarded again on this session.
            if (failure is CultNetWriteNotSentException) write.NotSent();
            else write.LeftSilent();
        }

        private async Task HandlePutAsync(CultNetDocumentPutRawMessage message, ICultNetSchemaServerPeer peer)
        {
            var write = BeginReceipted(peer, "put", message.MessageId, message.Document?.SchemaId, message.Document?.RecordKey, message.Document?.Payload);
            var idRefusal = write?.IdRefusal;
            if (idRefusal != null)
            {
                write!.Refused(idRefusal);
                return;
            }

            var missing = message.Document == null ? "document" : message.Document.SchemaId == null ? "schemaId" : null;
            if (missing != null)
            {
                Refuse(peer, write, CultNetErrorMessage.ForMessageInvalid(missing, $"{missing} is required"));
                return;
            }

            if (IsUnreadableDocument(message.Document!))
            {
                Refuse(peer, write, CultNetErrorMessage.ForUnreadableMessage());
                return;
            }

            if (write != null && !write.Begin()) return;

            var authorize = Authorize(peer, CultNetRemoteWriteOperation.Put, message.ShardId, message.ShardEpoch);
            try
            {
                await _database.ApplyPutAsync(message, authorize).ConfigureAwait(false);
                write?.Admitted();
            }
            catch (CultNetRemoteWriteRefusedException ex)
            {
                Logger.LogWarning($"CultNet raw put refused: {ex.Message}");
                Refuse(peer, write, CultNetErrorMessage.ForRemoteWriteRefused(ex.Request, ex.Reason));
            }
            catch (CultNetStoredAtStampException ex)
            {
                Logger.LogWarning($"CultNet raw put refused: {ex.Message}");
                Refuse(peer, write, CultNetErrorMessage.ForMessageInvalid("document", "document.storedAt is not a stamp"));
            }
            catch (CultNetShardAuthorityException ex)
            {
                bool forwarded;
                try
                {
                    forwarded = await TryForwardPutAsync(ex, message).ConfigureAwait(false);
                }
                catch (CultNetWriteUnconfirmedException) when (write == null)
                {
                    // A peer that did not opt in is told nothing of a forward its primary left unanswered.
                    return;
                }
                catch (Exception failure) when (write != null)
                {
                    RelayForwardFailure(write, failure);
                    return;
                }

                if (forwarded)
                {
                    write?.Admitted();
                }
                else
                {
                    Logger.LogError($"CultNet raw put authority failed: {ex.Message}");
                    Refuse(peer, write, CreateRoutingError(ex));
                }
            }
            catch (CultNetUnownedSchemaException ex)
            {
                Logger.LogWarning($"CultNet raw put refused: {ex.Message}");
                Refuse(peer, write, CultNetErrorMessage.ForUnownedSchema(ex));
            }
            catch (Exception ex) when (CommittedWithLogFailure(ex))
            {
                // The write committed and was published; only its shard log failed, so the peer is not told it was refused.
                Logger.LogWarning($"CultNet raw put committed but its shard log failed: {ex.Message}");
                write?.Admitted();
            }
            catch (Exception ex)
            {
                Logger.LogError($"CultNet raw put failed: {ex.Message}");
                Refuse(peer, write, new CultNetErrorMessage { Error = CultNetWriteReceiptSession.WriteFailedText });
            }
        }

        private async Task HandleDeleteAsync(CultNetDocumentDeleteMessage message, ICultNetSchemaServerPeer peer)
        {
            var write = BeginReceipted(peer, "delete", message.MessageId, message.SchemaId, message.RecordKey, null);
            var idRefusal = write?.IdRefusal;
            if (idRefusal != null)
            {
                write!.Refused(idRefusal);
                return;
            }

            if (message.SchemaId == null)
            {
                Refuse(peer, write, CultNetErrorMessage.ForMessageInvalid("schemaId", "schemaId is required"));
                return;
            }

            if (IsUnreadableWriteTarget(message.SchemaId, message.RecordKey))
            {
                Refuse(peer, write, CultNetErrorMessage.ForUnreadableMessage());
                return;
            }

            if (write != null && !write.Begin()) return;

            var authorize = Authorize(peer, CultNetRemoteWriteOperation.Delete, message.ShardId, message.ShardEpoch);
            try
            {
                await _database.ApplyDeleteAsync(message, authorize).ConfigureAwait(false);
                write?.Admitted();
            }
            catch (CultNetRemoteWriteRefusedException ex)
            {
                Logger.LogWarning($"CultNet raw delete refused: {ex.Message}");
                Refuse(peer, write, CultNetErrorMessage.ForRemoteWriteRefused(ex.Request, ex.Reason));
            }
            catch (CultNetShardAuthorityException ex)
            {
                bool forwarded;
                try
                {
                    forwarded = await TryForwardDeleteAsync(ex, message).ConfigureAwait(false);
                }
                catch (CultNetWriteUnconfirmedException) when (write == null)
                {
                    return;
                }
                catch (Exception failure) when (write != null)
                {
                    RelayForwardFailure(write, failure);
                    return;
                }

                if (forwarded)
                {
                    write?.Admitted();
                }
                else
                {
                    Refuse(peer, write, CreateRoutingError(ex));
                }
            }
            catch (CultNetUnownedSchemaException ex)
            {
                Logger.LogWarning($"CultNet raw delete refused: {ex.Message}");
                Refuse(peer, write, CultNetErrorMessage.ForUnownedSchema(ex));
            }
            catch (Exception ex) when (CommittedWithLogFailure(ex))
            {
                Logger.LogWarning($"CultNet raw delete committed but its shard log failed: {ex.Message}");
                write?.Admitted();
            }
            catch (Exception)
            {
                Refuse(peer, write, new CultNetErrorMessage { Error = CultNetWriteReceiptSession.WriteFailedText });
            }
        }

        private Task HandleSubscribeAsync(CultNetDatabaseSubscribeMessage message, ICultNetSchemaServerPeer peer)
        {
            var subscriptionId = string.IsNullOrWhiteSpace(message.SubscriptionId)
                ? message.MessageId
                : message.SubscriptionId;
            if (string.IsNullOrWhiteSpace(subscriptionId))
            {
                peer.SendCultNet(CultNetErrorMessage.ForMessageInvalid("subscriptionId", "Database subscription requires a subscriptionId or messageId."));
                return Task.CompletedTask;
            }

            var key = SubscriptionKey(peer, subscriptionId);
            if (!TryRegisterSubscription(peer, key, () => CreateSubscription(message, subscriptionId, peer)))
            {
                peer.SendCultNet(new CultNetErrorMessage
                {
                    Error = $"Peer subscription limit ({_options.MaxSubscriptionsPerPeer}) exceeded."
                });
                return Task.CompletedTask;
            }

            if (message.IncludeSnapshot)
            {
                try
                {
                    peer.SendCultNet(CreateSnapshotResponse(new CultNetSnapshotRequestMessage
                    {
                        MessageId = message.MessageId,
                        SchemaIds = message.SchemaIds,
                        RecordKeys = message.RecordKeys
                    }, peer));
                }
                catch
                {
                    RemoveSubscription(key);
                    throw;
                }
            }
            else
            {
                peer.SendCultNet(new CultNetSnapshotResponseRawMessage
                {
                    MessageId = message.MessageId,
                    Documents = Array.Empty<CultNetRawDocumentRecord>()
                });
            }

            return Task.CompletedTask;
        }

        private Task HandleSubscribeV1Async(CultNetDatabaseSubscribeV1Message message, ICultNetSchemaServerPeer peer)
        {
            var subscriptionId = string.IsNullOrWhiteSpace(message.SubscriptionId)
                ? message.MessageId
                : message.SubscriptionId;
            if (string.IsNullOrWhiteSpace(subscriptionId))
            {
                peer.SendCultNet(CultNetErrorMessage.ForMessageInvalid("subscriptionId", "Database subscription requires a subscriptionId or messageId."));
                return Task.CompletedTask;
            }

            // S-11: the door runs first, unconditionally (R-F) - a selection that is invalid for reasons
            // unrelated to its hop (an empty keys list, an undeclared index, ...) reports that refusal,
            // not a hop refusal that has nothing to do with why it was actually rejected.
            try
            {
                message.Selection.Validate(_database.Cache.Registry.AllDescriptors.ToArray());
            }
            catch (CultNetSelectionInvalidException ex)
            {
                peer.SendCultNet(CultNetErrorMessage.ForSelectionInvalid(ex));
                return Task.CompletedTask;
            }

            // This server delivers live changes through the single-row fast path (CreateChangeMessage /
            // CultNetSelectionEvaluator.Matches), which is set-independent by construction - the same
            // ceiling v0 subscriptions on this server already have. A hop-bearing selection is
            // set-dependent (D6) and needs the subscription server's reconcile loop instead, so it is
            // refused here, after the door, rather than reaching Matches' own InvalidOperationException
            // on the first change. The refused field names whichever hop is actually set - cited, not
            // always cites - so the refusal describes the selection that was actually sent.
            if (message.Selection.HasHop)
            {
                var hopField = message.Selection.Cites != null ? "cites" : "cited";
                peer.SendCultNet(new CultNetErrorMessage
                {
                    Error = $"selection_invalid: selection.{hopField} needs the subscription server's reconcile loop (D6); this server only fast-matches a single row.",
                    Code = "selection_invalid",
                    Details = new CultNetErrorDetails { Field = hopField }
                });
                return Task.CompletedTask;
            }

            var key = SubscriptionKey(peer, subscriptionId);
            if (!TryRegisterSubscription(peer, key, () => CreateSubscription(message.Selection, subscriptionId, peer)))
            {
                peer.SendCultNet(new CultNetErrorMessage
                {
                    Error = $"Peer subscription limit ({_options.MaxSubscriptionsPerPeer}) exceeded."
                });
                return Task.CompletedTask;
            }

            if (message.IncludeSnapshot)
            {
                try
                {
                    peer.SendCultNet(CreateSelectionResponse(new CultNetSnapshotRequestV1Message
                    {
                        MessageId = message.MessageId,
                        Selection = message.Selection
                    }, peer));
                }
                catch (CultNetSelectionInvalidException ex)
                {
                    RemoveSubscription(key);
                    peer.SendCultNet(CultNetErrorMessage.ForSelectionInvalid(ex));
                }
                catch (CultNetSelectionCursorException ex)
                {
                    RemoveSubscription(key);
                    peer.SendCultNet(CultNetErrorMessage.ForCursor(ex));
                }
                catch (CultNetSelectionReferenceOutsideTargetException ex)
                {
                    RemoveSubscription(key);
                    peer.SendCultNet(CultNetErrorMessage.ForReferenceOutsideTarget(ex));
                }
                catch
                {
                    RemoveSubscription(key);
                    throw;
                }
            }
            else
            {
                peer.SendCultNet(new CultNetSnapshotResponseRawV1Message
                {
                    MessageId = message.MessageId,
                    AsOf = _database.CurrentAsOf()
                });
            }

            return Task.CompletedTask;
        }

        private Task HandleUnsubscribeAsync(CultNetDatabaseUnsubscribeMessage message, ICultNetSchemaServerPeer peer)
        {
            var subscriptionId = string.IsNullOrWhiteSpace(message.SubscriptionId)
                ? message.MessageId
                : message.SubscriptionId;
            if (!string.IsNullOrWhiteSpace(subscriptionId))
            {
                RemoveSubscription(SubscriptionKey(peer, subscriptionId));
            }

            return Task.CompletedTask;
        }

        private void RemoveSubscription(string key)
        {
            IDisposable? removed = null;
            lock (_subscriptionGate)
            {
                _subscriptions.TryRemove(key, out removed);
            }

            removed?.Dispose();
        }

        private sealed class SubscriptionEntry : IDisposable
        {
            private readonly IDisposable _inner;

            public SubscriptionEntry(string peerKey, IDisposable inner)
            {
                PeerKey = peerKey;
                _inner = inner;
            }

            public string PeerKey { get; }

            public void Dispose() => _inner.Dispose();
        }

        private bool TryRegisterSubscription(ICultNetSchemaServerPeer peer, string key, Func<IDisposable> createSubscription)
        {
            var peerKey = PeerKey(peer);
            IDisposable? replaced = null;
            lock (_subscriptionGate)
            {
                if (_disposed)
                {
                    return false;
                }

                if (!_subscriptions.ContainsKey(key))
                {
                    var currentCount = _subscriptions.Values.Count(
                        existing => existing is SubscriptionEntry sub && string.Equals(sub.PeerKey, peerKey, StringComparison.Ordinal));
                    if (currentCount >= _options.MaxSubscriptionsPerPeer)
                    {
                        return false;
                    }
                }
                else if (_subscriptions.TryRemove(key, out var existing))
                {
                    replaced = existing;
                }

                _subscriptions[key] = new SubscriptionEntry(peerKey, createSubscription());
            }

            replaced?.Dispose();
            return true;
        }

        private IDisposable CreateSubscription(
            CultNetDatabaseSubscribeMessage request,
            string subscriptionId,
            ICultNetSchemaServerPeer peer)
        {
            // v0 has no engine of its own (docs/cultnet-selection-cut.md, D3/D4): it lowers into a
            // Selection and is matched by the one evaluator, same as a v1 subscribe.
            var selection = new CultNetSelection
            {
                Schemas = request.SchemaIds,
                Keys = request.RecordKeys,
                Projection = CultNetSelectionProjections.Document
            };
            return CreateSubscription(selection, subscriptionId, peer);
        }

        private IDisposable CreateSubscription(
            CultNetSelection selection,
            string subscriptionId,
            ICultNetSchemaServerPeer peer)
        {
            // Keys this subscriber only ever received as a refusal: it was never given them as records.
            var refused = new HashSet<string>(StringComparer.Ordinal);
            return _database.WatchCommits().Subscribe(commit =>
            {
                if (!IsPeerConnected(peer))
                {
                    return;
                }

                try
                {
                    foreach (var message in DeliverCommitCore(commit, subscriptionId, selection, refused, error => peer.SendCultNet(error), peer))
                    {
                        if (!IsPeerConnected(peer))
                        {
                            return;
                        }

                        peer.SendCultNet(message);
                    }
                }
                catch (Exception ex)
                {
                    Logger.LogWarning($"CultNet commit delivery failed for subscription '{subscriptionId}': {ex.Message}");
                }
            });
        }

        // One subscriber's view of one commit. Its changes go out together, tagged with the commit, so a replica applies them as one.
        internal IReadOnlyList<CultNetDatabaseChangeRawMessage> DeliverCommit(
            CultNetDatabaseCommit commit,
            string subscriptionId,
            CultNetSelection selection,
            HashSet<string> refused,
            Action<CultNetErrorMessage> sendError) =>
            DeliverCommitCore(commit, subscriptionId, selection, refused, sendError, peer: null);

        private IReadOnlyList<CultNetDatabaseChangeRawMessage> DeliverCommitCore(
            CultNetDatabaseCommit commit,
            string subscriptionId,
            CultNetSelection selection,
            HashSet<string> refused,
            Action<CultNetErrorMessage> sendError,
            ICultNetSchemaServerPeer? peer)
        {
            var outbound = new List<CultNetDatabaseChangeRawMessage>();
            foreach (var change in commit.Changes)
            {
                var message = DeliverChangeCore(change, subscriptionId, selection, refused, sendError, peer);
                if (message != null)
                    outbound.Add(message);
            }

            if (outbound.Count > 1)
            {
                foreach (var message in outbound)
                {
                    message.CommitId = commit.Id;
                    message.CommitCount = outbound.Count;
                }
            }

            return outbound;
        }

        // One subscriber's view of one change. A variant is not a record CultNet can carry (Q6): the subscriber is told, by key, and
        // is not later told the variant was removed, because it never held it.
        internal CultNetDatabaseChangeRawMessage? DeliverChange(
            object change,
            string subscriptionId,
            CultNetSelection selection,
            HashSet<string> refused,
            Action<CultNetErrorMessage> sendError) =>
            DeliverChangeCore(change, subscriptionId, selection, refused, sendError, peer: null);

        private CultNetDatabaseChangeRawMessage? DeliverChangeCore(
            object change,
            string subscriptionId,
            CultNetSelection selection,
            HashSet<string> refused,
            Action<CultNetErrorMessage> sendError,
            ICultNetSchemaServerPeer? peer)
        {
            CultNetDatabaseChangeRawMessage? outbound;
            try
            {
                outbound = CreateChangeMessageCore(change, subscriptionId, selection, peer);
            }
            catch (NotSupportedException)
            {
                var refusedKey = change.GetType().GetProperty("Key")?.GetValue(change) is CultRecordKey changed ? changed.Value : string.Empty;
                lock (refused)
                    refused.Add(refusedKey);
                sendError(new CultNetErrorMessage { Error = "the record is a variant CultNet cannot carry" });
                return null;
            }

            if (outbound == null)
                return null;
            var recordKey = outbound.RecordKey ?? outbound.Document?.RecordKey ?? string.Empty;
            bool wasRefused;
            lock (refused)
                wasRefused = refused.Remove(recordKey);
            return wasRefused && outbound.ChangeKind == "removed" ? null : outbound;
        }

        internal CultNetDatabaseChangeRawMessage? CreateChangeMessage(
            object change,
            string subscriptionId,
            CultNetSelection selection) =>
            CreateChangeMessageCore(change, subscriptionId, selection, peer: null);

        private CultNetDatabaseChangeRawMessage? CreateChangeMessageCore(
            object change,
            string subscriptionId,
            CultNetSelection selection,
            ICultNetSchemaServerPeer? peer)
        {
            var changeType = change.GetType();
            var key = (CultRecordKey)(changeType.GetProperty("Key")?.GetValue(change) ?? new CultRecordKey(string.Empty));
            var schemaId = (string?)changeType.GetProperty("SchemaId")?.GetValue(change) ?? string.Empty;
            var documentType = changeType.IsGenericType ? changeType.GetGenericArguments()[0] : null;
            var descriptor = documentType == null ? null : _database.Cache.Registry.GetRequired(documentType);
            var kind = (CultNetDatabaseChangeKind)(changeType.GetProperty("Kind")?.GetValue(change) ?? CultNetDatabaseChangeKind.Updated);
            var document = changeType.GetProperty("Document")?.GetValue(change);

            if (descriptor == null)
            {
                return null;
            }

            // R-M: the one binding-alias reconciler (CultNetDocumentRegistry.ExpandSchemaBindingAliases).
            var effectiveSelection = _database.Documents.ExpandSchemaBindingAliases(selection);
            if (!CultNetSelectionEvaluator.Matches(descriptor, key, document, effectiveSelection))
            {
                return null;
            }

            if (!CanReadDescriptor(peer, CultNetDatabaseReadOperation.Subscribe, descriptor, key, shardId: null, shardEpoch: null))
            {
                return null;
            }

            if (kind == CultNetDatabaseChangeKind.Removed || document == null)
            {
                return new CultNetDatabaseChangeRawMessage
                {
                    MessageId = Guid.NewGuid().ToString("N"),
                    SubscriptionId = subscriptionId,
                    ChangeKind = "removed",
                    RecordKey = key.Value,
                    SchemaId = schemaId
                };
            }

            CultNetDocumentRegistry.RefuseVariantChange(_database.Cache, key);
            return new CultNetDatabaseChangeRawMessage
            {
                MessageId = Guid.NewGuid().ToString("N"),
                SubscriptionId = subscriptionId,
                ChangeKind = kind == CultNetDatabaseChangeKind.Added ? "added" : "updated",
                Document = _database.Documents.ToRawRecord(descriptor, key, document, DateTimeOffset.UtcNow.ToString("O"))
            };
        }

        private static string PeerKey(ICultNetSchemaServerPeer peer)
        {
            if (peer is ICultNetSchemaServerPeerIdentity identity)
            {
                return identity.PeerKey;
            }

            var id = FallbackPeerIds.GetValue(peer, _ => new StrongBox<long>(Interlocked.Increment(ref s_nextFallbackPeerId)));
            return $"peer:{id.Value}";
        }

        private static bool IsPeerConnected(ICultNetSchemaServerPeer peer) =>
            peer is not ICultNetSchemaServerPeerIdentity identity || identity.IsConnected;

        private static void EndPeer(ICultNetSchemaServerPeer peer)
        {
            if (peer is ICultNetSchemaServerPeerIdentity identity)
            {
                identity.End();
            }
            else if (peer is ICultNetReceiptAwarePeer receiptAware)
            {
                receiptAware.WriteReceiptChannel?.End();
            }
        }

        private static string SubscriptionKey(ICultNetSchemaServerPeer peer, string subscriptionId)
        {
            var peerKey = PeerKey(peer);
            return $"{peerKey.Length}:{peerKey}:{subscriptionId}";
        }

        private static string RequestMessageId(string messageId)
        {
            return string.IsNullOrWhiteSpace(messageId)
                ? Guid.NewGuid().ToString("N")
                : messageId;
        }

        private bool CanReadLogEntry(ICultNetSchemaServerPeer? peer, CultNetShardDescriptor shard, CultNetShardLogEntryMessage entry)
        {
            if (entry.Put?.Document != null)
            {
                return CanRead(
                    peer,
                    CultNetDatabaseReadOperation.ShardLog,
                    entry.Put.Document.SchemaId,
                    new CultRecordKey(entry.Put.Document.RecordKey),
                    shard.ShardId,
                    shard.Epoch);
            }

            if (entry.Delete != null)
            {
                return CanRead(
                    peer,
                    CultNetDatabaseReadOperation.ShardLog,
                    entry.Delete.SchemaId,
                    new CultRecordKey(entry.Delete.RecordKey),
                    shard.ShardId,
                    shard.Epoch);
            }

            return false;
        }

        private bool CanReadDescriptor(
            ICultNetSchemaServerPeer? peer,
            CultNetDatabaseReadOperation operation,
            CultDocumentDescriptor descriptor,
            CultRecordKey recordKey,
            string? shardId,
            long? shardEpoch)
        {
            var wireSchemaId = _database.Documents.WireSchemaId(descriptor);
            if (_options.RemoteReadAuthority == null)
            {
                return _options.AllowRemotePlayerDataReads || !IsPlayerDataDescriptor(descriptor);
            }

            return CanRead(peer, operation, wireSchemaId, recordKey, shardId, shardEpoch);
        }

        private bool CanRead(
            ICultNetSchemaServerPeer? peer,
            CultNetDatabaseReadOperation operation,
            string schemaId,
            CultRecordKey recordKey,
            string? shardId,
            long? shardEpoch)
        {
            var authority = _options.RemoteReadAuthority;
            if (authority == null)
            {
                return _options.AllowRemotePlayerDataReads || !IsPlayerDataSchemaId(schemaId);
            }

            try
            {
                return authority.CanRead(new CultNetDatabaseReadRequest(
                    peer,
                    operation,
                    schemaId,
                    recordKey,
                    shardId,
                    shardEpoch));
            }
            catch (Exception ex)
            {
                Logger.LogError($"CultNet remote read authority failed: {ex.Message}");
                return false;
            }
        }

        private bool IsPlayerDataDescriptor(CultDocumentDescriptor descriptor)
        {
            return descriptor.DocumentType == typeof(PlayerData) ||
                   IsPlayerDataSchemaId(descriptor.SchemaId) ||
                   IsPlayerDataSchemaId(_database.Documents.WireSchemaId(descriptor));
        }

        private bool IsPlayerDataSchemaId(string? schemaId)
        {
            if (string.IsNullOrWhiteSpace(schemaId))
            {
                return false;
            }

            if (CultNetSchemaAliasMatching.Matches("gamecult.player_data", schemaId))
            {
                return true;
            }

            var binding = _database.Documents.GetByDocumentType(typeof(PlayerData));
            if (binding != null && string.Equals(binding.SchemaId, schemaId, StringComparison.Ordinal))
            {
                return true;
            }

            return _database.Cache.Registry.AllDescriptors.Any(descriptor =>
                descriptor.DocumentType == typeof(PlayerData) &&
                CultNetSchemaAliasMatching.Matches(schemaId, descriptor));
        }

        // A CultNetShardLogException means the write committed and was published (the writer hears of a failed log afterwards);
        // the cache wraps it in an AggregateException when something else failed in the same hold.
        private static bool CommittedWithLogFailure(Exception exception) =>
            exception is CultNetShardLogException ||
            exception is AggregateException aggregate && aggregate.Flatten().InnerExceptions.Any(inner => inner is CultNetShardLogException);

        // Fixed text: the routing refusal never carries an exception's own message (the shard and reason travel in the hint).
        internal const string RoutingRefusalText = "the write belongs to another shard primary";

        private static CultNetErrorMessage CreateRoutingError(CultNetShardAuthorityException exception)
        {
            return new CultNetErrorMessage
            {
                Error = RoutingRefusalText,
                RoutingHint = new CultNetShardRoutingHint
                {
                    Reason = exception.Reason,
                    Shard = CultNetDatabase.ToMessage(exception.Shard)
                }
            };
        }

        /// <summary>
        /// Attempts to forward a rejected raw put to the shard owner.
        /// </summary>
        public async Task<bool> TryForwardPutAsync(
            CultNetShardAuthorityException exception,
            CultNetDocumentPutRawMessage message)
        {
            if (!_options.ForwardNonPrimaryWrites ||
                _options.WriteForwarder == null ||
                exception.Reason != "not_primary")
            {
                return false;
            }

            message.ShardId ??= exception.Shard.ShardId;
            message.ShardEpoch ??= exception.Shard.Epoch;
            await _options.WriteForwarder.ForwardPutAsync(exception.Shard, message).ConfigureAwait(false);
            return true;
        }

        /// <summary>
        /// Attempts to forward a rejected raw delete to the shard owner.
        /// </summary>
        public async Task<bool> TryForwardDeleteAsync(
            CultNetShardAuthorityException exception,
            CultNetDocumentDeleteMessage message)
        {
            if (!_options.ForwardNonPrimaryWrites ||
                _options.WriteForwarder == null ||
                exception.Reason != "not_primary")
            {
                return false;
            }

            message.ShardId ??= exception.Shard.ShardId;
            message.ShardEpoch ??= exception.Shard.Epoch;
            await _options.WriteForwarder.ForwardDeleteAsync(exception.Shard, message).ConfigureAwait(false);
            return true;
        }
    }
}
