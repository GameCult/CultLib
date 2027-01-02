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
            if (float.IsNaN(value) || float.IsNaN(min) || float.IsNaN(max))
            {
                return 0f;
            }
            double dMin = min;
            double dMax = max;
            double dVal = value;
            double span = dMax - dMin;
            if (!double.IsFinite(span) || span <= 1e-6)
            {
                return dVal >= dMax ? 1f : 0f;
            }
            return Clamp01((float)((dVal - dMin) / span));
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
            float span = hi - lo;
            if (MathF.Abs(span) <= 1e-6f)
            {
                return k < 0f ? 1f - t : t;
            }
            if (k < 0f)
            {
                return Clamp01((raw - hi) / (lo - hi));
            }
            return Clamp01((raw - lo) / span);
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
        /// Inverse linear response curve <c>1 - Linear(x, slope, offset)</c>, returning 0 for NaN.
        /// </summary>
        public static float Inverse(float x, float slope = 1f, float offset = 0f)
        {
            if (float.IsNaN(x))
            {
                return 0f;
            }
            return Clamp01(1f - Linear(x, slope, offset));
        }

        /// <summary>
        /// Applies Dave Mark's IAUS utility compensation factor (<c>mod = 1 - 1/N; final = score + (1 - score) * mod * score</c>)
        /// so multi-consideration products do not collapse toward zero.
        /// </summary>
        public static float Compensate(float productScore, int considerationCount)
        {
            float score = Clamp01(productScore);
            if (considerationCount <= 1)
            {
                return score;
            }
            float modFactor = 1f - (1f / considerationCount);
            float makeupValue = (1f - score) * modFactor;
            return Clamp01(score + makeupValue * score);
        }

        /// <summary>
        /// Multiplies a span of normalized considerations and applies <see cref="Compensate"/>.
        /// </summary>
        public static float CombineCompensated(ReadOnlySpan<float> considerations)
        {
            if (considerations.Length == 0)
            {
                return 0f;
            }
            float product = 1f;
            for (int i = 0; i < considerations.Length; i++)
            {
                product *= Clamp01(considerations[i]);
                if (product <= 0f)
                {
                    return 0f;
                }
            }
            return Compensate(product, considerations.Length);
        }

        private static float Sigmoid(float x, float k, float m)
        {
            float z = Math.Clamp(-k * (x - m), -60f, 60f);
            return 1f / (1f + MathF.Exp(z));
        }
    }
}
