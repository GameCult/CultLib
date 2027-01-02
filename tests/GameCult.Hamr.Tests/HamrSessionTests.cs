using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;
using FluentAssertions;
using GameCult.Einherjar;
using GameCult.Einherjar.BuiltinBrains;
using NUnit.Framework;

namespace GameCult.Hamr.Tests
{
    [TestFixture]
    public sealed class HamrSessionTests
    {
        private string _tempDir = string.Empty;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "hamr-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                {
                    Directory.Delete(_tempDir, recursive: true);
                }
            }
            catch
            {
            }
        }

        private enum HamrDockState { Undocked, Docked }
        private enum HamrDockVerb { Dock }
        private enum HamrBarrierState { Closed, Open }
        private enum HamrBarrierVerb { Repair }
        private enum HamrTerminalVerb { HackTerminal }

        [Test]
        public void EndToEnd_HeadlessSession_DrivesIntentAffordanceBrainRawDevOpAndQuit()
        {
            var builder = new SmartObjectOntologyBuilder();
            SmartObjectArchetype<HamrDockVerb> dockArch = builder.DefineArchetype<HamrDockVerb>(interactionRange: 25f);
            StateVar<HamrDockState> dockVar = dockArch.AddStateVar<HamrDockState>();
            AffordanceHandle<HamrDockVerb> dockHandle = dockArch.AddAffordance(
                HamrDockVerb.Dock,
                when: dockVar.Is(HamrDockState.Undocked),
                then: dockVar.Set(HamrDockState.Docked));

            SmartObjectArchetype<HamrBarrierVerb> barrierArch = builder.DefineArchetype<HamrBarrierVerb>(interactionRange: 5f);
            StateVar<HamrBarrierState> barrierVar = barrierArch.AddStateVar<HamrBarrierState>();
            barrierArch.When(barrierVar.Is(HamrBarrierState.Closed), SmartObjectWorldEffects.BlocksNavigation);
            barrierArch.AddAffordance(
                HamrBarrierVerb.Repair,
                when: barrierVar.Is(HamrBarrierState.Closed),
                then: barrierVar.Set(HamrBarrierState.Open));

            SmartObjectOntology ontology = builder.Build();
            SmartObjectSnapshot dockSnap = dockArch.Snapshot(dockVar.Set(HamrDockState.Undocked));
            SmartObjectSnapshot barrierSnap = barrierArch.Snapshot(barrierVar.Set(HamrBarrierState.Closed));

            var actor = new FakeEinheriActor(ontology, dockHandle, dockSnap, barrierSnap);
            var host = new FakeHamrHost(actor, ontology);

            var options = new HamrSessionOptions(_tempDir)
            {
                InitialSettleFrames = 2,
                WindowEndSettleFrames = 1,
                EnableVideoEncoding = false,
                MaxObservationContacts = 8
            };
            var session = new HamrSession(
                host,
                options,
                EinherjarRegistry.Default,
                new FfmpegFrameRecorder(probeOnInit: false));

            session.BeginSession();
            session.IsSimulationPaused.Should().BeTrue();
            session.Phase.Should().Be(HamrSessionPhase.SettlingInitial);

            // Settle initial frames -> ready.json + state_0000.json
            PumpUntilPhase(session, host, HamrSessionPhase.IdleWaitingForCommand, simDt: 1.0 / 60.0);

            string readyPath = Path.Combine(_tempDir, "ready.json");
            File.Exists(readyPath).Should().BeTrue();
            Directory.GetFiles(_tempDir, "*.tmp").Should().BeEmpty();

            var ready = JsonSerializer.Deserialize<HamrReadyState>(
                File.ReadAllText(readyPath),
                HamrJson.SerializerOptions)!;
            ready.Step.Should().Be(0);
            ready.ActorId.Should().Be(101u);
            ready.RegisteredBrains.Should().Contain(EinherjarBrains.Goap.WireName);
            ready.RegisteredAffordances.Should().Contain(new[] { "dock", "repair" });

            // Step 1: Intent(MoveTo) -> verify movement, AffordanceEstimate, and structured blocker feedback
            WriteStepCommand(1, new HamrStepCommand
            {
                DurationS = 0.5,
                CaptureFps = 10.0,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto
                {
                    Kind = TacticalIntentKind.MoveTo,
                    Position = new[] { 40f, 0f, 0f },
                    SpeedBias = 1.0f,
                    ToleranceM = 1.5f
                }
            });

            HamrStepState state1 = RunStepAndReadState(session, host, 1, simDt: 1.0 / 60.0);
            state1.Step.Should().Be(1);
            state1.Mode.Should().Be(HamrMode.Intent);
            state1.IsRawProbe.Should().BeFalse();
            state1.ActiveIntentKind.Should().Be(TacticalIntentKind.MoveTo);
            state1.AffordanceEstimate.Should().NotBeNull();
            state1.AffordanceEstimate!.Confidence.Should().BeGreaterThan(0f);
            state1.ExecutionFeedback.Should().NotBeNull();
            state1.ExecutionFeedback!.Status.Should().Be(EinheriIntentStatus.Blocked);
            state1.ExecutionFeedback.FailureReason.Should().Be(EinheriFailureReason.Obstructed);
            state1.ExecutionFeedback.BlockerHandle.Should().Be(9001UL);
            state1.ExecutionFeedback.BlockerDistanceM.Should().BeApproximately(4.5f, 1e-4f);
            state1.ExecutionFeedback.BlockerDirection.Should().BeEquivalentTo(new[] { 1f, 0f, 0f });
            state1.ExecutionFeedback.IsTerminal.Should().BeFalse();
            state1.ObservationSummary.Should().NotBeNull();
            state1.ObservationSummary!.Contacts.Should().NotBeEmpty();
            state1.ObservationSummary.Contacts[0].HandleId.Should().BeOneOf(2001UL, 2002UL, 9001UL);
            state1.ClipPath.Should().BeNull();
            state1.LastFramePath.Should().BeNull();

            // Step 2: Intent(InteractObjective w/ canonical affordance "dock") -> verify AffordanceHandle & HamrContactDto projection
            WriteStepCommand(2, new HamrStepCommand
            {
                DurationS = 0.25,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto
                {
                    Kind = TacticalIntentKind.InteractObjective,
                    TargetHandle = 2001UL,
                    Position = new[] { 15f, 0f, 0f },
                    AffordanceName = "dock"
                }
            });

            HamrStepState state2 = RunStepAndReadState(session, host, 2, simDt: 1.0 / 60.0);
            state2.ActiveIntentKind.Should().Be(TacticalIntentKind.InteractObjective);
            state2.IsRawProbe.Should().BeFalse();
            actor.LastExecutedIntent.Affordance.Should().Be((AffordanceHandle)dockHandle);
            state2.ExecutionFeedback!.Status.Should().Be(EinheriIntentStatus.Completed);
            var dockContact = state2.ObservationSummary!.Contacts.Should().ContainSingle(c => c.HandleId == 2001UL).Subject;
            dockContact.IsLiveSensed.Should().BeTrue();
            dockContact.PositionUncertaintyM.Should().Be(0f);
            dockContact.ArchetypeName.Should().Be(nameof(HamrDockVerb));
            dockContact.ActiveStates.Should().Contain("hamr_dock_state=undocked");
            dockContact.AvailableAffordances.Should().Contain("dock");
            dockContact.ClaimedByActorId.Should().Be(0UL);

            string state2Json = File.ReadAllText(Path.Combine(_tempDir, "state_0002.json"));
            state2Json.Should().Contain("\"archetype_name\"");
            state2Json.Should().Contain("\"active_states\"");
            state2Json.Should().Contain("\"available_affordances\"");

            // Step 3: Brain("goap", duration=2.0s) -> verify GoapEinherjarBrain drives ticks
            WriteStepCommand(3, new HamrStepCommand
            {
                DurationS = 2.0,
                Mode = HamrMode.Brain,
                BrainId = "goap"
            });

            HamrStepState state3 = RunStepAndReadState(session, host, 3, simDt: 1.0 / 30.0);
            state3.Mode.Should().Be(HamrMode.Brain);
            state3.IsRawProbe.Should().BeFalse();
            state3.ActiveBrainId.Should().Be(EinherjarBrains.Goap.WireName);
            state3.SimTimeS.Should().BeGreaterThanOrEqualTo(2.7);
            actor.ExecutedIntents.Count.Should().BeGreaterThan(50);
            // Enemy contact 2002 is live, engageable, and has LOS, so GOAP should engage or flank/attack it.
            state3.ActiveIntentKind.Should().BeOneOf(
                TacticalIntentKind.EngageTarget,
                TacticalIntentKind.OrbitOrFlank,
                TacticalIntentKind.InteractObjective);

            // Step 4: Raw(probe) -> verify IsRawProbe=true and RawOverride forwarded 1:1
            WriteStepCommand(4, new HamrStepCommand
            {
                DurationS = 0.2,
                Mode = HamrMode.Raw,
                Raw = new HamrRawInputDto
                {
                    Throttle = 0.8f,
                    Steer = -0.25f,
                    Vertical = 0.5f,
                    Fire = true,
                    Boost = true
                }
            });

            HamrStepState state4 = RunStepAndReadState(session, host, 4, simDt: 1.0 / 60.0);
            state4.Mode.Should().Be(HamrMode.Raw);
            state4.IsRawProbe.Should().BeTrue();
            state4.ActiveBrainId.Should().BeNull();
            state4.ActiveIntentKind.Should().Be(TacticalIntentKind.RawOverride);
            actor.LastExecutedIntent.Kind.Should().Be(TacticalIntentKind.RawOverride);
            actor.LastExecutedIntent.RawInput.MoveAxis.Should().Be(new Vector3(-0.25f, 0.5f, 0.8f));
            actor.LastExecutedIntent.RawInput.PrimaryFire.Should().Be(1f);
            actor.LastExecutedIntent.RawInput.ActionMask.Should().Be(1u);

            // Step 5: DevOp(teleport) -> verify applied ONLY via IHamrHost.ApplyDevOp, never via IEinheri
            int executedCountBeforeDevOp = actor.ExecutedIntents.Count;
            WriteStepCommand(5, new HamrStepCommand
            {
                DurationS = 0.0,
                LookYawDeg = 45f,
                LookPitchDeg = -10f,
                CameraMode = "chase",
                DevOps = new List<HamrDevOp>
                {
                    new HamrDevOp
                    {
                        Teleport = new[] { 250f, 12f, -80f },
                        SwapArchetype = "vanguard_v2"
                    }
                }
            });

            HamrStepState state5 = RunStepAndReadState(session, host, 5, simDt: 1.0 / 60.0);
            host.AppliedDevOps.Should().HaveCount(1);
            host.AppliedDevOps[0].Teleport.Should().Equal(250f, 12f, -80f);
            host.AppliedDevOps[0].SwapArchetype.Should().Be("vanguard_v2");
            host.LastCameraMode.Should().Be("chase");
            actor.ExecutedIntents.Count.Should().Be(executedCountBeforeDevOp);
            state5.ObservationSummary!.Self.Position.Should().Equal(250f, 12f, -80f);

            // Step 6: Quit -> verify clean Done transition and RequestQuit(0)
            WriteStepCommand(6, new HamrStepCommand
            {
                DurationS = 0.0,
                Quit = true
            });

            HamrStepState state6 = RunStepAndReadState(session, host, 6, simDt: 1.0 / 60.0, expectedEndPhase: HamrSessionPhase.Done);
            state6.Quit.Should().BeTrue();
            host.QuitExitCode.Should().Be(0);
            session.Phase.Should().Be(HamrSessionPhase.Done);

            // Confirm no leftover .tmp files anywhere in session dir
            Directory.GetFiles(_tempDir, "*.tmp", SearchOption.AllDirectories).Should().BeEmpty();
        }

        [Test]
        public void IntentDto_MapsSnakeCaseAndCamelCaseAndUnresolvedAffordanceCleanly()
        {
            const string json = """
                {
                  "duration_s": 1.5,
                  "mode": "intent",
                  "intent": {
                    "kind": "interact_objective",
                    "target_handle": 42,
                    "position": [10.0, 2.0, -5.0],
                    "affordance_name": "hack_terminal",
                    "fire_policy": "burst"
                  }
                }
                """;

            HamrStepCommand cmd = JsonSerializer.Deserialize<HamrStepCommand>(json, HamrJson.SerializerOptions)!;
            cmd.Mode.Should().Be(HamrMode.Intent);
            cmd.Intent.Should().NotBeNull();
            cmd.Intent!.Kind.Should().Be(TacticalIntentKind.InteractObjective);

            var builder = new SmartObjectOntologyBuilder();
            SmartObjectArchetype<HamrTerminalVerb> termArch = builder.DefineArchetype<HamrTerminalVerb>(interactionRange: 3f);
            AffordanceHandle<HamrTerminalVerb> hackHandle = termArch.AddAffordance(HamrTerminalVerb.HackTerminal);
            SmartObjectOntology ontology = builder.Build();

            TacticalIntent intent = cmd.Intent.ToTacticalIntent(ontology, preferredRange: 50f, out string? unresolved);
            unresolved.Should().BeNull();
            intent.TargetHandle.Should().Be(42UL);
            intent.TargetPosition.Should().Be(new Vector3(10f, 2f, -5f));
            intent.Affordance.Should().Be((AffordanceHandle)hackHandle);
            intent.FirePolicy.Should().Be(EinheriFirePolicy.Burst);

            cmd.Intent.AffordanceName = "unknown_action";
            TacticalIntent intentMissing = cmd.Intent.ToTacticalIntent(ontology, preferredRange: 50f, out string? unresolvedMissing);
            unresolvedMissing.Should().Be("unknown_action");
            intentMissing.Affordance.IsValid.Should().BeFalse();
        }

        [Test]
        public void FfmpegFrameRecorder_GracefullyNoOpsWhenNoFramesOrDisabled()
        {
            var disabled = new FfmpegFrameRecorder(probeOnInit: false);
            disabled.IsAvailable.Should().BeFalse();
            disabled.TryMuxFramesToMp4(_tempDir, 10.0, Path.Combine(_tempDir, "out.mp4"), out _).Should().BeFalse();

            var enabled = new FfmpegFrameRecorder(probeOnInit: true);
            string emptyDir = Path.Combine(_tempDir, "empty-frames");
            Directory.CreateDirectory(emptyDir);
            enabled.TryMuxFramesToMp4(emptyDir, 10.0, Path.Combine(_tempDir, "out.mp4"), out _).Should().BeFalse();
        }

        [Test]
        public void ConsecutiveBrainAliasSteps_ReuseLiveBrainInstanceAndResetOnlyOnce()
        {
            var builder = new SmartObjectOntologyBuilder();
            SmartObjectArchetype<HamrDockVerb> dockArch = builder.DefineArchetype<HamrDockVerb>();
            AffordanceHandle<HamrDockVerb> dockHandle = dockArch.AddAffordance(HamrDockVerb.Dock);
            SmartObjectOntology ontology = builder.Build();
            SmartObjectSnapshot dockSnap = dockArch.Snapshot();

            var actor = new FakeEinheriActor(ontology, dockHandle, dockSnap, dockSnap);
            var host = new FakeHamrHost(actor, ontology);

            var spyBrain = new SpyEinherjarBrain(EinherjarBrains.Goap);
            int factoryCalls = 0;
            var registry = new EinherjarRegistry();
            registry.Register(
                () =>
                {
                    factoryCalls++;
                    return spyBrain;
                },
                EinherjarBrainArchitecture.Goap,
                wireName: EinherjarBrains.Goap.WireName,
                description: "Spy GOAP brain");

            var options = new HamrSessionOptions(_tempDir)
            {
                InitialSettleFrames = 0,
                WindowEndSettleFrames = 0,
                EnableVideoEncoding = false
            };
            var session = new HamrSession(host, options, registry, new FfmpegFrameRecorder(probeOnInit: false));
            session.BeginSession();

            // Step 1: brain "goap" (alias) -> constructs brain and calls Reset once
            WriteStepCommand(1, new HamrStepCommand { DurationS = 0.2, Mode = HamrMode.Brain, BrainId = "goap" });
            HamrStepState s1 = RunStepAndReadState(session, host, 1, simDt: 1.0 / 30.0);
            s1.ActiveBrainId.Should().Be(EinherjarBrains.Goap.WireName);
            factoryCalls.Should().Be(1);
            spyBrain.ResetCount.Should().Be(1);
            int decideCountAfterStep1 = spyBrain.DecideCount;
            decideCountAfterStep1.Should().BeGreaterThan(0);

            // Step 2: consecutive brain "goap" -> reuses same instance, no second Reset
            WriteStepCommand(2, new HamrStepCommand { DurationS = 0.2, Mode = HamrMode.Brain, BrainId = "goap" });
            HamrStepState s2 = RunStepAndReadState(session, host, 2, simDt: 1.0 / 30.0);
            s2.ActiveBrainId.Should().Be(EinherjarBrains.Goap.WireName);
            factoryCalls.Should().Be(1);
            spyBrain.ResetCount.Should().Be(1);
            spyBrain.DecideCount.Should().BeGreaterThan(decideCountAfterStep1);

            // Step 3: switch to Raw, then zero-duration Brain -> must not leak RawOverride
            WriteStepCommand(3, new HamrStepCommand
            {
                DurationS = 0.1,
                Mode = HamrMode.Raw,
                Raw = new HamrRawInputDto { Throttle = 1f }
            });
            HamrStepState s3 = RunStepAndReadState(session, host, 3, simDt: 1.0 / 30.0);
            s3.IsRawProbe.Should().BeTrue();
            s3.ActiveIntentKind.Should().Be(TacticalIntentKind.RawOverride);

            WriteStepCommand(4, new HamrStepCommand
            {
                DurationS = 0.0,
                Mode = HamrMode.Brain,
                BrainId = "goap"
            });
            HamrStepState s4 = RunStepAndReadState(session, host, 4, simDt: 1.0 / 30.0);
            s4.Mode.Should().Be(HamrMode.Brain);
            s4.IsRawProbe.Should().BeFalse();
            s4.ActiveIntentKind.Should().Be(TacticalIntentKind.Hold);
        }

        [Test]
        public void MalformedCommand_15ErrorBailout_PreservesDiagnosticInStateEvents()
        {
            var ontology = new SmartObjectOntologyBuilder().Build();
            var actor = new FakeEinheriActor(ontology, default, default, default);
            var host = new FakeHamrHost(actor, ontology);
            var options = new HamrSessionOptions(_tempDir)
            {
                InitialSettleFrames = 0,
                WindowEndSettleFrames = 0,
                EnableVideoEncoding = false
            };
            var session = new HamrSession(host, options, EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));
            session.BeginSession();

            string badCmdPath = Path.Combine(_tempDir, "cmd_0001.json");
            File.WriteAllText(badCmdPath, "{ not valid json !!!");

            for (int i = 0; i < 20 && session.Phase != HamrSessionPhase.Done; i++)
            {
                session.StepProcessFrame(1.0 / 60.0);
            }

            session.Phase.Should().Be(HamrSessionPhase.Done);
            host.QuitExitCode.Should().Be(0);

            string statePath = Path.Combine(_tempDir, "state_0001.json");
            File.Exists(statePath).Should().BeTrue();
            HamrStepState state = JsonSerializer.Deserialize<HamrStepState>(
                File.ReadAllText(statePath),
                HamrJson.SerializerOptions)!;
            state.Quit.Should().BeTrue();
            state.Events.Should().ContainSingle(e => e.StartsWith("Failed reading '", StringComparison.Ordinal));
        }

        [Test]
        public void WriteJsonAtomic_OverwritesExistingStateFileCleanly()
        {
            string statePath = Path.Combine(_tempDir, "state_0001.json");
            var first = new HamrStepState { Step = 1, SimTimeS = 1.0, ActiveIntentKind = TacticalIntentKind.Hold };
            var second = new HamrStepState { Step = 1, SimTimeS = 2.5, ActiveIntentKind = TacticalIntentKind.MoveTo };

            HamrSession.WriteJsonAtomic(statePath, first);
            HamrSession.WriteJsonAtomic(statePath, second);

            Directory.GetFiles(_tempDir, "*.tmp").Should().BeEmpty();
            HamrStepState loaded = JsonSerializer.Deserialize<HamrStepState>(
                File.ReadAllText(statePath),
                HamrJson.SerializerOptions)!;
            loaded.SimTimeS.Should().BeApproximately(2.5, 1e-6);
            loaded.ActiveIntentKind.Should().Be(TacticalIntentKind.MoveTo);
        }

        [Test]
        public void NanAndInfinityFields_SanitizeCleanly_AndWriteJsonAtomicNeverThrowsJsonException()
        {
            var feedback = new EinheriExecutionFeedback(
                TacticalIntentKind.MoveTo,
                EinheriIntentStatus.Blocked,
                targetHandle: 1UL,
                ageSec: float.NaN,
                blockerDirection: new Vector3(float.NaN, float.PositiveInfinity, float.NegativeInfinity),
                blockerDistanceM: float.PositiveInfinity);
            HamrExecutionFeedbackDto fbDto = HamrExecutionFeedbackDto.From(in feedback);
            fbDto.AgeSec.Should().Be(0f);
            fbDto.BlockerDistanceM.Should().Be(0f);
            fbDto.BlockerDirection.Should().Equal(0f, 0f, 0f);

            var self = new EinheriSelfState(
                new Vector3(float.NaN, 1f, float.NegativeInfinity),
                new Vector3(float.PositiveInfinity, 0f, float.NaN),
                new Vector3(0f, 0f, float.NaN),
                healthRatio: float.NaN,
                shieldOrArmorRatio: float.PositiveInfinity,
                heatOrResourceLoad: float.NegativeInfinity,
                maxSpeed: float.NaN,
                maxWeaponRange: float.PositiveInfinity,
                preferredRange: float.NaN);
            HamrSelfStateDto selfDto = HamrSelfStateDto.From(in self);
            selfDto.HealthRatio.Should().Be(0f);
            selfDto.ShieldOrArmorRatio.Should().Be(0f);
            selfDto.HeatOrResourceLoad.Should().Be(0f);
            selfDto.Position.Should().Equal(0f, 1f, 0f);

            var contact = new EinheriContact(
                10UL,
                EinheriContactKind.HostileCombatant,
                EinheriContactFlags.Visible | EinheriContactFlags.CanEngage,
                new Vector3(float.NaN, 0f, 0f),
                new Vector3(float.PositiveInfinity, 0f, 0f),
                new Vector3(0f, float.NaN, 0f),
                healthRatio: float.NaN,
                threatScore: float.PositiveInfinity,
                valueScore: float.NegativeInfinity,
                positionUncertaintyM: float.NaN);
            HamrContactDto cDto = HamrContactDto.From(in contact, ontology: null);
            cDto.HealthRatio.Should().Be(0f);
            cDto.ThreatScore.Should().Be(0f);
            cDto.ValueScore.Should().Be(0f);
            cDto.PositionUncertaintyM.Should().Be(999999f);

            var zone = new EinheriZonePressure(
                true,
                new Vector3(float.NaN, 0f, 0f),
                safeRadius: float.PositiveInfinity,
                signedDistanceToEdge: float.NaN,
                urgency: float.NaN);
            HamrZonePressureDto zDto = HamrZonePressureDto.From(in zone);
            zDto.SafeRadius.Should().Be(0f);
            zDto.SignedDistanceToEdge.Should().Be(0f);
            zDto.Urgency.Should().Be(0f);

            var stepState = new HamrStepState
            {
                Step = 1,
                SimTimeS = double.NaN,
                AvgFps = double.PositiveInfinity,
                ExecutionFeedback = fbDto,
                ObservationSummary = new HamrObservationSummaryDto
                {
                    Dt = float.NaN,
                    Self = selfDto,
                    Contacts = new List<HamrContactDto> { cDto },
                    Zone = zDto
                },
                CollisionEvents = new List<HamrCollisionEvent>
                {
                    new HamrCollisionEvent
                    {
                        Kind = "wall",
                        ApproachSpeed = float.NaN,
                        Impulse = float.PositiveInfinity,
                        Point = new[] { float.NaN, 1f, float.NegativeInfinity },
                        SimTimeS = double.NaN
                    }
                }
            };

            string path = Path.Combine(_tempDir, "nan_state.json");
            Action write = () => HamrSession.WriteJsonAtomic(path, stepState);
            write.Should().NotThrow();
            string raw = File.ReadAllText(path);
            raw.Should().NotContain("NaN").And.NotContain("Infinity");
        }

        [Test]
        public void IntentDto_RoundTripsAllSixTacticalFields_AndOmittedPositionDoesNotFabricateAltitude()
        {
            const string json = """
                {
                  "kind": "orbit_or_flank",
                  "target_handle": 77,
                  "tolerance_m": 2.5,
                  "orbit_arc_rad": 1.25,
                  "side_sign": -1.0,
                  "altitude_hint_m": 45.0,
                  "prefer_cover": true,
                  "allow_self_heal": true
                }
                """;
            HamrIntentDto dto = JsonSerializer.Deserialize<HamrIntentDto>(json, HamrJson.SerializerOptions)!;
            TacticalIntent intent = dto.ToTacticalIntent(ontology: null, preferredRange: 50f, out string? unresolved);
            unresolved.Should().BeNull();
            intent.TargetPosition.Should().Be(Vector3.Zero, "omitted Position must NOT fabricate (0, altitude, 0)");
            intent.ToleranceM.Should().BeApproximately(2.5f, 1e-5f);
            intent.OrbitArcRad.Should().BeApproximately(1.25f, 1e-5f);
            intent.SideSign.Should().BeApproximately(-1.0f, 1e-5f);
            intent.AltitudeHintM.Should().BeApproximately(45.0f, 1e-5f);
            intent.PreferCover.Should().BeTrue();
            intent.AllowSelfHeal.Should().BeTrue();

            // 2D Position [x, z] still applies AltitudeHintM as Y
            dto.Position = new[] { 10f, -20f };
            TacticalIntent intent2D = dto.ToTacticalIntent(ontology: null, preferredRange: 50f, out _);
            intent2D.TargetPosition.Should().Be(new Vector3(10f, 45f, -20f));
        }

        [Test]
        public void SnakeCaseEnumConverter_RejectsInvalidIntegerAndNumericString()
        {
            Action badInt = () => JsonSerializer.Deserialize<HamrIntentDto>("{\"kind\": 999}", HamrJson.SerializerOptions);
            badInt.Should().Throw<JsonException>();

            Action badNeg = () => JsonSerializer.Deserialize<HamrIntentDto>("{\"kind\": -1}", HamrJson.SerializerOptions);
            badNeg.Should().Throw<JsonException>();

            Action badNumericStr = () => JsonSerializer.Deserialize<HamrIntentDto>("{\"kind\": \"999\"}", HamrJson.SerializerOptions);
            badNumericStr.Should().Throw<JsonException>();

            Action badDefinedNumericStr = () => JsonSerializer.Deserialize<HamrIntentDto>("{\"kind\": \"1\"}", HamrJson.SerializerOptions);
            badDefinedNumericStr.Should().Throw<JsonException>();

            Action badPaddedNumericStr = () => JsonSerializer.Deserialize<HamrIntentDto>("{\"kind\": \" 1 \"}", HamrJson.SerializerOptions);
            badPaddedNumericStr.Should().Throw<JsonException>();

            Action badFlags = () => JsonSerializer.Deserialize<EinheriCapabilities>("65536", HamrJson.SerializerOptions);
            badFlags.Should().Throw<JsonException>();

            HamrSession.TryValidateScenarioPath(@"C:..\secret.json", null, out _, out string? driveRelErr).Should().BeFalse();
            driveRelErr.Should().NotBeNullOrEmpty();
            HamrSession.TryValidateScenarioPath(@"C:foo\bar.json", null, out _, out _).Should().BeFalse();
        }

        [Test]
        public void WindowAccumulator_SkipsNonFinitePositions_AndAccumulatesSubThresholdDot()
        {
            var acc = new HamrWindowAccumulator();
            var selfAtOrigin = new EinheriSelfState(new Vector3(100f, 0f, 0f), Vector3.Zero, Vector3.UnitZ, healthRatio: 1.0f);
            var nanHostile = new EinheriContact(
                10UL,
                EinheriContactKind.HostileCombatant,
                EinheriContactFlags.Visible | EinheriContactFlags.CanEngage,
                new Vector3(float.NaN, float.NaN, float.NaN));

            // Tick 1: self at (100,0,0), hostile at NaN -> min_hostile_dist_m must stay null (not 100m to origin!)
            acc.RecordTick(new EinheriObservation(new EinheriTickContext(1u, 0.1f, 0.1f, 1u, 1u, 1), selfAtOrigin, new[] { nanHostile }), 0.1);

            // Tick 2: self position goes NaN, health drops by 0.005 (below 0.01 threshold)
            var nanSelfPos = new EinheriSelfState(new Vector3(float.NaN, 0f, 0f), Vector3.Zero, Vector3.UnitZ, healthRatio: 0.995f);
            acc.RecordTick(new EinheriObservation(new EinheriTickContext(2u, 0.1f, 0.2f, 1u, 1u, 1), nanSelfPos, ReadOnlySpan<EinheriContact>.Empty), 0.1);

            // Tick 3: self still at (100,0,0), health drops by another 0.005 -> cumulative -0.010 fires damage_taken!
            var selfTick3 = new EinheriSelfState(new Vector3(100f, 0f, 0f), Vector3.Zero, Vector3.UnitZ, healthRatio: 0.990f);
            acc.RecordTick(new EinheriObservation(new EinheriTickContext(3u, 0.1f, 0.3f, 1u, 1u, 1), selfTick3, ReadOnlySpan<EinheriContact>.Empty), 0.1);

            HamrWindowDigestDto digest = acc.BuildDigest();
            digest.MinHostileDistM.Should().BeNull("non-finite contact positions must be skipped rather than turned into (0,0,0)");
            digest.PathDistanceM.Should().Be(0f, "non-finite self positions must not fabricate path distance");
            digest.NotableEvents.Should().ContainSingle(e => e.Kind == "damage_taken");
            digest.NotableEvents[0].Delta.Should().BeApproximately(-0.01f, 1e-4f);
        }

        [Test]
        public void FfmpegFrameRecorder_UsesArgumentList_EvenPadFilter_AndStdioRedirection()
        {
            string framesDir = Path.Combine(_tempDir, "odd frames \"dir\"");
            string outClip = Path.Combine(_tempDir, "out clip.mp4");
            var psi = FfmpegFrameRecorder.BuildMuxStartInfo(framesDir, 15.0, outClip);

            psi.Arguments.Should().BeNullOrEmpty();
            psi.ArgumentList.Should().ContainInOrder("-vf", "pad=ceil(iw/2)*2:ceil(ih/2)*2");
            psi.ArgumentList.Should().Contain(Path.Combine(framesDir, "f_%04d.png"));
            psi.ArgumentList.Should().Contain(outClip);
            psi.RedirectStandardOutput.Should().BeTrue();
            psi.RedirectStandardError.Should().BeTrue();

            string percentDir = Path.Combine(_tempDir, "100%dir", "frames_0001");
            var percentPsi = FfmpegFrameRecorder.BuildMuxStartInfo(percentDir, 15.0, outClip);
            percentPsi.WorkingDirectory.Should().Be(Path.GetFullPath(percentDir));
            percentPsi.ArgumentList.Should().Contain("f_%04d.png");
            percentPsi.ArgumentList.Should().Contain(Path.GetFullPath(outClip));
        }

        [Test]
        public void Round2HighFriction_NaNTicksAndFps_AccumulatorNaNGuards_AndLootFilterBitmaskValidation()
        {
            // 1. SnakeCaseEnumConverter<EinheriLootFilter>: rejects undefined bitmask bits while accepting Any (0xFFFFFFFFu) and defined combinations.
            JsonSerializer.Deserialize<EinheriLootFilter>("\"any\"", HamrJson.SerializerOptions)
                .Should().Be(EinheriLootFilter.Any);
            JsonSerializer.Deserialize<EinheriLootFilter>("4294967295", HamrJson.SerializerOptions)
                .Should().Be(EinheriLootFilter.Any);
            JsonSerializer.Deserialize<EinheriLootFilter>("\"weapon, module\"", HamrJson.SerializerOptions)
                .Should().Be(EinheriLootFilter.Weapon | EinheriLootFilter.Module);

            Action badNumericMask = () => JsonSerializer.Deserialize<EinheriLootFilter>("1024", HamrJson.SerializerOptions);
            badNumericMask.Should().Throw<JsonException>();
            Action badHighMask = () => JsonSerializer.Deserialize<EinheriLootFilter>("2147483648", HamrJson.SerializerOptions);
            badHighMask.Should().Throw<JsonException>();

            // 2. HamrWindowAccumulator guards non-finite path/health/heat deltas cleanly.
            var acc = new HamrWindowAccumulator();
            var s1 = new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitZ, healthRatio: float.MaxValue, heatOrResourceLoad: -float.MaxValue);
            var s2 = new EinheriSelfState(new Vector3(1e38f, 0f, 0f), Vector3.Zero, Vector3.UnitZ, healthRatio: -float.MaxValue, heatOrResourceLoad: float.MaxValue);
            acc.RecordTick(new EinheriObservation(new EinheriTickContext(1, 0.1f, float.NaN, 1, 1, 1), s1, ReadOnlySpan<EinheriContact>.Empty), 0.1, -1, null);
            acc.RecordTick(new EinheriObservation(new EinheriTickContext(2, 0.1f, float.NaN, 1, 1, 1), s2, ReadOnlySpan<EinheriContact>.Empty), 0.1, -1, null);
            HamrWindowDigestDto digest = acc.BuildDigest();
            float.IsFinite(digest.PathDistanceM).Should().BeTrue();
            float.IsFinite(digest.Health.Delta).Should().BeTrue();
            float.IsFinite(digest.HeatOrResource.Delta).Should().BeTrue();
            digest.NotableEvents.Should().OnlyContain(ev => !ev.Delta.HasValue || float.IsFinite(ev.Delta.Value));

            // 3. HamrSession guards NaN DefaultCaptureFps and NaN obs.Tick.ElapsedTimeSec.
            var ontology = new SmartObjectOntologyBuilder().Build();
            var actor = new FakeEinheriActor(ontology, default, default, default);
            var host = new FakeHamrHost(actor, ontology);
            var options = new HamrSessionOptions(_tempDir)
            {
                InitialSettleFrames = 0,
                WindowEndSettleFrames = 0,
                EnableVideoEncoding = false,
                DefaultCaptureMode = HamrCaptureMode.None,
                DefaultCaptureFps = double.NaN
            };
            var session = new HamrSession(host, options, EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));
            session.BeginSession();
            HamrSession.WriteJsonAtomic(Path.Combine(_tempDir, "cmd_0001.json"), new HamrStepCommand { DurationS = 0.05 });
            for (int i = 0; i < 10 && session.NextStepIndex < 2; i++)
            {
                if (session.Phase == HamrSessionPhase.RunningWindow)
                {
                    session.StepSimulationTick(1.0 / 60.0);
                }
                session.StepProcessFrame(1.0 / 60.0);
            }
            session.NextStepIndex.Should().Be(2);
            File.Exists(Path.Combine(_tempDir, "state_0001.json")).Should().BeTrue();
        }

        [Test]
        public void UnknownBrainId_AndUnresolvedIntentAffordance_FailExplicitlyWithoutSilentlyHolding()
        {
            var ontology = new SmartObjectOntologyBuilder().Build();
            var actor = new FakeEinheriActor(ontology, default, default, default);
            var host = new FakeHamrHost(actor, ontology);
            var options = new HamrSessionOptions(_tempDir)
            {
                InitialSettleFrames = 0,
                WindowEndSettleFrames = 0,
                EnableVideoEncoding = false,
                DefaultCaptureMode = HamrCaptureMode.None
            };
            var session = new HamrSession(host, options, EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));
            session.BeginSession();

            WriteStepCommand(1, new HamrStepCommand
            {
                DurationS = 1.0,
                Mode = HamrMode.Brain,
                BrainId = "nonexistent_brain"
            });
            HamrStepState s1 = RunStepAndReadState(session, host, 1, simDt: 1.0 / 60.0);
            s1.WindowEndReason.Should().Be(HamrWindowEndReason.PolicyCompileError);
            s1.PolicyTelemetry!.CompileError.Should().Contain("nonexistent_brain");
            actor.ExecutedIntents.Should().BeEmpty("unknown brain_id must reject before stepping physics");

            WriteStepCommand(2, new HamrStepCommand
            {
                DurationS = 1.0,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto
                {
                    Kind = TacticalIntentKind.InteractObjective,
                    TargetHandle = 2001UL,
                    AffordanceName = "missing_verb"
                }
            });
            HamrStepState s2 = RunStepAndReadState(session, host, 2, simDt: 1.0 / 60.0);
            s2.WindowEndReason.Should().Be(HamrWindowEndReason.PolicyCompileError);
            s2.PolicyTelemetry!.CompileError.Should().Contain("missing_verb");
            actor.ExecutedIntents.Should().BeEmpty("unresolved affordance_name must reject before stepping physics");
        }

        private sealed class SpyEinherjarBrain : IEinherjarBrain
        {
            public BrainKey Key { get; }
            public int ResetCount { get; private set; }
            public int DecideCount { get; private set; }

            public SpyEinherjarBrain(BrainKey key) => Key = key;

            public void Reset(int matchSeed, uint actorId, uint teamId)
            {
                ResetCount++;
            }

            public TacticalIntent Decide(in EinheriObservation obs)
            {
                DecideCount++;
                return TacticalIntent.MoveTo(new Vector3(10f, 0f, 0f));
            }
        }

        private void WriteStepCommand(int step, HamrStepCommand cmd)
        {
            string cmdPath = Path.Combine(_tempDir, $"cmd_{step:D4}.json");
            HamrSession.WriteJsonAtomic(cmdPath, cmd);
        }

        private HamrStepState RunStepAndReadState(
            HamrSession session,
            FakeHamrHost host,
            int step,
            double simDt,
            HamrSessionPhase expectedEndPhase = HamrSessionPhase.IdleWaitingForCommand)
        {
            PumpUntilPhase(session, host, expectedEndPhase, simDt);
            string statePath = Path.Combine(_tempDir, $"state_{step:D4}.json");
            File.Exists(statePath).Should().BeTrue();
            Directory.GetFiles(_tempDir, "*.tmp").Should().BeEmpty();
            return JsonSerializer.Deserialize<HamrStepState>(
                File.ReadAllText(statePath),
                HamrJson.SerializerOptions)!;
        }

        private static void PumpUntilPhase(
            HamrSession session,
            FakeHamrHost host,
            HamrSessionPhase targetPhase,
            double simDt)
        {
            for (int iter = 0; iter < 500; iter++)
            {
                session.StepProcessFrame(simDt);
                if (session.Phase == targetPhase)
                {
                    return;
                }
                if (!session.IsSimulationPaused && session.Phase == HamrSessionPhase.RunningWindow)
                {
                    host.ActorImpl.AdvanceClock(simDt);
                    session.StepSimulationTick(simDt);
                }
            }

            Assert.Fail($"Session did not reach phase {targetPhase}; stuck in {session.Phase}.");
        }

        private sealed class FakeEinheriActor : IEinheri
        {
            private readonly SmartObjectOntology _ontology;
            private readonly AffordanceHandle _dockHandle;
            private readonly List<EinheriContact> _contacts = new List<EinheriContact>();

            public uint TickCounter { get; private set; }
            public float ElapsedTimeSec { get; private set; }
            public Vector3 Position { get; set; } = Vector3.Zero;
            public Vector3 Velocity { get; private set; } = Vector3.Zero;
            public TacticalIntent LastExecutedIntent { get; private set; }
            public List<TacticalIntent> ExecutedIntents { get; } = new List<TacticalIntent>();
            private EinheriExecutionFeedback _lastFeedback = EinheriExecutionFeedback.None;

            public FakeEinheriActor(
                SmartObjectOntology ontology,
                AffordanceHandle dockHandle,
                SmartObjectSnapshot dockSnap,
                SmartObjectSnapshot barrierSnap)
            {
                _ontology = ontology;
                _dockHandle = dockHandle;

                _contacts.Add(new EinheriContact(
                    handleId: 2001UL,
                    kind: EinheriContactKind.Objective,
                    flags: EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.IsPriority,
                    position: new Vector3(15f, 0f, 0f),
                    smartObject: dockSnap,
                    claimedByActorId: 0UL,
                    positionUncertaintyM: 0f,
                    isLiveSensed: true));

                _contacts.Add(new EinheriContact(
                    handleId: 2002UL,
                    kind: EinheriContactKind.HostileCombatant,
                    flags: EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage | EinheriContactFlags.IsThreatening,
                    position: new Vector3(60f, 0f, 10f),
                    threatScore: 0.9f,
                    valueScore: 0.8f,
                    positionUncertaintyM: 0f,
                    isLiveSensed: true));

                _contacts.Add(new EinheriContact(
                    handleId: 9001UL,
                    kind: EinheriContactKind.Obstacle,
                    flags: EinheriContactFlags.Visible,
                    position: new Vector3(4.5f, 0f, 0f),
                    smartObject: barrierSnap,
                    claimedByActorId: 77UL,
                    positionUncertaintyM: 0.5f,
                    isLiveSensed: false));
            }

            public EinheriCapabilities Capabilities => EinheriCapabilities.Standard3D;

            public IEinheriMotionModel? MotionModel => null;

            public void AdvanceClock(double dt)
            {
                TickCounter++;
                ElapsedTimeSec += (float)dt;
            }

            public EinheriObservation Observe()
            {
                var tick = new EinheriTickContext(TickCounter, 1f / 60f, ElapsedTimeSec, actorId: 101u, teamId: 1u, matchSeed: 42);
                var self = new EinheriSelfState(
                    position: Position,
                    velocity: Velocity,
                    forward: Vector3.UnitZ,
                    healthRatio: 0.95f,
                    shieldOrArmorRatio: 1.0f,
                    heatOrResourceLoad: 0.1f,
                    maxSpeed: 30f,
                    maxAccel: 50f,
                    maxWeaponRange: 120f,
                    preferredRange: 65f,
                    is3D: true,
                    canFire: true);

                return new EinheriObservation(
                    tick,
                    self,
                    System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_contacts),
                    EinheriZonePressure.None,
                    _lastFeedback,
                    MotionModel,
                    _ontology);
            }

            public EinheriAffordanceEstimate EstimateAffordance(in TacticalIntent intent)
            {
                var obs = Observe();
                return EinheriAffordance.Estimate(Capabilities, in intent, in obs);
            }

            public EinheriExecutionFeedback Execute(in TacticalIntent intent)
            {
                LastExecutedIntent = intent;
                ExecutedIntents.Add(intent);

                if (intent.Kind == TacticalIntentKind.MoveTo)
                {
                    _lastFeedback = EinheriExecutionFeedback.Blocked(
                        intent.Kind,
                        intent.TargetHandle,
                        reasonCode: 12,
                        ageSec: 0.1f,
                        failureReason: EinheriFailureReason.Obstructed,
                        blockerDirection: Vector3.UnitX,
                        blockerDistanceM: 4.5f,
                        blockerHandle: 9001UL,
                        isTerminal: false);
                    return _lastFeedback;
                }

                if (intent.Kind == TacticalIntentKind.InteractObjective &&
                    intent.Affordance == _dockHandle)
                {
                    _lastFeedback = EinheriExecutionFeedback.Completed(intent.Kind, intent.TargetHandle);
                    return _lastFeedback;
                }

                if (intent.Kind == TacticalIntentKind.RawOverride)
                {
                    Velocity = intent.RawInput.MoveAxis * 10f;
                    Position += Velocity * (1f / 60f);
                }

                _lastFeedback = EinheriExecutionFeedback.Accepted(intent.Kind, intent.TargetHandle);
                return _lastFeedback;
            }
        }

        [Test]
        public void Round3_OversizedCommand_NonFiniteCamera_AndNanContactSort_AreHandledSafely()
        {
            // 1. Nan-position contact must sort strictly AFTER finite-distance contacts in HamrObservationSummaryDto.
            var self = new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitX);
            var contacts = new[]
            {
                new EinheriContact(101UL, EinheriContactKind.HostileCombatant, EinheriContactFlags.Visible | EinheriContactFlags.CanEngage, new Vector3(float.NaN, 0f, 0f), isLiveSensed: true),
                new EinheriContact(102UL, EinheriContactKind.HostileCombatant, EinheriContactFlags.Visible | EinheriContactFlags.CanEngage, new Vector3(25f, 0f, 0f), isLiveSensed: true)
            };
            var obs = new EinheriObservation(new EinheriTickContext(1, 1f / 60f, 0f, 1, 1, 1), self, contacts);
            HamrObservationSummaryDto summary = HamrObservationSummaryDto.From(obs.ToSummary(), ontology: null, maxContacts: 1);
            summary.Contacts.Should().HaveCount(1);
            summary.Contacts[0].HandleId.Should().Be(102UL, "NaN-position contact must not evict finite nearby threat");

            // 2. Non-finite LookYawDeg / LookPitchDeg are sanitized before SetCamera, and >2 MiB cmd file forfeits cleanly.
            var ontBuilder = new SmartObjectOntologyBuilder();
            SmartObjectOntology ont = ontBuilder.Build();
            var actor = new FakeEinheriActor(ont, default, default, default);
            var host = new FakeHamrHost(actor, ont);
            var session = new HamrSession(
                host,
                new HamrSessionOptions(_tempDir) { DefaultCaptureMode = HamrCaptureMode.None, EnableVideoEncoding = false },
                EinherjarRegistry.Default,
                new FfmpegFrameRecorder(probeOnInit: false));
            session.BeginSession();
            while (session.Phase == HamrSessionPhase.SettlingInitial)
            {
                session.StepProcessFrame(1.0 / 60.0);
            }

            // Step 1: non-finite look_yaw_deg (1e40 -> +Infinity) + finite look_pitch_deg + camera_mode
            File.WriteAllText(
                Path.Combine(_tempDir, "cmd_0001.json"),
                "{\"duration_s\":0.0,\"look_yaw_deg\":1e40,\"look_pitch_deg\":-15,\"camera_mode\":\"free\"}");
            session.StepProcessFrame(1.0 / 60.0);
            host.LastCameraYawDeg.Should().BeNull();
            host.LastCameraPitchDeg.Should().Be(-15f);
            host.LastCameraMode.Should().Be("free");
            var state1 = JsonSerializer.Deserialize<HamrStepState>(
                File.ReadAllText(Path.Combine(_tempDir, "state_0001.json")),
                HamrJson.SerializerOptions)!;
            state1.Events.Should().Contain(e => e.Contains("look_yaw_deg"));

            // Step 2: >2 MiB cmd_0002.json forfeits cleanly without OOM.
            string bigPath = Path.Combine(_tempDir, "cmd_0002.json");
            using (var fs = new FileStream(bigPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                byte[] header = System.Text.Encoding.UTF8.GetBytes("{\"mode\":\"intent\",\"pad\":\"");
                fs.Write(header, 0, header.Length);
                byte[] chunk = new byte[64 * 1024];
                Array.Fill(chunk, (byte)'a');
                for (int i = 0; i < 34; i++)
                {
                    fs.Write(chunk, 0, chunk.Length);
                }
                byte[] trailer = System.Text.Encoding.UTF8.GetBytes("\"}");
                fs.Write(trailer, 0, trailer.Length);
            }
            session.StepProcessFrame(1.0 / 60.0);
            session.Phase.Should().Be(HamrSessionPhase.Done);
            var state2 = JsonSerializer.Deserialize<HamrStepState>(
                File.ReadAllText(Path.Combine(_tempDir, "state_0002.json")),
                HamrJson.SerializerOptions)!;
            state2.Quit.Should().BeTrue();
            state2.Events.Should().Contain(e => e.Contains("maximum size"));
        }

        private sealed class FakeHamrHost : IHamrHost
        {
            private readonly FakeEinheriActor _actor;
            public List<HamrDevOp> AppliedDevOps { get; } = new List<HamrDevOp>();
            public string? LastCameraMode { get; private set; }
            public float? LastCameraYawDeg { get; private set; }
            public float? LastCameraPitchDeg { get; private set; }
            public int? QuitExitCode { get; private set; }
            public bool IsPaused { get; private set; } = true;

            public FakeHamrHost(FakeEinheriActor actor, SmartObjectOntology ontology)
            {
                _actor = actor;
                Ontology = ontology;
            }

            public FakeEinheriActor ActorImpl => _actor;
            public IEinheri Actor => _actor;
            public SmartObjectOntology? Ontology { get; }

            public void ApplyDevOp(HamrDevOp op)
            {
                AppliedDevOps.Add(op);
                if (op.Teleport != null && op.Teleport.Length >= 3)
                {
                    _actor.Position = new Vector3(op.Teleport[0], op.Teleport[1], op.Teleport[2]);
                }
            }

            public void SetCamera(float? yawDeg, float? pitchDeg, string? mode)
            {
                LastCameraYawDeg = yawDeg;
                LastCameraPitchDeg = pitchDeg;
                LastCameraMode = mode;
            }

            public void SyncPauseState(bool paused)
            {
                IsPaused = paused;
            }

            public void FlushRender()
            {
            }

            public string? CaptureFramePng(string outPath) => null;

            public void DrainCollisions(List<HamrCollisionEvent> destination)
            {
            }

            public void DrainEvents(List<string> destination)
            {
            }

            public void RequestQuit(int exitCode)
            {
                QuitExitCode = exitCode;
            }
        }
    }
}
