using System;
using System.Collections.Generic;
using System.Text;

namespace GameCult.Valhalla
{
    /// <summary>
    /// Tournament pairing mode scheduled by <see cref="TournamentScheduler"/>.
    /// </summary>
    public enum TournamentMode
    {
        /// <summary>Free-for-all where each contender slot acts as its own squad (<c>SquadSize == 1</c>).</summary>
        Ffa = 0,

        /// <summary>Team/squad tournament where each squad controls <c>SquadSize</c> contender slots.</summary>
        Squads = 1
    }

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

        /// <summary>Contender slots per squad (<c>1</c> in FFA).</summary>
        public int SquadSize { get; }

        /// <summary>Optional scenario variant tag.</summary>
        public string VariantTag { get; }

        /// <summary>Bot identifier assigned to each contender slot (<c>Length == slotCount</c>).</summary>
        public string[] SlotBotIds { get; }

        /// <summary>Bot identifier assigned to each squad (<c>Length == slotCount / squadSize</c>).</summary>
        public string[] SquadBotIds { get; }

        /// <summary>
        /// Initializes a <see cref="MatchFixture"/>.
        /// </summary>
        public MatchFixture(
            int fixtureIndex,
            string scenarioId,
            int seed,
            int squadSize,
            string variantTag,
            string[] slotBotIds,
            string[] squadBotIds)
        {
            FixtureIndex = fixtureIndex;
            ScenarioId = scenarioId ?? string.Empty;
            Seed = seed;
            SquadSize = squadSize;
            VariantTag = variantTag ?? string.Empty;
            SlotBotIds = slotBotIds ?? throw new ArgumentNullException(nameof(slotBotIds));
            SquadBotIds = squadBotIds ?? throw new ArgumentNullException(nameof(squadBotIds));
        }
    }

    /// <summary>
    /// Deterministic balanced tournament fixture scheduler parameterized by arbitrary <c>slotCount</c> and <c>squadSize</c>.
    /// </summary>
    public static class TournamentScheduler
    {
        /// <summary>
        /// Builds a deterministic balanced list of <see cref="MatchFixture"/> entries across <paramref name="seeds"/>
        /// and <paramref name="botIds"/>.
        /// </summary>
        public static IReadOnlyList<MatchFixture> BuildSchedule(
            IReadOnlyList<ScenarioSeedSpec> seeds,
            IReadOnlyList<string> botIds,
            TournamentMode mode,
            int slotCount,
            int squadSize = 1,
            int mirrors = 4)
        {
            if (seeds == null)
            {
                throw new ArgumentNullException(nameof(seeds));
            }
            if (botIds == null)
            {
                throw new ArgumentNullException(nameof(botIds));
            }
            if (botIds.Count == 0)
            {
                throw new ArgumentException("At least one bot id is required.", nameof(botIds));
            }
            for (int i = 0; i < botIds.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(botIds[i]))
                {
                    throw new ArgumentException($"BotId at index {i} cannot be null or whitespace.", nameof(botIds));
                }
            }
            for (int i = 0; i < seeds.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(seeds[i].ScenarioId))
                {
                    throw new ArgumentException($"ScenarioId at index {i} cannot be null or whitespace.", nameof(seeds));
                }
            }
            if (slotCount < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(slotCount), "SlotCount must be >= 1.");
            }
            if (squadSize < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(squadSize), "SquadSize must be >= 1.");
            }
            if (slotCount % squadSize != 0)
            {
                throw new ArgumentException($"SlotCount ({slotCount}) must be evenly divisible by SquadSize ({squadSize}).", nameof(squadSize));
            }
            if (mirrors < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(mirrors), "Mirrors must be >= 1.");
            }

            switch (mode)
            {
                case TournamentMode.Ffa:
                    if (squadSize != 1)
                    {
                        throw new ArgumentException("FFA mode requires squadSize == 1.", nameof(squadSize));
                    }
                    return BuildFfaSchedule(seeds, botIds, slotCount, mirrors);

                case TournamentMode.Squads:
                    return BuildSquadsSchedule(seeds, botIds, slotCount, squadSize, mirrors);

                default:
                    throw new ArgumentOutOfRangeException(nameof(mode));
            }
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

        private static List<MatchFixture> BuildFfaSchedule(
            IReadOnlyList<ScenarioSeedSpec> seeds,
            IReadOnlyList<string> botIds,
            int slotCount,
            int mirrors)
        {
            int b = botIds.Count;
            var fixtures = new List<MatchFixture>(seeds.Count * mirrors);
            int fixtureIdx = 0;

            if (b <= slotCount)
            {
                int stride = (b > mirrors && b % mirrors == 0) ? b / mirrors : 1;
                for (int sIdx = 0; sIdx < seeds.Count; sIdx++)
                {
                    ScenarioSeedSpec seedSpec = seeds[sIdx];
                    for (int m = 0; m < mirrors; m++)
                    {
                        var slots = new string[slotCount];
                        for (int s = 0; s < slotCount; s++)
                        {
                            int botIndex = (sIdx + s + m * stride) % b;
                            slots[s] = botIds[botIndex];
                        }
                        fixtures.Add(new MatchFixture(
                            fixtureIdx++,
                            seedSpec.ScenarioId,
                            seedSpec.Seed,
                            squadSize: 1,
                            seedSpec.VariantTag,
                            slots,
                            (string[])slots.Clone()));
                    }
                }
                return fixtures;
            }

            // B > slotCount: pick balanced slotCount-bot subset per seed via coprime step, then mirror slots cyclically
            int step = FindCoprimeStep(b, 5);
            int slotStride = Math.Max(1, slotCount / Math.Min(mirrors, slotCount));
            for (int sIdx = 0; sIdx < seeds.Count; sIdx++)
            {
                ScenarioSeedSpec seedSpec = seeds[sIdx];
                var subset = new string[slotCount];
                int start = (sIdx * slotCount) % b;
                for (int k = 0; k < slotCount; k++)
                {
                    subset[k] = botIds[(start + k * step) % b];
                }

                for (int m = 0; m < mirrors; m++)
                {
                    var slots = new string[slotCount];
                    int shift = (m * slotStride) % slotCount;
                    for (int s = 0; s < slotCount; s++)
                    {
                        slots[s] = subset[(s + shift) % slotCount];
                    }
                    fixtures.Add(new MatchFixture(
                        fixtureIdx++,
                        seedSpec.ScenarioId,
                        seedSpec.Seed,
                        squadSize: 1,
                        seedSpec.VariantTag,
                        slots,
                        (string[])slots.Clone()));
                }
            }

            return fixtures;
        }

        private static List<MatchFixture> BuildSquadsSchedule(
            IReadOnlyList<ScenarioSeedSpec> seeds,
            IReadOnlyList<string> botIds,
            int slotCount,
            int squadSize,
            int mirrors)
        {
            int squadCount = slotCount / squadSize;
            int b = botIds.Count;
            var fixtures = new List<MatchFixture>(seeds.Count * mirrors);
            int fixtureIdx = 0;

            if (b == 1)
            {
                for (int sIdx = 0; sIdx < seeds.Count; sIdx++)
                {
                    ScenarioSeedSpec seedSpec = seeds[sIdx];
                    var single = new string[squadCount];
                    for (int q = 0; q < squadCount; q++)
                    {
                        single[q] = botIds[0];
                    }
                    fixtures.Add(CreateSquadsFixture(fixtureIdx++, seedSpec, slotCount, squadSize, single));
                }
                return fixtures;
            }

            if (squadCount == 1)
            {
                int count = Math.Min(mirrors, b);
                for (int sIdx = 0; sIdx < seeds.Count; sIdx++)
                {
                    ScenarioSeedSpec seedSpec = seeds[sIdx];
                    for (int m = 0; m < count; m++)
                    {
                        string bot = botIds[(sIdx + m) % b];
                        fixtures.Add(CreateSquadsFixture(fixtureIdx++, seedSpec, slotCount, squadSize, new[] { bot }));
                    }
                }
                return fixtures;
            }

            if (b == 2 && squadCount == 4)
            {
                int[][] patterns =
                {
                    new[] { 0, 1, 0, 1 },
                    new[] { 1, 0, 1, 0 },
                    new[] { 0, 1, 1, 0 },
                    new[] { 1, 0, 0, 1 }
                };
                int count = Math.Min(mirrors, patterns.Length);
                for (int sIdx = 0; sIdx < seeds.Count; sIdx++)
                {
                    ScenarioSeedSpec seedSpec = seeds[sIdx];
                    for (int m = 0; m < count; m++)
                    {
                        int[] pat = patterns[(m + sIdx * 2) % patterns.Length];
                        fixtures.Add(CreateSquadsFixture(
                            fixtureIdx++,
                            seedSpec,
                            slotCount,
                            squadSize,
                            new[] { botIds[pat[0]], botIds[pat[1]], botIds[pat[2]], botIds[pat[3]] }));
                    }
                }
                return fixtures;
            }

            if (b < squadCount)
            {
                int count = Math.Min(mirrors, squadCount);
                for (int sIdx = 0; sIdx < seeds.Count; sIdx++)
                {
                    ScenarioSeedSpec seedSpec = seeds[sIdx];
                    for (int m = 0; m < count; m++)
                    {
                        var squads = new string[squadCount];
                        int off = (sIdx * count + m) % b;
                        for (int q = 0; q < squadCount; q++)
                        {
                            squads[q] = botIds[(off + q) % b];
                        }
                        fixtures.Add(CreateSquadsFixture(fixtureIdx++, seedSpec, slotCount, squadSize, squads));
                    }
                }
                return fixtures;
            }

            if (b == squadCount)
            {
                int count = Math.Min(mirrors, squadCount);
                for (int sIdx = 0; sIdx < seeds.Count; sIdx++)
                {
                    ScenarioSeedSpec seedSpec = seeds[sIdx];
                    for (int m = 0; m < count; m++)
                    {
                        int shift = (sIdx + m) % squadCount;
                        var squads = new string[squadCount];
                        for (int q = 0; q < squadCount; q++)
                        {
                            squads[q] = botIds[(q + shift) % squadCount];
                        }
                        fixtures.Add(CreateSquadsFixture(fixtureIdx++, seedSpec, slotCount, squadSize, squads));
                    }
                }
                return fixtures;
            }

            // B > squadCount: deterministic balanced greedy squadCount-tuple assignment across seeds + cyclic squad mirrors
            int mirrorCount = Math.Min(mirrors, squadCount);
            int[] totalAppearances = new int[b];
            var scenarioAppearances = new Dictionary<string, int[]>(StringComparer.Ordinal);
            int[,] pairCoAppearances = new int[b, b];
            int[] tuple = new int[squadCount];

            for (int sIdx = 0; sIdx < seeds.Count; sIdx++)
            {
                ScenarioSeedSpec seedSpec = seeds[sIdx];
                if (!scenarioAppearances.TryGetValue(seedSpec.ScenarioId, out int[]? scenarioCounts))
                {
                    scenarioCounts = new int[b];
                    scenarioAppearances[seedSpec.ScenarioId] = scenarioCounts;
                }

                uint scenarioHash = ComputeFnv1a(seedSpec.ScenarioId);

                for (int qSlot = 0; qSlot < squadCount; qSlot++)
                {
                    int bestBot = -1;
                    int bestTotal = int.MaxValue;
                    int bestScenario = int.MaxValue;
                    int bestPair = int.MaxValue;
                    ulong bestTie = ulong.MaxValue;

                    for (int cand = 0; cand < b; cand++)
                    {
                        bool alreadyPicked = false;
                        for (int prev = 0; prev < qSlot; prev++)
                        {
                            if (tuple[prev] == cand)
                            {
                                alreadyPicked = true;
                                break;
                            }
                        }
                        if (alreadyPicked)
                        {
                            continue;
                        }

                        int candTotal = totalAppearances[cand];
                        int candScenario = scenarioCounts[cand];
                        int candPair = 0;
                        for (int prev = 0; prev < qSlot; prev++)
                        {
                            candPair += pairCoAppearances[cand, tuple[prev]];
                        }
                        ulong candTie = DeterministicMix(sIdx, scenarioHash, seedSpec.Seed, cand);

                        if (candTotal < bestTotal ||
                            (candTotal == bestTotal &&
                             (candScenario < bestScenario ||
                              (candScenario == bestScenario &&
                               (candPair < bestPair ||
                                (candPair == bestPair &&
                                 (candTie < bestTie || (candTie == bestTie && cand < bestBot))))))))
                        {
                            bestBot = cand;
                            bestTotal = candTotal;
                            bestScenario = candScenario;
                            bestPair = candPair;
                            bestTie = candTie;
                        }
                    }

                    tuple[qSlot] = bestBot;
                }

                for (int qSlot = 0; qSlot < squadCount; qSlot++)
                {
                    int bi = tuple[qSlot];
                    totalAppearances[bi]++;
                    scenarioCounts[bi]++;
                    for (int other = qSlot + 1; other < squadCount; other++)
                    {
                        int bj = tuple[other];
                        pairCoAppearances[bi, bj]++;
                        pairCoAppearances[bj, bi]++;
                    }
                }

                for (int m = 0; m < mirrorCount; m++)
                {
                    var squads = new string[squadCount];
                    for (int q = 0; q < squadCount; q++)
                    {
                        squads[q] = botIds[tuple[(q + m) % squadCount]];
                    }
                    fixtures.Add(CreateSquadsFixture(fixtureIdx++, seedSpec, slotCount, squadSize, squads));
                }
            }

            return fixtures;
        }

        private static MatchFixture CreateSquadsFixture(
            int fixtureIndex,
            ScenarioSeedSpec seedSpec,
            int slotCount,
            int squadSize,
            string[] squadBotIds)
        {
            var slotBotIds = new string[slotCount];
            for (int slot = 0; slot < slotCount; slot++)
            {
                slotBotIds[slot] = squadBotIds[slot / squadSize];
            }
            return new MatchFixture(
                fixtureIndex,
                seedSpec.ScenarioId,
                seedSpec.Seed,
                squadSize,
                seedSpec.VariantTag,
                slotBotIds,
                squadBotIds);
        }

        private static ulong DeterministicMix(int seedIndex, uint scenarioHash, int seed, int botIndex)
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
                x ^= (uint)botIndex;
                x ^= x >> 30;
                x *= 0xBF58476D1CE4E5B9UL;
                x ^= x >> 27;
                x *= 0x94D049BB133111EBUL;
                x ^= x >> 31;
                return x;
            }
        }

        private static int FindCoprimeStep(int n, int preferred)
        {
            for (int candidate = preferred; candidate < n; candidate++)
            {
                if (Gcd(candidate, n) == 1)
                {
                    return candidate;
                }
            }
            return 1;
        }

        private static int Gcd(int a, int b)
        {
            while (b != 0)
            {
                int t = a % b;
                a = b;
                b = t;
            }
            return a;
        }
    }
}
