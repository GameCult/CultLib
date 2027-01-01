using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using FluentAssertions;
using GameCult.Einherjar.Policy;
using NUnit.Framework;

namespace GameCult.Einherjar.Tests
{
    [TestFixture]
    public sealed class PolicyTests
    {
        private enum AetheriaStationState { Undocked, Docked }
        private enum AetheriaStationVerb { TradeDock }

        [Test]
        public void PolicyOp_Is8Bytes_AndRegistryPreservesBehaviorTreeAlias()
        {
            Marshal.SizeOf<PolicyOp>().Should().Be(8);

            EinherjarBrains.Policy.WireName.Should().Be("einherjar.policy");
            EinherjarBrains.Policy.Architecture.Should().Be(EinherjarBrainArchitecture.Policy);

            EinherjarRegistry.Default.TryResolveWireName("behaviortree", out EinherjarBrainDescriptor? btDesc).Should().BeTrue();
            btDesc!.Key.Should().Be((BrainKey)EinherjarBrains.BehaviorTree);

            // Policy requires a CompiledPolicy and must not be registered with a parameterless factory in Default.
            EinherjarRegistry.Default.TryResolveWireName("policy", out _).Should().BeFalse();
            EinherjarRegistry.Default.TryResolveWireName("einherjar.policy", out _).Should().BeFalse();
        }

        [Test]
        public void ExpressionVm_NanSafe_Total_AndMissingContactSentinels()
        {
            EinheriObservation emptyObs = new EinheriObservation(
                new EinheriTickContext(1, 1f / 60f, 1.5f, 1, 1, 42),
                new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitX, healthRatio: 0.5f),
                ReadOnlySpan<EinheriContact>.Empty);
            PolicySenseCache emptySense = PolicySenseCache.Build(in emptyObs);
            var ctx = new PolicyEvalContext(
                in emptyObs,
                in emptySense,
                PolicyContactSlot.Missing,
                ReadOnlySpan<float>.Empty,
                activeBranchMask: 0UL);

            // ToBool edge cases
            PolicyExpressionVm.ToBool(float.NaN).Should().BeFalse();
            PolicyExpressionVm.ToBool(float.PositiveInfinity).Should().BeFalse();
            PolicyExpressionVm.ToBool(float.NegativeInfinity).Should().BeFalse();
            PolicyExpressionVm.ToBool(-0f).Should().BeFalse();
            PolicyExpressionVm.ToBool(0f).Should().BeFalse();
            PolicyExpressionVm.ToBool(1f).Should().BeTrue();

            // Missing contact sentinels
            string[] sentinelExprs =
            {
                "nearest_hostile.exists",
                "nearest_hostile.dist",
                "nearest_hostile.uncertainty",
                "nearest_hostile.health",
                "nearest_hostile.threat",
                "nearest_hostile.value",
                "nearest_hostile.has_los",
                "nearest_hostile.can_engage",
                "nearest_hostile.is_live",
                "nearest_hostile.is_threatening",
                "nearest_hostile.closing_speed",
                "best_hostile.dist",
                "pinned_target.dist",
                "pinned_target.uncertainty"
            };
            float[] expected = { 0f, 999999f, 999999f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 999999f, 999999f, 999999f };
            for (int i = 0; i < sentinelExprs.Length; i++)
            {
                // Compile with AllowPinnedTarget via policy for pinned_target checks
                var spec = new EinherjarPolicySpec
                {
                    Branches = new[]
                    {
                        new PolicyBranchSpec
                        {
                            Name = "b",
                            When = sentinelExprs[i],
                            Action = PolicyActionSpec.Hold()
                        }
                    }
                };
                EinherjarPolicyCompiler.TryCompile(spec, out CompiledPolicy compiled, out PolicyCompileError err).Should().BeTrue(err.ToString());
                float val = PolicyExpressionVm.Evaluate(in compiled.Branches[0].WhenExpr, in ctx);
                val.Should().Be(expected[i], $"expression '{sentinelExprs[i]}'");
            }

            // Div0 / Mod0 / Sqrt(-5) / inverted clamp / NaN self fields fuzz
            string[] safeExprs =
            {
                "1.0 / 0.0",
                "5.0 / 1e-8",
                "7.0 % 0.0",
                "sqrt(-5.0)",
                "sqrt(0.0)",
                "!(1.0 / 0.0)",
                "clamp(self.health, 0.9, 0.2)",
                "linear(self.health, 1.0, 1.0)",
                "inv_linear(self.health, 0.0, 1.0)",
                "quad(self.health, 2.0)",
                "logistic(self.health, 10.0, 0.5)",
                "smoothstep(self.health, 0.0, 1.0)",
                "self.health > 0.2 ? 10 : 20"
            };

            foreach (string src in safeExprs)
            {
                PolicyExpressionCompiler.TryCompileStandalone(src, out CompiledExpression expr, out PolicyCompileError err).Should().BeTrue(err.ToString());
                float res = PolicyExpressionVm.Evaluate(in expr, in ctx);
                float.IsFinite(res).Should().BeTrue($"'{src}' must be finite");
            }

            // NaN/Inf poisoned observation fields must still yield finite VM outputs.
            EinheriObservation nanObs = new EinheriObservation(
                new EinheriTickContext(1, float.NaN, float.PositiveInfinity, 1, 1, 1),
                new EinheriSelfState(
                    new Vector3(float.NaN, 0f, float.NegativeInfinity),
                    new Vector3(float.NaN, 0f, 0f),
                    Vector3.UnitX,
                    healthRatio: float.NaN,
                    shieldOrArmorRatio: float.PositiveInfinity,
                    heatOrResourceLoad: float.NegativeInfinity,
                    maxSpeed: 0f),
                new[]
                {
                    new EinheriContact(
                        10UL,
                        EinheriContactKind.HostileCombatant,
                        EinheriContactFlags.BearingOnly,
                        new Vector3(10f, 0f, 0f),
                        healthRatio: float.NaN,
                        threatScore: float.PositiveInfinity,
                        positionUncertaintyM: float.PositiveInfinity,
                        isLiveSensed: false)
                });
            PolicySenseCache nanSense = PolicySenseCache.Build(in nanObs);
            var nanCtx = new PolicyEvalContext(in nanObs, in nanSense, PolicyContactSlot.Missing, ReadOnlySpan<float>.Empty, 0UL);
            foreach (string src in safeExprs)
            {
                PolicyExpressionCompiler.TryCompileStandalone(src, out CompiledExpression expr, out _).Should().BeTrue();
                float.IsFinite(PolicyExpressionVm.EvaluateFinite(in expr, in nanCtx)).Should().BeTrue();
            }

            PolicyExpressionCompiler.TryCompileStandalone("nearest_hostile.uncertainty", out CompiledExpression uncExpr, out _).Should().BeTrue();
            PolicyExpressionVm.Evaluate(in uncExpr, in nanCtx).Should().Be(999999f);
        }

        [Test]
        public void Compiler_VarsTopologicalSort_AndRejectionRules()
        {
            // Out-of-order dependency chain: final -> mid -> base_hp
            var validSpec = new EinherjarPolicySpec
            {
                Vars = new[]
                {
                    new PolicyVarSpec { Name = "final_score", Expr = "mid_hp * 2.0 + 1.0" },
                    new PolicyVarSpec { Name = "mid_hp", Expr = "base_hp + 0.25" },
                    new PolicyVarSpec { Name = "base_hp", Expr = "self.health" }
                },
                Branches = new[]
                {
                    new PolicyBranchSpec
                    {
                        Name = "check",
                        When = "final_score > 2.0",
                        Action = PolicyActionSpec.MoveTo(new Vector3(10f, 0f, 0f))
                    },
                    new PolicyBranchSpec
                    {
                        Name = "fallback",
                        Action = PolicyActionSpec.Hold()
                    }
                }
            };

            EinherjarPolicyCompiler.TryCompile(validSpec, out CompiledPolicy compiled, out PolicyCompileError err).Should().BeTrue(err.ToString());
            compiled.Vars.Select(v => v.Name).Should().Equal("base_hp", "mid_hp", "final_score");

            var brain = new EinherjarPolicyBrain(compiled);
            var obsHigh = new EinheriObservation(
                new EinheriTickContext(1, 1f / 60f, 0.016f, 1, 1, 1),
                new EinheriSelfState(Vector3.Zero, healthRatio: 0.9f), // (0.9 + 0.25) * 2 + 1 = 3.3 > 2.0
                ReadOnlySpan<EinheriContact>.Empty);
            brain.Decide(in obsHigh).Kind.Should().Be(TacticalIntentKind.MoveTo);

            // Cycle rejection
            var cycleSpec = new EinherjarPolicySpec
            {
                Vars = new[]
                {
                    new PolicyVarSpec { Name = "a", Expr = "b + 1" },
                    new PolicyVarSpec { Name = "b", Expr = "a + 1" }
                },
                Branches = new[] { new PolicyBranchSpec { Name = "h", Action = PolicyActionSpec.Hold() } }
            };
            EinherjarPolicyCompiler.TryCompile(cycleSpec, out _, out PolicyCompileError cycleErr).Should().BeFalse();
            cycleErr.HasError.Should().BeTrue();

            // Self-reference rejection
            var selfRefSpec = new EinherjarPolicySpec
            {
                Vars = new[] { new PolicyVarSpec { Name = "a", Expr = "a + 1" } },
                Branches = new[] { new PolicyBranchSpec { Name = "h", Action = PolicyActionSpec.Hold() } }
            };
            EinherjarPolicyCompiler.TryCompile(selfRefSpec, out _, out _).Should().BeFalse();

            // Built-in shadowing rejection
            var shadowSpec = new EinherjarPolicySpec
            {
                Vars = new[] { new PolicyVarSpec { Name = "self", Expr = "1" } },
                Branches = new[] { new PolicyBranchSpec { Name = "h", Action = PolicyActionSpec.Hold() } }
            };
            EinherjarPolicyCompiler.TryCompile(shadowSpec, out _, out _).Should().BeFalse();

            // pinned_target rejected in vars and standalone break_when
            var pinnedInVar = new EinherjarPolicySpec
            {
                Vars = new[] { new PolicyVarSpec { Name = "p", Expr = "pinned_target.exists" } },
                Branches = new[] { new PolicyBranchSpec { Name = "h", Action = PolicyActionSpec.Hold() } }
            };
            EinherjarPolicyCompiler.TryCompile(pinnedInVar, out _, out _).Should().BeFalse();
            PolicyExpressionCompiler.TryCompileStandalone("pinned_target.exists", out _, out _).Should().BeFalse();

            // in_branch rejected outside policy mode and for unknown branch
            PolicyExpressionCompiler.TryCompileStandalone("in_branch('h')", out _, out _).Should().BeFalse();
            var unknownBranchRef = new EinherjarPolicySpec
            {
                Branches = new[] { new PolicyBranchSpec { Name = "h", When = "in_branch('missing')", Action = PolicyActionSpec.Hold() } }
            };
            EinherjarPolicyCompiler.TryCompile(unknownBranchRef, out _, out _).Should().BeFalse();

            // String literal outside in_branch rejected
            PolicyExpressionCompiler.TryCompileStandalone("'hello' == 'hello'", out _, out _).Should().BeFalse();

            // Strict XOR on PolicyBranchSpec (both or neither)
            var bothXor = new EinherjarPolicySpec
            {
                Branches = new[]
                {
                    new PolicyBranchSpec
                    {
                        Name = "bad",
                        Action = PolicyActionSpec.Hold(),
                        Branches = new[] { new PolicyBranchSpec { Name = "c", Action = PolicyActionSpec.Hold() } }
                    }
                }
            };
            EinherjarPolicyCompiler.TryCompile(bothXor, out _, out _).Should().BeFalse();

            var neitherXor = new EinherjarPolicySpec
            {
                Branches = new[] { new PolicyBranchSpec { Name = "bad" } }
            };
            EinherjarPolicyCompiler.TryCompile(neitherXor, out _, out _).Should().BeFalse();

            // Nesting depth 4 passes, depth 5 fails
            PolicyBranchSpec leaf = new PolicyBranchSpec { Name = "d4", Action = PolicyActionSpec.Hold() };
            PolicyBranchSpec d3 = new PolicyBranchSpec { Name = "d3", Branches = new[] { leaf } };
            PolicyBranchSpec d2 = new PolicyBranchSpec { Name = "d2", Branches = new[] { d3 } };
            PolicyBranchSpec d1 = new PolicyBranchSpec { Name = "d1", Branches = new[] { d2 } };
            EinherjarPolicyCompiler.TryCompile(new EinherjarPolicySpec { Branches = new[] { d1 } }, out _, out err).Should().BeTrue(err.ToString());

            PolicyBranchSpec d0 = new PolicyBranchSpec { Name = "d0", Branches = new[] { d1 } };
            EinherjarPolicyCompiler.TryCompile(new EinherjarPolicySpec { Branches = new[] { d0 } }, out _, out _).Should().BeFalse();

            // Hysteresis enter == exit fails
            var badHyst = new EinherjarPolicySpec
            {
                Branches = new[]
                {
                    new PolicyBranchSpec
                    {
                        Name = "h",
                        Hysteresis = new PolicyHysteresisSpec { Expr = "self.health", Enter = 0.5f, Exit = 0.5f },
                        Action = PolicyActionSpec.Hold()
                    }
                }
            };
            EinherjarPolicyCompiler.TryCompile(badHyst, out _, out _).Should().BeFalse();
        }

        [Test]
        public void Runtime_Hysteresis_Preemption_CooldownUnderPreemption_AndNestedFallback()
        {
            // Rising hysteresis on heat (enter >= 0.8, exit <= 0.4)
            // Falling hysteresis on health (enter <= 0.3, exit >= 0.7)
            var spec = new EinherjarPolicySpec
            {
                Branches = new[]
                {
                    new PolicyBranchSpec
                    {
                        Name = "emergency_vent",
                        Hysteresis = new PolicyHysteresisSpec { Expr = "self.heat", Enter = 0.8f, Exit = 0.4f },
                        Action = PolicyActionSpec.Hold(reasonCode: 1)
                    },
                    new PolicyBranchSpec
                    {
                        Name = "retreat_low_hp",
                        Hysteresis = new PolicyHysteresisSpec { Expr = "self.health", Enter = 0.3f, Exit = 0.7f },
                        MinDwellSec = 1.0f,
                        CooldownSec = 0.5f,
                        Action = PolicyActionSpec.RetreatAndRepair(new Vector3(-50f, 0f, 0f), reasonCode: 2)
                    },
                    new PolicyBranchSpec
                    {
                        Name = "combat_group",
                        Branches = new[]
                        {
                            new PolicyBranchSpec
                            {
                                Name = "engage_hostile",
                                When = "nearest_hostile.exists",
                                Action = PolicyActionSpec.EngageTarget(PolicyTargetBinding.NearestHostile, reasonCode: 3)
                            }
                        }
                    },
                    new PolicyBranchSpec
                    {
                        Name = "patrol",
                        Action = PolicyActionSpec.MoveTo(new Vector3(100f, 0f, 0f), reasonCode: 4)
                    }
                }
            };

            EinherjarPolicyCompiler.TryCompile(spec, out CompiledPolicy compiled, out PolicyCompileError err).Should().BeTrue(err.ToString());
            var brain = new EinherjarPolicyBrain(compiled);
            brain.Reset(1, 1, 1);

            var hostile = new EinheriContact(50UL, EinheriContactKind.HostileCombatant, EinheriContactFlags.Visible | EinheriContactFlags.CanEngage, new Vector3(40f, 0f, 0f));

            TacticalIntent Step(float health, float heat, bool withHostile, float dt = 0.1f, uint tick = 1)
            {
                EinheriContact[] contacts = withHostile ? new[] { hostile } : Array.Empty<EinheriContact>();
                var obs = new EinheriObservation(
                    new EinheriTickContext(tick, dt, tick * dt, 1, 1, 1),
                    new EinheriSelfState(Vector3.Zero, healthRatio: health, heatOrResourceLoad: heat),
                    contacts);
                return brain.Decide(in obs);
            }

            // 1. Nested combat_group + engage_hostile active when hostile present; mask sets both bits!
            Step(0.9f, 0.2f, withHostile: true).ReasonCode.Should().Be(3u);
            brain.ActiveLeafBranchName.Should().Be("engage_hostile");
            // Check in_branch mask bits for both parent (index 2) and child (index 3)
            (brain.ActiveBranchMask & (1UL << 2)).Should().NotBe(0UL);
            (brain.ActiveBranchMask & (1UL << 3)).Should().NotBe(0UL);

            // 2. Hostile disappears -> combat_group child fails, parent returns Failure -> falls through to patrol
            Step(0.9f, 0.2f, withHostile: false).ReasonCode.Should().Be(4u);
            brain.ActiveLeafBranchName.Should().Be("patrol");

            // 3. Falling hysteresis enters retreat_low_hp at health 0.30 (min_dwell = 1.0s)
            Step(0.30f, 0.2f, withHostile: false).ReasonCode.Should().Be(2u);
            // Still latched at 0.55 even after dwell expires (10 ticks of 0.1s)
            for (int i = 0; i < 10; i++)
            {
                Step(0.55f, 0.2f, withHostile: false).ReasonCode.Should().Be(2u);
            }

            // 4. Higher-priority emergency_vent (heat 0.80) preempts retreat_low_hp EVEN IF dwell refreshed!
            // Re-trigger retreat_low_hp after exiting at 0.75 and waiting 0.5s cooldown
            Step(0.75f, 0.2f, withHostile: false).ReasonCode.Should().Be(4u); // exits retreat -> cooldown 0.5s starts
            // During cooldown (at 0.2s), dropping health to 0.25 must NOT enter retreat yet
            Step(0.25f, 0.2f, withHostile: false, dt: 0.2f).ReasonCode.Should().Be(4u);
            Step(0.25f, 0.2f, withHostile: false, dt: 0.4f).ReasonCode.Should().Be(2u); // cooldown expired (0.6 >= 0.5), enters retreat with fresh 1.0s dwell!

            // Now heat spikes to 0.80 -> emergency_vent immediately preempts retreat_low_hp despite 1.0s dwell!
            Step(0.25f, 0.80f, withHostile: false, dt: 0.1f).ReasonCode.Should().Be(1u);
            // Rising hysteresis keeps emergency_vent latched at heat 0.50 while retreat_low_hp cooldown ticks under preemption!
            for (int i = 0; i < 6; i++)
            {
                Step(0.25f, 0.50f, withHostile: false, dt: 0.1f).ReasonCode.Should().Be(1u);
            }
            // Heat cools to 0.40 -> emergency_vent exits; retreat_low_hp cooldown (0.5s) already ticked down during those 0.6s, so it activates immediately!
            Step(0.25f, 0.40f, withHostile: false, dt: 0.1f).ReasonCode.Should().Be(2u);
        }

        [Test]
        public void Runtime_MissingTargetAtomicFallthrough_AndMidLatchHalt()
        {
            const ulong bossHandle = 888UL;
            var spec = new EinherjarPolicySpec
            {
                Branches = new[]
                {
                    new PolicyBranchSpec
                    {
                        Name = "boss_phase",
                        PinnedHandle = bossHandle,
                        Hysteresis = new PolicyHysteresisSpec { Expr = "pinned_target.health", Enter = 0.5f, Exit = 0.0f },
                        MinDwellSec = 3.0f,
                        CooldownSec = 1.0f,
                        Interrupt = true,
                        Action = PolicyActionSpec.EngageTarget(PolicyTargetBinding.PinnedTarget, reasonCode: 10)
                    },
                    new PolicyBranchSpec
                    {
                        Name = "try_loot_no_fallback",
                        When = "true",
                        MinDwellSec = 2.0f,
                        Interrupt = true,
                        Action = PolicyActionSpec.LootNearest(EinheriLootFilter.Weapon, fallbackPosition: null, reasonCode: 11)
                    },
                    new PolicyBranchSpec
                    {
                        Name = "try_structure_missing",
                        When = "true",
                        Action = PolicyActionSpec.AttackStructure(PolicyTargetBinding.NearestStructure, reasonCode: 12)
                    },
                    new PolicyBranchSpec
                    {
                        Name = "try_loot_with_fallback",
                        When = "self.heat > 0.5",
                        Action = PolicyActionSpec.LootNearest(EinheriLootFilter.Any, fallbackPosition: new Vector3(0f, 0f, 100f), reasonCode: 13)
                    },
                    new PolicyBranchSpec
                    {
                        Name = "idle_hold",
                        Action = PolicyActionSpec.Hold(reasonCode: 14)
                    }
                }
            };

            EinherjarPolicyCompiler.TryCompile(spec, out CompiledPolicy compiled, out PolicyCompileError err).Should().BeTrue(err.ToString());
            var brain = new EinherjarPolicyBrain(compiled);
            brain.Reset(1, 1, 1);

            // Tick 1: bossHandle absent, no loot, no structure -> boss_phase, try_loot_no_fallback, try_structure_missing
            // all fail atomically WITHOUT latching, starting dwell, incrementing activations, or firing interrupt!
            var obsEmpty = new EinheriObservation(
                new EinheriTickContext(1, 0.1f, 0.1f, 1, 1, 1),
                new EinheriSelfState(Vector3.Zero, heatOrResourceLoad: 0.1f),
                ReadOnlySpan<EinheriContact>.Empty);
            brain.Decide(in obsEmpty).ReasonCode.Should().Be(14u);
            brain.ConsumePendingInterrupt(out _).Should().BeFalse();

            var activePath = new List<string>();
            var varsDict = new Dictionary<string, float>();
            var branchTel = new List<PolicyBranchTelemetry>();
            brain.CopyTelemetry(activePath, varsDict, branchTel);
            branchTel.Find(b => b.Name == "boss_phase").Activations.Should().Be(0u);
            branchTel.Find(b => b.Name == "try_loot_no_fallback").Activations.Should().Be(0u);
            branchTel.Find(b => b.Name == "try_loot_no_fallback").HysteresisLatched.Should().BeFalse();

            // LootNearest WITH fallback position succeeds with handle == 0 when heat > 0.5
            var obsNorthLoot = new EinheriObservation(
                new EinheriTickContext(2, 0.1f, 0.2f, 1, 1, 1),
                new EinheriSelfState(Vector3.Zero, heatOrResourceLoad: 0.6f),
                ReadOnlySpan<EinheriContact>.Empty);
            TacticalIntent lootFallback = brain.Decide(in obsNorthLoot);
            lootFallback.Kind.Should().Be(TacticalIntentKind.LootNearest);
            lootFallback.TargetHandle.Should().Be(0UL);
            lootFallback.TargetPosition.Should().Be(new Vector3(0f, 0f, 100f));

            // Now boss appears -> boss_phase latches (3s dwell) and fires interrupt
            var bossContact = new EinheriContact(bossHandle, EinheriContactKind.HostileCombatant, EinheriContactFlags.Visible | EinheriContactFlags.CanEngage, new Vector3(30f, 0f, 0f), healthRatio: 0.8f);
            var obsBoss = new EinheriObservation(
                new EinheriTickContext(3, 0.1f, 0.3f, 1, 1, 1),
                new EinheriSelfState(Vector3.Zero),
                new[] { bossContact });
            brain.Decide(in obsBoss).ReasonCode.Should().Be(10u);
            brain.ConsumePendingInterrupt(out string? intBranch).Should().BeTrue();
            intBranch.Should().Be("boss_phase");

            // Boss vanishes mid-dwell -> immediately Halt() (starts 1.0s cooldown) and falls through!
            brain.Decide(in obsEmpty).ReasonCode.Should().Be(14u);
            brain.CopyTelemetry(activePath, varsDict, branchTel);
            PolicyBranchTelemetry bossTel = branchTel.Find(b => b.Name == "boss_phase");
            bossTel.IsActive.Should().BeFalse();
            bossTel.HysteresisLatched.Should().BeFalse();
            bossTel.CooldownRemainingSec.Should().BeApproximately(1.0f, 1e-4f);
        }

        [Test]
        public void RealConsumers_RustToDust_And_Aetheria_ZeroAllocation_10000Ticks()
        {
            // Aetheria SmartObjectOntology + station trade + interceptor + shield hysteresis
            var builder = new SmartObjectOntologyBuilder();
            SmartObjectArchetype<AetheriaStationVerb> stationArch = builder.DefineArchetype<AetheriaStationVerb>(interactionRange: 18f);
            StateVar<AetheriaStationState> dockVar = stationArch.AddStateVar<AetheriaStationState>();
            AffordanceHandle<AetheriaStationVerb> tradeDock = stationArch.AddAffordance(
                AetheriaStationVerb.TradeDock,
                when: dockVar.Is(AetheriaStationState.Undocked),
                then: dockVar.Set(AetheriaStationState.Docked));
            SmartObjectOntology ontology = builder.Build();
            SmartObjectSnapshot stationSnap = stationArch.Snapshot(dockVar.Set(AetheriaStationState.Undocked));

            var aetheriaSpec = new EinherjarPolicySpec
            {
                Name = "aetheria_trader_escort",
                Vars = new[]
                {
                    new PolicyVarSpec { Name = "threat_density", Expr = "threats_within(120.0) + hostiles_within(80.0)" },
                    new PolicyVarSpec { Name = "dist_home", Expr = "dist_to(0.0, 0.0)" }
                },
                Branches = new[]
                {
                    new PolicyBranchSpec
                    {
                        Name = "shield_recover",
                        Hysteresis = new PolicyHysteresisSpec { Expr = "self.shield", Enter = 0.25f, Exit = 0.75f },
                        MinDwellSec = 0.5f,
                        Action = PolicyActionSpec.RetreatAndRepair(new Vector3(0f, 0f, 0f), reasonCode: 100)
                    },
                    new PolicyBranchSpec
                    {
                        Name = "interceptor_duel",
                        PinnedHandle = 3001UL,
                        When = "pinned_target.exists && (threat_density > 0 || in_branch('interceptor_duel'))",
                        Action = PolicyActionSpec.OrbitOrFlank(PolicyTargetBinding.PinnedTarget, desiredRange: 50f, reasonCode: 101)
                    },
                    new PolicyBranchSpec
                    {
                        Name = "station_trade",
                        When = "nearest_objective.exists && dist_home < 500",
                        Action = PolicyActionSpec.InteractObjective(PolicyTargetBinding.NearestObjective, affordance: tradeDock, reasonCode: 102)
                    },
                    new PolicyBranchSpec
                    {
                        Name = "north_patrol",
                        Action = PolicyActionSpec.LootNearest(EinheriLootFilter.Any, fallbackPosition: new Vector3(0f, 0f, 200f), reasonCode: 103)
                    }
                }
            };

            EinherjarPolicyCompiler.TryCompile(aetheriaSpec, out CompiledPolicy compiled, out PolicyCompileError err).Should().BeTrue(err.ToString());
            var brain = new EinherjarPolicyBrain(compiled);
            brain.Reset(42, 7, 1);

            var contacts = new[]
            {
                new EinheriContact(3001UL, EinheriContactKind.HostileCombatant, EinheriContactFlags.Visible | EinheriContactFlags.CanEngage | EinheriContactFlags.HasLineOfSight, new Vector3(45f, 0f, 15f), threatScore: 0.9f),
                new EinheriContact(4001UL, EinheriContactKind.Objective, EinheriContactFlags.Visible | EinheriContactFlags.IsPriority, new Vector3(-20f, 0f, 10f), smartObject: stationSnap)
            };
            var selfHealthy = new EinheriSelfState(new Vector3(5f, 0f, 5f), Vector3.UnitZ * 10f, Vector3.UnitZ, healthRatio: 0.9f, shieldOrArmorRatio: 0.9f, is3D: true);
            var tick = new EinheriTickContext(1, 1f / 60f, 0.016f, 7, 1, 42);

            // Verify Aetheria behavior sequence
            var obsCombat = new EinheriObservation(tick, selfHealthy, contacts, ontology: ontology);
            brain.Decide(in obsCombat).Kind.Should().Be(TacticalIntentKind.OrbitOrFlank);

            var obsTrade = new EinheriObservation(tick, selfHealthy, new[] { contacts[1] }, ontology: ontology);
            TacticalIntent tradeIntent = brain.Decide(in obsTrade);
            tradeIntent.Kind.Should().Be(TacticalIntentKind.InteractObjective);
            tradeIntent.Affordance.Should().Be((AffordanceHandle)tradeDock);

            // RustToDust scenario: north-loot / engage / retreat
            var rtdSpec = new EinherjarPolicySpec
            {
                Name = "rtd_scavenger",
                Branches = new[]
                {
                    new PolicyBranchSpec
                    {
                        Name = "zone_escape",
                        When = "zone.active && zone.dist < 5.0",
                        Action = PolicyActionSpec.RetreatAndRepair(reasonCode: 201)
                    },
                    new PolicyBranchSpec
                    {
                        Name = "engage_close",
                        When = "best_hostile.exists && best_hostile.dist < 80.0",
                        Action = PolicyActionSpec.EngageTarget(PolicyTargetBinding.BestHostile, reasonCode: 202)
                    },
                    new PolicyBranchSpec
                    {
                        Name = "north_loot",
                        Action = PolicyActionSpec.LootNearest(EinheriLootFilter.Any, fallbackPosition: new Vector3(0f, 0f, 150f), reasonCode: 203)
                    }
                }
            };
            EinherjarPolicyCompiler.TryCompile(rtdSpec, out CompiledPolicy rtdCompiled, out PolicyCompileError rtdErr).Should().BeTrue(rtdErr.ToString());
            var rtdBrain = new EinherjarPolicyBrain(rtdCompiled);
            rtdBrain.Reset(1, 1, 1);

            var rtdZoneOut = new EinheriZonePressure(true, Vector3.Zero, 100f, -3f, 0.9f, -Vector3.UnitZ);
            rtdBrain.Decide(new EinheriObservation(tick, selfHealthy, contacts, rtdZoneOut)).ReasonCode.Should().Be(201u);
            rtdBrain.Decide(new EinheriObservation(tick, selfHealthy, contacts)).ReasonCode.Should().Be(202u);
            rtdBrain.Decide(new EinheriObservation(tick, selfHealthy, ReadOnlySpan<EinheriContact>.Empty)).ReasonCode.Should().Be(203u);

            // Zero-allocation 10,000-tick proof on the complex Aetheria policy!
            for (int w = 0; w < 8; w++)
            {
                var warmObs = new EinheriObservation(tick, selfHealthy, contacts, ontology: ontology);
                _ = brain.Decide(in warmObs);
            }
            brain.Reset(42, 7, 1);

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (uint t = 1; t <= 10000; t++)
            {
                var tCtx = new EinheriTickContext(t, 1f / 60f, t / 60f, 7, 1, 42);
                var obs = new EinheriObservation(tCtx, selfHealthy, contacts, ontology: ontology);
                _ = brain.Decide(in obs);
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            allocated.Should().Be(0L);
        }

        [Test]
        public void SenseCache_IgnoresBearingOnlyAndNonEngageableHostiles_ForNearestAndBestHostile()
        {
            var contacts = new[]
            {
                // Close 5m bearing-only horizon ping (should be ignored)
                new EinheriContact(
                    1001UL,
                    EinheriContactKind.HostileCombatant,
                    EinheriContactFlags.BearingOnly,
                    new Vector3(5f, 0f, 0f),
                    threatScore: 10f,
                    positionUncertaintyM: 999999f,
                    isLiveSensed: false),
                // Close 5m neutral/non-engageable contact even with Visible + IsLiveSensed (should be ignored)
                new EinheriContact(
                    1002UL,
                    EinheriContactKind.HostileCombatant,
                    EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight,
                    new Vector3(0f, 0f, 5f),
                    threatScore: 10f,
                    isLiveSensed: true),
                // Close 5m BearingOnly + CanEngage hybrid flag (should still be ignored because BearingOnly is set)
                new EinheriContact(
                    1003UL,
                    EinheriContactKind.HostileCombatant,
                    EinheriContactFlags.BearingOnly | EinheriContactFlags.CanEngage,
                    new Vector3(-5f, 0f, 0f),
                    threatScore: 10f,
                    isLiveSensed: true),
                // Real engageable hostile at 80m
                new EinheriContact(
                    2001UL,
                    EinheriContactKind.HostileCombatant,
                    EinheriContactFlags.Visible | EinheriContactFlags.CanEngage | EinheriContactFlags.HasLineOfSight,
                    new Vector3(80f, 0f, 0f),
                    threatScore: 0.8f,
                    isLiveSensed: true)
            };

            var obs = new EinheriObservation(
                new EinheriTickContext(1, 1f / 60f, 1.0f, 1, 1, 42),
                new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitX, healthRatio: 1.0f),
                contacts);

            PolicySenseCache sense = PolicySenseCache.Build(in obs);

            sense.NearestHostile.Exists.Should().BeTrue();
            sense.NearestHostile.HandleId.Should().Be(2001UL);
            sense.NearestHostile.Dist.Should().BeApproximately(80f, 1e-3f);

            sense.BestHostile.Exists.Should().BeTrue();
            sense.BestHostile.HandleId.Should().Be(2001UL);
            sense.BestHostile.Dist.Should().BeApproximately(80f, 1e-3f);
        }

        [Test]
        public void NanHealthSensor_DoesNotTriggerEmergencyRetreat_AndParserAndEnumBoundsAreEnforced()
        {
            // 1. self.health = NaN must NOT trigger health < 0.3 retreat across direct, var, clamp, smoothstep, dist_to, or hysteresis!
            var retreatSpec = new EinherjarPolicySpec
            {
                Vars = new[]
                {
                    new PolicyVarSpec { Name = "hp", Expr = "self.health" }
                },
                Branches = new[]
                {
                    new PolicyBranchSpec
                    {
                        Name = "emergency_retreat",
                        When = "self.health < 0.3 || self.health <= 0.3 || hp < 0.3 || clamp(self.health, 0, 1) < 0.3 || smoothstep(self.health, 0, 1) < 0.3 || dist_to(0, 0) < 5.0 || self.health + 0.1 < 0.3 || min(self.health, 1.0) < 0.3 || self.health == 0.0",
                        Action = PolicyActionSpec.RetreatAndRepair(Vector3.Zero, reasonCode: 911u)
                    },
                    new PolicyBranchSpec
                    {
                        Name = "hysteresis_retreat",
                        Hysteresis = new PolicyHysteresisSpec
                        {
                            Expr = "self.health",
                            Enter = 0.3f,
                            Exit = 0.5f
                        },
                        Action = PolicyActionSpec.RetreatAndRepair(Vector3.Zero, reasonCode: 912u)
                    },
                    new PolicyBranchSpec
                    {
                        Name = "hold_steady",
                        Action = PolicyActionSpec.Hold(reasonCode: 200u)
                    }
                }
            };
            EinherjarPolicyCompiler.TryCompile(retreatSpec, out CompiledPolicy compiled, out PolicyCompileError err).Should().BeTrue(err.ToString());
            var brain = new EinherjarPolicyBrain(compiled);
            brain.Reset(1, 1, 1);

            var nanHealthSelf = new EinheriSelfState(new Vector3(float.NaN, 0f, 0f), Vector3.Zero, Vector3.UnitX, healthRatio: float.NaN);
            var obsNan = new EinheriObservation(new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1), nanHealthSelf, ReadOnlySpan<EinheriContact>.Empty);
            TacticalIntent intentNan = brain.Decide(in obsNan);
            intentNan.Kind.Should().Be(TacticalIntentKind.Hold);
            intentNan.ReasonCode.Should().Be(200u);

            // Confirm healthy vs genuinely low finite health still works.
            var lowHealthSelf = new EinheriSelfState(new Vector3(100f, 0f, 0f), Vector3.Zero, Vector3.UnitX, healthRatio: 0.2f);
            var obsLow = new EinheriObservation(new EinheriTickContext(2, 1f / 60f, 0.016f, 1, 1, 1), lowHealthSelf, ReadOnlySpan<EinheriContact>.Empty);
            brain.Decide(in obsLow).ReasonCode.Should().Be(911u);

            // 1b. Also verify undefined EinheriLootFilter bit pattern is rejected by PolicySpec.
            var badLootSpec = new EinherjarPolicySpec
            {
                Branches = new[]
                {
                    new PolicyBranchSpec
                    {
                        Name = "bad_loot",
                        Action = new PolicyActionSpec
                        {
                            Kind = TacticalIntentKind.LootNearest,
                            LootFilter = (EinheriLootFilter)0x12340000u
                        }
                    }
                }
            };
            EinherjarPolicyCompiler.TryCompile(badLootSpec, out _, out PolicyCompileError lootErr).Should().BeFalse();
            lootErr.Message.Should().Contain("EinheriLootFilter");

            // 2. PythonicPolicyParser rejects oversized source (> MaxSourceLength).
            string oversized = "rule r:\n    hold()\n" + new string('#', PythonicPolicyParser.MaxSourceLength + 32);
            PythonicPolicyParser.TryParse(oversized, out _, out PolicyCompileError sizeErr).Should().BeFalse();
            sizeErr.Message.Should().Contain("exceeds maximum");

            // 3. PolicySpec rejects invalid cast enum values.
            var badEnumSpec = new EinherjarPolicySpec
            {
                Branches = new[]
                {
                    new PolicyBranchSpec
                    {
                        Name = "bad_enum",
                        Action = new PolicyActionSpec
                        {
                            Kind = (TacticalIntentKind)250
                        }
                    }
                }
            };
            EinherjarPolicyCompiler.TryCompile(badEnumSpec, out _, out PolicyCompileError enumErr).Should().BeFalse();
            enumErr.Message.Should().Contain("TacticalIntentKind");

            // 4. EinherjarPolicyBrain respects ProjectilesInheritVelocity == false vs true.
            var shootSpec = new EinherjarPolicySpec
            {
                Branches = new[]
                {
                    new PolicyBranchSpec
                    {
                        Name = "engage",
                        When = "best_hostile.exists",
                        Action = PolicyActionSpec.EngageTarget(PolicyTargetBinding.BestHostile)
                    }
                }
            };
            EinherjarPolicyCompiler.TryCompile(shootSpec, out CompiledPolicy shootCompiled, out _).Should().BeTrue();
            var shootBrain = new EinherjarPolicyBrain(shootCompiled);
            shootBrain.Reset(1, 1, 1);

            var contacts = new[]
            {
                new EinheriContact(
                    10UL,
                    EinheriContactKind.HostileCombatant,
                    EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage,
                    new Vector3(0f, 0f, 80f),
                    velocity: Vector3.Zero,
                    aimPosition: new Vector3(0f, 0f, 80f))
            };
            var nonInertial = new EinheriSelfState(Vector3.Zero, new Vector3(60f, 0f, 0f), Vector3.UnitZ, projectileSpeed: 200f, projectilesInheritVelocity: false);
            TacticalIntent nonInertialIntent = shootBrain.Decide(new EinheriObservation(new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1), nonInertial, contacts));
            nonInertialIntent.TargetPosition.X.Should().BeApproximately(0f, 1e-3f);

            var inertial = new EinheriSelfState(Vector3.Zero, new Vector3(60f, 0f, 0f), Vector3.UnitZ, projectileSpeed: 200f, projectilesInheritVelocity: true);
            TacticalIntent inertialIntent = shootBrain.Decide(new EinheriObservation(new EinheriTickContext(2, 1f / 60f, 0.016f, 1, 1, 1), inertial, contacts));
            inertialIntent.TargetPosition.X.Should().BeLessThan(-10f);
        }
    }
}
