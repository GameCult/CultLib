using System;
using System.Linq;
using System.Threading.Tasks;

namespace GameCult.Networking
{
    /// <summary>
    /// Bridges schema-v0 simulation observation messages into a local observation hub.
    /// </summary>
    public sealed class CultNetSimulationObservationServer : IDisposable
    {
        private readonly ICultNetSchemaServer _server;
        private readonly CultNetSimulationObservationHub _hub;
        private readonly Action<CultNetSimulationObservationMessage, ICultNetSchemaServerPeer?>? _authorizeObservation;
        private readonly Func<CultNetSimulationObservationMessage, ICultNetSchemaServerPeer?, double>? _resolveObservationWeight;
        private readonly Func<CultNetSimulationObservationMessage, ICultNetSchemaServerPeer, Task> _observationHandler;
        private volatile bool _disposed;

        /// <summary>
        /// Creates and attaches a simulation observation bridge.
        /// </summary>
        public CultNetSimulationObservationServer(
            ICultNetSchemaServer server,
            CultNetSimulationObservationHub hub,
            Action<CultNetSimulationObservationMessage>? authorizeObservation = null)
            : this(
                server,
                hub,
                authorizeObservation == null
                    ? null
                    : (Action<CultNetSimulationObservationMessage, ICultNetSchemaServerPeer?>)((message, _) => authorizeObservation(message)),
                peerAware: true,
                resolveObservationWeight: null)
        {
        }

        /// <summary>
        /// Creates and attaches a peer-aware simulation observation bridge with optional server-side weight resolution.
        /// </summary>
        public CultNetSimulationObservationServer(
            ICultNetSchemaServer server,
            CultNetSimulationObservationHub hub,
            Action<CultNetSimulationObservationMessage, ICultNetSchemaServerPeer?>? authorizeObservation,
            bool peerAware = true,
            Func<CultNetSimulationObservationMessage, ICultNetSchemaServerPeer?, double>? resolveObservationWeight = null)
        {
            _ = peerAware;
            _server = server ?? throw new ArgumentNullException(nameof(server));
            _hub = hub ?? throw new ArgumentNullException(nameof(hub));
            _authorizeObservation = authorizeObservation;
            _resolveObservationWeight = resolveObservationWeight;
            _observationHandler = HandleObservationAsync;
            _server.OnCultNet(_observationHandler);
        }

        /// <summary>
        /// Gets the observation hub used by this bridge.
        /// </summary>
        public CultNetSimulationObservationHub Hub => _hub;

        /// <summary>
        /// Applies an observation message and returns current candidate messages for the same subject.
        /// </summary>
        public CultNetSimulationConsensusCandidateMessage[] CreateCandidateMessages(
            CultNetSimulationObservationMessage message) =>
            CreateCandidateMessages(message, peer: null);

        /// <summary>
        /// Applies an observation message with optional transport peer identity and returns current candidate messages for the same subject.
        /// </summary>
        public CultNetSimulationConsensusCandidateMessage[] CreateCandidateMessages(
            CultNetSimulationObservationMessage message,
            ICultNetSchemaServerPeer? peer)
        {
            if (message == null) throw new ArgumentNullException(nameof(message));
            if (message.Observation == null)
            {
                throw new ArgumentException("Observation payload is required.", nameof(message));
            }

            _authorizeObservation?.Invoke(message, peer);

            var fieldError = CultNetSimulationConsensus.ValidateObservationFields(message.Observation);
            if (fieldError != null)
            {
                throw new ArgumentException(fieldError, nameof(message));
            }

            var weightError = CultNetSimulationConsensus.ValidateWeight(
                message.Observation.Weight,
                _hub.MaxObservationWeight);
            if (weightError != null)
            {
                throw new ArgumentOutOfRangeException("weight", weightError);
            }

            var resolvedWeight = _resolveObservationWeight?.Invoke(message, peer) ?? 1d;
            var resolvedWeightError = CultNetSimulationConsensus.ValidateWeight(resolvedWeight, _hub.MaxObservationWeight);
            if (resolvedWeightError != null)
            {
                throw new ArgumentOutOfRangeException(
                    "weight",
                    "Observation weight is rejected by server policy.");
            }

            if (message.Observation.Weight > resolvedWeight)
            {
                throw new ArgumentOutOfRangeException(
                    "weight",
                    $"Observation weight {message.Observation.Weight} exceeds server-resolved weight {resolvedWeight} for witness '{message.Observation.WitnessRuntimeId}'.");
            }

            return _hub.Submit(message)
                .Select(candidate => CultNetSimulationConsensusCandidateMessage.FromCandidate(
                    message.MessageId,
                    candidate))
                .ToArray();
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _server.RemoveCultNetMessageListener<CultNetSimulationObservationMessage>(_observationHandler);
        }

        private Task HandleObservationAsync(CultNetSimulationObservationMessage message, ICultNetSchemaServerPeer peer)
        {
            try
            {
                foreach (var candidate in CreateCandidateMessages(message, peer))
                {
                    peer.SendCultNet(candidate);
                }
            }
            catch (UnauthorizedAccessException ex)
            {
                peer.SendCultNet(new CultNetErrorMessage
                {
                    Error = string.IsNullOrWhiteSpace(ex.Message)
                        ? "Simulation observation denied."
                        : ex.Message
                });
            }
            catch (ArgumentException ex)
            {
                var field = string.Equals(ex.ParamName, "weight", StringComparison.Ordinal)
                    ? "weight"
                    : "observation";
                var reason = string.IsNullOrWhiteSpace(ex.Message)
                    ? "Simulation observation is invalid."
                    : ex.Message;
                peer.SendCultNet(CultNetErrorMessage.ForMessageInvalid(field, reason));
            }
            catch (Exception)
            {
                peer.SendCultNet(new CultNetErrorMessage
                {
                    Error = "Simulation observation could not be processed."
                });
            }

            return Task.CompletedTask;
        }
    }
}
