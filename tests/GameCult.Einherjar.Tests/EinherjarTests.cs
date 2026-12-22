using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using GameCult.Einherjar.BuiltinBrains;
using NUnit.Framework;

namespace GameCult.Einherjar.Tests
{
    [TestFixture]
    public sealed class EinherjarTests
    {
        private static string FindRepoRoot()
        {
            string? dir = TestContext.CurrentContext.TestDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                if (File.Exists(Path.Combine(dir, "CultLib.sln")))
                {
                    return dir;
                }
                dir = Directory.GetParent(dir)?.FullName;
            }
            throw new InvalidOperationException("Could not locate CultLib.sln from test directory.");
        }

        [Test]
        public void ProjectSetup_TargetsNetStandard21_CSharp9_AndZeroExternalDependencies()
        {
            string repoRoot = FindRepoRoot();
            string csprojPath = Path.Combine(repoRoot, "src", "GameCult.Einherjar", "GameCult.Einherjar.csproj");
            File.Exists(csprojPath).Should().BeTrue();

            XDocument doc = XDocument.Load(csprojPath);
            doc.Descendants("TargetFramework").Select(x => x.Value).Should().ContainSingle().Which.Should().Be("netstandard2.1");
            doc.Descendants("LangVersion").Select(x => x.Value).Should().ContainSingle().Which.Should().Be("9.0");
            doc.Descendants("PackageReference").Should().BeEmpty();
            doc.Descendants("ProjectReference").Should().BeEmpty();

            Assembly einherjarAsm = typeof(IEinheri).Assembly;
            TargetFrameworkAttribute? tfm = einherjarAsm.GetCustomAttribute<TargetFrameworkAttribute>();
            tfm.Should().NotBeNull();
            tfm!.FrameworkName.Should().Be(".NETStandard,Version=v2.1");

            string[] referencedNames = einherjarAsm.GetReferencedAssemblies().Select(a => a.Name ?? string.Empty).ToArray();
            referencedNames.Should().NotContain(n => n.Contains("CultMath", StringComparison.OrdinalIgnoreCase));
            referencedNames.Should().NotContain(n => n.Contains("System.Text.Json", StringComparison.OrdinalIgnoreCase));
            referencedNames.Should().OnlyContain(n => n == "netstandard");
        }

        [Test]
        public void SourceFiles_ContainNoForbiddenNonDeterministicOrModernApis()
        {
            string repoRoot = FindRepoRoot();
            string srcDir = Path.Combine(repoRoot, "src", "GameCult.Einherjar");
            string[] csFiles = Directory.GetFiles(srcDir, "*.cs", SearchOption.AllDirectories);
            csFiles.Should().NotBeEmpty();

            var forbidden = new Regex(@"\b(BitOperations|DateTime|Stopwatch)\b|Random\.Shared|System\.Text\.Json", RegexOptions.Compiled);
            foreach (string file in csFiles)
            {
                string content = File.ReadAllText(file);
                Match match = forbidden.Match(content);
                match.Success.Should().BeFalse($"Forbidden token '{match.Value}' found in {file}");
            }
        }

        [TestCase(GoapEinherjarBrain.DefaultId, 60f)]
        [TestCase(GoapEinherjarBrain.DefaultId, 30f)]
        [TestCase(UtilityEinherjarBrain.DefaultId, 60f)]
        [TestCase(UtilityEinherjarBrain.DefaultId, 30f)]
        [TestCase(BehaviorTreeEinherjarBrain.DefaultId, 60f)]
        [TestCase(BehaviorTreeEinherjarBrain.DefaultId, 30f)]
        public void Determinism_10000Ticks_ProducesByteIdenticalIntentSequences(string brainId, float hz)
        {
            const int ticks = 10000;
            const int matchSeed = 133742;
            const uint actorId = 7;
            const uint teamId = 2;
            float dt = 1f / hz;

            byte[] runA = RunBrainScenario(brainId, matchSeed, actorId, teamId, ticks, dt);
            byte[] runB = RunBrainScenario(brainId, matchSeed, actorId, teamId, ticks, dt);

            runA.Should().Equal(runB);

            // Different seed should alter trajectory/intents when orbit/patrol choices engage.
            byte[] runDiffSeed = RunBrainScenario(brainId, matchSeed + 1, actorId, teamId, 600, dt);
            runA.Take(runDiffSeed.Length).ToArray().Should().NotEqual(runDiffSeed);
        }

        private static byte[] RunBrainScenario(string brainId, int matchSeed, uint actorId, uint teamId, int ticks, float dt)
        {
            IEinherjarBrain brain = EinherjarRegistry.Default.Create(brainId);
            brain.Reset(matchSeed, actorId, teamId);

            using var ms = new MemoryStream(ticks * 64);
            using var bw = new BinaryWriter(ms);

            var rng = new EinherjarRng(0xCAFEBABE12345678UL);
            Vector3 selfPos = new Vector3(10f, 0f, -15f);
            Vector3 selfVel = new Vector3(4f, 0f, 0f);
            Vector3 enemyPos = new Vector3(65f, 0f, 20f);
            Vector3 enemyVel = new Vector3(-2f, 0f, 3f);

            EinheriExecutionFeedback feedback = EinheriExecutionFeedback.None;
            EinheriContact[] contacts = new EinheriContact[6];

            for (int t = 0; t < ticks; t++)
            {
                float elapsed = t * dt;
                enemyPos += enemyVel * dt;
                if ((t % 180) == 90)
                {
                    enemyVel = new Vector3(-enemyVel.Z, 0f, enemyVel.X);
                }

                float health = 0.62f + 0.35f * MathF.Sin(elapsed * 0.4f);
                float heat = 0.45f + 0.48f * MathF.Sin(elapsed * 0.7f);
                float radius = 140f - (t % 600) * 0.12f;
                float distToCenter = Vector3.Distance(selfPos, Vector3.Zero);
                float signedEdge = radius - distToCenter;
                float urgency = signedEdge < 20f ? Math.Clamp((20f - signedEdge) / 25f, 0f, 1.5f) : 0f;

                var zone = new EinheriZonePressure(
                    hasActiveZone: true,
                    safeCenter: Vector3.Zero,
                    safeRadius: radius,
                    signedDistanceToEdge: signedEdge,
                    urgency: urgency,
                    escapeDirection: distToCenter > 1e-3f ? Vector3.Normalize(-selfPos) : Vector3.UnitZ);

                var self = new EinheriSelfState(
                    selfPos,
                    selfVel,
                    Vector3.Normalize(new Vector3(MathF.Cos(elapsed), 0f, MathF.Sin(elapsed))),
                    healthRatio: health,
                    shieldOrArmorRatio: 0.8f,
                    heatOrResourceLoad: heat,
                    maxSpeed: 24f,
                    maxAccel: 48f,
                    turnRateRadPerSec: MathF.PI,
                    maxWeaponRange: 110f,
                    preferredRange: 55f,
                    projectileSpeed: 220f,
                    is3D: false,
                    canFire: heat < 0.94f);

                bool enemyVisible = (t % 50) < 40;
                EinheriContactFlags enemyFlags = enemyVisible
                    ? EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage | EinheriContactFlags.IsThreatening
                    : EinheriContactFlags.BearingOnly; // !CanEngage bearing-only EW track

                contacts[0] = new EinheriContact(1001UL, EinheriContactKind.HostileCombatant, enemyFlags, enemyPos, enemyVel, enemyPos, 0.7f, 0.85f);
                contacts[1] = new EinheriContact(2001UL, EinheriContactKind.Structure, EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage, new Vector3(-45f, 0f, 35f), default, null, 0.9f, 0.3f, 0.7f);
                contacts[2] = new EinheriContact(3001UL, EinheriContactKind.LootDrop, EinheriContactFlags.Visible, new Vector3(25f, 0f, -30f), default, null, 1f, 0f, 0.8f, EinheriLootFilter.Weapon);
                contacts[3] = new EinheriContact(4001UL, EinheriContactKind.RepairPickup, EinheriContactFlags.Visible, new Vector3(-20f, 0f, -25f), default, null, 1f, 0f, 0.9f, EinheriLootFilter.Repair);
                contacts[4] = new EinheriContact(5001UL, EinheriContactKind.Objective, EinheriContactFlags.Visible, new Vector3(0f, 0f, 40f), default, null, 1f, 0f, 0.95f);
                contacts[5] = new EinheriContact(6001UL, EinheriContactKind.OrdnanceThreat, EinheriContactFlags.Visible, selfPos + new Vector3((t % 120) < 12 ? 12f : 90f, 0f, 5f));

                var tickCtx = new EinheriTickContext((uint)t, dt, elapsed, actorId, teamId, matchSeed);
                var obs = new EinheriObservation(tickCtx, self, contacts, zone, feedback);
                TacticalIntent intent = brain.Decide(in obs);

                WriteIntentBytes(bw, in intent);

                // Simple kinematic advance so selfPos evolves deterministically.
                Vector3 moveTarget = intent.Kind == TacticalIntentKind.EngageTarget || intent.Kind == TacticalIntentKind.AttackStructure
                    ? intent.SecondaryPosition
                    : intent.TargetPosition;
                Vector3 toGoal = moveTarget - selfPos;
                if (toGoal.LengthSquared() > 1e-4f && intent.SpeedScale > 0f)
                {
                    selfVel = Vector3.Normalize(toGoal) * (self.MaxSpeed * Math.Clamp(intent.SpeedScale, 0f, 1f));
                    selfPos += selfVel * dt;
                }
                else
                {
                    selfVel = Vector3.Zero;
                }

                if ((t % 300) == 250 && intent.TargetHandle != 0)
                {
                    feedback = EinheriExecutionFeedback.Blocked(intent.Kind, intent.TargetHandle, reasonCode: 77);
                }
                else
                {
                    feedback = EinheriExecutionFeedback.Accepted(intent.Kind, intent.TargetHandle);
                }

                // Keep rng exercised without affecting brain directly.
                _ = rng.NextUInt32();
            }

            bw.Flush();
            return ms.ToArray();
        }

        private static void WriteIntentBytes(BinaryWriter bw, in TacticalIntent intent)
        {
            bw.Write((byte)intent.Kind);
            bw.Write(intent.TargetHandle);
            bw.Write(intent.TargetPosition.X);
            bw.Write(intent.TargetPosition.Y);
            bw.Write(intent.TargetPosition.Z);
            bw.Write(intent.SecondaryPosition.X);
            bw.Write(intent.SecondaryPosition.Y);
            bw.Write(intent.SecondaryPosition.Z);
            bw.Write(intent.DesiredRange);
            bw.Write(intent.SpeedScale);
            bw.Write((byte)intent.FirePolicy);
            bw.Write((uint)intent.LootFilter);
            bw.Write(intent.RawInput.MoveAxis.X);
            bw.Write(intent.RawInput.MoveAxis.Y);
            bw.Write(intent.RawInput.MoveAxis.Z);
            bw.Write(intent.RawInput.AimDirection.X);
            bw.Write(intent.RawInput.AimDirection.Y);
            bw.Write(intent.RawInput.AimDirection.Z);
            bw.Write(intent.RawInput.PrimaryFire);
            bw.Write(intent.RawInput.SecondaryFire);
            bw.Write(intent.RawInput.ActionMask);
            bw.Write(intent.RawInput.HasAimDirection);
            bw.Write(intent.ReasonCode);
        }

        private sealed class FakePortalMotionModel : IEinheriMotionModel
        {
            private readonly Vector3 _jumpZoneMin = new Vector3(95f, -50f, -50f);
            private readonly Vector3 _jumpZoneMax = new Vector3(250f, 50f, 50f);
            private readonly Vector3 _blockedWallCenter = new Vector3(30f, 0f, 0f);

            public EinheriReachEstimate EstimateReach(Vector3 from, Vector3 to)
            {
                if (to.X < -200f)
                {
                    return EinheriReachEstimate.Unreachable;
                }

                bool usesJump = to.X >= _jumpZoneMin.X && to.X <= _jumpZoneMax.X && from.X < _jumpZoneMin.X;
                float time = usesJump ? 1.2f : Vector3.Distance(from, to) / 20f;
                float risk = usesJump ? 0.35f : 0.05f;
                return EinheriReachEstimate.Reachable(time, risk, usesJump);
            }

            public bool HasLineOfSight(Vector3 from, Vector3 to)
            {
                // Simple sphere occlusion around _blockedWallCenter of radius 8.
                Vector3 seg = to - from;
                float lenSq = seg.LengthSquared();
                if (lenSq <= 1e-6f)
                {
                    return true;
                }
                float t = Math.Clamp(Vector3.Dot(_blockedWallCenter - from, seg) / lenSq, 0f, 1f);
                Vector3 closest = from + seg * t;
                return Vector3.DistanceSquared(closest, _blockedWallCenter) > 64f;
            }
        }

        private sealed class FakeEinheri : IEinheri
        {
            private readonly EinheriContact[] _contacts;
            private readonly HashSet<ulong> _validHandles = new HashSet<ulong>();
            private readonly HashSet<ulong> _blockedHandles = new HashSet<ulong>();
            private EinheriExecutionFeedback _lastFeedback = EinheriExecutionFeedback.None;
            private uint _tick;

            public FakeEinheri(IEinheriMotionModel? motion, EinheriContact[] contacts, params ulong[] blockedHandles)
            {
                Capabilities = EinheriCapabilities.Standard3D | EinheriCapabilities.DiscontinuousJump;
                MotionModel = motion;
                _contacts = contacts;
                foreach (EinheriContact c in contacts)
                {
                    _validHandles.Add(c.HandleId);
                }
                foreach (ulong bh in blockedHandles)
                {
                    _blockedHandles.Add(bh);
                }
            }

            public EinheriCapabilities Capabilities { get; }
            public IEinheriMotionModel? MotionModel { get; }
            public List<TacticalIntent> ExecutedIntents { get; } = new List<TacticalIntent>();

            public EinheriObservation Observe()
            {
                _tick++;
                var tick = new EinheriTickContext(_tick, 1f / 30f, _tick / 30f, actorId: 1, teamId: 1, matchSeed: 99);
                var self = new EinheriSelfState(
                    position: new Vector3(0f, 0f, 0f),
                    velocity: Vector3.Zero,
                    forward: Vector3.UnitX,
                    healthRatio: 0.9f,
                    shieldOrArmorRatio: 0.9f,
                    heatOrResourceLoad: 0.1f,
                    maxSpeed: 25f,
                    maxAccel: 50f,
                    turnRateRadPerSec: MathF.PI,
                    maxWeaponRange: 100f,
                    preferredRange: 50f,
                    projectileSpeed: 200f,
                    is3D: true,
                    canFire: true);
                return new EinheriObservation(tick, self, _contacts, EinheriZonePressure.None, _lastFeedback, MotionModel);
            }

            public EinheriExecutionFeedback Execute(in TacticalIntent intent)
            {
                ExecutedIntents.Add(intent);

                if (intent.TargetHandle != 0)
                {
                    if (!_validHandles.Contains(intent.TargetHandle))
                    {
                        _lastFeedback = EinheriExecutionFeedback.InvalidHandle(intent.Kind, intent.TargetHandle, reasonCode: 404);
                        return _lastFeedback;
                    }
                    if (_blockedHandles.Contains(intent.TargetHandle))
                    {
                        _lastFeedback = EinheriExecutionFeedback.Blocked(intent.Kind, intent.TargetHandle, reasonCode: 503);
                        return _lastFeedback;
                    }
                }

                if (intent.Kind == TacticalIntentKind.MoveTo && MotionModel != null &&
                    !MotionModel.EstimateReach(Vector3.Zero, intent.TargetPosition).IsReachable)
                {
                    _lastFeedback = EinheriExecutionFeedback.Blocked(intent.Kind, intent.TargetHandle, reasonCode: 504);
                    return _lastFeedback;
                }

                _lastFeedback = intent.Kind == TacticalIntentKind.Hold
                    ? EinheriExecutionFeedback.Completed(intent.Kind)
                    : EinheriExecutionFeedback.Accepted(intent.Kind, intent.TargetHandle);
                return _lastFeedback;
            }
        }

        [Test]
        public void FakeEinheri_ExercisesAllIntentKinds_CustomMotionModel_AndFeedbackHandling()
        {
            var motion = new FakePortalMotionModel();
            var contacts = new[]
            {
                new EinheriContact(11UL, EinheriContactKind.HostileCombatant, EinheriContactFlags.Visible | EinheriContactFlags.CanEngage | EinheriContactFlags.HasLineOfSight, new Vector3(120f, 0f, 0f)),
                new EinheriContact(22UL, EinheriContactKind.HostileCombatant, EinheriContactFlags.BearingOnly, new Vector3(80f, 0f, 60f)), // !CanEngage
                new EinheriContact(33UL, EinheriContactKind.Structure, EinheriContactFlags.Visible | EinheriContactFlags.CanEngage | EinheriContactFlags.HasLineOfSight, new Vector3(0f, 0f, 60f)),
                new EinheriContact(44UL, EinheriContactKind.LootDrop, EinheriContactFlags.Visible, new Vector3(10f, 0f, 10f), lootCategory: EinheriLootFilter.Weapon),
                new EinheriContact(55UL, EinheriContactKind.RepairPickup, EinheriContactFlags.Visible, new Vector3(-15f, 0f, 0f)),
                new EinheriContact(66UL, EinheriContactKind.Objective, EinheriContactFlags.Visible, new Vector3(0f, 0f, -45f))
            };

            var actor = new FakeEinheri(motion, contacts, blockedHandles: 33UL);
            actor.Capabilities.Should().HaveFlag(EinheriCapabilities.DiscontinuousJump);

            EinheriObservation obs = actor.Observe();
            EinheriObservationSummary summary = obs.ToSummary();
            summary.HasCustomMotionModel.Should().BeTrue();
            summary.Contacts.Should().HaveCount(6);

            // Discontinuous jump reach check
            EinheriReachEstimate jumpReach = motion.EstimateReach(Vector3.Zero, new Vector3(120f, 0f, 0f));
            jumpReach.IsReachable.Should().BeTrue();
            jumpReach.UsesDiscontinuousJump.Should().BeTrue();

            // Exercise all 9 TacticalIntentKinds
            var intents = new[]
            {
                TacticalIntent.Hold(),
                TacticalIntent.MoveTo(new Vector3(120f, 0f, 0f)),
                TacticalIntent.EngageTarget(11UL, new Vector3(120f, 0f, 0f), new Vector3(70f, 0f, 0f), 50f),
                TacticalIntent.AttackStructure(33UL, new Vector3(0f, 0f, 60f), new Vector3(0f, 0f, 20f), 40f), // Blocked!
                TacticalIntent.LootNearest(EinheriLootFilter.Weapon, 44UL, new Vector3(10f, 0f, 10f)),
                TacticalIntent.RetreatAndRepair(new Vector3(-15f, 0f, 0f), 55UL),
                TacticalIntent.OrbitOrFlank(11UL, new Vector3(70f, 20f, 0f), new Vector3(120f, 0f, 0f), 50f),
                TacticalIntent.InteractObjective(66UL, new Vector3(0f, 0f, -45f)),
                TacticalIntent.RawOverride(new EinheriRawInput(Vector3.UnitX, Vector3.UnitZ, 1f, 0f, 3u, hasAimDirection: true))
            };

            Enum.GetValues(typeof(TacticalIntentKind)).Length.Should().Be(9);

            EinheriExecutionFeedback fbHold = actor.Execute(intents[0]);
            fbHold.Status.Should().Be(EinheriIntentStatus.Completed);

            EinheriExecutionFeedback fbMove = actor.Execute(intents[1]);
            fbMove.Status.Should().Be(EinheriIntentStatus.Accepted);

            EinheriExecutionFeedback fbEngage = actor.Execute(intents[2]);
            fbEngage.Status.Should().Be(EinheriIntentStatus.Accepted);

            EinheriExecutionFeedback fbBlocked = actor.Execute(intents[3]);
            fbBlocked.Status.Should().Be(EinheriIntentStatus.Blocked);
            fbBlocked.TargetHandle.Should().Be(33UL);

            actor.Execute(intents[4]).Status.Should().Be(EinheriIntentStatus.Accepted);
            actor.Execute(intents[5]).Status.Should().Be(EinheriIntentStatus.Accepted);
            actor.Execute(intents[6]).Status.Should().Be(EinheriIntentStatus.Accepted);
            actor.Execute(intents[7]).Status.Should().Be(EinheriIntentStatus.Accepted);
            actor.Execute(intents[8]).Status.Should().Be(EinheriIntentStatus.Accepted);

            // InvalidHandle feedback
            EinheriExecutionFeedback fbInvalid = actor.Execute(TacticalIntent.EngageTarget(9999UL, Vector3.Zero, Vector3.Zero));
            fbInvalid.Status.Should().Be(EinheriIntentStatus.InvalidHandle);

            // Unreachable MoveTo -> Blocked feedback
            EinheriExecutionFeedback fbUnreach = actor.Execute(TacticalIntent.MoveTo(new Vector3(-300f, 0f, 0f)));
            fbUnreach.Status.Should().Be(EinheriIntentStatus.Blocked);
        }

        [Test]
        public void BuiltinBrains_RespectBearingOnlyContacts_AndSuppressBlockedHandles()
        {
            var bearingOnlyContact = new EinheriContact(
                777UL,
                EinheriContactKind.HostileCombatant,
                EinheriContactFlags.BearingOnly, // !CanEngage
                new Vector3(80f, 0f, 0f));

            var engageableEnemy = new EinheriContact(
                888UL,
                EinheriContactKind.HostileCombatant,
                EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage,
                new Vector3(45f, 0f, 10f));

            var backupObjective = new EinheriContact(
                999UL,
                EinheriContactKind.Objective,
                EinheriContactFlags.Visible,
                new Vector3(0f, 0f, 40f),
                valueScore: 0.9f);

            var tick = new EinheriTickContext(1, 1f / 30f, 0.033f, 1, 1, 42);
            var self = new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitX);

            foreach (EinherjarBrainDescriptor desc in EinherjarRegistry.Default.GetDescriptors())
            {
                IEinherjarBrain brain = desc.Factory();
                brain.Reset(42, 1, 1);

                // 1. Bearing-only !CanEngage must NEVER trigger EngageTarget or weapons fire.
                var obsBearing = new EinheriObservation(tick, self, new[] { bearingOnlyContact });
                TacticalIntent bearingIntent = brain.Decide(in obsBearing);
                bearingIntent.Kind.Should().NotBe(TacticalIntentKind.EngageTarget, $"brain {desc.Id} must not engage !CanEngage track");
                bearingIntent.Kind.Should().NotBe(TacticalIntentKind.OrbitOrFlank, $"brain {desc.Id} must not orbit/fire on !CanEngage track");
                bearingIntent.FirePolicy.Should().Be(EinheriFirePolicy.HoldFire);

                // 2. When engageable enemy 888 is reported InvalidHandle/Blocked, brain suppresses 888 and falls back to 999.
                var obsBlocked = new EinheriObservation(
                    new EinheriTickContext(2, 1f / 30f, 0.066f, 1, 1, 42),
                    self,
                    new[] { engageableEnemy, backupObjective },
                    lastFeedback: EinheriExecutionFeedback.InvalidHandle(TacticalIntentKind.EngageTarget, 888UL));
                TacticalIntent fallbackIntent = brain.Decide(in obsBlocked);
                fallbackIntent.TargetHandle.Should().NotBe(888UL, $"brain {desc.Id} should suppress invalidated handle 888");
                fallbackIntent.Kind.Should().Be(TacticalIntentKind.InteractObjective);
            }
        }

        [Test]
        public void SpatialTactics_InterceptAndTacticalScoring_WorkAcrossGroundAndNewtonianFrames()
        {
            // Ground / stationary shooter intercept
            Vector3 shooterPos = Vector3.Zero;
            Vector3 targetPos = new Vector3(100f, 0f, 0f);
            Vector3 targetVel = new Vector3(0f, 0f, 20f);
            float projSpeed = 100f;

            EinherjarSpatialTactics.TryComputeIntercept(shooterPos, Vector3.Zero, targetPos, targetVel, projSpeed, out Vector3 aim, out float tti)
                .Should().BeTrue();
            tti.Should().BeGreaterThan(0.9f);
            Vector3 expectedTargetAtHit = targetPos + targetVel * tti;
            Vector3 projectileAtHit = shooterPos + Vector3.Normalize(aim - shooterPos) * (projSpeed * tti);
            Vector3.Distance(projectileAtHit, expectedTargetAtHit).Should().BeLessThan(1e-2f);

            // Co-moving Newtonian ships -> aim directly at targetPos
            EinherjarSpatialTactics.TryComputeIntercept(shooterPos, targetVel, targetPos, targetVel, projSpeed, out Vector3 coMovingAim, out float coMovingTti)
                .Should().BeTrue();
            coMovingTti.Should().BeApproximately(1.0f, 1e-4f);
            Vector3.Distance(coMovingAim, targetPos).Should().BeLessThan(1e-4f);

            // Uncatchable target
            EinherjarSpatialTactics.TryComputeIntercept(shooterPos, Vector3.Zero, targetPos, new Vector3(300f, 0f, 0f), 100f, out _, out _)
                .Should().BeFalse();

            // Flank scoring avoids target forward threat cone and respects LOS + zone
            var motion = new FakePortalMotionModel();
            var zone = new EinheriZonePressure(true, Vector3.Zero, 90f, 40f, 0.2f);
            var query = new EinheriTacticalQuery(
                selfPos: new Vector3(60f, 0f, 0f),
                targetPos: new Vector3(0f, 0f, 0f),
                targetForward: new Vector3(1f, 0f, 0f),
                desiredRange: 45f,
                minRange: 20f,
                maxRange: 90f,
                preferredSideSign: 1f,
                is3D: true,
                requireLineOfSight: true);

            Span<EinheriTacticalCandidate> cands = stackalloc EinheriTacticalCandidate[8];
            int count = EinherjarSpatialTactics.EvaluateTacticalCandidates(in query, in zone, motion, cands);
            count.Should().BeGreaterThan(0);
            cands[0].HasLineOfSight.Should().BeTrue();
            cands[0].ThreatAlignment.Should().BeLessThan(0.5f);
            Vector3.Distance(cands[0].Position, zone.SafeCenter).Should().BeLessThanOrEqualTo(zone.SafeRadius + 0.01f);
        }

        [Test]
        public void PlannersAndCurves_VerifyGoap_BehaviorTree_UtilityCurves_AndKinematicMotion()
        {
            // GOAP multi-step chain: 0 -> A (bit 1) -> B (bit 2) -> Goal (bit 4)
            var ops = new[]
            {
                new GoapOperator(1, 0u, 1u, 1u, 0u, 1f),
                new GoapOperator(2, 1u, 2u, 2u, 0u, 1f),
                new GoapOperator(3, 3u, 4u, 4u, 0u, 1f)
            };
            Span<byte> plan = stackalloc byte[8];
            int len = GoapPlanner.Plan(0u, 4u, ops, 5, plan);
            len.Should().Be(3);
            plan.Slice(0, 3).ToArray().Should().Equal(1, 2, 3);

            // BehaviorTree MemSequence & Cooldown
            var bb = new TestBlackboard { Dt = 0.5f };
            int step1Calls = 0;
            int step2Calls = 0;
            int cooldownRuns = 0;
            var tree = new BtSelector<TestBlackboard>(
                new BtCooldown<TestBlackboard>(1.0f, new BtAction<TestBlackboard>(_ =>
                {
                    cooldownRuns++;
                    return cooldownRuns == 1 ? BtStatus.Success : BtStatus.Failure;
                })),
                new BtMemSequence<TestBlackboard>(
                    new BtAction<TestBlackboard>(_ => { step1Calls++; return BtStatus.Success; }),
                    new BtAction<TestBlackboard>(_ => { step2Calls++; return step2Calls == 1 ? BtStatus.Running : BtStatus.Success; })));

            tree.Tick(bb).Should().Be(BtStatus.Success); // cooldown fires
            tree.Tick(bb).Should().Be(BtStatus.Running); // cooldown blocks (0.5s left), MemSequence hits Running on step2
            step1Calls.Should().Be(1);
            step2Calls.Should().Be(1);

            tree.Tick(bb).Should().Be(BtStatus.Success); // cooldown hits 0 (next tick ready), MemSequence resumes at step2 directly!
            step1Calls.Should().Be(1);
            step2Calls.Should().Be(2);

            // UtilityCurves bounds
            UtilityCurves.Normalize(50f, 0f, 100f).Should().BeApproximately(0.5f, 1e-5f);
            UtilityCurves.Linear(0.25f).Should().BeApproximately(0.25f, 1e-5f);
            UtilityCurves.Quadratic(0.5f).Should().BeApproximately(0.25f, 1e-5f);
            UtilityCurves.Logistic(0f).Should().BeApproximately(0f, 1e-5f);
            UtilityCurves.Logistic(1f).Should().BeApproximately(1f, 1e-5f);
            UtilityCurves.Smoothstep(0.5f).Should().BeApproximately(0.5f, 1e-5f);
            UtilityCurves.Inverse(0.2f).Should().BeApproximately(0.8f, 1e-5f);
            UtilityCurves.Compensate(0.25f, 3).Should().BeGreaterThan(0.25f);

            // KinematicMotionModel
            var movingToward = new KinematicMotionModel(20f, 20f, MathF.PI, currentVelocity: new Vector3(20f, 0f, 0f), currentForward: Vector3.UnitX);
            var movingAway = new KinematicMotionModel(20f, 20f, MathF.PI, currentVelocity: new Vector3(-20f, 0f, 0f), currentForward: -Vector3.UnitX);
            var estToward = movingToward.EstimateReach(Vector3.Zero, new Vector3(100f, 0f, 0f));
            var estAway = movingAway.EstimateReach(Vector3.Zero, new Vector3(100f, 0f, 0f));
            estToward.IsReachable.Should().BeTrue();
            estAway.IsReachable.Should().BeTrue();
            estToward.EstimatedTimeSec.Should().BeLessThan(estAway.EstimatedTimeSec);
        }

        private sealed class TestBlackboard : IBtBlackboard
        {
            public float Dt { get; set; }
        }
    }
}
