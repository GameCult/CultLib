using System;
using GameCult.Caching;

namespace GameCult.Networking
{
    /// <summary>
    /// Decides whether a connected peer may read a record or schema through
    /// <see cref="CultNetDatabaseServer"/>.
    /// </summary>
    public interface ICultNetDatabaseReadAuthority
    {
        /// <summary>
        /// Returns <c>true</c> when the peer may read the requested target.
        /// </summary>
        bool CanRead(CultNetDatabaseReadRequest request);
    }

    /// <summary>
    /// The kind of remote read a peer asked for.
    /// </summary>
    public enum CultNetDatabaseReadOperation
    {
        /// <summary>Snapshot v0 request.</summary>
        Snapshot,
        /// <summary>Selection v1 snapshot request.</summary>
        Selection,
        /// <summary>Shard catalog request.</summary>
        ShardCatalog,
        /// <summary>Shard mutation log request.</summary>
        ShardLog,
        /// <summary>Database subscription snapshot or live change delivery.</summary>
        Subscribe
    }

    /// <summary>
    /// One remote database read, as the read authority sees it.
    /// </summary>
    public sealed class CultNetDatabaseReadRequest
    {
        /// <summary>
        /// Creates a read request.
        /// </summary>
        public CultNetDatabaseReadRequest(
            ICultNetSchemaServerPeer? peer,
            CultNetDatabaseReadOperation operation,
            string schemaId,
            CultRecordKey recordKey,
            string? shardId,
            long? shardEpoch)
        {
            Peer = peer;
            Operation = operation;
            SchemaId = schemaId;
            RecordKey = recordKey;
            ShardId = shardId;
            ShardEpoch = shardEpoch;
        }

        /// <summary>Gets the peer connection the request arrived on, or <c>null</c> for local server-side calls.</summary>
        public ICultNetSchemaServerPeer? Peer { get; }

        /// <summary>Gets the read operation.</summary>
        public CultNetDatabaseReadOperation Operation { get; }

        /// <summary>Gets the schema id of the record or shard entry.</summary>
        public string SchemaId { get; }

        /// <summary>Gets the record key, when a specific record is being evaluated.</summary>
        public CultRecordKey RecordKey { get; }

        /// <summary>Gets the shard id, when the read is shard-scoped.</summary>
        public string? ShardId { get; }

        /// <summary>Gets the shard epoch, when the read is shard-scoped.</summary>
        public long? ShardEpoch { get; }
    }
}
