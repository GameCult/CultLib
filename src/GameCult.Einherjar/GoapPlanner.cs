using System;

namespace GameCult.Einherjar
{
    /// <summary>
    /// Symbolic GOAP operator over 32-bit fact masks and byte action identifiers.
    /// </summary>
    public readonly struct GoapOperator
    {
        /// <summary>Action identifier emitted in the resulting plan (0 is reserved for None).</summary>
        public readonly byte ActionId;

        /// <summary>Fact bits that must all be set before this operator can execute.</summary>
        public readonly uint RequiredTrue;

        /// <summary>Fact bits that must all be clear before this operator can execute.</summary>
        public readonly uint RequiredFalse;

        /// <summary>Fact bits added when this operator executes.</summary>
        public readonly uint AddFacts;

        /// <summary>Fact bits cleared when this operator executes.</summary>
        public readonly uint RemoveFacts;

        /// <summary>Planning cost of applying this operator.</summary>
        public readonly float Cost;

        /// <summary>
        /// Initializes a <see cref="GoapOperator"/>.
        /// </summary>
        public GoapOperator(
            byte actionId,
            uint requiredTrue,
            uint requiredFalse,
            uint addFacts,
            uint removeFacts,
            float cost)
        {
            ActionId = actionId;
            RequiredTrue = requiredTrue;
            RequiredFalse = requiredFalse;
            AddFacts = addFacts;
            RemoveFacts = removeFacts;
            Cost = cost;
        }
    }

    /// <summary>
    /// Deterministic, zero-allocation bounded A* symbolic GOAP planner over <see cref="uint"/> fact bitmasks.
    /// </summary>
    public static class GoapPlanner
    {
        private const int MaxExpandedNodes = 64;
        private const int MaxSupportedHorizon = 16;
        private const int MaxSearchIterations = MaxExpandedNodes * 4;

        private struct SearchNode
        {
            public uint State;
            public float G;
            public float F;
            public int ParentIndex;
            public byte Action;
            public int Depth;
            public bool Closed;
        }

        /// <summary>
        /// Computes a bounded symbolic action sequence transforming <paramref name="startState"/> toward
        /// <paramref name="goalRequiredTrue"/>, falling back to the closest partial plan if the full goal
        /// is unreachable within <paramref name="maxHorizon"/> or the node budget.
        /// </summary>
        public static int Plan(
            uint startState,
            uint goalRequiredTrue,
            ReadOnlySpan<GoapOperator> operators,
            int maxHorizon,
            Span<byte> outPlan)
        {
            float minAllCost = operators.Length > 0 ? float.PositiveInfinity : 0f;
            float minGoalCost = float.PositiveInfinity;
            int maxGoalBitsPerOp = 1;

            for (int i = 0; i < operators.Length; i++)
            {
                float cost = operators[i].Cost;
                if (!float.IsFinite(cost) || cost < 0f)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(operators),
                        cost,
                        "GOAP operator cost must be finite and non-negative.");
                }
                if (cost < minAllCost)
                {
                    minAllCost = cost;
                }
                uint goalBitsAdded = operators[i].AddFacts & goalRequiredTrue;
                if (goalBitsAdded != 0u)
                {
                    if (cost < minGoalCost)
                    {
                        minGoalCost = cost;
                    }
                    int addedCount = PopCount(goalBitsAdded);
                    if (addedCount > maxGoalBitsPerOp)
                    {
                        maxGoalBitsPerOp = addedCount;
                    }
                }
            }

            if (!float.IsFinite(minAllCost))
            {
                minAllCost = 0f;
            }
            if (!float.IsFinite(minGoalCost))
            {
                minGoalCost = minAllCost;
            }

            if ((startState & goalRequiredTrue) == goalRequiredTrue || maxHorizon <= 0)
            {
                return 0;
            }

            int clampedHorizon = Math.Min(maxHorizon, MaxSupportedHorizon);

            Span<SearchNode> nodes = stackalloc SearchNode[MaxExpandedNodes];
            int count = 1;
            nodes[0] = new SearchNode
            {
                State = startState,
                G = 0f,
                F = Heuristic(startState, goalRequiredTrue, minAllCost, minGoalCost, maxGoalBitsPerOp),
                ParentIndex = -1,
                Action = 0,
                Depth = 0,
                Closed = false
            };

            int goalIndex = -1;
            int bestPartialIndex = 0;
            int bestPartialMissing = PopCount(goalRequiredTrue & ~startState);
            int iterations = 0;

            while (iterations++ < MaxSearchIterations)
            {
                int currentIdx = -1;
                float bestF = float.PositiveInfinity;
                for (int i = 0; i < count; i++)
                {
                    if (!nodes[i].Closed && nodes[i].F < bestF)
                    {
                        bestF = nodes[i].F;
                        currentIdx = i;
                    }
                }

                if (currentIdx < 0)
                {
                    break;
                }

                nodes[currentIdx].Closed = true;
                SearchNode cur = nodes[currentIdx];

                if ((cur.State & goalRequiredTrue) == goalRequiredTrue)
                {
                    goalIndex = currentIdx;
                    break;
                }

                if (cur.Depth >= clampedHorizon)
                {
                    continue;
                }

                for (int opIdx = 0; opIdx < operators.Length; opIdx++)
                {
                    ref readonly GoapOperator op = ref operators[opIdx];
                    if ((cur.State & op.RequiredTrue) != op.RequiredTrue)
                    {
                        continue;
                    }
                    if ((cur.State & op.RequiredFalse) != 0u)
                    {
                        continue;
                    }

                    uint nextState = (cur.State | op.AddFacts) & ~op.RemoveFacts;
                    if (nextState == cur.State)
                    {
                        continue;
                    }

                    float nextG = cur.G + op.Cost;
                    if (!float.IsFinite(nextG))
                    {
                        continue;
                    }
                    float h = Heuristic(nextState, goalRequiredTrue, minAllCost, minGoalCost, maxGoalBitsPerOp);
                    float nextF = nextG + h;
                    int missingCount = PopCount(goalRequiredTrue & ~nextState);

                    int nextDepth = cur.Depth + 1;
                    bool dominated = false;
                    int sameDepthIdx = -1;
                    for (int i = 0; i < count; i++)
                    {
                        if (nodes[i].State == nextState)
                        {
                            if (nodes[i].Depth < nextDepth && nodes[i].G <= nextG)
                            {
                                dominated = true;
                                break;
                            }
                            if (nodes[i].Depth == nextDepth)
                            {
                                if (nodes[i].G <= nextG + 1e-6f)
                                {
                                    dominated = true;
                                    break;
                                }
                                sameDepthIdx = i;
                            }
                        }
                    }

                    if (dominated)
                    {
                        continue;
                    }

                    if (sameDepthIdx >= 0)
                    {
                        nodes[sameDepthIdx].G = nextG;
                        nodes[sameDepthIdx].F = nextF;
                        nodes[sameDepthIdx].ParentIndex = currentIdx;
                        nodes[sameDepthIdx].Action = op.ActionId;
                        nodes[sameDepthIdx].Closed = false;

                        if (missingCount < bestPartialMissing ||
                            (missingCount == bestPartialMissing && nextG < nodes[bestPartialIndex].G))
                        {
                            bestPartialMissing = missingCount;
                            bestPartialIndex = sameDepthIdx;
                        }
                    }
                    else if (count < MaxExpandedNodes)
                    {
                        int idx = count++;
                        nodes[idx] = new SearchNode
                        {
                            State = nextState,
                            G = nextG,
                            F = nextF,
                            ParentIndex = currentIdx,
                            Action = op.ActionId,
                            Depth = nextDepth,
                            Closed = false
                        };

                        if (missingCount < bestPartialMissing ||
                            (missingCount == bestPartialMissing && nextG < nodes[bestPartialIndex].G))
                        {
                            bestPartialMissing = missingCount;
                            bestPartialIndex = idx;
                        }
                    }
                }
            }

            int traceIdx = goalIndex >= 0 ? goalIndex : bestPartialIndex;
            if (traceIdx <= 0)
            {
                return 0;
            }

            Span<byte> reversed = stackalloc byte[16];
            int len = 0;
            while (traceIdx > 0 && len < reversed.Length)
            {
                reversed[len++] = nodes[traceIdx].Action;
                traceIdx = nodes[traceIdx].ParentIndex;
            }

            int writeLen = Math.Min(len, outPlan.Length);
            for (int i = 0; i < writeLen; i++)
            {
                outPlan[i] = reversed[len - 1 - i];
            }
            return writeLen;
        }

        private static float Heuristic(
            uint state,
            uint goal,
            float minAllCost,
            float minGoalCost,
            int maxGoalBitsPerOp)
        {
            int missing = PopCount(goal & ~state);
            if (missing == 0)
            {
                return 0f;
            }
            int minSteps = (missing + maxGoalBitsPerOp - 1) / maxGoalBitsPerOp;
            return MathF.Max(minGoalCost, minSteps * minAllCost);
        }

        private static int PopCount(uint x)
        {
            x -= (x >> 1) & 0x55555555u;
            x = (x & 0x33333333u) + ((x >> 2) & 0x33333333u);
            x = (x + (x >> 4)) & 0x0F0F0F0Fu;
            return (int)((x * 0x01010101u) >> 24);
        }
    }
}
