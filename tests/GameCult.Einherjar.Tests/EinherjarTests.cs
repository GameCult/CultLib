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

        [TestCase("einherjar.goap", 60f)]
        [TestCase("einherjar.goap", 30f)]
        [TestCase("einherjar.utility", 60f)]
        [TestCase("einherjar.utility", 30f)]
        [TestCase("einherjar.behaviortree", 60f)]
        [TestCase("einherjar.behaviortree", 30f)]
        public void Determinism_10000Ticks_ProducesByteIdenticalIntentSequences(string brainWireName, float hz)
        {
            const int ticks = 10000;
            const int matchSeed = 133742;
            const uint actorId = 7;
            const uint teamId = 2;
            float dt = 1f / hz;

            EinherjarRegistry.Default.TryResolveWireName(brainWireName, out EinherjarBrainDescriptor? desc).Should().BeTrue();
            BrainKey key = desc!.Key;

            byte[] runA = RunBrainScenario(key, matchSeed, actorId, teamId, ticks, dt);
            byte[] runB = RunBrainScenario(key, matchSeed, actorId, teamId, ticks, dt);

            runA.Should().Equal(runB);

            // Different seed should alter trajectory/intents when orbit/patrol choices engage.
            byte[] runDiffSeed = RunBrainScenario(key, matchSeed + 1, actorId, teamId, 600, dt);
            runA.Take(runDiffSeed.Length).ToArray().Should().NotEqual(runDiffSeed);
        }

        private static byte[] RunBrainScenario(BrainKey brainKey, int matchSeed, uint actorId, uint teamId, int ticks, float dt)
        {
            IEinherjarBrain brain = EinherjarRegistry.Default.Create(brainKey);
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
            bw.Write(intent.Affordance.OntologyId);
            bw.Write(intent.Affordance.ArchetypeId);
            bw.Write(intent.Affordance.AffordanceIndex);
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
                return BuildObservation(_tick);
            }

            public EinheriAffordanceEstimate EstimateAffordance(in TacticalIntent intent)
            {
                EinheriObservation obs = BuildObservation(_tick == 0 ? 1u : _tick);
                return EinheriAffordance.Estimate(Capabilities, in intent, in obs);
            }

            private EinheriObservation BuildObservation(uint tickNumber)
            {
                var tick = new EinheriTickContext(tickNumber, 1f / 30f, tickNumber / 30f, actorId: 1, teamId: 1, matchSeed: 99);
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
                        _lastFeedback = EinheriExecutionFeedback.Blocked(
                            intent.Kind,
                            intent.TargetHandle,
                            reasonCode: 503,
                            failureReason: EinheriFailureReason.Obstructed,
                            blockerDirection: Vector3.UnitZ,
                            blockerDistanceM: 12.5f,
                            blockerHandle: 7001UL,
                            isTerminal: true);
                        return _lastFeedback;
                    }
                }

                if (intent.Kind == TacticalIntentKind.MoveTo && MotionModel != null &&
                    !MotionModel.EstimateReach(Vector3.Zero, intent.TargetPosition).IsReachable)
                {
                    _lastFeedback = EinheriExecutionFeedback.Blocked(
                        intent.Kind,
                        intent.TargetHandle,
                        reasonCode: 504,
                        failureReason: EinheriFailureReason.Unreachable,
                        isTerminal: true);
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
            fbBlocked.FailureReason.Should().Be(EinheriFailureReason.Obstructed);
            fbBlocked.BlockerDirection.Should().Be(Vector3.UnitZ);
            fbBlocked.BlockerDistanceM.Should().BeApproximately(12.5f, 1e-4f);
            fbBlocked.BlockerHandle.Should().Be(7001UL);
            fbBlocked.IsTerminal.Should().BeTrue();

            // Affordance gating checks on FakeEinheri
            actor.EstimateAffordance(intents[2]).Confidence.Should().BeGreaterThan(0.5f);
            actor.EstimateAffordance(TacticalIntent.MoveTo(new Vector3(-300f, 0f, 0f))).Should().Be(EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.Unreachable));
            actor.EstimateAffordance(TacticalIntent.EngageTarget(22UL, Vector3.Zero, Vector3.Zero)).Should().Be(EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.InvalidTarget));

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
                bearingIntent.Kind.Should().NotBe(TacticalIntentKind.EngageTarget, $"brain {desc.WireName} must not engage !CanEngage track");
                bearingIntent.Kind.Should().NotBe(TacticalIntentKind.OrbitOrFlank, $"brain {desc.WireName} must not orbit/fire on !CanEngage track");
                bearingIntent.FirePolicy.Should().Be(EinheriFirePolicy.HoldFire);

                // 2. When engageable enemy 888 is reported InvalidHandle/Blocked, brain suppresses 888 and falls back to 999.
                var obsBlocked = new EinheriObservation(
                    new EinheriTickContext(2, 1f / 30f, 0.066f, 1, 1, 42),
                    self,
                    new[] { engageableEnemy, backupObjective },
                    lastFeedback: EinheriExecutionFeedback.InvalidHandle(TacticalIntentKind.EngageTarget, 888UL));
                TacticalIntent fallbackIntent = brain.Decide(in obsBlocked);
                fallbackIntent.TargetHandle.Should().NotBe(888UL, $"brain {desc.WireName} should suppress invalidated handle 888");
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

        private enum LootVerb { LootSalvage }
        private enum DockVerb { DockRepair }

        [Test]
        public void SayCanAffordance_SmartObjectClaims_AndBeliefStateLkpSeparation_WorkAsExpected()
        {
            var builder = new SmartObjectOntologyBuilder();
            SmartObjectArchetype<LootVerb> lootArch = builder.DefineArchetype<LootVerb>(interactionRange: 5f);
            AffordanceHandle<LootVerb> lootHandle = lootArch.AddAffordance(LootVerb.LootSalvage, requiredCapabilities: EinheriCapabilities.Loot);
            SmartObjectArchetype<DockVerb> dockArch = builder.DefineArchetype<DockVerb>(interactionRange: 60f);
            AffordanceHandle<DockVerb> dockHandle = dockArch.AddAffordance(DockVerb.DockRepair);
            SmartObjectOntology ontology = builder.Build();

            SmartObjectSnapshot lootSnap = lootArch.Snapshot();
            SmartObjectSnapshot dockSnap = dockArch.Snapshot();

            var claimedLoot = new EinheriContact(
                101UL,
                EinheriContactKind.LootDrop,
                EinheriContactFlags.Visible,
                new Vector3(15f, 0f, 0f),
                valueScore: 1.0f,
                lootCategory: EinheriLootFilter.Weapon,
                smartObject: lootSnap,
                claimedByActorId: 99UL);

            var unclaimedObjective = new EinheriContact(
                102UL,
                EinheriContactKind.Objective,
                EinheriContactFlags.Visible,
                new Vector3(40f, 0f, 0f),
                valueScore: 0.7f,
                smartObject: dockSnap,
                claimedByActorId: 0UL);

            // Last Known Position (IsLiveSensed = false, PositionUncertaintyM = 35f) even if CanEngage was set
            var lkpEnemy = new EinheriContact(
                103UL,
                EinheriContactKind.HostileCombatant,
                EinheriContactFlags.CanEngage,
                new Vector3(60f, 0f, 0f),
                positionUncertaintyM: 35f,
                isLiveSensed: false);

            claimedLoot.SmartObject.Should().Be(lootSnap);
            claimedLoot.IsClaimed.Should().BeTrue();
            claimedLoot.IsClaimedByOther(actorId: 1).Should().BeTrue();
            claimedLoot.IsClaimedByOther(actorId: 99).Should().BeFalse();

            var tick = new EinheriTickContext(1, 1f / 30f, 0.033f, actorId: 1, teamId: 1, matchSeed: 7);
            var self = new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitX);

            // Affordance gating rejects loot claimed by another actor and reduces confidence on LKP uncertainty.
            var obs = new EinheriObservation(tick, self, new[] { claimedLoot, unclaimedObjective, lkpEnemy }, ontology: ontology);
            EinheriAffordance.Estimate(EinheriCapabilities.StandardGround, TacticalIntent.LootNearest(EinheriLootFilter.Weapon, 101UL), in obs)
                .Should().Be(EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.ClaimedByOther));

            EinheriAffordanceEstimate lkpAff = EinheriAffordance.Estimate(
                EinheriCapabilities.StandardGround,
                TacticalIntent.EngageTarget(103UL, lkpEnemy.Position, lkpEnemy.Position),
                in obs);
            lkpAff.Confidence.Should().BeLessThan(0.5f);

            // All built-in brains ignore loot claimed by actor 99, forward Affordance on InteractObjective,
            // and do not wall-hack fire at LKP enemy 103.
            foreach (EinherjarBrainDescriptor desc in EinherjarRegistry.Default.GetDescriptors())
            {
                IEinherjarBrain brain = desc.Factory();
                brain.Reset(7, 1, 1);

                var lkpOnlyObs = new EinheriObservation(tick, self, new[] { lkpEnemy }, ontology: ontology);
                TacticalIntent lkpIntent = brain.Decide(in lkpOnlyObs);
                lkpIntent.Kind.Should().NotBe(TacticalIntentKind.EngageTarget, $"brain {desc.WireName} must not direct-fire at non-live LKP contact");
                lkpIntent.FirePolicy.Should().Be(EinheriFirePolicy.HoldFire);

                TacticalIntent claimObsIntent = brain.Decide(in obs);
                claimObsIntent.TargetHandle.Should().NotBe(101UL, $"brain {desc.WireName} must skip smart object claimed by another actor");
                claimObsIntent.Kind.Should().Be(TacticalIntentKind.InteractObjective);
                claimObsIntent.Affordance.Should().Be((AffordanceHandle)dockHandle);
                claimObsIntent.DesiredRange.Should().Be(60f);
            }
        }

        [Test]
        public void SpatialTacticsFiniteGuards_WorkCleanly()
        {
            // NaN / Infinity safety in EvaluateTacticalCandidates & ClampGoalToZone
            var motion = new KinematicMotionModel(20f);
            var validZone = new EinheriZonePressure(true, Vector3.Zero, 100f, 50f, 0.2f);
            var nanQuery = new EinheriTacticalQuery(new Vector3(float.NaN, 0f, 0f), Vector3.Zero);
            Span<EinheriTacticalCandidate> cands = stackalloc EinheriTacticalCandidate[4];
            EinherjarSpatialTactics.EvaluateTacticalCandidates(in nanQuery, in validZone, motion, cands).Should().Be(0);

            var infZone = new EinheriZonePressure(true, new Vector3(float.PositiveInfinity, 0f, 0f), 100f, 0f, 0f);
            var validQuery = new EinheriTacticalQuery(new Vector3(20f, 0f, 0f), Vector3.Zero);
            EinherjarSpatialTactics.EvaluateTacticalCandidates(in validQuery, in infZone, motion, cands).Should().Be(0);

            Vector3 clampedNan = EinherjarSpatialTactics.ClampGoalToZone(
                new Vector3(10f, 0f, 0f),
                new Vector3(float.NaN, 0f, float.PositiveInfinity),
                in validZone,
                is3D: false);
            float.IsFinite(clampedNan.X).Should().BeTrue();
            float.IsFinite(clampedNan.Y).Should().BeTrue();
            float.IsFinite(clampedNan.Z).Should().BeTrue();
        }

        [Test]
        public void IausCompensation_And_UtilityCommitmentHysteresis_PreventActionThrashing()
        {
            // Exact Dave Mark IAUS formula: mod = 1 - 1/4 = 0.75; 0.25 + (0.75 * 0.75 * 0.25) = 0.390625
            UtilityCurves.Compensate(0.25f, 4).Should().BeApproximately(0.390625f, 1e-6f);
            UtilityCurves.CombineCompensated(new[] { 0.5f, 0.5f, 0.5f }).Should().BeApproximately(UtilityCurves.Compensate(0.125f, 3), 1e-6f);

            // Two near-tied options (Loot vs Objective) oscillate slightly every tick.
            var brainNoHyst = new UtilityEinherjarBrain(commitmentHysteresis: 0f);
            var brainWithHyst = new UtilityEinherjarBrain(commitmentHysteresis: 0.25f);
            brainNoHyst.Reset(1, 1, 1);
            brainWithHyst.Reset(1, 1, 1);

            var self = new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitX);
            int switchesNoHyst = 0;
            int switchesWithHyst = 0;
            TacticalIntentKind? prevNoHyst = null;
            TacticalIntentKind? prevWithHyst = null;

            for (uint t = 0; t < 20; t++)
            {
                bool favorLoot = (t % 2) == 0;
                var contacts = new[]
                {
                    new EinheriContact(501UL, EinheriContactKind.LootDrop, EinheriContactFlags.Visible, new Vector3(12f, 0f, 0f), valueScore: favorLoot ? 0.95f : 0.30f, lootCategory: EinheriLootFilter.Weapon),
                    new EinheriContact(502UL, EinheriContactKind.Objective, EinheriContactFlags.Visible, new Vector3(-35f, 0f, 0f), valueScore: favorLoot ? 0.40f : 0.95f)
                };

                var obs = new EinheriObservation(new EinheriTickContext(t + 1, 1f / 30f, (t + 1) / 30f, 1, 1, 1), self, contacts);
                TacticalIntent a = brainNoHyst.Decide(in obs);
                TacticalIntent b = brainWithHyst.Decide(in obs);

                if (prevNoHyst.HasValue && prevNoHyst.Value != a.Kind) switchesNoHyst++;
                if (prevWithHyst.HasValue && prevWithHyst.Value != b.Kind) switchesWithHyst++;
                prevNoHyst = a.Kind;
                prevWithHyst = b.Kind;
            }

            switchesNoHyst.Should().BeGreaterThan(5);
            switchesWithHyst.Should().Be(0);
        }

        [Test]
        public void Coordinator_EnforcesResourceClaims_AttackTokenCaps_AndDeterministicTtlExpiry()
        {
            var coord = new EinherjarCoordinator();

            // Resource claim exclusivity + refresh + release + TTL expiry
            coord.TryClaim(resourceHandle: 9001UL, actorId: 1, simTime: 10.0, ttlSec: 5.0).Should().BeTrue();
            coord.GetClaimOwner(9001UL, simTime: 12.0).Should().Be(1u);
            coord.TryClaim(resourceHandle: 9001UL, actorId: 2, simTime: 12.0, ttlSec: 5.0).Should().BeFalse();

            // Owner refresh extends TTL to 12 + 5 = 17
            coord.TryClaim(resourceHandle: 9001UL, actorId: 1, simTime: 12.0, ttlSec: 5.0).Should().BeTrue();
            coord.TryClaim(resourceHandle: 9001UL, actorId: 2, simTime: 16.9, ttlSec: 5.0).Should().BeFalse();

            // Expired at simTime = 17.0 -> actor 2 acquires
            coord.GetClaimOwner(9001UL, simTime: 17.0).Should().Be(0u);
            coord.TryClaim(resourceHandle: 9001UL, actorId: 2, simTime: 17.0, ttlSec: 3.0).Should().BeTrue();
            coord.ReleaseClaim(9001UL, actorId: 1).Should().BeFalse();
            coord.ReleaseClaim(9001UL, actorId: 2).Should().BeTrue();
            coord.GetClaimOwner(9001UL, simTime: 18.0).Should().Be(0u);

            // Attack-token pool with maxConcurrent = 2
            const uint poolId = 77u;
            coord.TryAcquireToken(poolId, actorId: 10, maxConcurrent: 2, simTime: 1.0, ttlSec: 4.0).Should().BeTrue();
            coord.TryAcquireToken(poolId, actorId: 20, maxConcurrent: 2, simTime: 1.5, ttlSec: 4.0).Should().BeTrue();
            coord.GetActiveTokenCount(poolId, simTime: 2.0).Should().Be(2);

            // 3rd actor blocked while pool is full
            coord.TryAcquireToken(poolId, actorId: 30, maxConcurrent: 2, simTime: 2.0, ttlSec: 4.0).Should().BeFalse();

            // Existing holder refreshes without consuming another slot
            coord.TryAcquireToken(poolId, actorId: 10, maxConcurrent: 2, simTime: 2.5, ttlSec: 4.0).Should().BeTrue();
            coord.GetActiveTokenCount(poolId, simTime: 2.5).Should().Be(2);

            // Actor 20 expires at t = 5.5 -> Actor 30 succeeds
            coord.TryAcquireToken(poolId, actorId: 30, maxConcurrent: 2, simTime: 5.5, ttlSec: 4.0).Should().BeTrue();
            coord.GetActiveTokenCount(poolId, simTime: 5.5).Should().Be(2);

            coord.ReleaseToken(poolId, actorId: 10).Should().BeTrue();
            coord.GetActiveTokenCount(poolId, simTime: 5.6).Should().Be(1);
        }

        [Flags]
        private enum BadFlagsEnum { None = 0, A = 1 }
        private enum TooSmallEnum { OnlyOne = 0 }
        private enum DuplicateValueEnum { First = 0, Second = 0 }
        private enum NegativeNonContigEnum { Off = -10, Standby = 5, Active = 100 }
        private enum BinarySwitchEnum { Alpha, Beta }
        private enum FourValEnum { V0, V1, V2, V3 }
        private enum ConflictTestVerb { DoA, DoB }
        private enum DupVerbA { SharedAction }
        private enum DupVerbB { SharedAction }
        private enum OverflowVerb { Ping }
        private enum StatelessPodVerb { CollectPod, KickBall }

        [Test]
        public void SmartObjectOntology_SasPacking_AndLifecycleInvariants()
        {
            // 1. Struct layout size is 12 bytes
            System.Runtime.InteropServices.Marshal.SizeOf<SmartObjectSnapshot>().Should().Be(12);

            // 2. Reject Flags, <2 values, duplicate underlying values
            var bInvalid = new SmartObjectOntologyBuilder();
            var archInvalid = bInvalid.DefineArchetype<ConflictTestVerb>();
            Action addFlags = () => archInvalid.AddStateVar<BadFlagsEnum>();
            addFlags.Should().Throw<ArgumentException>();
            Action addSmall = () => archInvalid.AddStateVar<TooSmallEnum>();
            addSmall.Should().Throw<ArgumentException>();
            Action addDup = () => archInvalid.AddStateVar<DuplicateValueEnum>();
            addDup.Should().Throw<ArgumentException>();

            // 3. Overflow > 32 packed bits throws InvalidOperationException
            var bOverflow = new SmartObjectOntologyBuilder();
            var archOverflow = bOverflow.DefineArchetype<OverflowVerb>();
            for (int i = 0; i < 16; i++)
            {
                archOverflow.AddStateVar<FourValEnum>(); // 16 * 2 = 32 bits
            }
            Action add33rd = () => archOverflow.AddStateVar<BinarySwitchEnum>();
            add33rd.Should().Throw<InvalidOperationException>();

            // 4. Non-contiguous & negative enums pack by ordinal 0..N-1; Snapshot before Build throws
            var b1 = new SmartObjectOntologyBuilder();
            b1.OntologyId.Should().NotBe(0u);
            var a1 = b1.DefineArchetype<ConflictTestVerb>(interactionRange: 4f);
            StateVar<NegativeNonContigEnum> power = a1.AddStateVar<NegativeNonContigEnum>();
            StateVar<FourValEnum> mode = a1.AddStateVar<FourValEnum>();
            power.BitWidth.Should().Be(2);
            mode.BitWidth.Should().Be(2);
            mode.BitOffset.Should().Be(2);

            Action snapBeforeBuild = () => a1.Snapshot();
            snapBeforeBuild.Should().Throw<InvalidOperationException>();

            // StatePredicate & and StateAssignment | invariants
            StatePredicate pActive = power.Is(NegativeNonContigEnum.Active);
            StatePredicate pStandby = power.Is(NegativeNonContigEnum.Standby);
            StatePredicate pMode2 = mode.Is(FourValEnum.V2);
            (StatePredicate.Empty & pActive).Should().Be(pActive);
            (pActive & StatePredicate.Empty).Should().Be(pActive);
            (pActive & pActive).Should().Be(pActive);
            StatePredicate combinedPred = pActive & pMode2;
            Action conflictPred = () => _ = pActive & pStandby;
            conflictPred.Should().Throw<ArgumentException>();

            StateAssignment sActive = power.Set(NegativeNonContigEnum.Active);
            StateAssignment sStandby = power.Set(NegativeNonContigEnum.Standby);
            StateAssignment sMode2 = mode.Set(FourValEnum.V2);
            (StateAssignment.Empty | sActive).Should().Be(sActive);
            (sActive | StateAssignment.Empty).Should().Be(sActive);
            (sActive | sActive).Should().Be(sActive);
            StateAssignment combinedAssign = sActive | sMode2;
            Action conflictAssign = () => _ = sActive | sStandby;
            conflictAssign.Should().Throw<ArgumentException>();

            a1.When(pActive, SmartObjectWorldEffects.Hazardous);
            a1.When(pMode2, SmartObjectWorldEffects.ProvidesCover);
            AffordanceHandle<ConflictTestVerb> hA = a1.AddAffordance(ConflictTestVerb.DoA, when: combinedPred, then: sStandby);

            // Stateless 0-var archetype works cleanly
            SmartObjectArchetype<StatelessPodVerb> podArch = b1.DefineArchetype<StatelessPodVerb>(interactionRange: 2.5f);
            podArch.AddAffordance(StatelessPodVerb.CollectPod);
            podArch.AddAffordance(StatelessPodVerb.KickBall);

            SmartObjectOntology ont1 = b1.Build();

            // Builder is frozen after Build()
            Action rebuild = () => b1.Build();
            rebuild.Should().Throw<InvalidOperationException>();
            Action defineAfter = () => b1.DefineArchetype<StatelessPodVerb>();
            defineAfter.Should().Throw<InvalidOperationException>();
            Action addVarAfter = () => a1.AddStateVar<BinarySwitchEnum>();
            addVarAfter.Should().Throw<InvalidOperationException>();
            Action whenAfter = () => a1.When(pActive, SmartObjectWorldEffects.None);
            whenAfter.Should().Throw<InvalidOperationException>();
            Action affAfter = () => a1.AddAffordance(ConflictTestVerb.DoB);
            affAfter.Should().Throw<InvalidOperationException>();

            // Default snapshot has ordinal 0 for omitted vars
            SmartObjectSnapshot defaultSnap = a1.Snapshot();
            defaultSnap.StateBits.Should().Be(0u);
            ont1.GetWorldEffects(defaultSnap).Should().Be(SmartObjectWorldEffects.None);
            SmartObjectSnapshot activeSnap = a1.Snapshot(combinedAssign);
            power.Read(activeSnap).Should().Be(NegativeNonContigEnum.Active);
            mode.Read(activeSnap).Should().Be(FourValEnum.V2);
            ont1.GetWorldEffects(activeSnap).Should().Be(SmartObjectWorldEffects.Hazardous | SmartObjectWorldEffects.ProvidesCover);
            ont1.CanExecute(activeSnap, hA, EinheriCapabilities.StandardGround, EinheriActorTags.None, out _).Should().BeTrue();

            SmartObjectSnapshot standbySnap = activeSnap.With(sStandby);
            power.Read(standbySnap).Should().Be(NegativeNonContigEnum.Standby);
            mode.Read(standbySnap).Should().Be(FourValEnum.V2); // untouched variable preserved

            SmartObjectSnapshot podSnap = podArch.Snapshot();
            ont1.GetWorldEffects(podSnap).Should().Be(SmartObjectWorldEffects.None);
            ont1.GetInteractionRange(podSnap).Should().Be(2.5f);

            // Cross-ontology isolation
            var b2 = new SmartObjectOntologyBuilder();
            b2.OntologyId.Should().NotBe(b1.OntologyId);
            var a2 = b2.DefineArchetype<ConflictTestVerb>();
            var p2 = a2.AddStateVar<BinarySwitchEnum>();
            SmartObjectOntology ont2 = b2.Build();
            Action crossPred = () => _ = pActive & p2.Is(BinarySwitchEnum.Beta);
            crossPred.Should().Throw<ArgumentException>();
            Action crossWith = () => _ = activeSnap.With(p2.Set(BinarySwitchEnum.Beta));
            crossWith.Should().Throw<ArgumentException>();
            Action crossEffects = () => ont2.GetWorldEffects(activeSnap);
            crossEffects.Should().Throw<ArgumentException>();

            // Global verb uniqueness enforced in Build()
            var bDup = new SmartObjectOntologyBuilder();
            bDup.DefineArchetype<DupVerbA>().AddAffordance(DupVerbA.SharedAction);
            bDup.DefineArchetype<DupVerbB>().AddAffordance(DupVerbB.SharedAction);
            Action dupBuild = () => bDup.Build();
            dupBuild.Should().Throw<InvalidOperationException>();

            // Max 64 global affordances enforced
            var bCap = new SmartObjectOntologyBuilder();
            var aCap = bCap.DefineArchetype<OverflowVerb>();
            for (int i = 0; i < SmartObjectOntologyBuilder.MaxGlobalAffordances; i++)
            {
                aCap.AddAffordance(OverflowVerb.Ping);
            }
            Action exceed64 = () => aCap.AddAffordance(OverflowVerb.Ping);
            exceed64.Should().Throw<InvalidOperationException>();
        }

        private enum DoorLockState { Unlocked, Locked }
        private enum DoorOpenState { Closed, Open }
        private enum DoorVerb { UnlockDoor, OpenDoor }

        [Test]
        public void GoapBrain_CausalBlockerReplanning_2AspectDoorChaining_AndNoKeyFallback()
        {
            var keyTag = new EinheriActorTags(1u << 0);
            var builder = new SmartObjectOntologyBuilder();
            SmartObjectArchetype<DoorVerb> doorArch = builder.DefineArchetype<DoorVerb>(interactionRange: 3.5f);
            StateVar<DoorLockState> lockVar = doorArch.AddStateVar<DoorLockState>();
            StateVar<DoorOpenState> openVar = doorArch.AddStateVar<DoorOpenState>();
            doorArch.When(openVar.Is(DoorOpenState.Closed), SmartObjectWorldEffects.BlocksNavigation);
            AffordanceHandle<DoorVerb> unlockHandle = doorArch.AddAffordance(
                DoorVerb.UnlockDoor,
                when: lockVar.Is(DoorLockState.Locked),
                then: lockVar.Set(DoorLockState.Unlocked),
                requiredActorTags: keyTag,
                cost: 1.0f);
            AffordanceHandle<DoorVerb> openHandle = doorArch.AddAffordance(
                DoorVerb.OpenDoor,
                when: lockVar.Is(DoorLockState.Unlocked) & openVar.Is(DoorOpenState.Closed),
                then: openVar.Set(DoorOpenState.Open),
                cost: 1.0f);
            SmartObjectOntology ontology = builder.Build();

            SmartObjectSnapshot doorSnap = doorArch.Snapshot(lockVar.Set(DoorLockState.Locked) | openVar.Set(DoorOpenState.Closed));
            var doorContact = new EinheriContact(
                500UL,
                EinheriContactKind.Obstacle,
                EinheriContactFlags.Visible,
                new Vector3(10f, 0f, 0f),
                smartObject: doorSnap);
            var backupObjective = new EinheriContact(
                600UL,
                EinheriContactKind.Objective,
                EinheriContactFlags.Visible,
                new Vector3(0f, 0f, 40f),
                valueScore: 0.9f);
            var lootBehindDoor = new EinheriContact(
                700UL,
                EinheriContactKind.LootDrop,
                EinheriContactFlags.Visible,
                new Vector3(25f, 0f, 0f),
                valueScore: 1.0f,
                lootCategory: EinheriLootFilter.Weapon);

            // 1. Actor WITH keyTag: LootNearest blocked by Locked+Closed Door -> UnlockDoor -> OpenDoor -> resumes LootNearest!
            var brain = new GoapEinherjarBrain();
            brain.Reset(11, 1, 1);

            var selfWithKey = new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitX, actorTags: keyTag);
            var obs1 = new EinheriObservation(
                new EinheriTickContext(1, 1f / 30f, 0.033f, 1, 1, 11),
                selfWithKey,
                new[] { doorContact, lootBehindDoor },
                ontology: ontology);
            TacticalIntent intent1 = brain.Decide(in obs1);
            intent1.Kind.Should().Be(TacticalIntentKind.LootNearest);
            intent1.TargetHandle.Should().Be(700UL);

            // Physics reports Blocked by door 500
            var obs2 = new EinheriObservation(
                new EinheriTickContext(2, 1f / 30f, 0.066f, 1, 1, 11),
                selfWithKey,
                new[] { doorContact, lootBehindDoor },
                lastFeedback: EinheriExecutionFeedback.Blocked(
                    TacticalIntentKind.LootNearest,
                    targetHandle: 700UL,
                    failureReason: EinheriFailureReason.Obstructed,
                    blockerHandle: 500UL),
                ontology: ontology);
            TacticalIntent intent2 = brain.Decide(in obs2);
            intent2.Kind.Should().Be(TacticalIntentKind.InteractObjective);
            intent2.TargetHandle.Should().Be(500UL);
            intent2.Affordance.Should().Be((AffordanceHandle)unlockHandle);
            intent2.DesiredRange.Should().Be(3.5f);

            // Door unlocks (still Closed -> still BlocksNavigation)
            doorContact = doorContact.WithSmartObject(doorContact.SmartObject.With(lockVar.Set(DoorLockState.Unlocked)));
            var obs3 = new EinheriObservation(
                new EinheriTickContext(3, 1f / 30f, 0.100f, 1, 1, 11),
                selfWithKey,
                new[] { doorContact, lootBehindDoor },
                lastFeedback: EinheriExecutionFeedback.Completed(TacticalIntentKind.InteractObjective, 500UL),
                ontology: ontology);
            TacticalIntent intent3 = brain.Decide(in obs3);
            intent3.Kind.Should().Be(TacticalIntentKind.InteractObjective);
            intent3.TargetHandle.Should().Be(500UL);
            intent3.Affordance.Should().Be((AffordanceHandle)openHandle);

            // Door opens (BlocksNavigation cleared!) -> brain resumes LootNearest 700 (not suppressed!)
            doorContact = doorContact.WithSmartObject(doorContact.SmartObject.With(openVar.Set(DoorOpenState.Open)));
            var obs4 = new EinheriObservation(
                new EinheriTickContext(4, 1f / 30f, 0.133f, 1, 1, 11),
                selfWithKey,
                new[] { doorContact, lootBehindDoor },
                lastFeedback: EinheriExecutionFeedback.Completed(TacticalIntentKind.InteractObjective, 500UL),
                ontology: ontology);
            TacticalIntent intent4 = brain.Decide(in obs4);
            intent4.Kind.Should().Be(TacticalIntentKind.LootNearest);
            intent4.TargetHandle.Should().Be(700UL);

            // 2. Actor WITHOUT keyTag: TryPlanClearEffect fails -> falls back to backupObjective 600 without looping
            var brainNoKey = new GoapEinherjarBrain();
            brainNoKey.Reset(11, 2, 1);
            var selfNoKey = new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitX, actorTags: EinheriActorTags.None);
            var lockedDoorContact = doorContact.WithSmartObject(doorSnap);
            var obsNoKey = new EinheriObservation(
                new EinheriTickContext(1, 1f / 30f, 0.033f, 2, 1, 11),
                selfNoKey,
                new[] { lockedDoorContact, lootBehindDoor, backupObjective },
                lastFeedback: EinheriExecutionFeedback.Blocked(
                    TacticalIntentKind.LootNearest,
                    targetHandle: 700UL,
                    failureReason: EinheriFailureReason.Obstructed,
                    blockerHandle: 500UL),
                ontology: ontology);
            TacticalIntent fallback = brainNoKey.Decide(in obsNoKey);
            fallback.Kind.Should().Be(TacticalIntentKind.InteractObjective);
            fallback.TargetHandle.Should().Be(600UL);

            // 3. Failure targeting blocker itself aborts unblock sub-plan cleanly + Zone escape preempts
            var brainAbort = new GoapEinherjarBrain();
            brainAbort.Reset(11, 3, 1);
            TacticalIntent enterUnblock = brainAbort.Decide(in obs2);
            enterUnblock.TargetHandle.Should().Be(500UL);

            var obsBlockerFailed = new EinheriObservation(
                new EinheriTickContext(3, 1f / 30f, 0.100f, 3, 1, 11),
                selfWithKey,
                new[] { lockedDoorContact, lootBehindDoor, backupObjective },
                lastFeedback: EinheriExecutionFeedback.Blocked(
                    TacticalIntentKind.InteractObjective,
                    targetHandle: 500UL,
                    failureReason: EinheriFailureReason.Obstructed),
                ontology: ontology);
            TacticalIntent afterAbort = brainAbort.Decide(in obsBlockerFailed);
            afterAbort.TargetHandle.Should().Be(600UL);

            // Zone escape preemption while unblock sub-plan is active
            var brainPreempt = new GoapEinherjarBrain();
            brainPreempt.Reset(11, 4, 1);
            brainPreempt.Decide(in obs2).TargetHandle.Should().Be(500UL);
            var urgentZone = new EinheriZonePressure(true, new Vector3(-50f, 0f, 0f), 20f, -5f, 1.0f, -Vector3.UnitX);
            var obsZone = new EinheriObservation(
                new EinheriTickContext(3, 1f / 30f, 0.100f, 4, 1, 11),
                selfWithKey,
                new[] { lockedDoorContact, lootBehindDoor },
                zone: urgentZone,
                ontology: ontology);
            TacticalIntent escapeIntent = brainPreempt.Decide(in obsZone);
            escapeIntent.Kind.Should().Be(TacticalIntentKind.MoveTo);
            escapeIntent.TargetHandle.Should().Be(0UL);
        }

        private enum ShutterState { Shut, Open }
        private enum ShutterVerb { OpenShutter }

        [Test]
        public void GoapBrain_MidPlanLiveMutation_AndLosShutterGenericity()
        {
            var builder = new SmartObjectOntologyBuilder();
            SmartObjectArchetype<DoorVerb> doorArch = builder.DefineArchetype<DoorVerb>(interactionRange: 3f);
            StateVar<DoorLockState> lockVar = doorArch.AddStateVar<DoorLockState>();
            StateVar<DoorOpenState> openVar = doorArch.AddStateVar<DoorOpenState>();
            doorArch.When(openVar.Is(DoorOpenState.Closed), SmartObjectWorldEffects.BlocksNavigation);
            doorArch.AddAffordance(DoorVerb.UnlockDoor, lockVar.Is(DoorLockState.Locked), lockVar.Set(DoorLockState.Unlocked));
            doorArch.AddAffordance(DoorVerb.OpenDoor, lockVar.Is(DoorLockState.Unlocked) & openVar.Is(DoorOpenState.Closed), openVar.Set(DoorOpenState.Open));

            SmartObjectArchetype<ShutterVerb> shutterArch = builder.DefineArchetype<ShutterVerb>(interactionRange: 4f);
            StateVar<ShutterState> shutterVar = shutterArch.AddStateVar<ShutterState>();
            shutterArch.When(shutterVar.Is(ShutterState.Shut), SmartObjectWorldEffects.BlocksLineOfSight);
            AffordanceHandle<ShutterVerb> openShutter = shutterArch.AddAffordance(
                ShutterVerb.OpenShutter,
                when: shutterVar.Is(ShutterState.Shut),
                then: shutterVar.Set(ShutterState.Open));

            SmartObjectOntology ontology = builder.Build();

            // 1. Mid-plan live state mutation: MoveTo blocked by Locked+Closed door, then external script opens door
            var brainMove = new GoapEinherjarBrain();
            brainMove.Reset(5, 1, 1);
            var self = new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitX);
            var zone = new EinheriZonePressure(true, new Vector3(50f, 0f, 0f), 100f, 50f, 0.1f);
            var door = new EinheriContact(
                800UL,
                EinheriContactKind.Obstacle,
                EinheriContactFlags.Visible,
                new Vector3(10f, 0f, 0f),
                smartObject: doorArch.Snapshot(lockVar.Set(DoorLockState.Locked) | openVar.Set(DoorOpenState.Closed)));

            TacticalIntent patrolMove = brainMove.Decide(new EinheriObservation(
                new EinheriTickContext(1, 1f / 30f, 0.033f, 1, 1, 5), self, new[] { door }, zone, ontology: ontology));
            patrolMove.Kind.Should().Be(TacticalIntentKind.MoveTo);

            TacticalIntent unblockStep = brainMove.Decide(new EinheriObservation(
                new EinheriTickContext(2, 1f / 30f, 0.066f, 1, 1, 5),
                self,
                new[] { door },
                zone,
                EinheriExecutionFeedback.Blocked(TacticalIntentKind.MoveTo, 0UL, failureReason: EinheriFailureReason.Obstructed, blockerHandle: 800UL),
                ontology: ontology));
            unblockStep.Kind.Should().Be(TacticalIntentKind.InteractObjective);
            unblockStep.TargetHandle.Should().Be(800UL);

            // External agent opens door directly -> brain immediately resumes exact saved MoveTo!
            door = door.WithSmartObject(door.SmartObject.With(openVar.Set(DoorOpenState.Open)));
            TacticalIntent resumedMove = brainMove.Decide(new EinheriObservation(
                new EinheriTickContext(3, 1f / 30f, 0.100f, 1, 1, 5),
                self,
                new[] { door },
                zone,
                EinheriExecutionFeedback.Accepted(TacticalIntentKind.InteractObjective, 800UL),
                ontology: ontology));
            resumedMove.Should().Be(patrolMove);

            // Mid-subplan claim by another actor aborts unblock and suppresses blocker (never resumes into closed door!)
            var brainClaimed = new GoapEinherjarBrain();
            brainClaimed.Reset(5, 1, 1);
            var closedDoor = new EinheriContact(
                801UL,
                EinheriContactKind.Obstacle,
                EinheriContactFlags.Visible,
                new Vector3(10f, 0f, 0f),
                smartObject: doorArch.Snapshot(lockVar.Set(DoorLockState.Locked) | openVar.Set(DoorOpenState.Closed)));
            var lootBehindClaimedDoor = new EinheriContact(
                802UL,
                EinheriContactKind.LootDrop,
                EinheriContactFlags.Visible,
                new Vector3(20f, 0f, 0f),
                valueScore: 1f,
                lootCategory: EinheriLootFilter.Weapon);
            var backupAfterClaim = new EinheriContact(
                803UL,
                EinheriContactKind.LootDrop,
                EinheriContactFlags.Visible,
                new Vector3(0f, 0f, 40f),
                valueScore: 0.4f,
                lootCategory: EinheriLootFilter.Salvage);

            brainClaimed.Decide(new EinheriObservation(
                new EinheriTickContext(1, 1f / 30f, 0.033f, 1, 1, 5),
                self,
                new[] { closedDoor, lootBehindClaimedDoor, backupAfterClaim },
                ontology: ontology)).TargetHandle.Should().Be(802UL);

            brainClaimed.Decide(new EinheriObservation(
                new EinheriTickContext(2, 1f / 30f, 0.066f, 1, 1, 5),
                self,
                new[] { closedDoor, lootBehindClaimedDoor, backupAfterClaim },
                lastFeedback: EinheriExecutionFeedback.Blocked(TacticalIntentKind.LootNearest, 802UL, failureReason: EinheriFailureReason.Obstructed, blockerHandle: 801UL),
                ontology: ontology)).TargetHandle.Should().Be(801UL);

            var claimedDoor = new EinheriContact(
                801UL,
                EinheriContactKind.Obstacle,
                EinheriContactFlags.Visible,
                new Vector3(10f, 0f, 0f),
                smartObject: closedDoor.SmartObject,
                claimedByActorId: 99UL);
            TacticalIntent afterClaimAbort = brainClaimed.Decide(new EinheriObservation(
                new EinheriTickContext(3, 1f / 30f, 0.100f, 1, 1, 5),
                self,
                new[] { claimedDoor, lootBehindClaimedDoor, backupAfterClaim },
                lastFeedback: EinheriExecutionFeedback.Accepted(TacticalIntentKind.InteractObjective, 801UL),
                ontology: ontology));
            afterClaimAbort.TargetHandle.Should().Be(803UL);

            // 2. LOS shutter genericity: EngageTarget blocked by NoLineOfSight -> clears BlocksLineOfSight -> resumes combat!
            var brainLos = new GoapEinherjarBrain();
            brainLos.Reset(5, 2, 1);
            var shutter = new EinheriContact(
                900UL,
                EinheriContactKind.Obstacle,
                EinheriContactFlags.Visible,
                new Vector3(15f, 0f, 0f),
                smartObject: shutterArch.Snapshot(shutterVar.Set(ShutterState.Shut)));
            var enemy = new EinheriContact(
                901UL,
                EinheriContactKind.HostileCombatant,
                EinheriContactFlags.Visible | EinheriContactFlags.CanEngage | EinheriContactFlags.HasLineOfSight,
                new Vector3(60f, 0f, 0f),
                threatScore: 0.9f);

            brainLos.Decide(new EinheriObservation(
                new EinheriTickContext(1, 1f / 30f, 0.033f, 2, 1, 5), self, new[] { shutter, enemy }, ontology: ontology))
                .TargetHandle.Should().Be(901UL);

            TacticalIntent clearShutter = brainLos.Decide(new EinheriObservation(
                new EinheriTickContext(2, 1f / 30f, 0.066f, 2, 1, 5),
                self,
                new[] { shutter, enemy },
                lastFeedback: EinheriExecutionFeedback.Blocked(
                    TacticalIntentKind.EngageTarget,
                    targetHandle: 901UL,
                    failureReason: EinheriFailureReason.NoLineOfSight,
                    blockerHandle: 900UL),
                ontology: ontology));
            clearShutter.Kind.Should().Be(TacticalIntentKind.InteractObjective);
            clearShutter.TargetHandle.Should().Be(900UL);
            clearShutter.Affordance.Should().Be((AffordanceHandle)openShutter);

            shutter = shutter.WithSmartObject(shutter.SmartObject.With(shutterVar.Set(ShutterState.Open)));
            TacticalIntent resumeCombat = brainLos.Decide(new EinheriObservation(
                new EinheriTickContext(3, 1f / 30f, 0.100f, 2, 1, 5),
                self,
                new[] { shutter, enemy },
                lastFeedback: EinheriExecutionFeedback.Completed(TacticalIntentKind.InteractObjective, 900UL),
                ontology: ontology));
            resumeCombat.TargetHandle.Should().Be(901UL);
            resumeCombat.Kind.Should().BeOneOf(TacticalIntentKind.EngageTarget, TacticalIntentKind.OrbitOrFlank);
        }

        private enum AetheriaRitualVerb { ChannelGate }
        private enum BadVerbName { _LeadingUnderscore }

        [Test]
        public void SmartObjectOntology_VerseGrammarParity_NoEchoRule_AndDomainExamples()
        {
            // Canonical verb grammar ^[a-z][a-z0-9_]{0,47}$ and role grammar ^[a-z][a-z0-9_]{0,31}$ (rejecting "actor")
            EinheriAffordanceId.IsCanonical("a").Should().BeTrue();
            EinheriAffordanceId.IsCanonical("open_docking_bay_2").Should().BeTrue();
            EinheriAffordanceId.IsCanonical(new string('a', 48)).Should().BeTrue();
            EinheriAffordanceId.IsCanonical(new string('a', 49)).Should().BeFalse();
            EinheriAffordanceId.IsCanonical("Uppercase").Should().BeFalse();
            EinheriAffordanceId.IsCanonical("_bad").Should().BeFalse();

            EinheriAffordanceId.IsValidRoleName("salvage_drone").Should().BeTrue();
            EinheriAffordanceId.IsValidRoleName("actor").Should().BeFalse();
            EinheriAffordanceId.IsValidRoleName(new string('r', 33)).Should().BeFalse();
            EinheriAffordanceId.ToSnakeCase("ChannelGate").Should().Be("channel_gate");
            EinheriAffordanceId.ToSnakeCase("MyScoutBrain").Should().Be("my_scout_brain");

            var idA = new EinheriAffordanceId("dock_repair");
            var idB = new EinheriAffordanceId("dock_repair");
            idA.Hash.Should().Be(idB.Hash).And.NotBe(0u);

            // No-echo rule: invalid author-supplied strings NEVER appear in exception messages
            const string secretBadVerb = "SECRET_BAD_VERB_99";
            const string secretBadRole = "SECRET_BAD_ROLE_88";
            Action badId = () => _ = new EinheriAffordanceId(secretBadVerb);
            badId.Should().Throw<ArgumentException>().Which.Message.Should().NotContain(secretBadVerb);

            Action badRole = () => _ = new SmartObjectRoleDef(secretBadRole);
            badRole.Should().Throw<ArgumentException>().Which.Message.Should().NotContain(secretBadRole);

            Action reservedActorRole = () => _ = new SmartObjectRoleDef("actor");
            reservedActorRole.Should().Throw<ArgumentException>();

            var bBadEnum = new SmartObjectOntologyBuilder();
            var aBadEnum = bBadEnum.DefineArchetype<BadVerbName>();
            Action badEnumVerb = () => aBadEnum.AddAffordance(BadVerbName._LeadingUnderscore);
            badEnumVerb.Should().Throw<ArgumentException>().Which.Message.Should().NotContain("_LeadingUnderscore");

            // Aetheria multi-role & RustToDust affordance setup + duplicate role rejection
            var engineerTag = new EinheriActorTags(1u << 2);
            var builder = new SmartObjectOntologyBuilder();
            SmartObjectArchetype<AetheriaRitualVerb> gateArch = builder.DefineArchetype<AetheriaRitualVerb>(interactionRange: 5f);
            Action dupRoles = () => gateArch.AddAffordance(
                AetheriaRitualVerb.ChannelGate,
                roles: new[]
                {
                    new SmartObjectRoleDef("chanter"),
                    new SmartObjectRoleDef("chanter")
                });
            dupRoles.Should().Throw<ArgumentException>();

            AffordanceHandle<AetheriaRitualVerb> channelHandle = gateArch.AddAffordance(
                AetheriaRitualVerb.ChannelGate,
                requiredCapabilities: EinheriCapabilities.InteractObjective,
                requiredActorTags: engineerTag,
                roles: new[]
                {
                    new SmartObjectRoleDef("chanter", EinheriCapabilities.InteractObjective, engineerTag),
                    new SmartObjectRoleDef("anchor", EinheriCapabilities.Move)
                });
            SmartObjectOntology ontology = builder.Build();
            ontology.TryGetAffordanceRoles(channelHandle, out ReadOnlySpan<SmartObjectRoleDef> roles).Should().BeTrue();
            roles.Length.Should().Be(2);

            var gateContact = new EinheriContact(
                333UL,
                EinheriContactKind.Objective,
                EinheriContactFlags.Visible,
                new Vector3(20f, 0f, 0f),
                smartObject: gateArch.Snapshot());
            var obsNoTag = new EinheriObservation(
                new EinheriTickContext(1, 1f / 30f, 0.033f, 1, 1, 1),
                new EinheriSelfState(Vector3.Zero, actorTags: EinheriActorTags.None),
                new[] { gateContact },
                ontology: ontology);
            EinheriAffordance.Estimate(
                EinheriCapabilities.StandardGround,
                TacticalIntent.InteractObjective(333UL, gateContact.Position, affordance: channelHandle),
                in obsNoTag).Should().Be(EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.PreconditionNotMet));

            var obsOutOfRange = new EinheriObservation(
                new EinheriTickContext(1, 1f / 30f, 0.033f, 1, 1, 1),
                new EinheriSelfState(Vector3.Zero, actorTags: engineerTag),
                new[] { gateContact },
                ontology: ontology);
            EinheriAffordance.Estimate(
                EinheriCapabilities.StandardGround,
                TacticalIntent.InteractObjective(333UL, gateContact.Position, affordance: channelHandle),
                in obsOutOfRange).Reason.Should().Be(EinheriFailureReason.OutOfRange);

            var nonSmartContact = new EinheriContact(334UL, EinheriContactKind.Objective, EinheriContactFlags.Visible, new Vector3(2f, 0f, 0f));
            var obsNoArchetype = new EinheriObservation(
                new EinheriTickContext(1, 1f / 30f, 0.033f, 1, 1, 1),
                new EinheriSelfState(Vector3.Zero, actorTags: engineerTag),
                new[] { nonSmartContact },
                ontology: ontology);
            EinheriAffordance.Estimate(
                EinheriCapabilities.StandardGround,
                TacticalIntent.InteractObjective(334UL, nonSmartContact.Position, affordance: channelHandle),
                in obsNoArchetype).Should().Be(EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.InvalidTarget));
        }

        private sealed class MyCustomScoutBrain : IEinherjarBrain
        {
            public BrainKey Key { get; }

            public MyCustomScoutBrain(BrainKey key = default)
            {
                Key = key;
            }

            public void Reset(int matchSeed, uint actorId, uint teamId) { }
            public TacticalIntent Decide(in EinheriObservation obs) => TacticalIntent.Hold();
        }

        private sealed class SecondGoapBrain : IEinherjarBrain
        {
            public BrainKey Key => default;
            public void Reset(int matchSeed, uint actorId, uint teamId) { }
            public TacticalIntent Decide(in EinheriObservation obs) => TacticalIntent.Hold();
        }

        [Test]
        public void EinherjarRegistry_TypedBrainKeys_AutoSnakeCase_AndWireResolution()
        {
            // Typed built-in keys
            GoapEinherjarBrain goap = EinherjarRegistry.Default.Create(EinherjarBrains.Goap);
            UtilityEinherjarBrain util = EinherjarRegistry.Default.Create(EinherjarBrains.Utility);
            BehaviorTreeEinherjarBrain bt = EinherjarRegistry.Default.Create(EinherjarBrains.BehaviorTree);
            goap.Key.Should().Be((BrainKey)EinherjarBrains.Goap);
            util.Key.Should().Be((BrainKey)EinherjarBrains.Utility);
            bt.Key.Should().Be((BrainKey)EinherjarBrains.BehaviorTree);

            // Wire resolution on Default
            EinherjarRegistry.Default.TryResolveWireName("goap", out EinherjarBrainDescriptor? goapDesc).Should().BeTrue();
            goapDesc!.Key.Should().Be((BrainKey)EinherjarBrains.Goap);
            EinherjarRegistry.Default.TryResolveWireName("utility", out EinherjarBrainDescriptor? utilDesc).Should().BeTrue();
            utilDesc!.WireName.Should().Be("einherjar.utility");
            EinherjarRegistry.Default.TryResolveWireName("einherjar.behaviortree", out EinherjarBrainDescriptor? btDesc).Should().BeTrue();
            btDesc!.Architecture.Should().Be(EinherjarBrainArchitecture.BehaviorTree);
            EinherjarRegistry.Default.TryResolveWireName("nonexistent", out _).Should().BeFalse();

            // Custom registration auto-derives snake_case wire name & typed BrainKey<T>
            var reg = EinherjarRegistry.CreateDefault();
            BrainKey<MyCustomScoutBrain> scoutKey = reg.Register(() => new MyCustomScoutBrain());
            scoutKey.WireName.Should().Be("my_custom_scout_brain");
            scoutKey.Architecture.Should().Be(EinherjarBrainArchitecture.Custom);
            MyCustomScoutBrain createdScout = reg.Create(scoutKey);
            createdScout.Should().NotBeNull();
            BrainKey untypedKey = scoutKey;
            reg.Create(untypedKey).Should().BeOfType<MyCustomScoutBrain>();

            // Unique architecture resolution succeeds when only one brain has that architecture,
            // and returns false when ambiguous across multiple brains of the same architecture.
            var uniqueArchReg = new EinherjarRegistry();
            uniqueArchReg.Register(() => new MyCustomScoutBrain(), EinherjarBrainArchitecture.Goap, wireName: "custom.scout");
            uniqueArchReg.TryResolveWireName("goap", out EinherjarBrainDescriptor? uniqueGoap).Should().BeTrue();
            uniqueGoap!.WireName.Should().Be("custom.scout");

            uniqueArchReg.Register(() => new SecondGoapBrain(), EinherjarBrainArchitecture.Goap);
            uniqueArchReg.TryResolveWireName("goap", out _).Should().BeFalse();

            // Colliding wire name with different CLR brain type throws
            Action collide = () => reg.Register(() => new SecondGoapBrain(), wireName: "my_custom_scout_brain");
            collide.Should().Throw<ArgumentException>();
        }

        [Test]
        public void ZeroAllocation_HotPath_Proof()
        {
            var keyTag = new EinheriActorTags(1u << 0);
            var builder = new SmartObjectOntologyBuilder();
            SmartObjectArchetype<DoorVerb> doorArch = builder.DefineArchetype<DoorVerb>(interactionRange: 3f);
            StateVar<DoorLockState> lockVar = doorArch.AddStateVar<DoorLockState>();
            StateVar<DoorOpenState> openVar = doorArch.AddStateVar<DoorOpenState>();
            doorArch.When(openVar.Is(DoorOpenState.Closed), SmartObjectWorldEffects.BlocksNavigation);
            AffordanceHandle<DoorVerb> unlockHandle = doorArch.AddAffordance(
                DoorVerb.UnlockDoor,
                lockVar.Is(DoorLockState.Locked),
                lockVar.Set(DoorLockState.Unlocked),
                requiredActorTags: keyTag);
            doorArch.AddAffordance(
                DoorVerb.OpenDoor,
                lockVar.Is(DoorLockState.Unlocked) & openVar.Is(DoorOpenState.Closed),
                openVar.Set(DoorOpenState.Open));
            SmartObjectOntology ontology = builder.Build();

            SmartObjectSnapshot lockedDoor = doorArch.Snapshot(lockVar.Set(DoorLockState.Locked) | openVar.Set(DoorOpenState.Closed));
            StateAssignment unlockDelta = lockVar.Set(DoorLockState.Unlocked);

            var contacts = new[]
            {
                new EinheriContact(500UL, EinheriContactKind.Obstacle, EinheriContactFlags.Visible, new Vector3(10f, 0f, 0f), smartObject: lockedDoor),
                new EinheriContact(700UL, EinheriContactKind.LootDrop, EinheriContactFlags.Visible, new Vector3(25f, 0f, 0f), valueScore: 1f, lootCategory: EinheriLootFilter.Weapon)
            };
            var self = new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitX, actorTags: keyTag);
            var brain = new GoapEinherjarBrain();
            brain.Reset(1, 1, 1);

            Span<AffordanceHandle> planBuf = stackalloc AffordanceHandle[8];
            var tick = new EinheriTickContext(1, 1f / 30f, 0.033f, 1, 1, 1);
            var feedback = EinheriExecutionFeedback.Blocked(
                TacticalIntentKind.LootNearest,
                targetHandle: 700UL,
                failureReason: EinheriFailureReason.Obstructed,
                blockerHandle: 500UL);
            var interactIntent = TacticalIntent.InteractObjective(500UL, new Vector3(10f, 0f, 0f), affordance: unlockHandle);

            // Warm up JIT before measuring
            for (int w = 0; w < 4; w++)
            {
                _ = ontology.GetWorldEffects(lockedDoor);
                _ = ontology.CanExecute(lockedDoor, unlockHandle, EinheriCapabilities.StandardGround, keyTag, out _);
                _ = lockedDoor.With(unlockDelta);
                _ = ontology.TryPlanClearEffect(lockedDoor, SmartObjectWorldEffects.BlocksNavigation, EinheriCapabilities.StandardGround, keyTag, planBuf, out _);
                var warmObs = new EinheriObservation(tick, self, contacts, lastFeedback: feedback, ontology: ontology);
                _ = EinheriAffordance.Estimate(EinheriCapabilities.StandardGround, in interactIntent, in warmObs);
                brain.Reset(1, 1, 1);
                _ = brain.Decide(in warmObs);
            }

            brain.Reset(1, 1, 1);
            long before = GC.GetAllocatedBytesForCurrentThread();

            for (int i = 0; i < 100; i++)
            {
                _ = ontology.GetWorldEffects(lockedDoor);
                _ = ontology.CanExecute(lockedDoor, unlockHandle, EinheriCapabilities.StandardGround, keyTag, out _);
                _ = lockedDoor.With(unlockDelta);
                _ = ontology.TryPlanClearEffect(lockedDoor, SmartObjectWorldEffects.BlocksNavigation, EinheriCapabilities.StandardGround, keyTag, planBuf, out _);
                var obs = new EinheriObservation(tick, self, contacts, lastFeedback: feedback, ontology: ontology);
                _ = EinheriAffordance.Estimate(EinheriCapabilities.StandardGround, in interactIntent, in obs);
                _ = brain.Decide(in obs);
            }

            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            allocated.Should().Be(0L);
        }

        [Test]
        public void ProjectilesInheritVelocity_FalseByDefault_DoesNotDeflectStationaryTargetAim()
        {
            var selfPos = Vector3.Zero;
            var selfVel = new Vector3(60f, 0f, 0f);
            var targetPos = new Vector3(0f, 0f, 80f);
            var contacts = new[]
            {
                new EinheriContact(
                    101UL,
                    EinheriContactKind.HostileCombatant,
                    EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage,
                    targetPos,
                    velocity: Vector3.Zero,
                    aimPosition: targetPos,
                    healthRatio: 1f,
                    threatScore: 1f)
            };

            // Default ProjectilesInheritVelocity == false: stationary target aim must stay at targetPos.
            var nonInertialSelf = new EinheriSelfState(
                selfPos,
                selfVel,
                Vector3.UnitZ,
                maxWeaponRange: 200f,
                preferredRange: 80f,
                projectileSpeed: 200f);
            nonInertialSelf.ProjectilesInheritVelocity.Should().BeFalse();

            var brain = new UtilityEinherjarBrain();
            brain.Reset(1, 1, 1);
            var obsNonInertial = new EinheriObservation(new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1), nonInertialSelf, contacts);
            TacticalIntent intentNonInertial = brain.Decide(in obsNonInertial);
            Vector3 aimNonInertial = intentNonInertial.Kind == TacticalIntentKind.OrbitOrFlank
                ? intentNonInertial.SecondaryPosition
                : intentNonInertial.TargetPosition;
            aimNonInertial.X.Should().BeApproximately(0f, 1e-3f);
            aimNonInertial.Z.Should().BeApproximately(80f, 1e-3f);

            // ProjectilesInheritVelocity == true: aim leads against shooter velocity (-selfVel * t).
            var inertialSelf = new EinheriSelfState(
                selfPos,
                selfVel,
                Vector3.UnitZ,
                maxWeaponRange: 200f,
                preferredRange: 80f,
                projectileSpeed: 200f,
                projectilesInheritVelocity: true);
            brain.Reset(1, 1, 1);
            var obsInertial = new EinheriObservation(new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1), inertialSelf, contacts);
            TacticalIntent intentInertial = brain.Decide(in obsInertial);
            Vector3 aimInertial = intentInertial.Kind == TacticalIntentKind.OrbitOrFlank
                ? intentInertial.SecondaryPosition
                : intentInertial.TargetPosition;
            aimInertial.X.Should().BeLessThan(-10f);
        }

        [TestCase(60f)]
        [TestCase(120f)]
        public void UtilityBrain_HealthyActor_EngagesZeroThreatLiveEnemy_OverZeroValueLootAndBearingTrack(float enemyDist)
        {
            var self = new EinheriSelfState(
                Vector3.Zero,
                Vector3.Zero,
                Vector3.UnitX,
                healthRatio: 1f,
                maxWeaponRange: 120f,
                preferredRange: 75f);
            var contacts = new[]
            {
                new EinheriContact(
                    1001UL,
                    EinheriContactKind.HostileCombatant,
                    EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage,
                    new Vector3(enemyDist, 0f, 0f),
                    healthRatio: 1f,
                    threatScore: 0f,
                    isLiveSensed: true),
                new EinheriContact(
                    2001UL,
                    EinheriContactKind.LootDrop,
                    EinheriContactFlags.Visible,
                    new Vector3(0f, 0f, 20f),
                    valueScore: 0f),
                new EinheriContact(
                    3001UL,
                    EinheriContactKind.HostileCombatant,
                    EinheriContactFlags.BearingOnly,
                    new Vector3(-50f, 0f, 0f),
                    positionUncertaintyM: float.PositiveInfinity,
                    isLiveSensed: false)
            };

            var brain = new UtilityEinherjarBrain();
            brain.Reset(42, 1, 1);
            var obs = new EinheriObservation(new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 42), self, contacts);
            TacticalIntent intent = brain.Decide(in obs);

            intent.Kind.Should().BeOneOf(TacticalIntentKind.EngageTarget, TacticalIntentKind.OrbitOrFlank);
            intent.TargetHandle.Should().Be(1001UL);
        }

        [Test]
        public void GoapBrain_HealthyHullOverheated_VentsHeatInsteadOfDeadlocking()
        {
            var self = new EinheriSelfState(
                Vector3.Zero,
                Vector3.Zero,
                Vector3.UnitX,
                healthRatio: 0.85f,
                heatOrResourceLoad: 0.92f,
                maxWeaponRange: 120f,
                preferredRange: 60f);
            var contacts = new[]
            {
                new EinheriContact(
                    1001UL,
                    EinheriContactKind.HostileCombatant,
                    EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage,
                    new Vector3(60f, 0f, 0f),
                    healthRatio: 1f,
                    threatScore: 0.5f,
                    isLiveSensed: true)
            };

            var brain = new GoapEinherjarBrain();
            brain.Reset(1, 1, 1);
            var obs = new EinheriObservation(new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1), self, contacts);
            TacticalIntent intent = brain.Decide(in obs);

            intent.Kind.Should().BeOneOf(TacticalIntentKind.RetreatAndRepair, TacticalIntentKind.MoveTo);
            intent.FirePolicy.Should().Be(EinheriFirePolicy.HoldFire);

            // Also when NO enemies exist, healthy-hull overheated bot vents heat instead of patrolling/idling.
            brain.Reset(2, 1, 1);
            var noEnemySelf = new EinheriSelfState(
                Vector3.Zero,
                Vector3.Zero,
                Vector3.UnitX,
                healthRatio: 0.9f,
                heatOrResourceLoad: 0.95f);
            var obsNoEnemy = new EinheriObservation(new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 2), noEnemySelf, ReadOnlySpan<EinheriContact>.Empty);
            TacticalIntent noEnemyIntent = brain.Decide(in obsNoEnemy);
            noEnemyIntent.ReasonCode.Should().Be(11u);
            noEnemyIntent.FirePolicy.Should().Be(EinheriFirePolicy.HoldFire);
        }

        [Test]
        public void UtilityBrain_NanHealth_DoesNotTriggerEmergencyRetreat()
        {
            var self = new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitX, healthRatio: float.NaN, heatOrResourceLoad: 0f);
            var brain = new UtilityEinherjarBrain();
            brain.Reset(1, 1, 1);
            var obs = new EinheriObservation(new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1), self, ReadOnlySpan<EinheriContact>.Empty);
            TacticalIntent intent = brain.Decide(in obs);
            intent.Kind.Should().NotBe(TacticalIntentKind.RetreatAndRepair);
        }

        [Test]
        public void AlternatingBlockedAndInProgressFeedback_DoesNotOscillateSideSignWithinCooldown()
        {
            var bt = new BehaviorTreeEinherjarBrain();
            bt.Reset(7, 1, 1);
            var self = new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitX, maxWeaponRange: 120f, preferredRange: 50f);
            var enemy = new[]
            {
                new EinheriContact(99UL, EinheriContactKind.HostileCombatant, EinheriContactFlags.Visible | EinheriContactFlags.CanEngage, new Vector3(50f, 0f, 0f), isLiveSensed: true)
            };

            float? prevZ = null;
            int signFlips = 0;
            for (int t = 0; t < 20; t++)
            {
                var fb = (t % 2 == 0)
                    ? EinheriExecutionFeedback.Blocked(TacticalIntentKind.OrbitOrFlank, targetHandle: 99UL, ageSec: 0f)
                    : new EinheriExecutionFeedback(TacticalIntentKind.OrbitOrFlank, EinheriIntentStatus.InProgress, targetHandle: 99UL);
                var obs = new EinheriObservation(new EinheriTickContext((uint)t, 1f / 60f, t / 60f, 1, 1, 7), self, enemy, lastFeedback: fb);
                TacticalIntent intent = bt.Decide(in obs);
                if (prevZ.HasValue && MathF.Sign(intent.TargetPosition.Z) != MathF.Sign(prevZ.Value) && MathF.Abs(intent.TargetPosition.Z) > 0.1f)
                {
                    signFlips++;
                }
                if (MathF.Abs(intent.TargetPosition.Z) > 0.1f)
                {
                    prevZ = intent.TargetPosition.Z;
                }
            }
            signFlips.Should().BeLessThanOrEqualTo(1, "alternating Blocked/InProgress ticks must not flip SideSign more than once per 1.0s cooldown");
        }

        [Test]
        public void GoapPlanner_RejectsInvalidCosts_UsesAdmissibleHeuristic_AndTerminatesSafely()
        {
            Span<byte> plan = stackalloc byte[8];
            var negOps = new[] { new GoapOperator(1, 0u, 0u, 1u, 0u, -0.5f) };
            Action actNeg = () =>
            {
                Span<byte> p = stackalloc byte[8];
                GoapPlanner.Plan(0u, 1u, negOps, 4, p);
            };
            actNeg.Should().Throw<ArgumentOutOfRangeException>();

            var nanOps = new[] { new GoapOperator(1, 0u, 0u, 1u, 0u, float.NaN) };
            Action actNan = () =>
            {
                Span<byte> p = stackalloc byte[8];
                GoapPlanner.Plan(0u, 1u, nanOps, 4, p);
            };
            actNan.Should().Throw<ArgumentOutOfRangeException>();

            // Admissible multi-step optimal plan selection (cheaper 2-step path cost 2.0 beats 1-step cost 5.0).
            var ops = new[]
            {
                new GoapOperator(1, 0u, 0u, 1u, 0u, 5.0f),
                new GoapOperator(2, 0u, 0u, 2u, 0u, 1.0f),
                new GoapOperator(3, 2u, 0u, 1u, 0u, 1.0f)
            };
            int len = GoapPlanner.Plan(0u, 1u, ops, 4, plan);
            len.Should().Be(2);
            plan[0].Should().Be(2);
            plan[1].Should().Be(3);

            // Zero-cost cycle graph must terminate cleanly without infinite reopening.
            var cycleOps = new[]
            {
                new GoapOperator(1, 0u, 0u, 2u, 4u, 0f),
                new GoapOperator(2, 2u, 0u, 4u, 2u, 0f)
            };
            GoapPlanner.Plan(0u, 8u, cycleOps, 8, plan).Should().BeGreaterThanOrEqualTo(0);
        }

        [Test]
        public void AffordanceEstimate_NonFinitePositions_AreNotExecutable()
        {
            var self = new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitX);
            var nanEnemy = new EinheriContact(
                1001UL,
                EinheriContactKind.HostileCombatant,
                EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage,
                new Vector3(float.NaN, 0f, 0f));
            var nanObj = new EinheriContact(
                2001UL,
                EinheriContactKind.Objective,
                EinheriContactFlags.Visible,
                new Vector3(float.PositiveInfinity, 0f, 0f));
            var obs = new EinheriObservation(new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1), self, new[] { nanEnemy, nanObj });

            EinheriAffordanceEstimate engageEst = EinheriAffordance.Estimate(
                EinheriCapabilities.StandardGround,
                TacticalIntent.EngageTarget(1001UL, Vector3.Zero, Vector3.Zero),
                in obs);
            engageEst.IsExecutable.Should().BeFalse();
            engageEst.Confidence.Should().Be(0f);

            EinheriAffordanceEstimate moveEst = EinheriAffordance.Estimate(
                EinheriCapabilities.StandardGround,
                TacticalIntent.MoveTo(new Vector3(float.NaN, 0f, 0f)),
                in obs);
            moveEst.IsExecutable.Should().BeFalse();
            moveEst.Confidence.Should().Be(0f);

            EinheriAffordanceEstimate objEst = EinheriAffordance.Estimate(
                EinheriCapabilities.StandardGround,
                TacticalIntent.InteractObjective(2001UL, Vector3.Zero),
                in obs);
            objEst.IsExecutable.Should().BeFalse();
            objEst.Confidence.Should().Be(0f);
        }

        [Test]
        public void HighFrictionFixes_Registry_BlockedMemory_StickySideSign_Logistic_AndZoneClamps()
        {
            // 1. Registry.Create(EinherjarBrains.Policy) fails clearly explaining CompiledPolicy requirement.
            Action createPolicy = () => EinherjarRegistry.Default.Create(EinherjarBrains.Policy);
            createPolicy.Should().Throw<InvalidOperationException>().WithMessage("*CompiledPolicy*");

            // 2. UtilityCurves.Logistic negative steepness is monotonically decreasing.
            UtilityCurves.Logistic(0f, -10f, 0.5f).Should().BeApproximately(1f, 1e-4f);
            UtilityCurves.Logistic(1f, -10f, 0.5f).Should().BeApproximately(0f, 1e-4f);
            UtilityCurves.Logistic(0.2f, -10f, 0.5f).Should().BeGreaterThan(UtilityCurves.Logistic(0.8f, -10f, 0.5f));

            // 3. ClampGoalToZone with SafeRadius < 1f clamps inside SafeRadius (to SafeCenter when margin >= SafeRadius).
            var tinyZone = new EinheriZonePressure(true, new Vector3(10f, 0f, 10f), safeRadius: 0.5f, signedDistanceToEdge: -5f, urgency: 1f);
            Vector3 clamped = EinherjarSpatialTactics.ClampGoalToZone(Vector3.Zero, new Vector3(50f, 0f, 50f), in tinyZone, is3D: false, margin: 5f);
            Vector3.Distance(clamped, tinyZone.SafeCenter).Should().BeLessThanOrEqualTo(0.5f + 1e-4f);

            // Negative zone.Urgency must not turn out-of-zone penalty into a reward.
            var negUrgencyZone = new EinheriZonePressure(true, Vector3.Zero, safeRadius: 20f, signedDistanceToEdge: -10f, urgency: -5f);
            var query = new EinheriTacticalQuery(new Vector3(0f, 0f, 0f), new Vector3(30f, 0f, 0f), desiredRange: 10f);
            Span<EinheriTacticalCandidate> cands = stackalloc EinheriTacticalCandidate[4];
            int count = EinherjarSpatialTactics.EvaluateTacticalCandidates(in query, in negUrgencyZone, KinematicMotionModel.FromSelf(new EinheriSelfState(Vector3.Zero)), cands);
            count.Should().BeGreaterThan(0);
            Vector3.Distance(cands[0].Position, Vector3.Zero).Should().BeLessThanOrEqualTo(20f);

            // 4. Sticky blocked feedback must NOT flip SideSign every tick.
            var bt = new BehaviorTreeEinherjarBrain();
            bt.Reset(7, 1, 1);
            var self = new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitX, maxWeaponRange: 120f, preferredRange: 50f);
            var enemy = new[]
            {
                new EinheriContact(99UL, EinheriContactKind.HostileCombatant, EinheriContactFlags.Visible | EinheriContactFlags.CanEngage, new Vector3(50f, 0f, 0f), isLiveSensed: true)
            };
            var stickyBlocked = EinheriExecutionFeedback.Blocked(TacticalIntentKind.OrbitOrFlank, targetHandle: 99UL, ageSec: 0.1f);
            float? prevZ = null;
            int signFlips = 0;
            for (int t = 0; t < 10; t++)
            {
                var fb = new EinheriExecutionFeedback(
                    stickyBlocked.LastIntentKind,
                    stickyBlocked.Status,
                    targetHandle: 99UL,
                    ageSec: 0.1f + t * 0.016f);
                var obs = new EinheriObservation(new EinheriTickContext((uint)t, 1f / 60f, t / 60f, 1, 1, 7), self, enemy, lastFeedback: fb);
                TacticalIntent intent = bt.Decide(in obs);
                if (prevZ.HasValue && MathF.Sign(intent.TargetPosition.Z) != MathF.Sign(prevZ.Value) && MathF.Abs(intent.TargetPosition.Z) > 0.1f)
                {
                    signFlips++;
                }
                if (MathF.Abs(intent.TargetPosition.Z) > 0.1f)
                {
                    prevZ = intent.TargetPosition.Z;
                }
            }
            signFlips.Should().Be(0, "sticky blocked feedback across consecutive ticks must not oscillate orbit side every tick");

            // 5. BlockedHandleMemory evicts soonest-expiring slot (not always slot 3).
            var btMem = new BehaviorTreeEinherjarBrain();
            btMem.Reset(1, 1, 1);
            var fiveEnemies = new[]
            {
                new EinheriContact(1UL, EinheriContactKind.HostileCombatant, EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage, new Vector3(40f, 0f, 0f)),
                new EinheriContact(2UL, EinheriContactKind.HostileCombatant, EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage, new Vector3(50f, 0f, 0f)),
                new EinheriContact(3UL, EinheriContactKind.HostileCombatant, EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage, new Vector3(60f, 0f, 0f)),
                new EinheriContact(4UL, EinheriContactKind.HostileCombatant, EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage, new Vector3(70f, 0f, 0f)),
                new EinheriContact(5UL, EinheriContactKind.HostileCombatant, EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage, new Vector3(80f, 0f, 0f))
            };
            // Suppress 1 (8s), 2 (2s), 3 (8s), 4 (8s) across 0.5s ticks, then suppress 5 (8s): slot 2 (shortest remaining!) must be evicted, NOT slot 4!
            btMem.Decide(new EinheriObservation(new EinheriTickContext(1, 0.5f, 0.5f, 1, 1, 1), self, fiveEnemies, lastFeedback: EinheriExecutionFeedback.InvalidHandle(TacticalIntentKind.EngageTarget, 1UL)));
            btMem.Decide(new EinheriObservation(new EinheriTickContext(2, 0.5f, 1.0f, 1, 1, 1), self, fiveEnemies, lastFeedback: EinheriExecutionFeedback.Blocked(TacticalIntentKind.EngageTarget, 2UL)));
            btMem.Decide(new EinheriObservation(new EinheriTickContext(3, 0.5f, 1.5f, 1, 1, 1), self, fiveEnemies, lastFeedback: EinheriExecutionFeedback.InvalidHandle(TacticalIntentKind.EngageTarget, 3UL)));
            btMem.Decide(new EinheriObservation(new EinheriTickContext(4, 0.5f, 2.0f, 1, 1, 1), self, fiveEnemies, lastFeedback: EinheriExecutionFeedback.InvalidHandle(TacticalIntentKind.EngageTarget, 4UL)));
            TacticalIntent after5 = btMem.Decide(new EinheriObservation(new EinheriTickContext(5, 0.1f, 2.1f, 1, 1, 1), self, fiveEnemies, lastFeedback: EinheriExecutionFeedback.InvalidHandle(TacticalIntentKind.EngageTarget, 5UL)));
            after5.TargetHandle.Should().Be(2UL, "soonest-expiring handle 2 should be evicted before long-suppressed handle 4");
        }

        [Test]
        public void Round2Fixes_LowHullLoot_RetreatAwayFromThreat_HighHeatHoldFire_NaNGuards_AndCausalDepth()
        {
            // 1. GoapEinherjarBrain: low hull (< 0.32f) retreats instead of chasing loot (FactHealthyHull required on ActLootNearest),
            //    retreats away from nearest hostile threat instead of (0, 0, 0), and holds fire when heat >= 0.85f.
            var goap = new GoapEinherjarBrain();
            goap.Reset(1, 1, 1);
            var selfPos = new Vector3(100f, 0f, 100f);
            var enemyPos = new Vector3(120f, 0f, 100f);
            var lootPos = new Vector3(105f, 0f, 100f);
            var contacts = new[]
            {
                new EinheriContact(10UL, EinheriContactKind.HostileCombatant,
                    EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage,
                    enemyPos, threatScore: 1f, isLiveSensed: true),
                new EinheriContact(20UL, EinheriContactKind.LootDrop, EinheriContactFlags.Visible, lootPos, valueScore: 1f)
            };
            var lowHullSelf = new EinheriSelfState(
                selfPos, Vector3.Zero, Vector3.UnitX,
                healthRatio: 0.2f, shieldOrArmorRatio: 0f, heatOrResourceLoad: 0.88f,
                maxSpeed: 20f, is3D: false, canFire: true);
            var lowHullObs = new EinheriObservation(new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1), lowHullSelf, contacts);
            TacticalIntent goapIntent = goap.Decide(in lowHullObs);
            goapIntent.Kind.Should().Be(TacticalIntentKind.RetreatAndRepair);
            goapIntent.TargetPosition.X.Should().BeLessThan(selfPos.X, "must retreat away from enemy at +X, not toward (0,0,0)");
            goapIntent.FirePolicy.Should().Be(EinheriFirePolicy.HoldFire, "high heat >= 0.85f during GOAP retreat must hold fire");

            // 2. BehaviorTreeEinherjarBrain: retreats away from threat and holds fire when heat >= 0.90f.
            var bt = new BehaviorTreeEinherjarBrain();
            bt.Reset(1, 1, 1);
            var hotSelf = new EinheriSelfState(
                selfPos, Vector3.Zero, Vector3.UnitX,
                healthRatio: 0.9f, shieldOrArmorRatio: 1f, heatOrResourceLoad: 0.91f,
                maxSpeed: 20f, is3D: false, canFire: true);
            var hotObs = new EinheriObservation(new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1), hotSelf, contacts);
            TacticalIntent btIntent = bt.Decide(in hotObs);
            btIntent.Kind.Should().Be(TacticalIntentKind.RetreatAndRepair);
            btIntent.TargetPosition.X.Should().BeLessThan(selfPos.X);
            btIntent.FirePolicy.Should().Be(EinheriFirePolicy.HoldFire);

            // 2b. BehaviorTreeEinherjarBrain: NaN HeatOrResourceLoad also triggers safe heat retreat with HoldFire,
            //     and 2D retreat with zero separation + vertical-only Forward falls back cleanly to +X.
            var nanHeatSelf = new EinheriSelfState(
                selfPos, Vector3.Zero, Vector3.UnitY,
                healthRatio: 0.9f, shieldOrArmorRatio: 1f, heatOrResourceLoad: float.NaN,
                maxSpeed: 20f, is3D: false, canFire: true);
            var samePosContacts = new[]
            {
                new EinheriContact(10UL, EinheriContactKind.HostileCombatant,
                    EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage,
                    selfPos, threatScore: 1f, isLiveSensed: true)
            };
            TacticalIntent btNanHeat = bt.Decide(new EinheriObservation(new EinheriTickContext(2, 1f / 60f, 0.1f, 1, 1, 1), nanHeatSelf, samePosContacts));
            btNanHeat.Kind.Should().Be(TacticalIntentKind.RetreatAndRepair);
            btNanHeat.FirePolicy.Should().Be(EinheriFirePolicy.HoldFire);
            float.IsFinite(btNanHeat.TargetPosition.X).Should().BeTrue();
            btNanHeat.TargetPosition.X.Should().BeGreaterThan(selfPos.X);

            // 3. UtilityEinherjarBrain: retreats away from threat instead of (0, 0, 0) and sanitizes NaN Zone.Urgency.
            var utility = new UtilityEinherjarBrain();
            utility.Reset(1, 1, 1);
            var critHullSelf = new EinheriSelfState(
                selfPos, Vector3.Zero, Vector3.UnitX,
                healthRatio: 0.05f, shieldOrArmorRatio: 0f, heatOrResourceLoad: 0.88f,
                maxSpeed: 20f, is3D: false, canFire: true);
            var critHullObs = new EinheriObservation(new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1), critHullSelf, contacts);
            TacticalIntent utilRetreat = utility.Decide(in critHullObs);
            utilRetreat.Kind.Should().Be(TacticalIntentKind.RetreatAndRepair);
            utilRetreat.TargetPosition.X.Should().BeLessThan(selfPos.X);

            var nanUrgencyZone = new EinheriZonePressure(
                true, new Vector3(0f, 0f, 0f), safeRadius: 50f, signedDistanceToEdge: -10f, urgency: float.NaN);
            var zoneObs = new EinheriObservation(
                new EinheriTickContext(2, 1f / 60f, 0.1f, 1, 1, 1),
                new EinheriSelfState(new Vector3(100f, 0f, 0f), Vector3.Zero, Vector3.UnitX, healthRatio: 1f),
                ReadOnlySpan<EinheriContact>.Empty,
                nanUrgencyZone);
            TacticalIntent utilZone = utility.Decide(in zoneObs);
            utilZone.Kind.Should().Be(TacticalIntentKind.MoveTo, "NaN Zone.Urgency must not poison edgeRisk to 0");

            // 4. KinematicMotionModel: NaN currentVelocity / currentForward must not produce NaN EstimatedTimeSec.
            var nanVelSelf = new EinheriSelfState(
                Vector3.Zero,
                new Vector3(float.NaN, 0f, 0f),
                new Vector3(float.NaN, 0f, 1f),
                maxSpeed: 20f,
                maxAccel: 40f);
            EinheriReachEstimate reach = KinematicMotionModel.FromSelf(in nanVelSelf).EstimateReach(Vector3.Zero, new Vector3(40f, 0f, 0f));
            reach.IsReachable.Should().BeTrue();
            float.IsFinite(reach.EstimatedTimeSec).Should().BeTrue();

            // 5. EinheriAffordance: enforces UsesDiscontinuousJump on LootNearest & InteractObjective, and guards NaN MaxWeaponRange / RiskCost.
            var jumpMotion = new FixedReachMotionModel(EinheriReachEstimate.Reachable(1f, float.NaN, usesDiscontinuousJump: true));
            var lootContact = new EinheriContact(30UL, EinheriContactKind.LootDrop, EinheriContactFlags.Visible, new Vector3(10f, 0f, 0f));
            var objContact = new EinheriContact(40UL, EinheriContactKind.Objective, EinheriContactFlags.Visible, new Vector3(10f, 0f, 0f));
            var enemyFar = new EinheriContact(50UL, EinheriContactKind.HostileCombatant,
                EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage,
                new Vector3(500f, 0f, 0f), isLiveSensed: true);
            var nanRangeSelf = new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitX, maxWeaponRange: float.NaN);
            var affObs = new EinheriObservation(
                new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1),
                nanRangeSelf,
                new[] { lootContact, objContact, enemyFar },
                motion: jumpMotion);

            EinheriAffordance.Estimate(EinheriCapabilities.StandardGround, TacticalIntent.LootNearest(preferredHandle: 30UL), in affObs)
                .Reason.Should().Be(EinheriFailureReason.UnsupportedCapability);
            EinheriAffordance.Estimate(EinheriCapabilities.StandardGround, TacticalIntent.InteractObjective(40UL, objContact.Position), in affObs)
                .Reason.Should().Be(EinheriFailureReason.UnsupportedCapability);
            EinheriAffordanceEstimate jumpAllowed = EinheriAffordance.Estimate(
                EinheriCapabilities.StandardGround | EinheriCapabilities.DiscontinuousJump,
                TacticalIntent.LootNearest(preferredHandle: 30UL),
                in affObs);
            jumpAllowed.IsExecutable.Should().BeTrue();
            float.IsFinite(jumpAllowed.Confidence).Should().BeTrue();
            EinheriAffordance.Estimate(EinheriCapabilities.StandardGround, TacticalIntent.EngageTarget(50UL, enemyFar.Position, enemyFar.Position), in affObs)
                .Reason.Should().Be(EinheriFailureReason.OutOfRange);

            // 6. BtCooldown: NaN or negative Dt must not permanently disable cooldown.
            int childCalls = 0;
            var cd = new BtCooldown<TestBlackboard>(1.0f, new BtAction<TestBlackboard>(_ => { childCalls++; return BtStatus.Success; }));
            var bb = new TestBlackboard { Dt = 0.25f };
            cd.Tick(bb).Should().Be(BtStatus.Success);
            bb.Dt = float.NaN;
            cd.Tick(bb).Should().Be(BtStatus.Failure);
            bb.Dt = -5.0f;
            cd.Tick(bb).Should().Be(BtStatus.Failure);
            bb.Dt = 0.5f;
            cd.Tick(bb).Should().Be(BtStatus.Failure, "remaining cooldown (1.0 - 0.5 = 0.5) must still be active");
            childCalls.Should().Be(1);

            // 7. SmartObjectOntology.TryPlanClearEffect: cheaper deeper path to intermediate state must NOT clobber shallower path needed within maxDepth.
            var ontBuilder = new SmartObjectOntologyBuilder();
            var gateArch = ontBuilder.DefineArchetype<PlanTestVerb>(interactionRange: 4f);
            var stepVar = gateArch.AddStateVar<PlanTestState>();
            gateArch.When(stepVar.Is(PlanTestState.A), SmartObjectWorldEffects.BlocksNavigation);
            gateArch.When(stepVar.Is(PlanTestState.B), SmartObjectWorldEffects.BlocksNavigation);
            gateArch.When(stepVar.Is(PlanTestState.C), SmartObjectWorldEffects.BlocksNavigation);
            var aToC = gateArch.AddAffordance(PlanTestVerb.DirectToC, when: stepVar.Is(PlanTestState.A), then: stepVar.Set(PlanTestState.C), cost: 5f);
            var aToB = gateArch.AddAffordance(PlanTestVerb.StepB, when: stepVar.Is(PlanTestState.A), then: stepVar.Set(PlanTestState.B), cost: 0.5f);
            var bToC = gateArch.AddAffordance(PlanTestVerb.StepC, when: stepVar.Is(PlanTestState.B), then: stepVar.Set(PlanTestState.C), cost: 0.5f);
            var cToClear = gateArch.AddAffordance(PlanTestVerb.ClearFromC, when: stepVar.Is(PlanTestState.C), then: stepVar.Set(PlanTestState.Clear), cost: 1f);
            SmartObjectOntology ont = ontBuilder.Build();
            SmartObjectSnapshot startSnap = gateArch.Snapshot(stepVar.Set(PlanTestState.A));
            Span<AffordanceHandle> planBuf = stackalloc AffordanceHandle[2];
            // Path A->B->C->Clear has depth 3 (exceeds outPlan.Length 2), while A->C->Clear has depth 2!
            // B->C reaches C at depth 2 with lower cost (1.0 < 5.0), so depth-keying must keep A->C (depth 1) alive to reach Clear at depth 2.
            bool planned = ont.TryPlanClearEffect(
                startSnap,
                SmartObjectWorldEffects.BlocksNavigation,
                EinheriCapabilities.StandardGround,
                default,
                planBuf,
                out int planLen);
            planned.Should().BeTrue("depth-2 plan (DirectToC -> ClearFromC) must remain discoverable despite cheaper depth-2 detour to C");
            planLen.Should().Be(2);
            planBuf[0].Should().Be((AffordanceHandle)aToC);
            planBuf[1].Should().Be((AffordanceHandle)cToClear);
        }

        [Test]
        public void Round3_UtilityCurves_VectorNormalizeOverflow_NanContactHealth_AndUtilityReadiness()
        {
            // 1. UtilityCurves: Inverse(NaN) == 0f and wide-range Normalize computes in double without +Inf span overflow.
            UtilityCurves.Inverse(float.NaN).Should().Be(0f);
            UtilityCurves.Inverse(float.NaN, slope: 2f, offset: 0.5f).Should().Be(0f);
            UtilityCurves.Normalize(0f, -1e38f, 1e38f).Should().BeApproximately(0.5f, 1e-5f);
            UtilityCurves.Normalize(5e37f, -1e38f, 1e38f).Should().BeApproximately(0.75f, 1e-5f);

            // 2. BuiltinBrainHelpers.Sense: NaN HealthRatio on a hostile contact must NOT drop the contact.
            var nanEnemy = new EinheriContact(
                701UL,
                EinheriContactKind.HostileCombatant,
                EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage,
                new Vector3(40f, 0f, 0f),
                healthRatio: float.NaN,
                threatScore: 0.5f,
                isLiveSensed: true);
            var obsNanEnemy = new EinheriObservation(
                new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1),
                new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitX),
                new[] { nanEnemy });
            var utility = new UtilityEinherjarBrain();
            utility.Reset(1, 1, 1);
            TacticalIntent nanEnemyIntent = utility.Decide(in obsNanEnemy);
            nanEnemyIntent.Kind.Should().BeOneOf(TacticalIntentKind.EngageTarget, TacticalIntentKind.OrbitOrFlank);
            nanEnemyIntent.TargetHandle.Should().Be(701UL);

            // 3. Huge finite vectors (>= 1e19f) must not overflow LengthSquared() to +Inf and yield NaN.
            // Zone escape with huge EscapeDirection:
            var hugeZoneObs = new EinheriObservation(
                new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1),
                new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitX),
                ReadOnlySpan<EinheriContact>.Empty,
                new EinheriZonePressure(
                    hasActiveZone: true,
                    safeCenter: Vector3.Zero,
                    safeRadius: 500f,
                    signedDistanceToEdge: -10f,
                    urgency: 0.9f,
                    escapeDirection: new Vector3(1e20f, 0f, 1e20f)));
            utility.Reset(1, 1, 1);
            TacticalIntent zoneEscape = utility.Decide(in hugeZoneObs);
            float.IsFinite(zoneEscape.TargetPosition.X).Should().BeTrue();
            float.IsFinite(zoneEscape.TargetPosition.Z).Should().BeTrue();
            zoneEscape.TargetPosition.X.Should().BeGreaterThan(0f);

            // Ordnance evade with huge position offset:
            var hugeOrdObs = new EinheriObservation(
                new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1),
                new EinheriSelfState(new Vector3(1e20f, 0f, 0f), Vector3.Zero, Vector3.UnitX),
                new[]
                {
                    new EinheriContact(700UL, EinheriContactKind.OrdnanceThreat, EinheriContactFlags.Visible, new Vector3(-1e20f, 0f, 0f), isLiveSensed: true)
                });
            TacticalIntent ordRetreat = utility.Decide(in hugeOrdObs);
            float.IsFinite(ordRetreat.TargetPosition.X).Should().BeTrue();
            float.IsFinite(ordRetreat.TargetPosition.Z).Should().BeTrue();

            var goap = new GoapEinherjarBrain();
            goap.Reset(1, 1, 1);
            var hugeBlockerFeedback = EinheriExecutionFeedback.Blocked(
                TacticalIntentKind.MoveTo,
                targetHandle: 10UL,
                failureReason: EinheriFailureReason.Obstructed,
                blockerDirection: new Vector3(1e20f, 0f, 1e20f),
                blockerDistanceM: 5f,
                isTerminal: false);
            var hugeBlockerObs = new EinheriObservation(
                new EinheriTickContext(2, 1f / 60f, 0.1f, 1, 1, 1),
                new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitX),
                ReadOnlySpan<EinheriContact>.Empty,
                lastFeedback: hugeBlockerFeedback);
            TacticalIntent goapFallback = goap.Decide(in hugeBlockerObs);
            float.IsFinite(goapFallback.TargetPosition.X).Should().BeTrue();
            float.IsFinite(goapFallback.TargetPosition.Z).Should().BeTrue();

            // PolicyBrain RetreatAndRepair away from huge-coordinate hostile must remain finite.
            var policySpec = new GameCult.Einherjar.Policy.EinherjarPolicySpec
            {
                Branches = new[]
                {
                    new GameCult.Einherjar.Policy.PolicyBranchSpec
                    {
                        Name = "retreat",
                        Action = GameCult.Einherjar.Policy.PolicyActionSpec.RetreatAndRepair()
                    }
                }
            };
            GameCult.Einherjar.Policy.EinherjarPolicyCompiler.TryCompile(policySpec, out var policyCompiled, out _).Should().BeTrue();
            var policyBrain = new GameCult.Einherjar.Policy.EinherjarPolicyBrain(policyCompiled);
            policyBrain.Reset(1, 1, 1);
            var hugeHostile = new EinheriContact(
                702UL,
                EinheriContactKind.HostileCombatant,
                EinheriContactFlags.Visible | EinheriContactFlags.CanEngage,
                new Vector3(1e20f, 0f, 0f),
                isLiveSensed: true);
            var policyHugeObs = new EinheriObservation(
                new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1),
                new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitX),
                new[] { hugeHostile });
            TacticalIntent policyRetreat = policyBrain.Decide(in policyHugeObs);
            policyRetreat.Kind.Should().Be(TacticalIntentKind.RetreatAndRepair);
            float.IsFinite(policyRetreat.TargetPosition.X).Should().BeTrue();
            float.IsFinite(policyRetreat.TargetPosition.Z).Should().BeTrue();

            // 4. UtilityEinherjarBrain: critical hull / max heat / !CanFire must not dive into EngageEnemy over RetreatAndRepair.
            var engagedSelf = new EinheriSelfState(
                Vector3.Zero, Vector3.Zero, Vector3.UnitX,
                healthRatio: 1.0f, heatOrResourceLoad: 0f, maxWeaponRange: 120f, preferredRange: 60f, canFire: true);
            var closeEnemy = new EinheriContact(
                703UL,
                EinheriContactKind.HostileCombatant,
                EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage,
                new Vector3(60f, 0f, 0f),
                healthRatio: 0.4f,
                threatScore: 1.0f,
                isLiveSensed: true);

            // Commit to combat on tick 1 so commitment hysteresis is active.
            utility.Reset(1, 1, 1);
            utility.Decide(new EinheriObservation(new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1), engagedSelf, new[] { closeEnemy }))
                .Kind.Should().BeOneOf(TacticalIntentKind.EngageTarget, TacticalIntentKind.OrbitOrFlank);

            // Drop hull to critical 0.15 -> must switch to RetreatAndRepair despite commitment hysteresis.
            var critSelf = new EinheriSelfState(
                Vector3.Zero, Vector3.Zero, Vector3.UnitX,
                healthRatio: 0.15f, heatOrResourceLoad: 0f, maxWeaponRange: 120f, preferredRange: 60f, canFire: true);
            utility.Decide(new EinheriObservation(new EinheriTickContext(2, 1f / 60f, 0.1f, 1, 1, 1), critSelf, new[] { closeEnemy }))
                .Kind.Should().Be(TacticalIntentKind.RetreatAndRepair);

            // Reset & re-commit, then overheat to 0.96 -> must switch to RetreatAndRepair.
            utility.Reset(1, 1, 1);
            utility.Decide(new EinheriObservation(new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1), engagedSelf, new[] { closeEnemy }))
                .Kind.Should().BeOneOf(TacticalIntentKind.EngageTarget, TacticalIntentKind.OrbitOrFlank);
            var hotSelf = new EinheriSelfState(
                Vector3.Zero, Vector3.Zero, Vector3.UnitX,
                healthRatio: 1.0f, heatOrResourceLoad: 0.96f, maxWeaponRange: 120f, preferredRange: 60f, canFire: false);
            utility.Decide(new EinheriObservation(new EinheriTickContext(2, 1f / 60f, 0.1f, 1, 1, 1), hotSelf, new[] { closeEnemy }))
                .Kind.Should().Be(TacticalIntentKind.RetreatAndRepair);

            // With !CanFire and nearby loot, unarmed bot prefers LootNearest over diving into EngageEnemy.
            utility.Reset(1, 1, 1);
            var unarmedSelf = new EinheriSelfState(
                Vector3.Zero, Vector3.Zero, Vector3.UnitX,
                healthRatio: 1.0f, heatOrResourceLoad: 0f, maxWeaponRange: 120f, preferredRange: 60f, canFire: false);
            var nearbyLoot = new EinheriContact(
                704UL,
                EinheriContactKind.LootDrop,
                EinheriContactFlags.Visible,
                new Vector3(15f, 0f, 0f),
                valueScore: 0.9f,
                lootCategory: EinheriLootFilter.Weapon,
                isLiveSensed: true);
            utility.Decide(new EinheriObservation(new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1), unarmedSelf, new[] { closeEnemy, nearbyLoot }))
                .Kind.Should().Be(TacticalIntentKind.LootNearest);
        }

        [Test]
        public void BuiltinBrains_NanOrNonFiniteHealthRatio_FailsClosedToRetreatAcrossAllThreeArchitectures()
        {
            var selfPos = new Vector3(100f, 0f, 100f);
            var enemy = new EinheriContact(
                10UL,
                EinheriContactKind.HostileCombatant,
                EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage,
                new Vector3(130f, 0f, 100f),
                threatScore: 1f,
                isLiveSensed: true);
            var repair = new EinheriContact(
                20UL,
                EinheriContactKind.RepairPickup,
                EinheriContactFlags.Visible,
                new Vector3(60f, 0f, 100f));

            foreach (float badHealth in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
            {
                var badHealthSelf = new EinheriSelfState(
                    selfPos,
                    Vector3.Zero,
                    Vector3.UnitX,
                    healthRatio: badHealth,
                    shieldOrArmorRatio: 1f,
                    heatOrResourceLoad: 0f,
                    maxSpeed: 20f,
                    maxWeaponRange: 120f,
                    preferredRange: 55f,
                    is3D: false,
                    canFire: true);
                var obsWithEnemyOnly = new EinheriObservation(
                    new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1),
                    badHealthSelf,
                    new[] { enemy });
                var obsWithRepair = new EinheriObservation(
                    new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1),
                    badHealthSelf,
                    new[] { enemy, repair });

                foreach (IEinherjarBrain brain in new IEinherjarBrain[]
                {
                    new UtilityEinherjarBrain(),
                    new GoapEinherjarBrain(),
                    new BehaviorTreeEinherjarBrain()
                })
                {
                    brain.Reset(1, 1, 1);
                    TacticalIntent intentNoRepair = brain.Decide(in obsWithEnemyOnly);
                    intentNoRepair.Kind.Should().Be(
                        TacticalIntentKind.RetreatAndRepair,
                        $"{brain.GetType().Name} must fail closed on non-finite HealthRatio={badHealth}");
                    float.IsFinite(intentNoRepair.TargetPosition.X).Should().BeTrue();
                    float.IsFinite(intentNoRepair.TargetPosition.Z).Should().BeTrue();

                    brain.Reset(1, 1, 1);
                    TacticalIntent intentWithRepair = brain.Decide(in obsWithRepair);
                    intentWithRepair.Kind.Should().Be(
                        TacticalIntentKind.RetreatAndRepair,
                        $"{brain.GetType().Name} must fail closed with repair pickup on non-finite HealthRatio={badHealth}");
                    intentWithRepair.TargetHandle.Should().Be(repair.HandleId);
                }
            }
        }

        [Test]
        public void BuiltinBrains_NonFiniteHealthRatio_OverridesGoapUnblockSubPlan_AndUtilityCommitmentHysteresis()
        {
            var selfPos = new Vector3(100f, 0f, 100f);
            var enemy = new EinheriContact(
                10UL,
                EinheriContactKind.HostileCombatant,
                EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage,
                new Vector3(130f, 0f, 100f),
                threatScore: 1f,
                isLiveSensed: true);

            // 1. UtilityEinherjarBrain: even with huge custom commitmentHysteresis committed to EngageEnemy,
            //    non-finite HealthRatio must suppress commitment bonus on non-retreat actions and choose RetreatAndRepair.
            var utility = new UtilityEinherjarBrain(commitmentHysteresis: 5.0f);
            utility.Reset(1, 1, 1);
            var healthySelf = new EinheriSelfState(
                selfPos, Vector3.Zero, Vector3.UnitX,
                healthRatio: 1.0f, heatOrResourceLoad: 0f,
                maxSpeed: 20f, maxWeaponRange: 120f, preferredRange: 55f, is3D: false, canFire: true);
            utility.Decide(new EinheriObservation(new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1), healthySelf, new[] { enemy }))
                .Kind.Should().BeOneOf(TacticalIntentKind.EngageTarget, TacticalIntentKind.OrbitOrFlank);

            var nanSelf = new EinheriSelfState(
                selfPos, Vector3.Zero, Vector3.UnitX,
                healthRatio: float.NaN, heatOrResourceLoad: 0f,
                maxSpeed: 20f, maxWeaponRange: 120f, preferredRange: 55f, is3D: false, canFire: true);
            utility.Decide(new EinheriObservation(new EinheriTickContext(2, 1f / 60f, 0.1f, 1, 1, 1), nanSelf, new[] { enemy }))
                .Kind.Should().Be(TacticalIntentKind.RetreatAndRepair);

            // 2. GoapEinherjarBrain: both Blocked feedback triggering a blocker-clear sub-plan AND an active _hasUnblockSubPlan
            //    must be preempted/cleared when HealthRatio is non-finite.
            var ontBuilder = new SmartObjectOntologyBuilder();
            var gateArch = ontBuilder.DefineArchetype<PlanTestVerb>(interactionRange: 4f);
            var gateVar = gateArch.AddStateVar<PlanTestState>();
            gateArch.When(gateVar.Is(PlanTestState.A), SmartObjectWorldEffects.BlocksNavigation);
            gateArch.AddAffordance(PlanTestVerb.DirectToC, when: gateVar.Is(PlanTestState.A), then: gateVar.Set(PlanTestState.Clear), cost: 1f);
            SmartObjectOntology ont = ontBuilder.Build();
            SmartObjectSnapshot gateSnap = gateArch.Snapshot(gateVar.Set(PlanTestState.A));

            var blocker = new EinheriContact(
                55UL,
                EinheriContactKind.Objective,
                EinheriContactFlags.Visible,
                new Vector3(110f, 0f, 100f),
                smartObject: gateSnap);
            var blockedFeedback = EinheriExecutionFeedback.Blocked(
                TacticalIntentKind.MoveTo,
                targetHandle: 10UL,
                failureReason: EinheriFailureReason.Obstructed,
                blockerHandle: 55UL);

            // Case 2a: fresh Blocked feedback with NaN HealthRatio must not enter blocker-interact sub-plan.
            var goap = new GoapEinherjarBrain();
            goap.Reset(1, 1, 1);
            goap.Decide(new EinheriObservation(
                    new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1),
                    nanSelf,
                    new[] { enemy, blocker },
                    lastFeedback: blockedFeedback,
                    ontology: ont))
                .Kind.Should().Be(TacticalIntentKind.RetreatAndRepair);

            // Case 2b: active _hasUnblockSubPlan started while healthy must clear when HealthRatio becomes NaN.
            goap.Reset(1, 1, 1);
            goap.Decide(new EinheriObservation(
                    new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1),
                    healthySelf,
                    new[] { enemy, blocker },
                    lastFeedback: blockedFeedback,
                    ontology: ont))
                .Kind.Should().Be(TacticalIntentKind.InteractObjective);
            goap.Decide(new EinheriObservation(
                    new EinheriTickContext(2, 1f / 60f, 0.1f, 1, 1, 1),
                    nanSelf,
                    new[] { enemy, blocker },
                    ontology: ont))
                .Kind.Should().Be(TacticalIntentKind.RetreatAndRepair);
        }

        private enum PlanTestState { A, B, C, Clear }
        private enum PlanTestVerb { DirectToC, StepB, StepC, ClearFromC }

        private sealed class FixedReachMotionModel : IEinheriMotionModel
        {
            private readonly EinheriReachEstimate _reach;
            public FixedReachMotionModel(EinheriReachEstimate reach) => _reach = reach;
            public EinheriReachEstimate EstimateReach(Vector3 from, Vector3 to) => _reach;
            public bool HasLineOfSight(Vector3 from, Vector3 to) => true;
        }

        private sealed class TestBlackboard : IBtBlackboard
        {
            public float Dt { get; set; }
        }
    }
}
