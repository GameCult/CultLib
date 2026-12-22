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

        private sealed class FakeHamrHost : IHamrHost
        {
            private readonly FakeEinheriActor _actor;
            public List<HamrDevOp> AppliedDevOps { get; } = new List<HamrDevOp>();
            public string? LastCameraMode { get; private set; }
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
