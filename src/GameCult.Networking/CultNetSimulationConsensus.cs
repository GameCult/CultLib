using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using MessagePack;
using R3;

namespace GameCult.Networking
{
    /// <summary>
    /// One witness report about a deterministic simulation fact.
    /// </summary>
    [MessagePackObject]
    public sealed class CultNetSimulationObservation
    {
        /// <summary>
        /// Gets or sets the observing runtime id.
        /// </summary>
        [Key("witnessRuntimeId")] public string WitnessRuntimeId { get; set; } = string.Empty;
        /// <summary>
        /// Gets or sets the shard id containing the observed simulation.
        /// </summary>
        [Key("shardId")] public string ShardId { get; set; } = string.Empty;
        /// <summary>
        /// Gets or sets the shard epoch observed by the witness.
        /// </summary>
        [Key("shardEpoch")] public long ShardEpoch { get; set; }
        /// <summary>
        /// Gets or sets the simulation frame or tick.
        /// </summary>
        [Key("frame")] public long Frame { get; set; }
        /// <summary>
        /// Gets or sets the subject this observation is about.
        /// </summary>
        [Key("subjectId")] public string SubjectId { get; set; } = string.Empty;
        /// <summary>
        /// Gets or sets the kind of claim, such as hit, input, collision, or ownership.
        /// </summary>
        [Key("claimKind")] public string ClaimKind { get; set; } = string.Empty;
        /// <summary>
        /// Gets or sets the content hash of the witness claim.
        /// </summary>
        [Key("claimHash")] public string ClaimHash { get; set; } = string.Empty;
        /// <summary>
        /// Gets or sets optional human-readable or app-specific claim detail.
        /// </summary>
        [Key("claimSummary")] public string? ClaimSummary { get; set; }
        /// <summary>
        /// Gets or sets the witness weight. Normal clients should use 1.
        /// </summary>
        [Key("weight")] public double Weight { get; set; } = 1d;
        /// <summary>
        /// Gets or sets the observation timestamp.
        /// </summary>
        [Key("observedAt")] public string ObservedAt { get; set; } = string.Empty;

        /// <summary>
        /// Computes a stable claim hash from ordered claim parts.
        /// </summary>
        public static string ComputeClaimHash(params string[] parts)
        {
            if (parts == null) throw new ArgumentNullException(nameof(parts));
            var canonical = string.Join("\u001F", parts.Select(part => part ?? string.Empty));
            using var sha = SHA256.Create();
            var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(canonical));
            return string.Concat(bytes.Select(value => value.ToString("x2")));
        }
    }

    /// <summary>
    /// Controls deterministic witness aggregation.
    /// </summary>
    public sealed class CultNetSimulationConsensusOptions
    {
        /// <summary>
        /// Gets or sets the minimum distinct witnesses required before a claim can be accepted.
        /// </summary>
        public int MinimumWitnesses { get; set; } = 1;
        /// <summary>
        /// Gets or sets the minimum weight required before a claim can be accepted.
        /// </summary>
        public double MinimumWeight { get; set; } = 1d;
        /// <summary>
        /// Gets or sets the fraction of observed weight required for quorum.
        /// </summary>
        public double QuorumRatio { get; set; } = 0.5d;
        private double _maxObservationWeight = 100d;

        /// <summary>
        /// Gets or sets the maximum accepted weight for a single observation.
        /// </summary>
        public double MaxObservationWeight
        {
            get => _maxObservationWeight;
            set
            {
                if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0d)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(value),
                        "MaxObservationWeight must be finite and positive.");
                }

                _maxObservationWeight = value;
            }
        }
        /// <summary>
        /// Gets or sets the maximum number of recent observations retained by an observation hub.
        /// </summary>
        public int MaxObservations { get; set; } = 16_384;
    }

    /// <summary>
    /// A deterministic consensus candidate derived from witness observations.
    /// </summary>
    public sealed class CultNetSimulationConsensusCandidate
    {
        /// <summary>
        /// Creates a consensus candidate.
        /// </summary>
        public CultNetSimulationConsensusCandidate(
            string shardId,
            long shardEpoch,
            long frame,
            string subjectId,
            string claimKind,
            string claimHash,
            string? claimSummary,
            int witnessCount,
            double supportWeight,
            double totalWeight,
            bool hasQuorum)
        {
            ShardId = shardId;
            ShardEpoch = shardEpoch;
            Frame = frame;
            SubjectId = subjectId;
            ClaimKind = claimKind;
            ClaimHash = claimHash;
            ClaimSummary = claimSummary;
            WitnessCount = witnessCount;
            SupportWeight = supportWeight;
            TotalWeight = totalWeight;
            HasQuorum = hasQuorum;
        }

        /// <summary>
        /// Gets the shard id.
        /// </summary>
        public string ShardId { get; }
        /// <summary>
        /// Gets the shard epoch.
        /// </summary>
        public long ShardEpoch { get; }
        /// <summary>
        /// Gets the simulation frame.
        /// </summary>
        public long Frame { get; }
        /// <summary>
        /// Gets the subject id.
        /// </summary>
        public string SubjectId { get; }
        /// <summary>
        /// Gets the claim kind.
        /// </summary>
        public string ClaimKind { get; }
        /// <summary>
        /// Gets the claim hash.
        /// </summary>
        public string ClaimHash { get; }
        /// <summary>
        /// Gets optional claim detail.
        /// </summary>
        public string? ClaimSummary { get; }
        /// <summary>
        /// Gets the distinct witness count supporting this candidate.
        /// </summary>
        public int WitnessCount { get; }
        /// <summary>
        /// Gets supporting witness weight.
        /// </summary>
        public double SupportWeight { get; }
        /// <summary>
        /// Gets total observed witness weight for the same subject/frame/kind.
        /// </summary>
        public double TotalWeight { get; }
        /// <summary>
        /// Gets whether the candidate crossed the configured quorum.
        /// </summary>
        public bool HasQuorum { get; }
        /// <summary>
        /// Gets support divided by total observed weight.
        /// </summary>
        public double Confidence => TotalWeight <= 0d ? 0d : SupportWeight / TotalWeight;
    }

    /// <summary>
    /// Aggregates simulation observations into deterministic consensus candidates.
    /// </summary>
    public sealed class CultNetSimulationConsensus
    {
        private readonly CultNetSimulationConsensusOptions _options;

        /// <summary>
        /// Creates a consensus aggregator.
        /// </summary>
        public CultNetSimulationConsensus(CultNetSimulationConsensusOptions? options = null)
        {
            _options = options ?? new CultNetSimulationConsensusOptions();
            if (double.IsNaN(_options.MaxObservationWeight) ||
                double.IsInfinity(_options.MaxObservationWeight) ||
                _options.MaxObservationWeight <= 0d)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options),
                    "MaxObservationWeight must be finite and positive.");
            }
        }

        /// <summary>
        /// Returns the strongest candidate for each observed shard/frame/subject/claim kind.
        /// </summary>
        public IReadOnlyList<CultNetSimulationConsensusCandidate> BuildCandidates(
            IEnumerable<CultNetSimulationObservation> observations)
        {
            if (observations == null) throw new ArgumentNullException(nameof(observations));
            var clean = observations
                .Where(IsAdmissible)
                .GroupBy(DeduplicationKey)
                .Select(group => group.First())
                .ToArray();

            return clean
                .GroupBy(SubjectKey)
                .Select(BuildCandidate)
                .OrderBy(candidate => candidate.ShardId, StringComparer.Ordinal)
                .ThenBy(candidate => candidate.ShardEpoch)
                .ThenBy(candidate => candidate.Frame)
                .ThenBy(candidate => candidate.SubjectId, StringComparer.Ordinal)
                .ThenBy(candidate => candidate.ClaimKind, StringComparer.Ordinal)
                .ToArray();
        }

        private CultNetSimulationConsensusCandidate BuildCandidate(
            IGrouping<string, CultNetSimulationObservation> subjectGroup)
        {
            var rawTotalWeight = subjectGroup.Sum(WeightOf);
            var maxWeight = subjectGroup.Max(WeightOf);
            var normalizedTotalWeight = maxWeight > 0d
                ? subjectGroup.Sum(observation => WeightOf(observation) / maxWeight)
                : 0d;

            var bestClaim = subjectGroup
                .GroupBy(observation => observation.ClaimHash, StringComparer.Ordinal)
                .Select(group =>
                {
                    var rawWeight = group.Sum(WeightOf);
                    var normalizedWeight = maxWeight > 0d
                        ? group.Sum(observation => WeightOf(observation) / maxWeight)
                        : 0d;
                    return new
                    {
                        ClaimHash = group.Key,
                        Observations = group.ToArray(),
                        RawWeight = rawWeight,
                        NormalizedWeight = normalizedWeight
                    };
                })
                .OrderByDescending(candidate => candidate.NormalizedWeight)
                .ThenBy(candidate => candidate.ClaimHash, StringComparer.Ordinal)
                .First();
            var first = bestClaim.Observations
                .OrderBy(observation => observation.WitnessRuntimeId, StringComparer.Ordinal)
                .First();
            var witnessCount = bestClaim.Observations
                .Select(observation => observation.WitnessRuntimeId)
                .Distinct(StringComparer.Ordinal)
                .Count();
            var hasQuorum = witnessCount >= _options.MinimumWitnesses &&
                            bestClaim.RawWeight >= _options.MinimumWeight &&
                            normalizedTotalWeight > 0d &&
                            bestClaim.NormalizedWeight / normalizedTotalWeight >= _options.QuorumRatio;

            var reportNormalized = double.IsInfinity(rawTotalWeight) || double.IsInfinity(bestClaim.RawWeight);
            var reportedSupportWeight = reportNormalized ? bestClaim.NormalizedWeight : bestClaim.RawWeight;
            var reportedTotalWeight = reportNormalized ? normalizedTotalWeight : rawTotalWeight;

            return new CultNetSimulationConsensusCandidate(
                first.ShardId,
                first.ShardEpoch,
                first.Frame,
                first.SubjectId,
                first.ClaimKind,
                bestClaim.ClaimHash,
                first.ClaimSummary,
                witnessCount,
                reportedSupportWeight,
                reportedTotalWeight,
                hasQuorum);
        }

        /// <summary>
        /// Gets the maximum accepted weight for a single observation.
        /// </summary>
        public double MaxObservationWeight => _options.MaxObservationWeight;

        /// <summary>
        /// Validates an observation weight against finite/positive bounds and the configured cap.
        /// Returns <c>null</c> when admissible, or a clear refusal reason otherwise.
        /// </summary>
        public static string? ValidateWeight(double weight, double maxObservationWeight = 100d)
        {
            if (double.IsNaN(maxObservationWeight) ||
                double.IsInfinity(maxObservationWeight) ||
                maxObservationWeight <= 0d)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxObservationWeight),
                    "MaxObservationWeight must be finite and positive.");
            }

            if (double.IsNaN(weight) || double.IsInfinity(weight))
            {
                return "Observation weight must be finite.";
            }

            if (weight <= 0d)
            {
                return "Observation weight must be positive.";
            }

            if (weight > maxObservationWeight)
            {
                return "Observation weight exceeds the maximum allowed weight.";
            }

            return null;
        }

        /// <summary>
        /// Validates non-weight observation fields and slot delimiters.
        /// Returns <c>null</c> when valid, or a clear refusal reason otherwise.
        /// </summary>
        public static string? ValidateObservationFields(CultNetSimulationObservation? observation)
        {
            if (observation == null)
            {
                return "Observation payload is required.";
            }

            if (string.IsNullOrWhiteSpace(observation.WitnessRuntimeId))
            {
                return "Observation WitnessRuntimeId must be non-empty.";
            }

            if (string.IsNullOrWhiteSpace(observation.ShardId))
            {
                return "Observation ShardId must be non-empty.";
            }

            if (string.IsNullOrWhiteSpace(observation.SubjectId))
            {
                return "Observation SubjectId must be non-empty.";
            }

            if (string.IsNullOrWhiteSpace(observation.ClaimKind))
            {
                return "Observation ClaimKind must be non-empty.";
            }

            if (string.IsNullOrWhiteSpace(observation.ClaimHash))
            {
                return "Observation ClaimHash must be non-empty.";
            }

            if (observation.ShardId.IndexOf('\u001F') >= 0 ||
                observation.SubjectId.IndexOf('\u001F') >= 0 ||
                observation.ClaimKind.IndexOf('\u001F') >= 0)
            {
                return "Observation slot identifiers cannot contain U+001F.";
            }

            return null;
        }

        /// <summary>
        /// Validates observation fields and weight against this consensus instance's configured options.
        /// Returns <c>null</c> when admissible, or a clear refusal reason otherwise.
        /// </summary>
        public string? ValidateObservation(CultNetSimulationObservation? observation)
        {
            return ValidateObservationFields(observation)
                ?? ValidateWeight(observation!.Weight, _options.MaxObservationWeight);
        }

        internal static bool IsValid(CultNetSimulationObservation observation)
        {
            return observation != null &&
                   !string.IsNullOrWhiteSpace(observation.WitnessRuntimeId) &&
                   !string.IsNullOrWhiteSpace(observation.ShardId) &&
                   !string.IsNullOrWhiteSpace(observation.SubjectId) &&
                   !string.IsNullOrWhiteSpace(observation.ClaimKind) &&
                   !string.IsNullOrWhiteSpace(observation.ClaimHash) &&
                   observation.ShardId.IndexOf('\u001F') < 0 &&
                   observation.SubjectId.IndexOf('\u001F') < 0 &&
                   observation.ClaimKind.IndexOf('\u001F') < 0 &&
                   ValidateWeight(observation.Weight, double.MaxValue) == null;
        }

        internal bool IsAdmissible(CultNetSimulationObservation observation)
        {
            return ValidateObservation(observation) == null;
        }

        private double WeightOf(CultNetSimulationObservation observation)
        {
            return ValidateWeight(observation.Weight, _options.MaxObservationWeight) == null
                ? observation.Weight
                : 0d;
        }

        private static string DeduplicationKey(CultNetSimulationObservation observation)
        {
            return EncodeKey(
                observation.WitnessRuntimeId,
                observation.ShardId,
                observation.ShardEpoch.ToString(CultureInfo.InvariantCulture),
                observation.Frame.ToString(CultureInfo.InvariantCulture),
                observation.SubjectId,
                observation.ClaimKind);
        }

        private static string SubjectKey(CultNetSimulationObservation observation)
        {
            return EncodeKey(
                observation.ShardId,
                observation.ShardEpoch.ToString(CultureInfo.InvariantCulture),
                observation.Frame.ToString(CultureInfo.InvariantCulture),
                observation.SubjectId,
                observation.ClaimKind);
        }

        private static string EncodeKey(params string[] parts)
        {
            var builder = new StringBuilder();
            foreach (var part in parts)
            {
                var value = part ?? string.Empty;
                builder.Append(value.Length.ToString(CultureInfo.InvariantCulture))
                    .Append(':')
                    .Append(value)
                    .Append('|');
            }

            return builder.ToString();
        }
    }

    /// <summary>
    /// Collects witness observations and publishes updated consensus candidates.
    /// </summary>
    public sealed class CultNetSimulationObservationHub : IDisposable
    {
        private readonly object _gate = new();
        private readonly Queue<CultNetSimulationObservation> _observations = new();
        private readonly int _maxObservations;
        private readonly CultNetSimulationConsensus _consensus;
        private readonly Subject<CultNetSimulationObservation> _observationStream = new();
        private readonly Subject<CultNetSimulationConsensusCandidate> _candidateStream = new();
        private volatile bool _disposed;

        /// <summary>
        /// Creates an observation hub.
        /// </summary>
        public CultNetSimulationObservationHub(CultNetSimulationConsensusOptions? options = null)
        {
            options ??= new CultNetSimulationConsensusOptions();
            if (options.MaxObservations <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options),
                    "MaxObservations must be positive.");
            }

            _maxObservations = options.MaxObservations;
            _consensus = new CultNetSimulationConsensus(options);
        }

        /// <summary>
        /// Gets the maximum accepted weight for a single observation.
        /// </summary>
        public double MaxObservationWeight => _consensus.MaxObservationWeight;

        /// <summary>
        /// Validates an observation's fields and weight against this hub's consensus options.
        /// Returns <c>null</c> when admissible, or a clear refusal reason otherwise.
        /// </summary>
        public string? ValidateObservation(CultNetSimulationObservation? observation) =>
            _consensus.ValidateObservation(observation);

        /// <summary>
        /// Gets a snapshot of observations currently held by the hub.
        /// </summary>
        public IReadOnlyList<CultNetSimulationObservation> Observations
        {
            get
            {
                lock (_gate)
                {
                    return _observations.Select(CloneObservation).ToArray();
                }
            }
        }

        /// <summary>
        /// Watches accepted witness observations.
        /// </summary>
        public Observable<CultNetSimulationObservation> WatchObservations()
        {
            ThrowIfDisposed();
            return _observationStream;
        }

        /// <summary>
        /// Watches consensus candidate updates.
        /// </summary>
        public Observable<CultNetSimulationConsensusCandidate> WatchCandidates()
        {
            ThrowIfDisposed();
            return _candidateStream;
        }

        /// <summary>
        /// Adds an observation and returns current candidates for the same observed subject.
        /// </summary>
        public IReadOnlyList<CultNetSimulationConsensusCandidate> Submit(CultNetSimulationObservation observation)
        {
            ThrowIfDisposed();
            if (observation == null) throw new ArgumentNullException(nameof(observation));
            if (!_consensus.IsAdmissible(observation))
            {
                return Array.Empty<CultNetSimulationConsensusCandidate>();
            }

            var stored = CloneObservation(observation);
            CultNetSimulationObservation[] snapshot;
            lock (_gate)
            {
                ThrowIfDisposed();
                while (_observations.Count >= _maxObservations)
                {
                    _observations.Dequeue();
                }

                _observations.Enqueue(stored);
                snapshot = _observations.Select(CloneObservation).ToArray();
            }

            try
            {
                _observationStream.OnNext(CloneObservation(stored));
            }
            catch (ObjectDisposedException)
            {
                return Array.Empty<CultNetSimulationConsensusCandidate>();
            }

            var candidates = _consensus.BuildCandidates(snapshot)
                .Where(candidate => MatchesSubject(candidate, stored))
                .ToArray();
            foreach (var candidate in candidates)
            {
                try
                {
                    _candidateStream.OnNext(candidate);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }

            return candidates;
        }

        private static CultNetSimulationObservation CloneObservation(CultNetSimulationObservation observation) =>
            new()
            {
                WitnessRuntimeId = observation.WitnessRuntimeId,
                ShardId = observation.ShardId,
                ShardEpoch = observation.ShardEpoch,
                Frame = observation.Frame,
                SubjectId = observation.SubjectId,
                ClaimKind = observation.ClaimKind,
                ClaimHash = observation.ClaimHash,
                ClaimSummary = observation.ClaimSummary,
                Weight = observation.Weight,
                ObservedAt = observation.ObservedAt
            };

        /// <summary>
        /// Adds an observation message and returns current candidates for the same observed subject.
        /// </summary>
        public IReadOnlyList<CultNetSimulationConsensusCandidate> Submit(CultNetSimulationObservationMessage message)
        {
            if (message == null) throw new ArgumentNullException(nameof(message));
            return Submit(message.Observation);
        }

        /// <inheritdoc />
        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _observations.Clear();
            }

            _observationStream.Dispose();
            _candidateStream.Dispose();
        }

        private static bool MatchesSubject(
            CultNetSimulationConsensusCandidate candidate,
            CultNetSimulationObservation observation)
        {
            return string.Equals(candidate.ShardId, observation.ShardId, StringComparison.Ordinal) &&
                   candidate.ShardEpoch == observation.ShardEpoch &&
                   candidate.Frame == observation.Frame &&
                   string.Equals(candidate.SubjectId, observation.SubjectId, StringComparison.Ordinal) &&
                   string.Equals(candidate.ClaimKind, observation.ClaimKind, StringComparison.Ordinal);
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(CultNetSimulationObservationHub));
            }
        }
    }
}
