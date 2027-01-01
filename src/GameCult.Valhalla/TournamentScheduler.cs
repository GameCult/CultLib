using System;
using System.Collections.Generic;
using System.Text;

namespace GameCult.Valhalla
{
    /// <summary>
    /// Deterministic scheduled match fixture emitted by <see cref="TournamentScheduler"/>.
    /// </summary>
    public sealed class MatchFixture
    {
        /// <summary>0-based fixture index within the schedule.</summary>
        public int FixtureIndex { get; }

        /// <summary>Game-defined scenario identifier.</summary>
        public string ScenarioId { get; }

        /// <summary>Deterministic simulation seed.</summary>
        public int Seed { get; }

        /// <summary>Optional scenario variant tag.</summary>
        public string VariantTag { get; }

        /// <summary>Ordered side specifications for this match (<c>Length == Roster.SideCount</c>).</summary>
        public SideSpec[] Sides { get; }

        /// <summary>Bot identifier assigned to each side (<c>Length == Roster.SideCount</c>).</summary>
        public string[] SideBotIds { get; }

        /// <summary>
        /// Initializes a <see cref="MatchFixture"/>.
        /// </summary>
        public MatchFixture(
            int fixtureIndex,
            string scenarioId,
            int seed,
            string variantTag,
            SideSpec[] sides,
            string[] sideBotIds)
        {
            if (fixtureIndex < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(fixtureIndex), "FixtureIndex must be >= 0.");
            }
            if (string.IsNullOrWhiteSpace(scenarioId))
            {
                throw new ArgumentException("ScenarioId cannot be null or whitespace.", nameof(scenarioId));
            }
            if (sides == null)
            {
                throw new ArgumentNullException(nameof(sides));
            }
            if (sideBotIds == null)
            {
                throw new ArgumentNullException(nameof(sideBotIds));
            }
            if (sides.Length < 1 || sides.Length != sideBotIds.Length)
            {
                throw new ArgumentException("Sides and SideBotIds must have identical length >= 1.", nameof(sideBotIds));
            }

            FixtureIndex = fixtureIndex;
            ScenarioId = scenarioId;
            Seed = seed;
            VariantTag = variantTag ?? string.Empty;
            Sides = (SideSpec[])sides.Clone();
            SideBotIds = (string[])sideBotIds.Clone();
        }
    }

    /// <summary>
    /// Unified deterministic balanced tournament fixture scheduler using union-find <c>all_diff</c>
    /// connectivity and role-balanced cyclic mirrors for symmetrical and asymmetrical rosters.
    /// </summary>
    public static class TournamentScheduler
    {
        /// <summary>
        /// Builds a deterministic balanced list of <see cref="MatchFixture"/> entries across <paramref name="seeds"/>,
        /// <paramref name="botIds"/>, and <paramref name="roster"/>.
        /// </summary>
        public static IReadOnlyList<MatchFixture> BuildSchedule(
            IReadOnlyList<ScenarioSeedSpec> seeds,
            IReadOnlyList<string> botIds,
            VerseRosterSpec roster,
            int mirrors = 4)
        {
            if (seeds == null) throw new ArgumentNullException(nameof(seeds));
            if (botIds == null) throw new ArgumentNullException(nameof(botIds));
            if (roster == null) throw new ArgumentNullException(nameof(roster));
            if (botIds.Count == 0)
            {
                throw new ArgumentException("At least one bot id is required.", nameof(botIds));
            }
            if (mirrors < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(mirrors), "Mirrors must be >= 1.");
            }

            var canonicalBots = new string[botIds.Count];
            var seenBots = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < botIds.Count; i++)
            {
                string id = botIds[i];
                if (string.IsNullOrWhiteSpace(id))
                {
                    throw new ArgumentException($"BotId at index {i} cannot be null or whitespace.", nameof(botIds));
                }
                if (!seenBots.Add(id))
                {
                    throw new ArgumentException($"Duplicate botId '{id}' in botIds.", nameof(botIds));
                }
                canonicalBots[i] = id;
            }
            Array.Sort(canonicalBots, StringComparer.Ordinal);

            for (int i = 0; i < seeds.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(seeds[i].ScenarioId))
                {
                    throw new ArgumentException($"ScenarioId at index {i} cannot be null or whitespace.", nameof(seeds));
                }
            }

            int b = canonicalBots.Length;
            var botHashes = new uint[b];
            for (int i = 0; i < b; i++)
            {
                botHashes[i] = ComputeFnv1a(canonicalBots[i]);
            }
            int k = roster.SideCount;
            var sidesTemplate = new SideSpec[k];
            for (int i = 0; i < k; i++)
            {
                sidesTemplate[i] = roster.Sides[i];
            }

            int mirrorCount = Math.Min(mirrors, k);
            var fixtures = new List<MatchFixture>(seeds.Count * mirrorCount);
            if (seeds.Count == 0)
            {
                return fixtures;
            }

            var uf = new UnionFind(b);
            int[] totalAppearances = new int[b];
            var scenarioAppearances = new Dictionary<string, int[]>(StringComparer.Ordinal);
            int[,] pairCoAppearances = new int[b, b];
            var roleAppearances = new Dictionary<string, int[]>(StringComparer.Ordinal);
            for (int r = 0; r < roster.DistinctRoles.Count; r++)
            {
                roleAppearances[roster.DistinctRoles[r]] = new int[b];
            }

            int[] tuple = new int[k];
            bool[] usedShift = new bool[k];
            int[] withinFixtureCount = new int[b];
            int fixtureIdx = 0;

            for (int sIdx = 0; sIdx < seeds.Count; sIdx++)
            {
                ScenarioSeedSpec seedSpec = seeds[sIdx];
                if (!scenarioAppearances.TryGetValue(seedSpec.ScenarioId, out int[]? scenarioCounts))
                {
                    scenarioCounts = new int[b];
                    scenarioAppearances[seedSpec.ScenarioId] = scenarioCounts;
                }

                uint scenarioHash = ComputeFnv1a(seedSpec.ScenarioId);
                Array.Clear(withinFixtureCount, 0, b);

                if (b >= k)
                {
                    for (int s = 0; s < k; s++)
                    {
                        int bestBot = -1;
                        int bestTotal = int.MaxValue;
                        int bestDisc = int.MaxValue;
                        int bestScenario = int.MaxValue;
                        int bestPair = int.MaxValue;
                        ulong bestTie = ulong.MaxValue;

                        for (int cand = 0; cand < b; cand++)
                        {
                            if (withinFixtureCount[cand] > 0)
                            {
                                continue;
                            }

                            int candRoot = uf.Find(cand);
                            bool sharesComponent = false;
                            int candPair = 0;
                            for (int prev = 0; prev < s; prev++)
                            {
                                int prevBot = tuple[prev];
                                if (uf.Find(prevBot) == candRoot)
                                {
                                    sharesComponent = true;
                                }
                                candPair += pairCoAppearances[cand, prevBot];
                            }

                            int candDisc = (s == 0 || !sharesComponent) ? 0 : 1;
                            int candTotal = totalAppearances[cand];
                            int candScenario = scenarioCounts[cand];
                            ulong candTie = DeterministicMix(sIdx, scenarioHash, seedSpec.Seed, botHashes[cand]);

                            if (candTotal < bestTotal ||
                                (candTotal == bestTotal &&
                                 (candDisc < bestDisc ||
                                  (candDisc == bestDisc &&
                                   (candScenario < bestScenario ||
                                    (candScenario == bestScenario &&
                                     (candPair < bestPair ||
                                      (candPair == bestPair &&
                                       (candTie < bestTie || (candTie == bestTie && cand < bestBot))))))))))
                            {
                                bestBot = cand;
                                bestTotal = candTotal;
                                bestDisc = candDisc;
                                bestScenario = candScenario;
                                bestPair = candPair;
                                bestTie = candTie;
                            }
                        }

                        tuple[s] = bestBot;
                        withinFixtureCount[bestBot]++;
                    }
                }
                else
                {
                    for (int s = 0; s < k; s++)
                    {
                        int bestBot = -1;
                        int bestTotal = int.MaxValue;
                        int bestDisc = int.MaxValue;
                        int bestScenario = int.MaxValue;
                        int bestWithin = int.MaxValue;
                        int bestPair = int.MaxValue;
                        ulong bestTie = ulong.MaxValue;

                        for (int cand = 0; cand < b; cand++)
                        {
                            int candRoot = uf.Find(cand);
                            bool sharesComponent = false;
                            int candPair = 0;
                            for (int prev = 0; prev < s; prev++)
                            {
                                int prevBot = tuple[prev];
                                if (uf.Find(prevBot) == candRoot)
                                {
                                    sharesComponent = true;
                                }
                                candPair += pairCoAppearances[cand, prevBot];
                            }

                            int candDisc = (s == 0 || !sharesComponent) ? 0 : 1;
                            int candTotal = totalAppearances[cand];
                            int candScenario = scenarioCounts[cand];
                            int candWithin = withinFixtureCount[cand];
                            ulong candTie = DeterministicMix(sIdx, scenarioHash, seedSpec.Seed, botHashes[cand]);

                            if (candTotal < bestTotal ||
                                (candTotal == bestTotal &&
                                 (candDisc < bestDisc ||
                                  (candDisc == bestDisc &&
                                   (candScenario < bestScenario ||
                                    (candScenario == bestScenario &&
                                     (candWithin < bestWithin ||
                                      (candWithin == bestWithin &&
                                       (candPair < bestPair ||
                                        (candPair == bestPair &&
                                         (candTie < bestTie || (candTie == bestTie && cand < bestBot))))))))))))
                            {
                                bestBot = cand;
                                bestTotal = candTotal;
                                bestDisc = candDisc;
                                bestScenario = candScenario;
                                bestWithin = candWithin;
                                bestPair = candPair;
                                bestTie = candTie;
                            }
                        }

                        tuple[s] = bestBot;
                        withinFixtureCount[bestBot]++;
                    }
                }

                for (int i = 0; i < k; i++)
                {
                    int bi = tuple[i];
                    totalAppearances[bi]++;
                    scenarioCounts[bi]++;
                    if (i > 0)
                    {
                        uf.Union(tuple[0], bi);
                    }
                    for (int j = i + 1; j < k; j++)
                    {
                        int bj = tuple[j];
                        pairCoAppearances[bi, bj]++;
                        pairCoAppearances[bj, bi]++;
                    }
                }

                Array.Clear(usedShift, 0, k);
                for (int m = 0; m < mirrorCount; m++)
                {
                    int bestShift = -1;
                    int bestRoleSum = int.MaxValue;
                    int bestGain = -1;

                    for (int shift = 0; shift < k; shift++)
                    {
                        if (usedShift[shift]) continue;

                        int roleSum = 0;
                        int gain = 0;
                        for (int q = 0; q < k; q++)
                        {
                            int botIdx = tuple[(q + shift) % k];
                            int[] countsForRole = roleAppearances[sidesTemplate[q].RoleId];
                            int c = countsForRole[botIdx];
                            roleSum += c;
                            if (c == 0)
                            {
                                gain++;
                            }
                        }

                        if (roleSum < bestRoleSum ||
                            (roleSum == bestRoleSum &&
                             (gain > bestGain || (gain == bestGain && (bestShift < 0 || shift < bestShift)))))
                        {
                            bestShift = shift;
                            bestRoleSum = roleSum;
                            bestGain = gain;
                        }
                    }

                    usedShift[bestShift] = true;
                    var sideBotIds = new string[k];
                    for (int q = 0; q < k; q++)
                    {
                        int botIdx = tuple[(q + bestShift) % k];
                        sideBotIds[q] = canonicalBots[botIdx];
                        roleAppearances[sidesTemplate[q].RoleId][botIdx]++;
                    }

                    fixtures.Add(new MatchFixture(
                        fixtureIdx++,
                        seedSpec.ScenarioId,
                        seedSpec.Seed,
                        seedSpec.VariantTag,
                        (SideSpec[])sidesTemplate.Clone(),
                        sideBotIds));
                }
            }

            return fixtures;
        }

        /// <summary>
        /// Computes a deterministic 32-bit FNV-1a hash over UTF-8 bytes of <paramref name="value"/>.
        /// </summary>
        public static uint ComputeFnv1a(string? value)
        {
            const uint fnvOffsetBasis = 2166136261u;
            if (string.IsNullOrEmpty(value))
            {
                return fnvOffsetBasis;
            }

            unchecked
            {
                uint hash = fnvOffsetBasis;
                byte[] bytes = Encoding.UTF8.GetBytes(value!);
                for (int i = 0; i < bytes.Length; i++)
                {
                    hash ^= bytes[i];
                    hash *= 16777619u;
                }
                return hash;
            }
        }

        private static ulong DeterministicMix(int seedIndex, uint scenarioHash, int seed, uint botIdHash)
        {
            unchecked
            {
                ulong x = 0x9E3779B97F4A7C15UL;
                x ^= (uint)seedIndex;
                x *= 0xBF58476D1CE4E5B9UL;
                x ^= scenarioHash;
                x *= 0x94D049BB133111EBUL;
                x ^= (uint)seed;
                x *= 0xBF58476D1CE4E5B9UL;
                x ^= botIdHash;
                x ^= x >> 30;
                x *= 0xBF58476D1CE4E5B9UL;
                x ^= x >> 27;
                x *= 0x94D049BB133111EBUL;
                x ^= x >> 31;
                return x;
            }
        }

        private sealed class UnionFind
        {
            private readonly int[] _parent;
            private readonly int[] _rank;

            public UnionFind(int n)
            {
                _parent = new int[n];
                _rank = new int[n];
                for (int i = 0; i < n; i++)
                {
                    _parent[i] = i;
                }
            }

            public int Find(int x)
            {
                while (_parent[x] != x)
                {
                    _parent[x] = _parent[_parent[x]];
                    x = _parent[x];
                }
                return x;
            }

            public void Union(int a, int b)
            {
                int ra = Find(a);
                int rb = Find(b);
                if (ra == rb) return;
                if (_rank[ra] < _rank[rb])
                {
                    _parent[ra] = rb;
                }
                else if (_rank[ra] > _rank[rb])
                {
                    _parent[rb] = ra;
                }
                else
                {
                    _parent[rb] = ra;
                    _rank[ra]++;
                }
            }
        }
    }
}
