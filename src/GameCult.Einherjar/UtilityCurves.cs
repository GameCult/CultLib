using System;

namespace GameCult.Einherjar
{
    /// <summary>
    /// Deterministic normalized response curves in [0, 1] for utility AI scoring.
    /// </summary>
    public static class UtilityCurves
    {
        /// <summary>
        /// Clamps <paramref name="x"/> to [0, 1], returning 0 for NaN.
        /// </summary>
        public static float Clamp01(float x)
        {
            if (float.IsNaN(x))
            {
                return 0f;
            }
            return x <= 0f ? 0f : (x >= 1f ? 1f : x);
        }

        /// <summary>
        /// Normalizes <paramref name="value"/> from [<paramref name="min"/>, <paramref name="max"/>] into [0, 1].
        /// </summary>
        public static float Normalize(float value, float min, float max)
        {
            float span = max - min;
            if (!float.IsFinite(span) || span <= 1e-6f)
            {
                return value >= max ? 1f : 0f;
            }
            return Clamp01((value - min) / span);
        }

        /// <summary>
        /// Linear response curve <c>clamp01(slope * clamp01(x) + offset)</c>.
        /// </summary>
        public static float Linear(float x, float slope = 1f, float offset = 0f)
        {
            return Clamp01(slope * Clamp01(x) + offset);
        }

        /// <summary>
        /// Power/quadratic response curve <c>clamp01(x)^exponent</c>.
        /// </summary>
        public static float Quadratic(float x, float exponent = 2f)
        {
            float t = Clamp01(x);
            if (exponent == 2f)
            {
                return t * t;
            }
            float exp = float.IsFinite(exponent) && exponent > 0.01f ? exponent : 2f;
            return Clamp01(MathF.Pow(t, exp));
        }

        /// <summary>
        /// Endpoint-normalized logistic sigmoid curve over [0, 1].
        /// </summary>
        public static float Logistic(float x, float steepness = 10f, float midpoint = 0.5f)
        {
            float t = Clamp01(x);
            float k = float.IsFinite(steepness) && MathF.Abs(steepness) > 1e-3f ? steepness : 10f;
            float m = Clamp01(midpoint);

            float raw = Sigmoid(t, k, m);
            float lo = Sigmoid(0f, k, m);
            float hi = Sigmoid(1f, k, m);
            float denom = hi - lo;
            if (MathF.Abs(denom) <= 1e-6f)
            {
                return t;
            }
            return Clamp01((raw - lo) / denom);
        }

        /// <summary>
        /// Hermite smoothstep curve <c>3t^2 - 2t^3</c> over [0, 1].
        /// </summary>
        public static float Smoothstep(float x)
        {
            float t = Clamp01(x);
            return t * t * (3f - 2f * t);
        }

        /// <summary>
        /// Inverse linear response curve <c>1 - Linear(x, slope, offset)</c>.
        /// </summary>
        public static float Inverse(float x, float slope = 1f, float offset = 0f)
        {
            return Clamp01(1f - Linear(x, slope, offset));
        }

        /// <summary>
        /// Applies Dave Mark's utility compensation factor so multi-consideration products
        /// do not collapse toward zero.
        /// </summary>
        public static float Compensate(float combinedScore, int considerationCount)
        {
            float score = Clamp01(combinedScore);
            if (considerationCount <= 1)
            {
                return score;
            }
            float modFactor = 1f - (1f / considerationCount);
            float makeupValue = (1f - score) * modFactor;
            return Clamp01(score + makeupValue * score);
        }

        private static float Sigmoid(float x, float k, float m)
        {
            float z = Math.Clamp(-k * (x - m), -60f, 60f);
            return 1f / (1f + MathF.Exp(z));
        }
    }
}
