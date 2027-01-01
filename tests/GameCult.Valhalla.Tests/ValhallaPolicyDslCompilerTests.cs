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
