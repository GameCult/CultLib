using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;
using FluentAssertions;
using GameCult.Einherjar;
using NUnit.Framework;

namespace GameCult.Hamr.Tests
{
    [TestFixture]
    public sealed class HamrDirectorAndRewindTests
    {
        private string _tempDir = string.Empty;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "hamr-director-tests-" + Guid.NewGuid().ToString("N"));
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

        [Test]
        public void LegacyHost_WithoutCapabilities_OmitsTakeAndBookmarks_AndReportsUnsupportedErrorsCleanly()
        {
            var actor = new MinimalTestActor();
            var host = new PlainLegacyHost(actor);
            HamrSession session = CreateSession(host);

            session.BeginSession();
            PumpUntilPhase(session, host, HamrSessionPhase.IdleWaitingForCommand, simDt: 1.0 / 60.0);

            // Step 1: normal command omits take_id and bookmarks in raw JSON.
            WriteStepCommand(1, new HamrStepCommand
            {
                DurationS = 0.0,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }
            });
            PumpStep(session, host, 1, simDt: 1.0 / 60.0);
            string state1Raw = File.ReadAllText(Path.Combine(_tempDir, "state_0001.json"));
            state1Raw.Should().NotContain("\"take_id\"");
            state1Raw.Should().NotContain("\"bookmarks\"");

            // Step 2: sending scenario, rewind, and cues does not crash and emits clear unsupported errors.
            WriteStepCommand(2, new HamrStepCommand
            {
                DurationS = 0.0,
                ScenarioPath = "scenarios/test.json",
                Rewind = new HamrRewindRequestDto { Bookmark = "start" },
                Cues = new List<HamrTimelineCueDto>
                {
                    new HamrTimelineCueDto { AtTick = 5, Kind = "spawn_wave" }
                }
            });
            HamrStepState state2 = PumpStep(session, host, 2, simDt: 1.0 / 60.0);
            state2.Events.Should().Contain(e => e.Contains("IHamrDirectorHost") && e.Contains("scenario"));
            state2.Events.Should().Contain(e => e.Contains("IHamrRewindHost") && e.Contains("rewind"));
            state2.Events.Should().Contain(e => e.Contains("IHamrDirectorHost") && e.Contains("cues"));
            state2.TakeId.Should().BeNull();
            state2.Bookmarks.Should().BeNull();
        }

        [Test]
        public void DirectorAndRewindHost_ExecutesInOrder_ResetsPolicyState_AndSerializesTakeAndBookmarks()
        {
            var actor = new MinimalTestActor();
            var host = new DirectorRewindMockHost(actor);
            HamrSession session = CreateSession(host);

            session.BeginSession();
            PumpUntilPhase(session, host, HamrSessionPhase.IdleWaitingForCommand, simDt: 1.0 / 60.0);

            // Step 1: ApplyScenario + ScheduleCues + Policy + Bookmark (duration_s > 0)
            using JsonDocument cuePayload = JsonDocument.Parse("{\"intensity\": 2}");
            WriteStepCommand(1, new HamrStepCommand
            {
                DurationS = 0.25,
                Mode = HamrMode.Policy,
                ScenarioPath = "scenarios/opening.json",
                Cues = new List<HamrTimelineCueDto>
                {
                    new HamrTimelineCueDto
                    {
                        AtSec = 0.1,
                        Kind = "phase_change",
                        Payload = cuePayload.RootElement.Clone()
                    }
                },
                Policy = new HamrPolicyDto
                {
                    Name = "take1_policy",
                    Branches = new List<HamrPolicyBranchDto>
                    {
                        new HamrPolicyBranchDto
                        {
                            Name = "hold_branch",
                            When = "true",
                            Action = new HamrPolicyActionDto { Kind = TacticalIntentKind.Hold }
                        }
                    }
                },
                Bookmark = "checkpoint_a"
            });
            HamrStepState state1 = PumpStep(session, host, 1, simDt: 1.0 / 60.0);

            host.CallLog.Should().Equal(
                "ApplyScenario:scenarios/opening.json",
                "ScheduleCues:1",
                "RecordBookmark:checkpoint_a");
            state1.TakeId.Should().Be("take_0");
            state1.Bookmarks.Should().ContainSingle(b => b.Name == "checkpoint_a" && b.TakeId == "take_0");
            state1.PolicyTelemetry.Should().NotBeNull();
            state1.PolicyTelemetry!.PolicyName.Should().Be("take1_policy");
            state1.PolicyTelemetry.TotalTicksEvaluated.Should().BeGreaterThan(0u);

            // Step 2: Rewind with duration_s == 0 (no new mode/policy) resets policy & break state cleanly to Intent/Hold.
            host.CallLog.Clear();
            WriteStepCommand(2, new HamrStepCommand
            {
                DurationS = 0.0,
                Rewind = new HamrRewindRequestDto
                {
                    Bookmark = "checkpoint_a",
                    NewTakeName = "branch_alpha"
                },
                Bookmark = "after_rewind"
            });
            HamrStepState state2 = PumpStep(session, host, 2, simDt: 1.0 / 60.0);

            host.CallLog.Should().Equal(
                "Rewind:checkpoint_a->branch_alpha",
                "RecordBookmark:after_rewind");
            state2.Mode.Should().Be(HamrMode.Intent);
            state2.ActiveIntentKind.Should().Be(TacticalIntentKind.Hold);
            state2.PolicyTelemetry.Should().BeNull();
            state2.TakeId.Should().Be("branch_alpha");
            state2.Bookmarks.Should().HaveCount(2);
            state2.Bookmarks![1].Name.Should().Be("after_rewind");
            state2.Bookmarks[1].TakeId.Should().Be("branch_alpha");
            state2.WindowEndReason.Should().Be(HamrWindowEndReason.ZeroDuration);

            // Step 3: Failed ApplyScenario and failed Rewind surface errors without crashing.
            host.CallLog.Clear();
            host.NextScenarioResult = HamrDirectorResult.Fail("missing scenario asset");
            host.NextRewindResult = HamrRewindResult.Fail("unknown bookmark");
            WriteStepCommand(3, new HamrStepCommand
            {
                DurationS = 0.0,
                ScenarioPath = "scenarios/missing.json",
                Rewind = new HamrRewindRequestDto { Bookmark = "nope" }
            });
            HamrStepState state3 = PumpStep(session, host, 3, simDt: 1.0 / 60.0);
            state3.Events.Should().Contain(e => e.Contains("ApplyScenario failed") && e.Contains("missing scenario asset"));
            state3.Events.Should().Contain(e => e.Contains("Rewind failed") && e.Contains("unknown bookmark"));
        }

        [Test]
        public void DirectorAndRewindHost_InlineScenario_OrderBeforeRewindAndCues_AndZeroDurationBookmark()
        {
            var actor = new MinimalTestActor();
            var host = new DirectorRewindMockHost(actor);
            HamrSession session = CreateSession(host);

            session.BeginSession();
            PumpUntilPhase(session, host, HamrSessionPhase.IdleWaitingForCommand, simDt: 1.0 / 60.0);

            using JsonDocument scenarioDoc = JsonDocument.Parse("{\"seed\": 42}");
            WriteStepCommand(1, new HamrStepCommand
            {
                DurationS = 0.0,
                Scenario = scenarioDoc.RootElement.Clone(),
                Rewind = new HamrRewindRequestDto { ToTick = 0, NewTakeName = "fresh_take" },
                Cues = new List<HamrTimelineCueDto>
                {
                    new HamrTimelineCueDto { AtTick = 1, Kind = "marker" }
                },
                Bookmark = "t0"
            });
            HamrStepState state1 = PumpStep(session, host, 1, simDt: 1.0 / 60.0);

            host.CallLog.Should().Equal(
                "ApplyScenario:<inline>",
                "Rewind:tick0->fresh_take",
                "ScheduleCues:1",
                "RecordBookmark:t0");
            state1.TakeId.Should().Be("fresh_take");
            state1.Bookmarks.Should().ContainSingle(b => b.Name == "t0");
        }

        private HamrSession CreateSession(IHamrHost host)
        {
            var options = new HamrSessionOptions(_tempDir)
            {
                InitialSettleFrames = 1,
                WindowEndSettleFrames = 1,
                EnableVideoEncoding = false,
                DefaultCaptureMode = HamrCaptureMode.None
            };
            return new HamrSession(host, options, EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));
        }

        private void WriteStepCommand(int step, HamrStepCommand cmd)
        {
            string path = Path.Combine(_tempDir, $"cmd_{step:D4}.json");
            HamrSession.WriteJsonAtomic(path, cmd);
        }

        private HamrStepState PumpStep(HamrSession session, ITestTickHost host, int step, double simDt)
        {
            session.StepProcessFrame(1.0 / 60.0);
            PumpUntilPhase(session, host, HamrSessionPhase.IdleWaitingForCommand, simDt);
            string statePath = Path.Combine(_tempDir, $"state_{step:D4}.json");
            return JsonSerializer.Deserialize<HamrStepState>(
                File.ReadAllText(statePath),
                HamrJson.SerializerOptions)!;
        }

        private static void PumpUntilPhase(HamrSession session, ITestTickHost host, HamrSessionPhase target, double simDt)
        {
            for (int i = 0; i < 600 && session.Phase != target && session.Phase != HamrSessionPhase.Done; i++)
            {
                if (!session.IsSimulationPaused && session.Phase == HamrSessionPhase.RunningWindow)
                {
                    host.TickWorld(simDt);
                    session.StepSimulationTick(simDt);
                }
                session.StepProcessFrame(1.0 / 60.0);
            }
            session.Phase.Should().Be(target);
        }

        private interface ITestTickHost
        {
            void TickWorld(double simDt);
        }

        private sealed class PlainLegacyHost : IHamrHost, ITestTickHost
        {
            private readonly MinimalTestActor _actor;
            public IEinheri Actor => _actor;
            public SmartObjectOntology? Ontology => null;

            public PlainLegacyHost(MinimalTestActor actor) => _actor = actor;
            public void ApplyDevOp(HamrDevOp op) { }
            public void SetCamera(float? yawDeg, float? pitchDeg, string? mode) { }
            public void SyncPauseState(bool paused) { }
            public void FlushRender() { }
            public string? CaptureFramePng(string outPath) => null;
            public void DrainCollisions(List<HamrCollisionEvent> destination) { }
            public void DrainEvents(List<string> destination) { }
            public void RequestQuit(int exitCode) { }
            public void TickWorld(double simDt) => _actor.Advance(simDt);
        }

        private sealed class DirectorRewindMockHost : IHamrHost, IHamrDirectorHost, IHamrRewindHost, ITestTickHost
        {
            private readonly MinimalTestActor _actor;
            private readonly List<HamrBookmarkDto> _bookmarks = new List<HamrBookmarkDto>();

            public List<string> CallLog { get; } = new List<string>();
            public HamrDirectorResult NextScenarioResult { get; set; } = HamrDirectorResult.Ok();
            public HamrDirectorResult NextCuesResult { get; set; } = HamrDirectorResult.Ok();
            public HamrRewindResult? NextRewindResult { get; set; }

            public IEinheri Actor => _actor;
            public SmartObjectOntology? Ontology => null;
            public string? ActiveTakeId { get; private set; } = "take_0";
            public IReadOnlyList<HamrBookmarkDto> Bookmarks => _bookmarks;

            public DirectorRewindMockHost(MinimalTestActor actor) => _actor = actor;

            public HamrDirectorResult ApplyScenario(string? scenarioPath, JsonElement? inlineScenario)
            {
                string label = !string.IsNullOrWhiteSpace(scenarioPath) ? scenarioPath! : "<inline>";
                CallLog.Add($"ApplyScenario:{label}");
                return NextScenarioResult;
            }

            public HamrDirectorResult ScheduleCues(IReadOnlyList<HamrTimelineCueDto> cues)
            {
                CallLog.Add($"ScheduleCues:{cues.Count}");
                return NextCuesResult;
            }

            public HamrRewindResult Rewind(HamrRewindRequestDto request)
            {
                string target = !string.IsNullOrWhiteSpace(request.Bookmark)
                    ? request.Bookmark!
                    : $"tick{request.ToTick ?? 0}";
                string nextTake = !string.IsNullOrWhiteSpace(request.NewTakeName)
                    ? request.NewTakeName!
                    : "branched";
                CallLog.Add($"Rewind:{target}->{nextTake}");

                if (NextRewindResult.HasValue && !NextRewindResult.Value.Succeeded)
                {
                    return NextRewindResult.Value;
                }

                ActiveTakeId = nextTake;
                if (request.ToTick.HasValue)
                {
                    _actor.SetTick((uint)Math.Max(0, request.ToTick.Value), request.ToSec ?? 0.0);
                }
                return HamrRewindResult.Ok(ActiveTakeId, (int)_actor.TickIndex, _actor.SimTimeS);
            }

            public HamrBookmarkDto? RecordBookmark(string name)
            {
                CallLog.Add($"RecordBookmark:{name}");
                var dto = new HamrBookmarkDto
                {
                    Name = name,
                    Tick = (int)_actor.TickIndex,
                    SimTimeSec = _actor.SimTimeS,
                    TakeId = ActiveTakeId ?? "take_0"
                };
                _bookmarks.Add(dto);
                return dto;
            }

            public void ApplyDevOp(HamrDevOp op) { }
            public void SetCamera(float? yawDeg, float? pitchDeg, string? mode) { }
            public void SyncPauseState(bool paused) { }
            public void FlushRender() { }
            public string? CaptureFramePng(string outPath) => null;
            public void DrainCollisions(List<HamrCollisionEvent> destination) { }
            public void DrainEvents(List<string> destination) { }
            public void RequestQuit(int exitCode) { }
            public void TickWorld(double simDt) => _actor.Advance(simDt);
        }

        private sealed class MinimalTestActor : IEinheri
        {
            public uint TickIndex { get; private set; }
            public double SimTimeS { get; private set; }
            public EinheriCapabilities Capabilities => EinheriCapabilities.StandardGround;
            public IEinheriMotionModel? MotionModel => null;

            public void Advance(double simDt)
            {
                TickIndex++;
                SimTimeS += simDt;
            }

            public void SetTick(uint tick, double simTimeS)
            {
                TickIndex = tick;
                SimTimeS = simTimeS;
            }

            public EinheriObservation Observe()
            {
                var tick = new EinheriTickContext(TickIndex, 1f / 60f, (float)SimTimeS, actorId: 1u, teamId: 1u, matchSeed: 42);
                var self = new EinheriSelfState(
                    Vector3.Zero,
                    Vector3.Zero,
                    Vector3.UnitZ,
                    healthRatio: 1f,
                    shieldOrArmorRatio: 1f,
                    heatOrResourceLoad: 0f,
                    maxSpeed: 10f,
                    maxWeaponRange: 50f,
                    preferredRange: 20f,
                    is3D: false,
                    canFire: true,
                    capabilities: Capabilities);
                return new EinheriObservation(tick, self, ReadOnlySpan<EinheriContact>.Empty, EinheriZonePressure.None);
            }

            public EinheriAffordanceEstimate EstimateAffordance(in TacticalIntent intent) => EinheriAffordanceEstimate.Full;
            public EinheriExecutionFeedback Execute(in TacticalIntent intent) => EinheriExecutionFeedback.None;
        }
    }
}
