using System;
using System.Numerics;

namespace GameCult.Einherjar
{
    /// <summary>
    /// Deterministic SplitMix64 pseudo-random number generator for Einherjar brains.
    /// Never reads system clocks or shared global RNG state.
    /// </summary>
    public struct EinherjarRng
    {
        private ulong _state;

        /// <summary>
        /// Initializes a deterministic generator from an explicit 64-bit seed.
        /// </summary>
        public EinherjarRng(ulong seed)
        {
            _state = seed != 0UL ? seed : 0x9E3779B97F4A7C15UL;
            NextUInt64();
        }

        /// <summary>
        /// Derives a deterministic generator from match seed, actor ID, and optional salt.
        /// </summary>
        public static EinherjarRng FromMatch(int matchSeed, uint actorId, uint salt = 0)
        {
            ulong combined = unchecked((ulong)(uint)matchSeed);
            combined = (combined << 32) ^ actorId ^ ((ulong)salt * 0x9E3779B97F4A7C15UL);
            return new EinherjarRng(Mix64(combined));
        }

        /// <summary>
        /// Advances the generator and returns the next 64-bit unsigned integer.
        /// </summary>
        public ulong NextUInt64()
        {
            unchecked
            {
                _state += 0x9E3779B97F4A7C15UL;
                return Mix64(_state);
            }
        }

        /// <summary>
        /// Advances the generator and returns the next 32-bit unsigned integer.
        /// </summary>
        public uint NextUInt32() => (uint)(NextUInt64() >> 32);

        /// <summary>
        /// Returns a deterministic integer in [<paramref name="minInclusive"/>, <paramref name="maxExclusive"/>).
        /// </summary>
        public int NextInt(int minInclusive, int maxExclusive)
        {
            if (maxExclusive <= minInclusive)
            {
                return minInclusive;
            }

            uint range = (uint)(maxExclusive - minInclusive);
            ulong product = (ulong)NextUInt32() * range;
            return minInclusive + (int)(product >> 32);
        }

        /// <summary>
        /// Returns a deterministic float in [0, 1).
        /// </summary>
        public float NextFloat01()
        {
            uint bits24 = NextUInt32() >> 8;
            return bits24 * (1.0f / 16777216.0f);
        }

        /// <summary>
        /// Returns a deterministic float in [<paramref name="minInclusive"/>, <paramref name="maxExclusive"/>).
        /// </summary>
        public float NextFloat(float minInclusive, float maxExclusive)
        {
            if (maxExclusive <= minInclusive)
            {
                return minInclusive;
            }
            return minInclusive + NextFloat01() * (maxExclusive - minInclusive);
        }

        /// <summary>
        /// Returns either <c>+1f</c> or <c>-1f</c>.
        /// </summary>
        public float NextSign() => (NextUInt64() & 1UL) == 0UL ? 1f : -1f;

        /// <summary>
        /// Returns a deterministic unit vector in the XZ plane.
        /// </summary>
        public Vector3 NextUnitVectorXZ()
        {
            float angle = NextFloat01() * (2f * MathF.PI);
            return new Vector3(MathF.Cos(angle), 0f, MathF.Sin(angle));
        }

        /// <summary>
        /// Returns a deterministic unit vector on the 3D unit sphere.
        /// </summary>
        public Vector3 NextUnitVector3D()
        {
            float z = NextFloat(-1f, 1f);
            float theta = NextFloat01() * (2f * MathF.PI);
            float r = MathF.Sqrt(MathF.Max(0f, 1f - z * z));
            return new Vector3(r * MathF.Cos(theta), z, r * MathF.Sin(theta));
        }

        private static ulong Mix64(ulong z)
        {
            unchecked
            {
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                return z ^ (z >> 31);
            }
        }
    }
}
