using System;
using System.Collections.Generic;
using System.Numerics;
using FluentAssertions;
using GameCult.Einherjar.Policy;
using NUnit.Framework;

namespace GameCult.Einherjar.Tests
{
    [TestFixture]
    public sealed class PythonicPolicyTests
    {
        private enum DockState { Undocked, Docked }
        private enum DockVerb { TradeDock }

        private static SmartObjectOntology CreateTestOntology(out AffordanceHandle<DockVerb> dockHandle)
        {
            var builder = new SmartObjectOntologyBuilder();
            SmartObjectArchetype<DockVerb> arch = builder.DefineArchetype<DockVerb>(interactionRange: 12f);
            StateVar<DockState> dockVar = arch.AddStateVar<DockState>();
            dockHandle = arch.AddAffordance(
                DockVerb.TradeDock,
                when: dockVar.Is(DockState.Undocked),
                then: dockVar.Set(DockState.Docked));
            return builder.Build();
        }

        private static void AssertCompiledPoliciesByteIdentical(CompiledPolicy actual, CompiledPolicy expected)
        {
            actual.Name.Should().Be(expected.Name);
            actual.InterruptOnInitialTick.Should().Be(expected.InterruptOnInitialTick);
            actual.RootBranchIndices.Should().Equal(expected.RootBranchIndices);
            actual.PinnedHandles.Should().Equal(expected.PinnedHandles);

            actual.Vars.Length.Should().Be(expected.Vars.Length);
            for (int i = 0; i < expected.Vars.Length; i++)
            {
                actual.Vars[i].Name.Should().Be(expected.Vars[i].Name);
                AssertExpressionsByteIdentical(actual.Vars[i].Expr, expected.Vars[i].Expr, $"var[{i}]");
            }

            actual.Branches.Length.Should().Be(expected.Branches.Length);
            for (int i = 0; i < expected.Branches.Length; i++)
            {
                CompiledPolicyBranch a = actual.Branches[i];
                CompiledPolicyBranch e = expected.Branches[i];
                a.Index.Should().Be(e.Index);
                a.Name.Should().Be(e.Name);
                a.HasWhen.Should().Be(e.HasWhen);
                if (e.HasWhen)
                {
                    AssertExpressionsByteIdentical(a.WhenExpr, e.WhenExpr, $"branch[{a.Name}].when");
                }
                a.HasHysteresis.Should().Be(e.HasHysteresis);
                if (e.HasHysteresis)
                {
                    a.Hysteresis.Enter.Should().Be(e.Hysteresis.Enter);
                    a.Hysteresis.Exit.Should().Be(e.Hysteresis.Exit);
                    a.Hysteresis.IsRising.Should().Be(e.Hysteresis.IsRising);
                    AssertExpressionsByteIdentical(a.Hysteresis.Expr, e.Hysteresis.Expr, $"branch[{a.Name}].hysteresis");
                }
                a.MinDwellSec.Should().Be(e.MinDwellSec);
                a.CooldownSec.Should().Be(e.CooldownSec);
                a.Interrupt.Should().Be(e.Interrupt);
                a.IsLeaf.Should().Be(e.IsLeaf);
                a.ChildIndices.Should().Equal(e.ChildIndices);
                if (e.IsLeaf)
                {
                    a.Action.Kind.Should().Be(e.Action.Kind);
                    a.Action.Target.Should().Be(e.Action.Target);
                    a.Action.Position.Should().Be(e.Action.Position);
                    a.Action.HasPosition.Should().Be(e.Action.HasPosition);
                    a.Action.SecondaryPosition.Should().Be(e.Action.SecondaryPosition);
                    a.Action.HasSecondaryPosition.Should().Be(e.Action.HasSecondaryPosition);
                    a.Action.DesiredRange.Should().Be(e.Action.DesiredRange);
                    a.Action.RangeRatio.Should().Be(e.Action.RangeRatio);
                    a.Action.SpeedScale.Should().Be(e.Action.SpeedScale);
                    a.Action.SideSign.Should().Be(e.Action.SideSign);
                    a.Action.FirePolicy.Should().Be(e.Action.FirePolicy);
                    a.Action.LootFilter.Should().Be(e.Action.LootFilter);
                    a.Action.Affordance.Should().Be(e.Action.Affordance);
                    a.Action.RawInput.Should().Be(e.Action.RawInput);
                    a.Action.ReasonCode.Should().Be(e.Action.ReasonCode);
                }
            }
        }

        private static void AssertExpressionsByteIdentical(in CompiledExpression actual, in CompiledExpression expected, string scope)
        {
            actual.MaxStackUsed.Should().Be(expected.MaxStackUsed, scope);
            actual.UsesPinnedTarget.Should().Be(expected.UsesPinnedTarget, scope);
            actual.Ops.Length.Should().Be(expected.Ops.Length, scope);
            for (int i = 0; i < expected.Ops.Length; i++)
            {
                actual.Ops[i].Op.Should().Be(expected.Ops[i].Op, $"{scope}.op[{i}]");
                actual.Ops[i].ArgA.Should().Be(expected.Ops[i].ArgA, $"{scope}.op[{i}]");
                actual.Ops[i].ArgB.Should().Be(expected.Ops[i].ArgB, $"{scope}.op[{i}]");
                actual.Ops[i].FloatArg.Should().Be(expected.Ops[i].FloatArg, $"{scope}.op[{i}]");
            }
        }

        [Test]
        public void FullFeatureParity_AndBytecodeEquivalence_AgainstHandBuiltSpec()
        {
            SmartObjectOntology ontology = CreateTestOntology(out AffordanceHandle<DockVerb> dockHandle);
            AffordanceHandle expectedAff = (AffordanceHandle)dockHandle;
            ulong packedAff = ((ulong)expectedAff.OntologyId << 32)
                | ((ulong)expectedAff.ArchetypeId << 16)
                | expectedAff.AffordanceIndex;

            const string pythonic = """
                policy "parity_suite":
                    interrupt_on_initial_tick = True

                    # Out-of-order dependency chain to verify topological sort parity
                    danger = low_hp or (heat_high and hostiles_within(30) >= 2)
                    low_hp = self.health < 0.35
                    heat_high = self.heat > 0.75

                    rule retreat(when=danger, hysteresis=(self.health, enter=0.35, exit=0.70), min_dwell=1.25, cooldown_s=2.5, interrupt=True):
                        retreat_and_repair(safe_position=(-50, 0, -25), speed_scale=0.9, fire_policy=opportunistic, reason_code=101)

                    rule boss_focus(when=pinned_target.exists and not pinned_target.health < 0.1, hysteresis(pinned_target.dist, 45.0, 60.0), pinned=9001, cooldown=0.5):
                        orbit_or_flank(target=pinned_target, desired_range=22.5, range_ratio=0.8, fire_policy=burst, speed_scale=0.85, side_sign=-1.0, secondary_position=(1, 2, 3), reason_code=102)

                    rule all_actions:
                        rule do_engage(when=best_hostile.exists):
                            engage_target(best_hostile, 18.0, fire_when_aligned, 0.95, 1.0, 103)
                        rule do_struct(when=nearest_structure.exists):
                            attack_structure(nearest_structure, 25.0, fire_at_will, 0.7, 104)
                        rule do_loot(when=nearest_loot.exists):
                            loot_nearest(weapon|ammo_or_energy, nearest_loot, (10, 0, 10), 0.8, opportunistic, 105)
                        rule do_dock_by_name(when=nearest_objective.exists):
                            interact_objective(nearest_objective, affordance="trade_dock", desired_range=8.0, speed_scale=0.6, fire_policy=hold_fire, fallback_position=(5, 1, 5), reason_code=106)
                        rule do_dock_by_handle(when=false):
                            interact_objective(handle(777), affordance=0, reason_code=107)
                        rule do_move(when=false):
                            move_to((100, 2, -40), 0.75, hold_fire, nearest_ally, 108)
                        rule do_raw(when=false):
                            raw_override(move_axis=(0.1, 0.2, 0.9), aim_direction=(0, 0, 1), primary_fire=0.8, secondary_fire=0.4, action_mask=6, has_aim_direction=True, reason_code=109)
                        rule do_hold:
                            hold(look_at=(0, 0, 50), fire_policy=hold_fire, reason_code=110)
                """;

            PythonicPolicyParser.TryCompile(pythonic, out CompiledPolicy pyCompiled, out PolicyCompileError pyErr, ontology)
                .Should().BeTrue(pyErr.ToString());

            // Also verify packed ulong affordance handle parses identically
            string packedAffSource = $"""
                rule dock_u(when=nearest_objective.exists):
                    interact_objective(nearest_objective, affordance={packedAff})
                """;
            PythonicPolicyParser.TryParse(packedAffSource, out EinherjarPolicySpec packedSpec, out PolicyCompileError packedErr)
                .Should().BeTrue(packedErr.ToString());
            packedSpec.Branches[0].Action!.Affordance.Should().Be(expectedAff);

            // Hand-built equivalent EinherjarPolicySpec
            var handSpec = new EinherjarPolicySpec
            {
                Name = "parity_suite",
                InterruptOnInitialTick = true,
                Vars = new[]
                {
                    new PolicyVarSpec { Name = "danger", Expr = "low_hp || (heat_high && hostiles_within(30) >= 2)" },
                    new PolicyVarSpec { Name = "low_hp", Expr = "self.health < 0.35" },
                    new PolicyVarSpec { Name = "heat_high", Expr = "self.heat > 0.75" }
                },
                Branches = new[]
                {
                    new PolicyBranchSpec
                    {
                        Name = "retreat",
                        When = "danger",
                        Hysteresis = new PolicyHysteresisSpec { Expr = "self.health", Enter = 0.35f, Exit = 0.70f },
                        MinDwellSec = 1.25f,
                        CooldownSec = 2.5f,
                        Interrupt = true,
                        Action = PolicyActionSpec.RetreatAndRepair(
                            safePosition: new Vector3(-50f, 0f, -25f),
                            speedScale: 0.9f,
                            firePolicy: EinheriFirePolicy.Opportunistic,
                            reasonCode: 101u)
                    },
                    new PolicyBranchSpec
                    {
                        Name = "boss_focus",
                        When = "pinned_target.exists && !(pinned_target.health < 0.1)",
                        Hysteresis = new PolicyHysteresisSpec { Expr = "pinned_target.dist", Enter = 45.0f, Exit = 60.0f },
                        PinnedHandle = 9001UL,
                        CooldownSec = 0.5f,
                        Action = new PolicyActionSpec
                        {
                            Kind = TacticalIntentKind.OrbitOrFlank,
                            Target = PolicyTargetBinding.PinnedTarget,
                            DesiredRange = 22.5f,
                            RangeRatio = 0.8f,
                            FirePolicy = EinheriFirePolicy.Burst,
                            SpeedScale = 0.85f,
                            SideSign = -1.0f,
                            SecondaryPosition = new Vector3(1f, 2f, 3f),
                            HasSecondaryPosition = true,
                            ReasonCode = 102u
                        }
                    },
                    new PolicyBranchSpec
                    {
                        Name = "all_actions",
                        Branches = new[]
                        {
                            new PolicyBranchSpec
                            {
                                Name = "do_engage",
                                When = "best_hostile.exists",
                                Action = PolicyActionSpec.EngageTarget(PolicyTargetBinding.BestHostile, 18.0f, EinheriFirePolicy.FireWhenAligned, 0.95f, 1.0f, 103u)
                            },
                            new PolicyBranchSpec
                            {
                                Name = "do_struct",
                                When = "nearest_structure.exists",
                                Action = PolicyActionSpec.AttackStructure(PolicyTargetBinding.NearestStructure, 25.0f, EinheriFirePolicy.FireAtWill, 0.7f, 104u)
                            },
                            new PolicyBranchSpec
                            {
                                Name = "do_loot",
                                When = "nearest_loot.exists",
                                Action = PolicyActionSpec.LootNearest(EinheriLootFilter.Weapon | EinheriLootFilter.AmmoOrEnergy, PolicyTargetBinding.NearestLoot, new Vector3(10f, 0f, 10f), 0.8f, EinheriFirePolicy.Opportunistic, 105u)
                            },
                            new PolicyBranchSpec
                            {
                                Name = "do_dock_by_name",
                                When = "nearest_objective.exists",
                                Action = PolicyActionSpec.InteractObjective(PolicyTargetBinding.NearestObjective, expectedAff, 8.0f, 0.6f, EinheriFirePolicy.HoldFire, new Vector3(5f, 1f, 5f), 106u)
                            },
                            new PolicyBranchSpec
                            {
                                Name = "do_dock_by_handle",
                                When = "false",
                                Action = PolicyActionSpec.InteractObjective(PolicyTargetBinding.Handle(777UL), default, reasonCode: 107u)
                            },
                            new PolicyBranchSpec
                            {
                                Name = "do_move",
                                When = "false",
                                Action = PolicyActionSpec.MoveTo(new Vector3(100f, 2f, -40f), 0.75f, EinheriFirePolicy.HoldFire, PolicyTargetBinding.NearestAlly, 108u)
                            },
                            new PolicyBranchSpec
                            {
                                Name = "do_raw",
                                When = "false",
                                Action = PolicyActionSpec.RawOverride(new EinheriRawInput(new Vector3(0.1f, 0.2f, 0.9f), new Vector3(0f, 0f, 1f), 0.8f, 0.4f, 6u, true), 109u)
                            },
                            new PolicyBranchSpec
                            {
                                Name = "do_hold",
                                Action = PolicyActionSpec.Hold(new Vector3(0f, 0f, 50f), EinheriFirePolicy.HoldFire, 110u)
                            }
                        }
                    }
                }
            };

            EinherjarPolicyCompiler.TryCompile(handSpec, out CompiledPolicy handCompiled, out PolicyCompileError handErr)
                .Should().BeTrue(handErr.ToString());

            AssertCompiledPoliciesByteIdentical(pyCompiled, handCompiled);
        }

        [Test]
        public void IfElifElseSugar_GeneratesDeterministicNames_AndMatchesExplicitBranches()
        {
            const string src = """
                if self.health < 0.3:
                  retreat_and_repair(reason_code=1)
                elif nearest_hostile.exists:
                  if nearest_hostile.dist < 20:
                    orbit_or_flank(nearest_hostile, 15.0, reason_code=2)
                  else:
                    engage_target(nearest_hostile, reason_code=3)
                else:
                  hold(reason_code=4)
                """;

            PythonicPolicyParser.TryParse(src, out EinherjarPolicySpec spec1, out PolicyCompileError err1).Should().BeTrue(err1.ToString());
            PythonicPolicyParser.TryParse(src, out EinherjarPolicySpec spec2, out PolicyCompileError err2).Should().BeTrue(err2.ToString());

            spec1.Branches.Should().HaveCount(3);
            spec1.Branches[0].Name.Should().Be(spec2.Branches[0].Name);
            spec1.Branches[1].Name.Should().Be(spec2.Branches[1].Name);
            spec1.Branches[2].Name.Should().Be(spec2.Branches[2].Name);
            spec1.Branches[2].When.Should().BeNull();
            spec1.Branches[1].Branches.Should().HaveCount(2);
            spec1.Branches[1].Branches![0].Name.Should().Be(spec2.Branches[1].Branches![0].Name);

            PythonicPolicyParser.TryCompile(src, out CompiledPolicy compiled, out PolicyCompileError cErr).Should().BeTrue(cErr.ToString());
            var brain = new EinherjarPolicyBrain(compiled);
            brain.Reset(1, 1, 1);

            var closeHostile = new EinheriContact(10UL, EinheriContactKind.HostileCombatant, EinheriContactFlags.Visible | EinheriContactFlags.CanEngage, new Vector3(10f, 0f, 0f));
            var farHostile = new EinheriContact(11UL, EinheriContactKind.HostileCombatant, EinheriContactFlags.Visible | EinheriContactFlags.CanEngage, new Vector3(50f, 0f, 0f));

            brain.Decide(new EinheriObservation(new EinheriTickContext(1, 0.1f, 0.1f, 1, 1, 1), new EinheriSelfState(Vector3.Zero, healthRatio: 0.2f), ReadOnlySpan<EinheriContact>.Empty)).ReasonCode.Should().Be(1u);
            brain.Decide(new EinheriObservation(new EinheriTickContext(2, 0.1f, 0.2f, 1, 1, 1), new EinheriSelfState(Vector3.Zero, healthRatio: 0.9f), new[] { closeHostile })).ReasonCode.Should().Be(2u);
            brain.Decide(new EinheriObservation(new EinheriTickContext(3, 0.1f, 0.3f, 1, 1, 1), new EinheriSelfState(Vector3.Zero, healthRatio: 0.9f), new[] { farHostile })).ReasonCode.Should().Be(3u);
            brain.Decide(new EinheriObservation(new EinheriTickContext(4, 0.1f, 0.4f, 1, 1, 1), new EinheriSelfState(Vector3.Zero, healthRatio: 0.9f), ReadOnlySpan<EinheriContact>.Empty)).ReasonCode.Should().Be(4u);
        }

        [Test]
        public void TokenAwareLowering_PreservesStringsContainingKeywords_AndHandlesTernaryAndExistingOperators()
        {
            const string branchName = "true and false if not or";
            const string otherBranch = "other and or";
            string src = $"""
                k = 10 if self.health > 0.5 else (20 if self.shield > 0.2 else 30)
                rule '{branchName}'(when=True and (not False || !false) && (k > 5 ? True : False)):
                    hold(reason_code=7)
                rule "{otherBranch}"(when=false):
                    hold(reason_code=8)
                rule check_str(when=in_branch('{branchName}') and not in_branch("{otherBranch}")):
                    move_to((1, 0, 2))
                """;

            PythonicPolicyParser.TryParse(src, out EinherjarPolicySpec spec, out PolicyCompileError parseErr)
                .Should().BeTrue(parseErr.ToString());

            // String literal inside in_branch(...) MUST NOT be altered by keyword lowering
            spec.Branches[2].When.Should().Contain($"in_branch('{branchName}')");
            spec.Branches[2].When.Should().Contain($"in_branch(\"{otherBranch}\")");

            PythonicPolicyParser.TryCompile(src, out CompiledPolicy compiled, out PolicyCompileError compErr)
                .Should().BeTrue(compErr.ToString());

            // Byte-for-byte comparison with C-style PolicyExpression equivalent
            var handSpec = new EinherjarPolicySpec
            {
                Vars = new[]
                {
                    new PolicyVarSpec { Name = "k", Expr = "self.health > 0.5 ? 10 : (self.shield > 0.2 ? 20 : 30)" }
                },
                Branches = new[]
                {
                    new PolicyBranchSpec
                    {
                        Name = branchName,
                        When = "true && (!false || !false) && (k > 5 ? true : false)",
                        Action = PolicyActionSpec.Hold(reasonCode: 7u)
                    },
                    new PolicyBranchSpec
                    {
                        Name = otherBranch,
                        When = "false",
                        Action = PolicyActionSpec.Hold(reasonCode: 8u)
                    },
                    new PolicyBranchSpec
                    {
                        Name = "check_str",
                        When = $"in_branch('{branchName}') && !in_branch(\"{otherBranch}\")",
                        Action = PolicyActionSpec.MoveTo(new Vector3(1f, 0f, 2f))
                    }
                }
            };
            EinherjarPolicyCompiler.TryCompile(handSpec, out CompiledPolicy handCompiled, out _).Should().BeTrue();
            AssertCompiledPoliciesByteIdentical(compiled, handCompiled);
        }

        [Test]
        public void ParseDiagnostics_ReportLineAndColumn_ForInvalidConstructs()
        {
            // 1. Tabs rejected with exact line:col
            string tabs = "rule a:\n\thold()\n";
            PythonicPolicyParser.TryCompile(tabs, out _, out PolicyCompileError tabErr).Should().BeFalse();
            tabErr.Line.Should().Be(2);
            tabErr.Column.Should().Be(1);
            tabErr.ToString().Should().Contain("@2:1]");

            // 2. Bad indent (3 spaces)
            string badIndent = "rule a:\n   hold()\n";
            PythonicPolicyParser.TryCompile(badIndent, out _, out PolicyCompileError indentErr).Should().BeFalse();
            indentErr.Line.Should().Be(2);

            // 3. Inconsistent indent (2 then 4)
            string mixedIndent = "rule a:\n  rule b:\n      hold()\n";
            PythonicPolicyParser.TryCompile(mixedIndent, out _, out PolicyCompileError mixIndentErr).Should().BeFalse();
            mixIndentErr.Line.Should().Be(3);

            // 4. Missing colon
            string missingColon = "rule a\n  hold()\n";
            PythonicPolicyParser.TryCompile(missingColon, out _, out PolicyCompileError colonErr).Should().BeFalse();
            colonErr.Line.Should().Be(1);
            colonErr.ToString().Should().Contain("@1:");

            // 5. Unknown action
            string unknownAction = "rule a:\n  fly_to_moon()\n";
            PythonicPolicyParser.TryCompile(unknownAction, out _, out PolicyCompileError actErr).Should().BeFalse();
            actErr.Line.Should().Be(2);
            actErr.Message.Should().Contain("fly_to_moon");

            // 6. Unknown keyword in rule args
            string unknownKw = "rule a(bogus=1):\n  hold()\n";
            PythonicPolicyParser.TryCompile(unknownKw, out _, out PolicyCompileError kwErr).Should().BeFalse();
            kwErr.Line.Should().Be(1);
            kwErr.Message.Should().Contain("bogus");

            // 7. Duplicate rule name
            string dupRule = "rule same:\n  hold()\nrule same:\n  hold()\n";
            PythonicPolicyParser.TryCompile(dupRule, out _, out PolicyCompileError dupErr).Should().BeFalse();
            dupErr.Line.Should().Be(3);
            dupErr.Message.Should().Contain("Duplicate");

            // 8. policy + if mix (top-level 'if' outside 'policy' block, and action + 'if' inside same branch)
            string policyIfOutside = "policy \"p\":\n  rule a:\n    hold()\nif self.health < 0.5:\n  hold()\n";
            PythonicPolicyParser.TryCompile(policyIfOutside, out _, out PolicyCompileError mix1Err).Should().BeFalse();
            mix1Err.Line.Should().Be(4);

            string actionAndIf = "rule a:\n  hold()\n  if self.health < 0.5:\n    hold()\n";
            PythonicPolicyParser.TryCompile(actionAndIf, out _, out PolicyCompileError mix2Err).Should().BeFalse();
            mix2Err.Line.Should().Be(3);

            // 9. Invalid affordance
            SmartObjectOntology ontology = CreateTestOntology(out _);
            string badAff = "rule a:\n  interact_objective(nearest_objective, affordance=\"nonexistent\")\n";
            PythonicPolicyParser.TryCompile(badAff, out _, out PolicyCompileError affErr, ontology).Should().BeFalse();
            affErr.Line.Should().Be(2);
            affErr.Message.Should().Contain("nonexistent");

            // 10. PolicyCompileError.ToString preserves [scope@offset] when Line == 0
            var legacyErr = new PolicyCompileError("boom", "branch[x].when", 4);
            legacyErr.ToString().Should().Be("[branch[x].when@4] boom");
            var lineErr = new PolicyCompileError("boom", "branch[x].when", 4, 3, 12);
            lineErr.ToString().Should().Be("[branch[x].when@3:12] boom");
        }

        [Test]
        public void LineColAccuracy_AcrossMultilineContinuations_LoweringShifts_AndQuotedRuleTrim()
        {
            // 1. Multiline continued expression: post-lowering compiler error on line 3 reports line 3 & exact column
            const string multilineCompileErr =
                "rule a(\n" +
                "    when=self.health > 0 and\n" +
                "    bad_symbol > 0):\n" +
                "  hold()\n";
            PythonicPolicyParser.TryCompile(multilineCompileErr, out _, out PolicyCompileError mlErr).Should().BeFalse();
            mlErr.Line.Should().Be(3);
            mlErr.Column.Should().Be(5);

            // 2. Multiline continued expression: lexer error '@' on line 3 reports line 3 & exact column
            const string multilineLexErr =
                "rule a(\n" +
                "    when=self.health > 0 and\n" +
                "    @ > 0):\n" +
                "  hold()\n";
            PythonicPolicyParser.TryCompile(multilineLexErr, out _, out PolicyCompileError mlLexErr).Should().BeFalse();
            mlLexErr.Line.Should().Be(3);
            mlLexErr.Column.Should().Be(5);

            // 3. Token lowering length change ('and not' -> '&& !') preserves original column of bad_symbol
            const string loweredColSrc = "rule a(when=self.health > 0 and not bad_symbol):\n  hold()\n";
            int expectedCol = loweredColSrc.IndexOf("bad_symbol", StringComparison.Ordinal) + 1; // 1-based column = 37
            PythonicPolicyParser.TryCompile(loweredColSrc, out _, out PolicyCompileError lcErr).Should().BeFalse();
            lcErr.Line.Should().Be(1);
            lcErr.Column.Should().Be(expectedCol);

            // 4. Quoted rule name with trailing space trims cleanly and catches duplicate on line 3
            const string quotedDupSrc = "rule \"dup\":\n  hold()\nrule \"dup \":\n  hold()\n";
            PythonicPolicyParser.TryCompile(quotedDupSrc, out _, out PolicyCompileError qdErr).Should().BeFalse();
            qdErr.Line.Should().Be(3);
            qdErr.Message.Should().Contain("Duplicate");
        }

        [Test]
        public void RejectsUndefinedNumericEnums_AndConflictingRawOverrideArgs_AndClampsMoveAxis()
        {
            PythonicPolicyParser.TryCompile("rule a:\n  hold(fire_policy=200)\n", out _, out PolicyCompileError fpErr)
                .Should().BeFalse();
            fpErr.Line.Should().Be(2);

            PythonicPolicyParser.TryCompile("rule a:\n  loot_nearest(loot_filter=200)\n", out _, out PolicyCompileError lfErr)
                .Should().BeFalse();
            lfErr.Line.Should().Be(2);

            // Valid flags combination still accepted (pipe and comma, snake_case and PascalCase)
            PythonicPolicyParser.TryCompile("rule a:\n  loot_nearest(loot_filter=weapon|repair)\n", out _, out PolicyCompileError okFlags)
                .Should().BeTrue(okFlags.ToString());
            PythonicPolicyParser.TryParse("rule a:\n  loot_nearest(loot_filter=\"Weapon, AmmoOrEnergy\")\n", out EinherjarPolicySpec pascalCommaSpec, out PolicyCompileError okPascalComma)
                .Should().BeTrue(okPascalComma.ToString());
            pascalCommaSpec.Branches[0].Action!.LootFilter.Should().Be(EinheriLootFilter.Weapon | EinheriLootFilter.AmmoOrEnergy);

            PythonicPolicyParser.TryParse("rule a:\n  loot_nearest(loot_filter=\"weapon, ammo_or_energy\")\n", out EinherjarPolicySpec snakeCommaSpec, out PolicyCompileError okSnakeComma)
                .Should().BeTrue(okSnakeComma.ToString());
            snakeCommaSpec.Branches[0].Action!.LootFilter.Should().Be(EinheriLootFilter.Weapon | EinheriLootFilter.AmmoOrEnergy);

            // Non-flags enum rejects comma-separated values; flags enum rejects mixed or numeric combined literals
            PythonicPolicyParser.TryCompile("rule a:\n  hold(fire_policy=\"HoldFire, Burst\")\n", out _, out PolicyCompileError fpCommaErr)
                .Should().BeFalse();
            fpCommaErr.Line.Should().Be(2);

            PythonicPolicyParser.TryCompile("rule a:\n  loot_nearest(loot_filter=\"Weapon, 200\")\n", out _, out PolicyCompileError lfMixedErr)
                .Should().BeFalse();
            lfMixedErr.Line.Should().Be(2);

            PythonicPolicyParser.TryCompile("rule a:\n  loot_nearest(loot_filter=3)\n", out _, out PolicyCompileError lfNumErr)
                .Should().BeFalse();
            lfNumErr.Line.Should().Be(2);

            // Conflicting raw_override arguments rejected
            PythonicPolicyParser.TryCompile("rule a:\n  raw_override(move_axis=(0, 0, 0), throttle=1.0)\n", out _, out PolicyCompileError axisConflict)
                .Should().BeFalse();
            axisConflict.Line.Should().Be(2);

            PythonicPolicyParser.TryCompile("rule a:\n  raw_override(primary_fire=0.2, fire=True)\n", out _, out PolicyCompileError fireConflict)
                .Should().BeFalse();
            fireConflict.Line.Should().Be(2);

            // Duplicate raw_override arg rejected
            PythonicPolicyParser.TryCompile("rule a:\n  raw_override(throttle=0.5, throttle=0.8)\n", out _, out PolicyCompileError dupRaw)
                .Should().BeFalse();
            dupRaw.Line.Should().Be(2);

            // move_axis clamped consistently to [-1, 1]
            PythonicPolicyParser.TryParse("rule a:\n  raw_override(move_axis=(5, -5, 0.5))\n", out EinherjarPolicySpec clampedSpec, out PolicyCompileError clampErr)
                .Should().BeTrue(clampErr.ToString());
            clampedSpec.Branches[0].Action!.RawInput.MoveAxis.Should().Be(new Vector3(1f, -1f, 0.5f));
        }

        [Test]
        public void ZeroArgCombatActions_DefaultTargetSlots_AndEmitLiveIntents()
        {
            const string src = """
                if nearest_hostile.exists and nearest_hostile.dist < 15:
                    orbit_or_flank()
                elif best_hostile.exists:
                    engage_target()
                elif nearest_structure.exists:
                    attack_structure()
                else:
                    hold()
                """;

            PythonicPolicyParser.TryParse(src, out EinherjarPolicySpec spec, out PolicyCompileError parseErr)
                .Should().BeTrue(parseErr.ToString());
            spec.Branches[0].Action!.Target.Should().Be(PolicyTargetBinding.NearestHostile);
            spec.Branches[1].Action!.Target.Should().Be(PolicyTargetBinding.BestHostile);
            spec.Branches[2].Action!.Target.Should().Be(PolicyTargetBinding.NearestStructure);

            // Keyword-only arguments preserve default target binding
            PythonicPolicyParser.TryParse("rule k:\n  engage_target(desired_range=30)\n", out EinherjarPolicySpec kwSpec, out PolicyCompileError kwErr)
                .Should().BeTrue(kwErr.ToString());
            kwSpec.Branches[0].Action!.Target.Should().Be(PolicyTargetBinding.BestHostile);
            kwSpec.Branches[0].Action!.DesiredRange.Should().Be(30f);

            PythonicPolicyParser.TryCompile(src, out CompiledPolicy compiled, out PolicyCompileError compErr)
                .Should().BeTrue(compErr.ToString());

            var brain = new EinherjarPolicyBrain(compiled);
            brain.Reset(1, 1, 1);

            var self = new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitZ, healthRatio: 1.0f);

            // Near low-threat hostile (handle 101 at 10m) vs higher-priority/threat hostile (handle 202 at 30m)
            var nearHostile = new EinheriContact(
                101UL,
                EinheriContactKind.HostileCombatant,
                EinheriContactFlags.Visible | EinheriContactFlags.CanEngage | EinheriContactFlags.HasLineOfSight,
                new Vector3(10f, 0f, 0f),
                healthRatio: 1.0f,
                threatScore: 0.1f,
                isLiveSensed: true);
            var bestHostile = new EinheriContact(
                202UL,
                EinheriContactKind.HostileCombatant,
                EinheriContactFlags.Visible | EinheriContactFlags.CanEngage | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.IsPriority,
                new Vector3(30f, 0f, 0f),
                healthRatio: 0.2f,
                threatScore: 5.0f,
                isLiveSensed: true);
            var structure = new EinheriContact(
                303UL,
                EinheriContactKind.Structure,
                EinheriContactFlags.Visible | EinheriContactFlags.CanEngage | EinheriContactFlags.HasLineOfSight,
                new Vector3(40f, 0f, 0f),
                isLiveSensed: true);

            // 1. orbit_or_flank() activates and targets NearestHostile (101)
            TacticalIntent orbitIntent = brain.Decide(new EinheriObservation(
                new EinheriTickContext(1u, 0.1f, 0.1f, 1u, 1u, 1),
                self,
                new[] { nearHostile, bestHostile, structure }));
            orbitIntent.Kind.Should().Be(TacticalIntentKind.OrbitOrFlank);
            orbitIntent.TargetHandle.Should().Be(101UL);

            // 2. engage_target() activates and targets BestHostile (202) when near hostile is >15m
            var midHostile = new EinheriContact(
                101UL,
                EinheriContactKind.HostileCombatant,
                EinheriContactFlags.Visible | EinheriContactFlags.CanEngage | EinheriContactFlags.HasLineOfSight,
                new Vector3(20f, 0f, 0f),
                healthRatio: 1.0f,
                threatScore: 0.1f,
                isLiveSensed: true);
            TacticalIntent engageIntent = brain.Decide(new EinheriObservation(
                new EinheriTickContext(2u, 0.1f, 0.2f, 1u, 1u, 1),
                self,
                new[] { midHostile, bestHostile, structure }));
            engageIntent.Kind.Should().Be(TacticalIntentKind.EngageTarget);
            engageIntent.TargetHandle.Should().Be(202UL);

            // 3. attack_structure() activates and targets NearestStructure (303) when hostiles are absent
            TacticalIntent structIntent = brain.Decide(new EinheriObservation(
                new EinheriTickContext(3u, 0.1f, 0.3f, 1u, 1u, 1),
                self,
                new[] { structure }));
            structIntent.Kind.Should().Be(TacticalIntentKind.AttackStructure);
            structIntent.TargetHandle.Should().Be(303UL);
        }

        [Test]
        public void CombatActions_WithTargetNone_FailClosedAtCompileTime()
        {
            foreach (TacticalIntentKind kind in new[]
                     {
                         TacticalIntentKind.EngageTarget,
                         TacticalIntentKind.OrbitOrFlank,
                         TacticalIntentKind.AttackStructure
                     })
            {
                var noneSpec = new EinherjarPolicySpec
                {
                    Branches = new[]
                    {
                        new PolicyBranchSpec
                        {
                            Name = "bad",
                            Action = new PolicyActionSpec { Kind = kind, Target = PolicyTargetBinding.None }
                        }
                    }
                };
                EinherjarPolicyCompiler.TryCompile(noneSpec, out _, out PolicyCompileError err)
                    .Should().BeFalse($"{kind} with TargetSlot.None must fail closed at compile time");
                err.HasError.Should().BeTrue();
                err.Message.Should().Contain("target");

                var zeroHandleSpec = new EinherjarPolicySpec
                {
                    Branches = new[]
                    {
                        new PolicyBranchSpec
                        {
                            Name = "bad_zero",
                            Action = new PolicyActionSpec
                            {
                                Kind = kind,
                                Target = new PolicyTargetBinding(PolicyTargetSlot.ExplicitHandle, 0UL)
                            }
                        }
                    }
                };
                EinherjarPolicyCompiler.TryCompile(zeroHandleSpec, out _, out PolicyCompileError zeroErr)
                    .Should().BeFalse($"{kind} with ExplicitHandle(0) must fail closed at compile time");
                zeroErr.HasError.Should().BeTrue();
            }

            PythonicPolicyParser.TryCompile("rule a:\n  engage_target(None)\n", out _, out PolicyCompileError pyNoneErr)
                .Should().BeFalse();
            pyNoneErr.Line.Should().Be(1);
            pyNoneErr.Message.Should().Contain("target");

            PythonicPolicyParser.TryCompile("rule a:\n  orbit_or_flank(target=None)\n", out _, out PolicyCompileError pyOrbitNoneErr)
                .Should().BeFalse();
            pyOrbitNoneErr.Message.Should().Contain("target");

            PythonicPolicyParser.TryCompile("rule a:\n  attack_structure(target_handle=0)\n", out _, out PolicyCompileError pyZeroHandleErr)
                .Should().BeFalse();
            pyZeroHandleErr.Message.Should().Contain("target");
        }

        [Test]
        public void PythonicRawOverride_ClampsPrimaryAndSecondaryFireToUnitRange()
        {
            const string src = """
                policy "raw_clamp":
                    if true:
                        raw_override(throttle=1.5, primary_fire=3.0, secondary_fire=-2.5)
                """;
            PythonicPolicyParser.TryCompile(src, out CompiledPolicy compiled, out PolicyCompileError err)
                .Should().BeTrue(err.ToString());

            var brain = new EinherjarPolicyBrain(compiled);
            brain.Reset(1, 1, 1);
            var obs = new EinheriObservation(
                new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1),
                new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitZ),
                ReadOnlySpan<EinheriContact>.Empty);

            TacticalIntent intent = brain.Decide(in obs);
            intent.Kind.Should().Be(TacticalIntentKind.RawOverride);
            intent.RawInput.MoveAxis.Z.Should().Be(1f);
            intent.RawInput.PrimaryFire.Should().Be(1f);
            intent.RawInput.SecondaryFire.Should().Be(0f);
        }

        [Test]
        public void Readme_PythonicPolicySnippet_CompilesAndExecutesCleanly()
        {
            const string policySource = """
                policy "boss_escort":
                    danger = threats_within(60) + (1 - self.health)
                    if self.health < 0.25:
                        retreat_and_repair((0, 0, 0))
                    elif danger > 0.2:
                        orbit_or_flank(nearest_hostile, desired_range=45)
                    else:
                        move_to((0, 0, 120))
                """;

            PythonicPolicyParser.TryCompile(policySource, out CompiledPolicy compiled, out PolicyCompileError err)
                .Should().BeTrue(err.ToString());

            var brain = new EinherjarPolicyBrain(compiled);
            brain.Reset(1, 1, 1);

            var lowHpObs = new EinheriObservation(
                new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1),
                new EinheriSelfState(new Vector3(10f, 0f, 0f), Vector3.Zero, Vector3.UnitZ, healthRatio: 0.15f),
                ReadOnlySpan<EinheriContact>.Empty);
            brain.Decide(in lowHpObs).Kind.Should().Be(TacticalIntentKind.RetreatAndRepair);

            var patrolObs = new EinheriObservation(
                new EinheriTickContext(2, 1f / 60f, 0.1f, 1, 1, 1),
                new EinheriSelfState(new Vector3(10f, 0f, 0f), Vector3.Zero, Vector3.UnitZ, healthRatio: 1.0f),
                ReadOnlySpan<EinheriContact>.Empty);
            TacticalIntent patrolIntent = brain.Decide(in patrolObs);
            patrolIntent.Kind.Should().Be(TacticalIntentKind.MoveTo);
            patrolIntent.TargetPosition.Should().Be(new Vector3(0f, 0f, 120f));
        }

        [Test]
        public void NestedBranches_InheritEnclosingPinnedHandle_WhenUnset()
        {
            const ulong parentHandle = 4242UL;
            const ulong overrideHandle = 9001UL;
            const ulong deepOverrideHandle = 9999UL;

            var spec = new EinherjarPolicySpec
            {
                Name = "nested_pin",
                Branches = new[]
                {
                    new PolicyBranchSpec
                    {
                        Name = "outer",
                        PinnedHandle = parentHandle,
                        Branches = new[]
                        {
                            new PolicyBranchSpec
                            {
                                Name = "mid_inherit",
                                Branches = new[]
                                {
                                    new PolicyBranchSpec
                                    {
                                        Name = "grandchild_inherit",
                                        When = "pinned_target.exists && pinned_target.health > 0.5",
                                        Action = PolicyActionSpec.EngageTarget(PolicyTargetBinding.PinnedTarget)
                                    }
                                }
                            },
                            new PolicyBranchSpec
                            {
                                Name = "child_override",
                                PinnedHandle = overrideHandle,
                                Branches = new[]
                                {
                                    new PolicyBranchSpec
                                    {
                                        Name = "grandchild_override_inherit",
                                        When = "pinned_target.exists && pinned_target.health > 0.5",
                                        Action = PolicyActionSpec.EngageTarget(PolicyTargetBinding.PinnedTarget)
                                    },
                                    new PolicyBranchSpec
                                    {
                                        Name = "grandchild_override_self",
                                        PinnedHandle = deepOverrideHandle,
                                        When = "pinned_target.exists",
                                        Action = PolicyActionSpec.EngageTarget(PolicyTargetBinding.PinnedTarget)
                                    }
                                }
                            }
                        }
                    }
                }
            };

            EinherjarPolicyCompiler.TryCompile(spec, out CompiledPolicy compiled, out PolicyCompileError err)
                .Should().BeTrue(err.ToString());

            // Branches in pre-order: outer, mid_inherit, grandchild_inherit, child_override, grandchild_override_inherit, grandchild_override_self
            compiled.PinnedHandles.Should().Equal(
                parentHandle,
                parentHandle,
                parentHandle,
                overrideHandle,
                overrideHandle,
                deepOverrideHandle);

            var brain = new EinherjarPolicyBrain(compiled);
            brain.Reset(1, 1, 1);

            var contacts = new[]
            {
                new EinheriContact(
                    parentHandle,
                    EinheriContactKind.HostileCombatant,
                    EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage,
                    new Vector3(30f, 0f, 0f),
                    healthRatio: 0.8f,
                    isLiveSensed: true),
                new EinheriContact(
                    overrideHandle,
                    EinheriContactKind.HostileCombatant,
                    EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage,
                    new Vector3(50f, 0f, 0f),
                    healthRatio: 0.9f,
                    isLiveSensed: true),
                new EinheriContact(
                    deepOverrideHandle,
                    EinheriContactKind.HostileCombatant,
                    EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage,
                    new Vector3(70f, 0f, 0f),
                    healthRatio: 0.95f,
                    isLiveSensed: true)
            };

            var obs1 = new EinheriObservation(
                new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1),
                new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitX),
                contacts);
            TacticalIntent intent1 = brain.Decide(in obs1);
            intent1.Kind.Should().Be(TacticalIntentKind.EngageTarget);
            intent1.TargetHandle.Should().Be(parentHandle);

            // When parent target drops below 0.5 health, grandchild_override_inherit inherits overrideHandle from child_override.
            contacts[0] = new EinheriContact(
                parentHandle,
                EinheriContactKind.HostileCombatant,
                EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage,
                new Vector3(30f, 0f, 0f),
                healthRatio: 0.2f,
                isLiveSensed: true);
            var obs2 = new EinheriObservation(
                new EinheriTickContext(2, 1f / 60f, 0.1f, 1, 1, 1),
                new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitX),
                contacts);
            TacticalIntent intent2 = brain.Decide(in obs2);
            intent2.TargetHandle.Should().Be(overrideHandle);

            // When overrideHandle also drops below 0.5 health, grandchild_override_self uses deepOverrideHandle.
            contacts[1] = new EinheriContact(
                overrideHandle,
                EinheriContactKind.HostileCombatant,
                EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage,
                new Vector3(50f, 0f, 0f),
                healthRatio: 0.2f,
                isLiveSensed: true);
            var obs3 = new EinheriObservation(
                new EinheriTickContext(3, 1f / 60f, 0.2f, 1, 1, 1),
                new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitX),
                contacts);
            TacticalIntent intent3 = brain.Decide(in obs3);
            intent3.TargetHandle.Should().Be(deepOverrideHandle);
        }

        [Test]
        public void ExpressionCompiler_RejectsChainedRelationalComparisons()
        {
            string[] chained =
            {
                "0.2 < self.health < 0.5",
                "self.health >= 0.2 > 0.1",
                "0.0 <= self.heat <= 1.0",
                "self.health == 0.5 == 1.0",
                "self.health != 0.5 != 1.0",
                "self.health == 0.5 != 0.0",
                "self.health == 0.5 < 1.0",
                "self.health < 0.5 == 1.0",
                "self.health != 0.5 >= 0.2",
                "self.health > 0.2 != 0.5"
            };
            foreach (string expr in chained)
            {
                PolicyExpressionCompiler.TryCompileStandalone(expr, out _, out PolicyCompileError err)
                    .Should().BeFalse($"chained comparison '{expr}' must be rejected");
                err.HasError.Should().BeTrue();
                err.Message.Should().Contain("Chained");
            }

            // Explicit parenthesized / boolean-combined forms still compile and work.
            PolicyExpressionCompiler.TryCompileStandalone("0.2 < self.health and self.health < 0.5", out CompiledExpression okExpr, out PolicyCompileError okErr)
                .Should().BeTrue(okErr.ToString());
            PolicyExpressionCompiler.TryCompileStandalone("(0.2 < self.health) == (self.shield < 0.8)", out CompiledExpression parenEqExpr, out PolicyCompileError parenErr)
                .Should().BeTrue(parenErr.ToString());
            var obs = new EinheriObservation(
                new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1),
                new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitX, healthRatio: 0.35f, shieldOrArmorRatio: 0.5f),
                ReadOnlySpan<EinheriContact>.Empty);
            PolicySenseCache sense = PolicySenseCache.Build(in obs);
            var ctx = new PolicyEvalContext(in obs, in sense, PolicyContactSlot.Missing, ReadOnlySpan<float>.Empty, 0UL);
            PolicyExpressionVm.EvaluateBool(in okExpr, in ctx).Should().BeTrue();
            PolicyExpressionVm.EvaluateBool(in parenEqExpr, in ctx).Should().BeTrue();
        }

        [Test]
        public void PythonicPolicyParser_ValidatesNumericAffordanceHandles()
        {
            SmartObjectOntology ont = CreateTestOntology(out AffordanceHandle<DockVerb> dockHandle);
            AffordanceHandle valid = dockHandle;
            ulong validPacked = ((ulong)valid.OntologyId << 32) | ((ulong)valid.ArchetypeId << 16) | valid.AffordanceIndex;

            // Valid packed handle compiles.
            PythonicPolicyParser.TryCompile(
                $"rule a:\n  interact_objective(nearest_objective, affordance={validPacked})\n",
                out _,
                out PolicyCompileError okErr,
                ont).Should().BeTrue(okErr.ToString());

            // 0 clears affordance and compiles.
            PythonicPolicyParser.TryCompile(
                "rule a:\n  interact_objective(nearest_objective, affordance=0)\n",
                out _,
                out PolicyCompileError zeroErr,
                ont).Should().BeTrue(zeroErr.ToString());

            // OntologyId == 0 (e.g. 1 or 0x00010001) is rejected even without ontology.
            PythonicPolicyParser.TryCompile(
                "rule a:\n  interact_objective(nearest_objective, affordance=1)\n",
                out _,
                out PolicyCompileError badOntZeroErr).Should().BeFalse();
            badOntZeroErr.HasError.Should().BeTrue();

            // Non-existent affordance index or wrong ontology/archetype is rejected when ontology is provided.
            ulong wrongOnt = ((ulong)(valid.OntologyId + 99u) << 32) | ((ulong)valid.ArchetypeId << 16) | valid.AffordanceIndex;
            ulong wrongArch = ((ulong)valid.OntologyId << 32) | ((ulong)(valid.ArchetypeId + 5) << 16) | valid.AffordanceIndex;
            ulong wrongIdx = ((ulong)valid.OntologyId << 32) | ((ulong)valid.ArchetypeId << 16) | (ushort)(valid.AffordanceIndex + 10);

            foreach (ulong bad in new[] { wrongOnt, wrongArch, wrongIdx })
            {
                PythonicPolicyParser.TryCompile(
                    $"rule a:\n  interact_objective(nearest_objective, affordance={bad})\n",
                    out _,
                    out PolicyCompileError badErr,
                    ont).Should().BeFalse($"unknown packed handle {bad} must fail");
                badErr.HasError.Should().BeTrue();
            }
        }
    }
}
