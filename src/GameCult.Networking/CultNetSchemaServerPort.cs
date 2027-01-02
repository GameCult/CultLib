using System;
using System.Net;
using System.Threading.Tasks;
using GameCult.Logging;

namespace GameCult.Networking
{
    /// <summary>
    /// Transport-neutral schema-v0 peer surface for service bridges.
    /// </summary>
    public interface ICultNetSchemaServerPeer
    {
        /// <summary>
        /// Sends a schema-v0 message to this peer.
        /// </summary>
        void SendCultNet<TMessage>(TMessage message)
            where TMessage : ICultNetSchemaMessage;
    }

    /// <summary>
    /// Transport-neutral schema-v0 server surface for service bridges.
    /// </summary>
    public interface ICultNetSchemaServer
    {
        /// <summary>
        /// Registers a schema-v0 handler.
        /// </summary>
        void OnCultNet<TMessage>(Func<TMessage, ICultNetSchemaServerPeer, Task> callback)
            where TMessage : ICultNetSchemaMessage;

        /// <summary>
        /// Removes a previously registered schema-v0 handler.
        /// </summary>
        void RemoveCultNetMessageListener<TMessage>(Delegate callback)
            where TMessage : ICultNetSchemaMessage;
    }

    /// <summary>Optional physical peer location used for locality-sensitive transport negotiation.</summary>
    public interface ICultNetSchemaServerPeerLocation
    {
        /// <summary>Gets the remote physical endpoint when the transport exposes one.</summary>
        EndPoint? RemoteEndPoint { get; }
    }

    /// <summary>
    /// Optional transport-neutral peer identity, liveness, and termination surface for stateful service bridges.
    /// </summary>
    public interface ICultNetSchemaServerPeerIdentity
    {
        /// <summary>Gets a stable identity key for this peer session within its host server.</summary>
        string PeerKey { get; }

        /// <summary>Gets whether the peer is currently connected and able to receive messages.</summary>
        bool IsConnected { get; }

        /// <summary>Ends the peer connection when a required answer cannot be delivered.</summary>
        void End();
    }

    /// <summary>
    /// Optional authenticated session identity exposed by transports that perform peer authentication.
    /// </summary>
    public interface ICultNetAuthenticatedSchemaPeer
    {
        /// <summary>Gets the authenticated player identifier, or <see cref="Guid.Empty"/> if unauthenticated.</summary>
        Guid AuthenticatedPlayerId { get; }

        /// <summary>Gets the authenticated username, or <c>null</c> if unauthenticated.</summary>
        string? AuthenticatedUsername { get; }

        /// <summary>Gets whether this peer holds a verified authenticated session identity.</summary>
        bool IsAuthenticated { get; }
    }

    /// <summary>
    /// Optional logger surface exposed by schema servers.
    /// </summary>
    public interface ICultNetSchemaServerLogger
    {
        /// <summary>Gets the logger used by the server.</summary>
        ILogger Logger { get; }
    }

    /// <summary>
    /// Optional transport-neutral peer Lifecycle surface for stateful service bridges.
    /// </summary>
    public interface ICultNetSchemaServerPeerLifecycle
    {
        /// <summary>
        /// Raised after a peer session is no longer able to receive service output.
        /// </summary>
        event Action<ICultNetSchemaServerPeer> PeerDisconnected;
    }

    internal interface ICultNetReceiptAwarePeer
    {
        CultNetWriteReceiptChannel? WriteReceiptChannel { get; }
    }
}
