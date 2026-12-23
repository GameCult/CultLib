using System;
using System.Collections.Generic;
using System.Numerics;
using FluentAssertions;
using GameCult.Einherjar.Policy;
using NUnit.Framework;

namespace GameCult.Einherjar.Tests
{
    [TestFixture]
    public sealed class PolicySchemaAndTelemetryTests
    {
        private enum GateState { Closed, Open }
        private enum LockState { Locked, Unlocked }
        private enum GateVerb { UnlockGate, OpenGate }

        [Test]
        public void UnifiedExpressionCompiler_SupportsPythonicOperators_Precedence_AndByteIdenticalTernary()
        {
            EinheriObservation obs = new EinheriObservation(
                new EinheriTickContext(1, 1f / 60f, 1.0f, 1, 1, 42),
                new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitZ, healthRatio: 0.4f, shieldOrArmorRatio: 0.8f),
                ReadOnlySpan<EinheriContact>.Empty);
            PolicySenseCache sense = PolicySenseCache.Build(in obs);
            var ctx = new PolicyEvalContext(in obs, in sense, PolicyContactSlot.Missing, ReadOnlySpan<float>.Empty, 0UL);

            // 1. Standalone break_when supports Pythonic and/or/not/True/False
            PolicyExpressionCompiler.TryCompileStandalone(
                "self.health < 0.5 and (not False or self.shield > 0.9) and True",
                out CompiledExpression pyBool,
                out PolicyCompileError err).Should().BeTrue(err.ToString());
            PolicyExpressionVm.EvaluateBool(in pyBool, in ctx).Should().BeTrue();

            // 2. Precedence: 'not a < b' MUST parse as '!(a < b)', NOT '(!a) < b'.
            // With self.health = 0.4:
            //   !(0.4 < 0.5)  => !true => false (0)
            //   (!0.4) < 0.5  => 0 < 0.5 => true (1)
            PolicyExpressionCompiler.TryCompileStandalone(
                "not self.health < 0.5",
                out CompiledExpression notLt,
                out err).Should().BeTrue(err.ToString());
            PolicyExpressionVm.EvaluateBool(in notLt, in ctx).Should().BeFalse();

            PolicyExpressionCompiler.TryCompileStandalone(
                "not self.health > 0.5",
                out CompiledExpression notGt,
                out err).Should().BeTrue(err.ToString());
            PolicyExpressionVm.EvaluateBool(in notGt, in ctx).Should().BeTrue();

            // C-style '!' stays unary (binds tighter than '<'): (!0.4) < 0.5 => 0 < 0.5 => true
            PolicyExpressionCompiler.TryCompileStandalone(
                "!self.health < 0.5",
                out CompiledExpression bangLt,
                out err).Should().BeTrue(err.ToString());
            PolicyExpressionVm.EvaluateBool(in bangLt, in ctx).Should().BeTrue();

            // 3. Pythonic conditional 'a if cond else b' compiles byte-for-byte identically to 'cond ? a : b'
            PolicyExpressionCompiler.TryCompileStandalone(
                "10 if self.health > 0.5 else 20 if self.shield > 0.5 else 30",
                out CompiledExpression pyTernary,
                out err).Should().BeTrue(err.ToString());
            PolicyExpressionCompiler.TryCompileStandalone(
                "self.health > 0.5 ? 10 : (self.shield > 0.5 ? 20 : 30)",
                out CompiledExpression cTernary,
                out err).Should().BeTrue(err.ToString());

            pyTernary.Ops.Should().Equal(cTernary.Ops);
            pyTernary.MaxStackUsed.Should().Be(cTernary.MaxStackUsed);
            PolicyExpressionVm.Evaluate(in pyTernary, in ctx).Should().Be(20f);

            // Reordered complex 'a' expression recalculates MaxStackUsed accurately
            PolicyExpressionCompiler.TryCompileStandalone(
                "clamp(self.health + self.shield, 0, 1) if self.health < 0.5 else 0",
                out CompiledExpression pyComplexTernary,
                out err).Should().BeTrue(err.ToString());
            PolicyExpressionCompiler.TryCompileStandalone(
                "self.health < 0.5 ? clamp(self.health + self.shield, 0, 1) : 0",
                out CompiledExpression cComplexTernary,
                out err).Should().BeTrue(err.ToString());

            pyComplexTernary.Ops.Should().Equal(cComplexTernary.Ops);
            pyComplexTernary.MaxStackUsed.Should().Be(cComplexTernary.MaxStackUsed);
            PolicyExpressionVm.Evaluate(in pyComplexTernary, in ctx).Should().Be(1f);

            // 4. Pythonic keywords are reserved and cannot be used as variable names
            foreach (string reserved in new[] { "and", "or", "not", "if", "else", "True", "False" })
            {
                var badSpec = new EinherjarPolicySpec
                {
                    Vars = new[] { new PolicyVarSpec { Name = reserved, Expr = "1" } },
                    Branches = new[] { new PolicyBranchSpec { Name = "b", Action = PolicyActionSpec.Hold() } }
                };
                EinherjarPolicyCompiler.TryCompile(badSpec, out _, out _).Should().BeFalse($"'{reserved}' must be reserved");
            }
        }

        [Test]
        public void EinherjarPolicyBrain_FixesOneTickActiveTime_AndTracksWindowTelemetryAndBranchSwitches()
        {
            const string src = """
                rule low_hp(when=self.health < 0.5):
                    retreat_and_repair(position=(0, 0, 0))
                rule healthy:
                    hold()
                """;
            PythonicPolicyParser.TryCompile(src, out CompiledPolicy policy, out PolicyCompileError err)
                .Should().BeTrue(err.ToString());

            var brain = new EinherjarPolicyBrain(policy);
            brain.Reset(matchSeed: 7, actorId: 1u, teamId: 1u);

            const float dt = 0.25f;
            var path = new List<string>();
            var vars = new Dictionary<string, float>();
            var branches = new List<PolicyBranchTelemetry>();

            // Tick 1: healthy activates for 1 tick -> ActiveTimeSec MUST equal dt (not 0.0)
            var obs1 = new EinheriObservation(
                new EinheriTickContext(1u, dt, 0.25f, 1u, 1u, 7),
                new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitZ, healthRatio: 1.0f),
                ReadOnlySpan<EinheriContact>.Empty);
            brain.Decide(in obs1);

            brain.TicksEvaluated.Should().Be(1u);
            brain.WindowTicksEvaluated.Should().Be(1u);
            brain.BranchSwitches.Should().Be(0u);
            brain.WindowBranchSwitches.Should().Be(0u);
            brain.CopyTelemetry(path, vars, branches);
            branches[1].Name.Should().Be("healthy");
            branches[1].Activations.Should().Be(1u);
            branches[1].WindowActivations.Should().Be(1u);
            branches[1].ActiveTimeSec.Should().BeApproximately(dt, 1e-5f);
            branches[1].WindowActiveTimeSec.Should().BeApproximately(dt, 1e-5f);

            // Tick 2: switch to low_hp -> exiting branch 'healthy' must NOT gain extra dt; 'low_hp' gains dt
            var obs2 = new EinheriObservation(
                new EinheriTickContext(2u, dt, 0.50f, 1u, 1u, 7),
                new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitZ, healthRatio: 0.2f),
                ReadOnlySpan<EinheriContact>.Empty);
            brain.Decide(in obs2);

            brain.TicksEvaluated.Should().Be(2u);
            brain.WindowTicksEvaluated.Should().Be(2u);
            brain.BranchSwitches.Should().Be(1u);
            brain.WindowBranchSwitches.Should().Be(1u);
            brain.CopyTelemetry(path, vars, branches);
            branches[0].Name.Should().Be("low_hp");
            branches[0].ActiveTimeSec.Should().BeApproximately(dt, 1e-5f);
            branches[0].WindowActiveTimeSec.Should().BeApproximately(dt, 1e-5f);
            branches[1].ActiveTimeSec.Should().BeApproximately(dt, 1e-5f);

            // BeginWindowTelemetry resets window counters without touching cumulative totals
            brain.BeginWindowTelemetry();
            brain.WindowTicksEvaluated.Should().Be(0u);
            brain.WindowBranchSwitches.Should().Be(0u);
            brain.TicksEvaluated.Should().Be(2u);
            brain.BranchSwitches.Should().Be(1u);
            brain.CopyTelemetry(path, vars, branches);
            branches[0].WindowActivations.Should().Be(0u);
            branches[0].WindowActiveTimeSec.Should().Be(0f);
            branches[0].Activations.Should().Be(1u);
            branches[0].ActiveTimeSec.Should().BeApproximately(dt, 1e-5f);

            // Tick 3: stay in low_hp for 1 tick in new window
            var obs3 = new EinheriObservation(
                new EinheriTickContext(3u, dt, 0.75f, 1u, 1u, 7),
                new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitZ, healthRatio: 0.2f),
                ReadOnlySpan<EinheriContact>.Empty);
            brain.Decide(in obs3);

            brain.WindowTicksEvaluated.Should().Be(1u);
            brain.TicksEvaluated.Should().Be(3u);
            brain.WindowBranchSwitches.Should().Be(0u);
            brain.CopyTelemetry(path, vars, branches);
            branches[0].WindowActiveTimeSec.Should().BeApproximately(dt, 1e-5f);
            branches[0].ActiveTimeSec.Should().BeApproximately(2f * dt, 1e-5f);
        }

        [Test]
        public void PolicySchema_AndSmartObjectOntologyDescribe_AreLockstepWithCompiler()
        {
            PolicySchemaDescriptor schema = PolicySchema.Describe();
            schema.Sensors.Should().NotBeEmpty();
            schema.Functions.Should().NotBeEmpty();
            schema.IntentKinds.Should().Contain("move_to").And.Contain("engage_target");
            schema.LootFilters.Should().Contain("weapon").And.Contain("repair");

            // Every sensor in PolicySchema compiles cleanly in PolicyExpressionCompiler
            foreach (PolicySensorDescriptor s in schema.Sensors)
            {
                if (s.PolicyOnly)
                {
                    var spec = new EinherjarPolicySpec
                    {
                        Branches = new[]
                        {
                            new PolicyBranchSpec { Name = "b", When = s.Name, Action = PolicyActionSpec.Hold() }
                        }
                    };
                    EinherjarPolicyCompiler.TryCompile(spec, out _, out PolicyCompileError pErr)
                        .Should().BeTrue($"policy-only sensor '{s.Name}' failed: {pErr}");
                }
                else
                {
                    PolicyExpressionCompiler.TryCompileStandalone(s.Name, out _, out PolicyCompileError sErr)
                        .Should().BeTrue($"standalone sensor '{s.Name}' failed: {sErr}");
                }
            }

            // Every function in PolicySchema compiles cleanly with its declared arity
            foreach (PolicyFunctionDescriptor fn in schema.Functions)
            {
                string args = string.Join(", ", System.Linq.Enumerable.Repeat("0", fn.Arity));
                string expr = $"{fn.Name}({args})";
                PolicyExpressionCompiler.TryCompileStandalone(expr, out _, out PolicyCompileError fErr)
                    .Should().BeTrue($"function '{expr}' failed: {fErr}");
            }

            // SmartObjectOntology.Describe emits wire names, state vars/values, and affordances/capabilities
            var builder = new SmartObjectOntologyBuilder();
            SmartObjectArchetype<GateVerb> gateArch = builder.DefineArchetype<GateVerb>(interactionRange: 3.5f);
            StateVar<GateState> gate = gateArch.AddStateVar<GateState>();
            StateVar<LockState> lockVar = gateArch.AddStateVar<LockState>();
            gateArch.AddAffordance(
                GateVerb.UnlockGate,
                when: lockVar.Is(LockState.Locked),
                then: lockVar.Set(LockState.Unlocked),
                requiredCapabilities: EinheriCapabilities.InteractObjective);
            gateArch.AddAffordance(
                GateVerb.OpenGate,
                when: gate.Is(GateState.Closed),
                then: gate.Set(GateState.Open),
                requiredCapabilities: EinheriCapabilities.Move | EinheriCapabilities.InteractObjective);
            SmartObjectOntology ontology = builder.Build();

            var archetypes = new List<SmartObjectArchetypeSchema>();
            ontology.Describe(archetypes);
            archetypes.Should().HaveCount(1);
            archetypes[0].Name.Should().Be("GateVerb");
            archetypes[0].InteractionRange.Should().BeApproximately(3.5f, 1e-5f);
            archetypes[0].StateVars.Should().HaveCount(2);
            archetypes[0].StateVars[0].Name.Should().Be("gate_state");
            archetypes[0].StateVars[0].Values.Should().ContainInOrder("closed", "open");
            archetypes[0].Affordances.Should().HaveCount(2);
            archetypes[0].Affordances[0].Name.Should().Be("unlock_gate");
            archetypes[0].Affordances[0].RequiredCapabilities.Should().Be(EinheriCapabilities.InteractObjective);
            archetypes[0].Affordances[1].Name.Should().Be("open_gate");
            archetypes[0].Affordances[1].RequiredCapabilities.Should().Be(EinheriCapabilities.Move | EinheriCapabilities.InteractObjective);
        }
    }
}
