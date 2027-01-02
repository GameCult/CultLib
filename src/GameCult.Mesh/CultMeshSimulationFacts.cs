using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GameCult.Caching;
using GameCult.Networking;
using MessagePack;

namespace GameCult.Mesh
{
    /// <summary>
    /// Committed simulation fact derived from witness consensus.
    /// </summary>
    [CultDocument("gamecult.mesh.simulation_fact", "gamecult.mesh.simulation_fact.v1")]
    [MessagePackObject]
    public sealed class CultMeshSimulationFact
    {
        /// <summary>
        /// Stable fact identifier.
        /// </summary>
        [Key(0)]
        [CultRole]
        public string FactId { get; set; } = string.Empty;

        /// <summary>
        /// Shard containing the simulation.
        /// </summary>
        [Key(1)]
        [CultRole]
        public string ShardId { get; set; } = string.Empty;

        /// <summary>
        /// Shard authority epoch observed by witnesses.
        /// </summary>
        [Key(2)]
        public long ShardEpoch { get; set; }

        /// <summary>
        /// Simulation frame or tick.
        /// </summary>
        [Key(3)]
        [CultRole]
        public long Frame { get; set; }

        /// <summary>
        /// Subject the fact is about.
        /// </summary>
        [Key(4)]
        [CultRole]
        public string SubjectId { get; set; } = string.Empty;

        /// <summary>
        /// Fact kind, such as hit, collision, or ownership.
        /// </summary>
        [Key(5)]
        [CultRole]
        public string ClaimKind { get; set; } = string.Empty;

        /// <summary>
        /// Hash of the accepted claim.
        /// </summary>
        [Key(6)]
        public string ClaimHash { get; set; } = string.Empty;

        /// <summary>
        /// Optional readable or app-specific claim detail.
        /// </summary>
        [Key(7)]
        public string? ClaimSummary { get; set; }

        /// <summary>
        /// Number of distinct witnesses supporting the fact.
        /// </summary>
        [Key(8)]
        public int WitnessCount { get; set; }

        /// <summary>
        /// Supporting witness weight.
        /// </summary>
        [Key(9)]
        public double SupportWeight { get; set; }

        /// <summary>
        /// Total observed weight for the same subject/frame/kind.
        /// </summary>
        [Key(10)]
        public double TotalWeight { get; set; }

        /// <summary>
        /// Support divided by total observed weight.
        /// </summary>
        [Key(11)]
        public double Confidence { get; set; }

        /// <summary>
        /// Commit timestamp.
        /// </summary>
        [Key(12)]
        public string CommittedAt { get; set; } = string.Empty;

        /// <summary>
        /// Builds a deterministic record key for a simulation fact.
        /// </summary>
        public static CultRecordKey CreateRecordKey(CultNetSimulationConsensusCandidate candidate)
        {
            if (candidate == null) throw new ArgumentNullException(nameof(candidate));
            return new CultRecordKey("simulation:" + ComputeFactId(candidate));
        }

        /// <summary>
        /// Builds the deterministic slot key for a consensus candidate over
        /// <c>(ShardId, ShardEpoch, Frame, SubjectId, ClaimKind)</c>.
        /// <see cref="CultNetSimulationConsensusCandidate.ClaimHash"/> is intentionally excluded because
        /// only one fact may commit per subject/frame slot across C#, Python, and TypeScript interop;
        /// conflicting claims for an already-committed slot are rejected by
        /// <see cref="CultMeshSimulationFactCommitter.CommitAsync"/>.
        /// </summary>
        public static string ComputeFactId(CultNetSimulationConsensusCandidate candidate)
        {
            if (candidate == null) throw new ArgumentNullException(nameof(candidate));
            ValidateSlotComponent(candidate.ShardId, nameof(candidate.ShardId));
            ValidateSlotComponent(candidate.SubjectId, nameof(candidate.SubjectId));
            ValidateSlotComponent(candidate.ClaimKind, nameof(candidate.ClaimKind));
            var canonical = string.Join("\u001F",
                candidate.ShardId,
                candidate.ShardEpoch,
                candidate.Frame,
                candidate.SubjectId,
                candidate.ClaimKind);
            using var sha = SHA256.Create();
            var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(canonical));
            return string.Concat(bytes.Select(value => value.ToString("x2")));
        }

        private static void ValidateSlotComponent(string? value, string name)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException($"Simulation fact slot component '{name}' must be non-empty.", name);
            }

            if (value!.IndexOf('\u001F') >= 0)
            {
                throw new ArgumentException($"Simulation fact slot component '{name}' must not contain U+001F.", name);
            }
        }

        /// <summary>
        /// Creates a committed fact document from a quorum candidate.
        /// </summary>
        public static CultMeshSimulationFact FromCandidate(
            CultNetSimulationConsensusCandidate candidate,
            string? committedAt = null)
        {
            if (candidate == null) throw new ArgumentNullException(nameof(candidate));
            return new CultMeshSimulationFact
            {
                FactId = ComputeFactId(candidate),
                ShardId = candidate.ShardId,
                ShardEpoch = candidate.ShardEpoch,
                Frame = candidate.Frame,
                SubjectId = candidate.SubjectId,
                ClaimKind = candidate.ClaimKind,
                ClaimHash = candidate.ClaimHash,
                ClaimSummary = candidate.ClaimSummary,
                WitnessCount = candidate.WitnessCount,
                SupportWeight = candidate.SupportWeight,
                TotalWeight = candidate.TotalWeight,
                Confidence = candidate.Confidence,
                CommittedAt = string.IsNullOrWhiteSpace(committedAt)
                    ? DateTimeOffset.UtcNow.ToString("O")
                    : committedAt!
            };
        }
    }

    /// <summary>
    /// Commits quorum simulation candidates into the CultMesh database.
    /// </summary>
    public sealed class CultMeshSimulationFactCommitter
    {
        private readonly CultNetDatabase _database;
        private readonly SemaphoreSlim _commitGate = new(1, 1);

        /// <summary>
        /// Creates a simulation fact committer.
        /// </summary>
        public CultMeshSimulationFactCommitter(CultNetDatabase database)
        {
            _database = database ?? throw new ArgumentNullException(nameof(database));
        }

        /// <summary>
        /// Commits a quorum candidate as a simulation fact document. Rejects conflicting claims
        /// targeting an already-committed slot and treats identical re-commits as idempotent.
        /// </summary>
        public async Task<CultRecordHandle<CultMeshSimulationFact>> CommitAsync(
            CultNetSimulationConsensusCandidate candidate)
        {
            if (candidate == null) throw new ArgumentNullException(nameof(candidate));
            if (!candidate.HasQuorum)
            {
                throw new InvalidOperationException("Simulation candidate cannot be committed before quorum.");
            }

            var key = CultMeshSimulationFact.CreateRecordKey(candidate);
            await _commitGate.WaitAsync().ConfigureAwait(false);
            try
            {
                var existing = await _database.GetAsync<CultMeshSimulationFact>(key).ConfigureAwait(false);
                if (existing != null)
                {
                    if (!string.Equals(existing.ClaimHash, candidate.ClaimHash, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            $"Simulation fact slot '{key.Value}' is already committed with claim hash '{existing.ClaimHash}' (cannot overwrite with '{candidate.ClaimHash}').");
                    }

                    return new CultRecordHandle<CultMeshSimulationFact>(key);
                }

                var fact = CultMeshSimulationFact.FromCandidate(candidate);
                return await _database.PutAsync(key, fact).ConfigureAwait(false);
            }
            finally
            {
                _commitGate.Release();
            }
        }
    }
}
