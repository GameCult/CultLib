using System;
using System.Collections.Generic;

namespace GameCult.Valhalla
{
    /// <summary>
    /// Configuration parameters for <see cref="OpenSkillEngine"/> (Weng &amp; Lin 2011 Algorithm 4).
    /// </summary>
    public sealed class OpenSkillConfig : IEquatable<OpenSkillConfig>
    {
        /// <summary>Default Weng &amp; Lin OpenSkill configuration.</summary>
        public static OpenSkillConfig Default { get; } = new OpenSkillConfig();

        /// <summary>Initial prior skill mean <c>mu</c>.</summary>
        public double InitialMu { get; }

        /// <summary>Initial prior skill uncertainty <c>sigma</c>.</summary>
        public double InitialSigma { get; }

        /// <summary>Skill-to-performance variance scale <c>beta</c>.</summary>
        public double Beta { get; }

        /// <summary>Additive dynamics factor <c>tau</c> applied before each match.</summary>
        public double Tau { get; }

        /// <summary>Minimum variance retention factor <c>kappa</c> in <c>(0, 1)</c>.</summary>
        public double Kappa { get; }

        /// <summary>Multiplier mapping <c>mu</c> deltas to Elo points.</summary>
        public double EloScale { get; }

        /// <summary>Anchor baseline Elo rating.</summary>
        public double BaselineElo { get; }

        /// <summary>
        /// Initializes an <see cref="OpenSkillConfig"/>.
        /// </summary>
        public OpenSkillConfig(
            double initialMu = 25.0,
            double initialSigma = 25.0 / 3.0,
            double beta = 25.0 / 6.0,
            double tau = 0.0,
            double kappa = 0.0001,
            double eloScale = 30.0,
            double baselineElo = 1200.0)
        {
            InitialMu = initialMu;
            InitialSigma = initialSigma;
            Beta = beta;
            Tau = tau;
            Kappa = kappa;
            EloScale = eloScale;
            BaselineElo = baselineElo;
        }

        /// <inheritdoc />
        public bool Equals(OpenSkillConfig? other)
        {
            if (ReferenceEquals(this, other)) return true;
            if (other is null) return false;
            return InitialMu.Equals(other.InitialMu)
                && InitialSigma.Equals(other.InitialSigma)
                && Beta.Equals(other.Beta)
                && Tau.Equals(other.Tau)
                && Kappa.Equals(other.Kappa)
                && EloScale.Equals(other.EloScale)
                && BaselineElo.Equals(other.BaselineElo);
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => Equals(obj as OpenSkillConfig);

        /// <inheritdoc />
        public override int GetHashCode()
            => HashCode.Combine(InitialMu, InitialSigma, Beta, Tau, Kappa, EloScale, BaselineElo);
    }

    /// <summary>
    /// Bayesian Gaussian skill estimate for a single bot identifier.
    /// </summary>
    public readonly struct SkillRating : IEquatable<SkillRating>
    {
        private readonly string? _botId;

        /// <summary>Canonical bot identifier.</summary>
        public string BotId => _botId ?? string.Empty;

        /// <summary>Mean skill estimate <c>mu</c>.</summary>
        public double Mu { get; }

        /// <summary>Skill standard deviation <c>sigma</c>.</summary>
        public double Sigma { get; }

        /// <summary>Number of rated matches completed.</summary>
        public int MatchesPlayed { get; }

        /// <summary>
        /// Initializes a <see cref="SkillRating"/>.
        /// </summary>
        public SkillRating(string botId, double mu, double sigma, int matchesPlayed)
        {
            _botId = botId ?? string.Empty;
            Mu = mu;
            Sigma = sigma;
            MatchesPlayed = matchesPlayed;
        }

        /// <inheritdoc />
        public bool Equals(SkillRating other)
        {
            return string.Equals(BotId, other.BotId, StringComparison.Ordinal)
                && Mu.Equals(other.Mu)
                && Sigma.Equals(other.Sigma)
                && MatchesPlayed == other.MatchesPlayed;
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is SkillRating other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() => HashCode.Combine(BotId, Mu, Sigma, MatchesPlayed);

        /// <summary>Equality operator.</summary>
        public static bool operator ==(SkillRating left, SkillRating right) => left.Equals(right);

        /// <summary>Inequality operator.</summary>
        public static bool operator !=(SkillRating left, SkillRating right) => !left.Equals(right);
    }

    /// <summary>
    /// Ranked team outcome entry passed to <see cref="OpenSkillEngine.UpdateMatch"/>.
    /// </summary>
    public readonly struct TeamPerformance : IEquatable<TeamPerformance>
    {
        /// <summary>1-based finish rank (lower is better; ties share rank).</summary>
        public int Rank { get; }

        /// <summary>Bot identifiers participating on this team.</summary>
        public IReadOnlyList<string> BotIds { get; }

        /// <summary>
        /// Initializes a <see cref="TeamPerformance"/>.
        /// </summary>
        public TeamPerformance(int rank, IReadOnlyList<string> botIds)
        {
            Rank = rank;
            BotIds = botIds ?? throw new ArgumentNullException(nameof(botIds));
        }

        /// <inheritdoc />
        public bool Equals(TeamPerformance other)
        {
            if (Rank != other.Rank) return false;
            if (ReferenceEquals(BotIds, other.BotIds)) return true;
            if (BotIds is null || other.BotIds is null || BotIds.Count != other.BotIds.Count) return false;
            for (int i = 0; i < BotIds.Count; i++)
            {
                if (!string.Equals(BotIds[i], other.BotIds[i], StringComparison.Ordinal))
                {
                    return false;
                }
            }
            return true;
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is TeamPerformance other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(Rank);
            if (BotIds != null)
            {
                hc.Add(BotIds.Count);
                for (int i = 0; i < BotIds.Count; i++)
                {
                    hc.Add(BotIds[i], StringComparer.Ordinal);
                }
            }
            return hc.ToHashCode();
        }

        /// <summary>Equality operator.</summary>
        public static bool operator ==(TeamPerformance left, TeamPerformance right) => left.Equals(right);

        /// <summary>Inequality operator.</summary>
        public static bool operator !=(TeamPerformance left, TeamPerformance right) => !left.Equals(right);
    }

    /// <summary>
    /// Weng &amp; Lin (2011) Algorithm 4: Plackett-Luce Bayesian online ranking with team aggregation
    /// and variance damping <c>gamma_i = sigma_i / c</c>.
    /// </summary>
    public sealed class OpenSkillEngine
    {
        private readonly Dictionary<string, SkillRating> _ratings = new Dictionary<string, SkillRating>(StringComparer.Ordinal);

        /// <summary>
        /// Initializes an <see cref="OpenSkillEngine"/> with optional <paramref name="config"/>.
        /// </summary>
        public OpenSkillEngine(OpenSkillConfig? config = null)
        {
            Config = config ?? new OpenSkillConfig();
            ValidateConfig(Config, nameof(config));
        }

        internal static void ValidateConfig(OpenSkillConfig config, string paramName)
        {
            if (!double.IsFinite(config.InitialMu) ||
                !double.IsFinite(config.InitialSigma) || config.InitialSigma <= 0.0 ||
                !double.IsFinite(config.Beta) || config.Beta < 0.0 ||
                !double.IsFinite(config.Tau) || config.Tau < 0.0 ||
                !double.IsFinite(config.Kappa) || config.Kappa <= 0.0 || config.Kappa >= 1.0 ||
                !double.IsFinite(config.EloScale) || config.EloScale <= 0.0 ||
                !double.IsFinite(config.BaselineElo))
            {
                throw new ArgumentException("Invalid OpenSkillConfig parameters.", paramName);
            }
        }

        /// <summary>Configuration used by this rating engine.</summary>
        public OpenSkillConfig Config { get; }

        /// <summary>All currently tracked bot ratings.</summary>
        public IReadOnlyDictionary<string, SkillRating> Ratings => _ratings;

        /// <summary>
        /// Ensures <paramref name="botId"/> has a rating entry and returns it.
        /// </summary>
        public SkillRating EnsureBot(string botId)
        {
            if (string.IsNullOrWhiteSpace(botId))
            {
                throw new ArgumentException("BotId cannot be null or whitespace.", nameof(botId));
            }

            if (!_ratings.TryGetValue(botId, out SkillRating existing))
            {
                existing = new SkillRating(botId, Config.InitialMu, Config.InitialSigma, 0);
                _ratings[botId] = existing;
            }
            return existing;
        }

        /// <summary>
        /// Returns the current rating for <paramref name="botId"/>, or the prior if unseen.
        /// </summary>
        public SkillRating GetRating(string botId)
        {
            if (_ratings.TryGetValue(botId, out SkillRating r))
            {
                return r;
            }
            return new SkillRating(botId, Config.InitialMu, Config.InitialSigma, 0);
        }

        /// <summary>
        /// Explicitly sets the rating for <paramref name="botId"/>.
        /// </summary>
        public void SetRating(string botId, double mu, double sigma, int matchesPlayed = 0)
        {
            if (string.IsNullOrWhiteSpace(botId))
            {
                throw new ArgumentException("BotId cannot be null or whitespace.", nameof(botId));
            }
            if (!double.IsFinite(mu) || !double.IsFinite(sigma) || sigma <= 0.0 || matchesPlayed < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(sigma), "Rating values must be finite with positive sigma.");
            }
            _ratings[botId] = new SkillRating(botId, mu, sigma, matchesPlayed);
        }

        /// <summary>
        /// Computes anchor-normalized Elo for <paramref name="botId"/> (or baseline-anchored when <paramref name="anchorBotId"/> is null or whitespace).
        /// </summary>
        public double GetElo(string botId, string? anchorBotId = null)
        {
            double anchorMu = !string.IsNullOrWhiteSpace(anchorBotId) && _ratings.TryGetValue(anchorBotId!, out SkillRating anchor)
                ? anchor.Mu
                : Config.InitialMu;
            double mu = _ratings.TryGetValue(botId, out SkillRating rating)
                ? rating.Mu
                : Config.InitialMu;
            return Config.BaselineElo + (mu - anchorMu) * Config.EloScale;
        }

        /// <summary>
        /// Computes the 95% uncertainty half-width in Elo points (<c>2 * sigma * EloScale</c>).
        /// </summary>
        public double GetUncertainty95(string botId)
        {
            double sigma = _ratings.TryGetValue(botId, out SkillRating rating)
                ? rating.Sigma
                : Config.InitialSigma;
            return 2.0 * sigma * Config.EloScale;
        }

        /// <summary>
        /// Computes conservative skill <c>mu - 3 * sigma</c>.
        /// </summary>
        public double GetConservativeMu(string botId)
        {
            SkillRating r = GetRating(botId);
            return r.Mu - 3.0 * r.Sigma;
        }

        /// <summary>
        /// Computes anchor-normalized conservative Elo for <paramref name="botId"/> (or baseline-anchored when <paramref name="anchorBotId"/> is null or whitespace).
        /// </summary>
        public double GetConservativeElo(string botId, string? anchorBotId = null)
        {
            double anchorMu = !string.IsNullOrWhiteSpace(anchorBotId) && _ratings.TryGetValue(anchorBotId!, out SkillRating anchor)
                ? anchor.Mu
                : Config.InitialMu;
            return Config.BaselineElo + (GetConservativeMu(botId) - anchorMu) * Config.EloScale;
        }

        /// <summary>
        /// Applies a permutation-invariant Weng &amp; Lin Algorithm 4 rating update for one completed match.
        /// </summary>
        public void UpdateMatch(IReadOnlyList<TeamPerformance> teams)
        {
            if (teams == null)
            {
                throw new ArgumentNullException(nameof(teams));
            }
            if (teams.Count == 0)
            {
                return;
            }

            // Validate and collect canonical per-team data
            var uniqueBots = new SortedSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < teams.Count; i++)
            {
                TeamPerformance team = teams[i];
                if (team.BotIds == null || team.BotIds.Count == 0)
                {
                    throw new ArgumentException($"Team at index {i} has zero BotIds.", nameof(teams));
                }
                for (int j = 0; j < team.BotIds.Count; j++)
                {
                    string id = team.BotIds[j];
                    if (string.IsNullOrWhiteSpace(id))
                    {
                        throw new ArgumentException("Team contains null or whitespace BotId.", nameof(teams));
                    }
                    uniqueBots.Add(id);
                }
            }

            // 1-2. Ensure bots, apply optional Tau dynamics once per unique bot, and snapshot
            var preMatch = new Dictionary<string, PreMatchSnapshot>(uniqueBots.Count, StringComparer.Ordinal);
            double tauSq = Config.Tau * Config.Tau;
            foreach (string botId in uniqueBots)
            {
                SkillRating r = EnsureBot(botId);
                double sigmaSq = r.Sigma * r.Sigma;
                if (tauSq > 0.0)
                {
                    sigmaSq += tauSq;
                }
                preMatch[botId] = new PreMatchSnapshot(r.Mu, sigmaSq, r.MatchesPlayed);
            }

            if (teams.Count == 1)
            {
                return;
            }

            // 3. Canonical sort of teams AND intra-team member ordering for bit-identical permutation invariance
            var canonicalTeams = new CanonicalTeam[teams.Count];
            for (int i = 0; i < teams.Count; i++)
            {
                TeamPerformance src = teams[i];
                var sortedIds = new string[src.BotIds.Count];
                for (int j = 0; j < src.BotIds.Count; j++)
                {
                    sortedIds[j] = src.BotIds[j];
                }
                Array.Sort(sortedIds, StringComparer.Ordinal);

                double muSum = 0.0;
                double sigmaSqSum = 0.0;
                for (int j = 0; j < sortedIds.Length; j++)
                {
                    PreMatchSnapshot snap = preMatch[sortedIds[j]];
                    muSum += snap.Mu;
                    sigmaSqSum += snap.SigmaSq;
                }

                canonicalTeams[i] = new CanonicalTeam(
                    src.Rank,
                    string.Join("\0", sortedIds),
                    sortedIds,
                    muSum,
                    sigmaSqSum);
            }

            Array.Sort(canonicalTeams, static (a, b) =>
            {
                int cmp = a.Rank.CompareTo(b.Rank);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.Key, b.Key);
            });

            // 4. Match scale factor c
            int k = canonicalTeams.Length;
            double betaSq = Config.Beta * Config.Beta;
            double cSq = 0.0;
            for (int q = 0; q < k; q++)
            {
                cSq += canonicalTeams[q].SigmaSq + canonicalTeams[q].BotIds.Length * betaSq;
            }
            if (cSq <= 1e-18 || !double.IsFinite(cSq))
            {
                return;
            }
            double c = Math.Sqrt(cSq);

            // 5. Log-sum-exp stabilized exponentials, tie multiplicities, and suffix sums
            double muMax = double.NegativeInfinity;
            for (int m = 0; m < k; m++)
            {
                if (canonicalTeams[m].Mu > muMax)
                {
                    muMax = canonicalTeams[m].Mu;
                }
            }

            Span<double> e = k <= 64 ? stackalloc double[k] : new double[k];
            Span<int> aCount = k <= 64 ? stackalloc int[k] : new int[k];
            Span<double> sDenom = k <= 64 ? stackalloc double[k] : new double[k];

            for (int m = 0; m < k; m++)
            {
                double exponent = Math.Max((canonicalTeams[m].Mu - muMax) / c, -500.0);
                e[m] = Math.Exp(exponent);
            }

            for (int q = 0; q < k; q++)
            {
                int rankQ = canonicalTeams[q].Rank;
                int ties = 0;
                double suffix = 0.0;
                for (int m = 0; m < k; m++)
                {
                    int rankM = canonicalTeams[m].Rank;
                    if (rankM == rankQ)
                    {
                        ties++;
                    }
                    if (rankM >= rankQ)
                    {
                        suffix += e[m];
                    }
                }
                aCount[q] = Math.Max(1, ties);
                sDenom[q] = Math.Max(suffix, 1e-300);
            }

            // 6-7. Compute team Omega_i / Delta_i and accumulate per-bot updates across slots
            var accum = new Dictionary<string, Accumulator>(uniqueBots.Count, StringComparer.Ordinal);
            foreach (string botId in uniqueBots)
            {
                accum[botId] = new Accumulator(0.0, 0.0, 0);
            }

            for (int i = 0; i < k; i++)
            {
                int rankI = canonicalTeams[i].Rank;
                double omega = 0.0;
                double deltaSum = 0.0;

                for (int q = 0; q < k; q++)
                {
                    if (canonicalTeams[q].Rank > rankI)
                    {
                        continue;
                    }
                    double invA = 1.0 / aCount[q];
                    double p = e[i] / sDenom[q];
                    omega += invA * ((q == i ? 1.0 : 0.0) - p);
                    deltaSum += invA * p * (1.0 - p);
                }

                double teamSigma = Math.Sqrt(Math.Max(0.0, canonicalTeams[i].SigmaSq));
                double delta = (teamSigma / c) * deltaSum;

                string[] members = canonicalTeams[i].BotIds;
                for (int m = 0; m < members.Length; m++)
                {
                    string botId = members[m];
                    double slotSigmaSq = preMatch[botId].SigmaSq;
                    double dMu = (slotSigmaSq / c) * omega;
                    double f = (slotSigmaSq / cSq) * delta;

                    Accumulator cur = accum[botId];
                    accum[botId] = new Accumulator(cur.DeltaMu + dMu, cur.ShrinkSum + f, cur.SlotCount + 1);
                }
            }

            // Apply simultaneously in canonical BotId order
            foreach (string botId in uniqueBots)
            {
                PreMatchSnapshot prev = preMatch[botId];
                Accumulator upd = accum[botId];
                if (upd.SlotCount == 0)
                {
                    continue;
                }

                double newMu = prev.Mu + upd.DeltaMu;
                double avgShrink = upd.ShrinkSum / upd.SlotCount;
                double factor = Math.Max(1.0 - avgShrink, Config.Kappa);
                double newSigmaSq = Math.Max(prev.SigmaSq * factor, 1e-12);
                double newSigma = Math.Sqrt(newSigmaSq);

                if (double.IsFinite(newMu) && double.IsFinite(newSigma) && newSigma > 0.0)
                {
                    _ratings[botId] = new SkillRating(botId, newMu, newSigma, prev.MatchesPlayed + 1);
                }
            }
        }

        private readonly struct PreMatchSnapshot
        {
            public readonly double Mu;
            public readonly double SigmaSq;
            public readonly int MatchesPlayed;

            public PreMatchSnapshot(double mu, double sigmaSq, int matchesPlayed)
            {
                Mu = mu;
                SigmaSq = sigmaSq;
                MatchesPlayed = matchesPlayed;
            }
        }

        private readonly struct Accumulator
        {
            public readonly double DeltaMu;
            public readonly double ShrinkSum;
            public readonly int SlotCount;

            public Accumulator(double deltaMu, double shrinkSum, int slotCount)
            {
                DeltaMu = deltaMu;
                ShrinkSum = shrinkSum;
                SlotCount = slotCount;
            }
        }

        private readonly struct CanonicalTeam
        {
            public readonly int Rank;
            public readonly string Key;
            public readonly string[] BotIds;
            public readonly double Mu;
            public readonly double SigmaSq;

            public CanonicalTeam(int rank, string key, string[] botIds, double mu, double sigmaSq)
            {
                Rank = rank;
                Key = key;
                BotIds = botIds;
                Mu = mu;
                SigmaSq = sigmaSq;
            }
        }
    }
}
