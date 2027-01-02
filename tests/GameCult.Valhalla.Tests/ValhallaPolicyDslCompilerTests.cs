using System;
using System.Collections.Generic;
using FluentAssertions;
using GameCult.Einherjar;
using GameCult.Einherjar.Policy;
using GameCult.Valhalla.Host.Einherjar;
using NUnit.Framework;

namespace GameCult.Valhalla.Tests
{
    [TestFixture]
    public sealed class ValhallaPolicyDslCompilerTests
    {
        private enum ProbeState { Idle, Active }
        private enum ProbeVerb { Activate }

        [Test]
        public void PolicyDslCompiler_HashesOnlyOnSuccess_AndOntologyDigestIsCanonicalAcrossOntologyIds()
        {
            // Failed compile must NOT call ComputePolicyDslHash (must return false cleanly on null/bad DSL)
            ValhallaPolicyDslCompiler.TryCompilePolicyDsl(null, out PolicySubmissionResult? nullRes, out PolicyCompileError nullErr)
                .Should().BeFalse();
            nullRes.Should().BeNull();
            nullErr.HasError.Should().BeTrue();

            ValhallaPolicyDslCompiler.TryCompilePolicyDsl("this is not valid policy dsl", out PolicySubmissionResult? badRes, out PolicyCompileError badErr)
                .Should().BeFalse();
            badRes.Should().BeNull();
            badErr.HasError.Should().BeTrue();

            Assert.Throws<InvalidOperationException>(() => ValhallaPolicyDslCompiler.CompilePolicyDsl("bad dsl"));

            // Two independent SmartObjectOntology builds with identical schema -> different OntologyId, identical ComputeCanonicalDigest
            SmartObjectOntology ont1 = BuildSampleOntology(cost: 1.5f);
            SmartObjectOntology ont2 = BuildSampleOntology(cost: 1.5f);
            ont1.OntologyId.Should().NotBe(ont2.OntologyId);

            string d1 = ont1.ComputeCanonicalDigest();
            string d2 = ont2.ComputeCanonicalDigest();
            d1.Should().MatchRegex("^[0-9a-f]{64}$");
            d2.Should().Be(d1);

            SmartObjectOntology ontChanged = BuildSampleOntology(cost: 2.5f);
            ontChanged.ComputeCanonicalDigest().Should().NotBe(d1);

            const string validDsl = @"
policy ""raid_test"":
    rule go(when=nearest_objective.exists):
        interact_objective(nearest_objective, affordance=""activate"", reason_code=1)
";
            ValhallaPolicyDslCompiler.TryCompilePolicyDsl(validDsl, out PolicySubmissionResult? okRes, out PolicyCompileError okErr, ont1)
                .Should().BeTrue(okErr.ToString());
            okRes.Should().NotBeNull();
            okRes!.SourceSha256.Should().Be(BotEntryMeta.ComputePolicyDslHash(validDsl));
            okRes.OntologyDigest.Should().Be(d1);

            const string noOntDsl = @"
policy ""no_ont"":
    rule wait:
        hold(reason_code=2)
";
            PolicySubmissionResult noOntRes = ValhallaPolicyDslCompiler.CompilePolicyDsl(noOntDsl);
            noOntRes.OntologyDigest.Should().BeEmpty();
            noOntRes.SourceSha256.Should().Be(BotEntryMeta.ComputePolicyDslHash(noOntDsl));
        }

        [Test]
        public void R4_PolicyDslCompiler_RejectsRawNumericAffordanceLiterals_AndEnforcesOntologyIdMatch()
        {
            SmartObjectOntology ont1 = BuildSampleOntology(cost: 1.5f);
            SmartObjectOntology ont2 = BuildSampleOntology(cost: 1.5f);
            ont1.OntologyId.Should().NotBe(ont2.OntologyId);

            // Compute a real packed ulong literal matching ont1's OntologyId to prove even same-process OntologyId numeric literals are rejected
            ont1.TryResolveAffordanceWireName("activate", out AffordanceHandle resolved1).Should().BeTrue();
            ulong packedFromOnt1 = ((ulong)resolved1.OntologyId << 32) | ((ulong)resolved1.ArchetypeId << 16) | resolved1.AffordanceIndex;

            string[] badNumericPolicies =
            {
                $@"
policy ""hex_kw"":
    rule go(when=nearest_objective.exists):
        interact_objective(nearest_objective, affordance=0x{packedFromOnt1:X16}, reason_code=1)
",
                $@"
policy ""dec_kw"":
    rule go(when=nearest_objective.exists):
        interact_objective(nearest_objective, affordance={packedFromOnt1}, reason_code=1)
",
                $@"
policy ""name_kw"":
    rule go(when=nearest_objective.exists):
        interact_objective(nearest_objective, affordance_name=0x{packedFromOnt1:X16}, reason_code=1)
",
                $@"
policy ""pos_hex"":
    rule go(when=nearest_objective.exists):
        interact_objective(nearest_objective, 0x{packedFromOnt1:X16})
",
                @"
policy ""zero_literal"":
    rule go(when=nearest_objective.exists):
        interact_objective(nearest_objective, affordance=0)
",
                $@"
policy ""multiline_pos"":
    rule go(when=nearest_objective.exists):
        interact_objective(
            nearest_objective,
            0x{packedFromOnt1:X16},
            reason_code=3
        )
",
                $@"
policy ""ws_around_eq"":
    rule go(when=nearest_objective.exists):
        interact_objective(nearest_objective, affordance = 0x{packedFromOnt1:X16}, reason_code=1)
",
                @"
policy ""unary_plus"":
    rule go(when=nearest_objective.exists):
        interact_objective(nearest_objective, affordance=+123, reason_code=1)
",
                $@"
policy ""upper_0x_kw"":
    rule go(when=nearest_objective.exists):
        interact_objective(nearest_objective, affordance=0X{packedFromOnt1:X16}, reason_code=1)
",
                $@"
policy ""upper_0x_pos"":
    rule go(when=nearest_objective.exists):
        interact_objective(nearest_objective, 0X{packedFromOnt1:X16})
"
            };

            foreach (string badDsl in badNumericPolicies)
            {
                ValhallaPolicyDslCompiler.TryCompilePolicyDsl(badDsl, out PolicySubmissionResult? resWithOnt, out PolicyCompileError errWithOnt, ont1)
                    .Should().BeFalse("raw numeric affordance literal must be rejected even with matching ontology");
                resWithOnt.Should().BeNull();
                errWithOnt.HasError.Should().BeTrue();

                ValhallaPolicyDslCompiler.TryCompilePolicyDsl(badDsl, out PolicySubmissionResult? resNoOnt, out PolicyCompileError errNoOnt, ontology: null)
                    .Should().BeFalse("raw numeric affordance literal must be rejected without ontology");
                resNoOnt.Should().BeNull();
                errNoOnt.HasError.Should().BeTrue();

                Assert.Throws<InvalidOperationException>(() => ValhallaPolicyDslCompiler.CompilePolicyDsl(badDsl, ont1));
            }

            // Comments and strings containing 'affordance=123' must NOT false-positive when real action uses symbolic name
            const string symbolicWithCommentsAndStrings = @"
# interact_objective(nearest_objective, affordance=0x0000000100010001)
policy ""affordance=123"":
    rule go(when=nearest_objective.exists):
        interact_objective(nearest_objective, affordance=""activate"", reason_code=1)
";
            PolicySubmissionResult sym1 = ValhallaPolicyDslCompiler.CompilePolicyDsl(symbolicWithCommentsAndStrings, ont1);
            PolicySubmissionResult sym2 = ValhallaPolicyDslCompiler.CompilePolicyDsl(symbolicWithCommentsAndStrings, ont2);

            sym1.SourceSha256.Should().Be(sym2.SourceSha256);
            sym1.OntologyDigest.Should().Be(sym2.OntologyDigest);
            sym1.Policy.Branches[0].Action.Affordance.OntologyId.Should().Be(ont1.OntologyId);
            sym2.Policy.Branches[0].Action.Affordance.OntologyId.Should().Be(ont2.OntologyId);
        }

        [Test]
        public void RetiredSubmissionKind_Discriminant1_IsRejectedAcrossLeagueModels()
        {
            const SubmissionKind retired = (SubmissionKind)1;
            string sha = BotEntryMeta.ComputeBuiltInHash("retired-test");
            var ts = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

            Enum.IsDefined(typeof(SubmissionKind), retired).Should().BeFalse();
            ((int)SubmissionKind.PolicyDsl).Should().Be(0);
            ((int)SubmissionKind.BuiltIn).Should().Be(2);

            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new BotEntryMeta("arch", "strat", retired, sha));

            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new BotCandidateSpec("bot1", "v1", "l1", "arch", "strat", retired, sha, ts));

            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new LeaderboardEntry(
                    "bot1", "arch", "strat", retired, sha, CompetitorStatus.Ok,
                    1, 1, 0, 0, 0, 0, 1, 0.1, 0.1, 0.0, 1200.0, 25.0, 8.0,
                    new Dictionary<string, int>(StringComparer.Ordinal),
                    new Dictionary<string, double>(StringComparer.Ordinal)));
        }

        private static SmartObjectOntology BuildSampleOntology(float cost)
        {
            var builder = new SmartObjectOntologyBuilder();
            SmartObjectArchetype<ProbeVerb> arch = builder.DefineArchetype<ProbeVerb>(interactionRange: 5.0f);
            StateVar<ProbeState> st = arch.AddStateVar<ProbeState>();
            arch.When(st.Is(ProbeState.Active), SmartObjectWorldEffects.ProvidesCover);
            arch.AddAffordance(
                ProbeVerb.Activate,
                when: st.Is(ProbeState.Idle),
                then: st.Set(ProbeState.Active),
                cost: cost,
                roles: new[] { new SmartObjectRoleDef("operator", EinheriCapabilities.InteractObjective) });
            return builder.Build();
        }
    }
}
