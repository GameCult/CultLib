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
    public sealed class HamrCameraAndReshootTests
    {
        private string _tempDir = string.Empty;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "hamr-camera-tests-" + Guid.NewGuid().ToString("N"));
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
        public void LegacyHost_WithoutCameraCapability_OmitsCameraOutputs_AndEmitsUnsupportedEvents()
        {
            var actor = new MinimalTestActor();
            var host = new PlainLegacyHost(actor);
            HamrSession session = CreateSession(host, HamrCaptureMode.None);

            session.BeginSession();
            PumpUntilPhase(session, host, HamrSessionPhase.IdleWaitingForCommand, simDt: 1.0 / 60.0);

            // Step 1: normal command omits extra_camera_clips and reshoot_outputs in raw JSON.
            WriteStepCommand(1, new HamrStepCommand
            {
                DurationS = 0.0,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }
            });
            PumpStep(session, host, 1, simDt: 1.0 / 60.0);
            string state1Raw = File.ReadAllText(Path.Combine(_tempDir, "state_0001.json"));
            state1Raw.Should().NotContain("\"extra_camera_clips\"");
            state1Raw.Should().NotContain("\"reshoot_outputs\"");

            // Step 2: sending camera_rig, reshoot, and extra_cameras emits clean Unsupported events without crashing.
            WriteStepCommand(2, new HamrStepCommand
            {
                DurationS = 0.0,
                CameraRig = new HamrCameraRigDto
                {
                    Name = "hero",
                    Mode = "orbit",
                    DistanceM = 12f,
                    OrbitSpeedDegPerSec = 30f
                },
                ExtraCameras = new List<HamrCameraRigDto>
                {
                    new HamrCameraRigDto { Name = "overview", Mode = "free", Position = new[] { 0f, 30f, -20f } }
                },
                Reshoot = new HamrReshootRequestDto
                {
                    TakeId = "take_0",
                    FromSec = 0.0,
                    ToSec = 2.0,
                    Fps = 10
                }
            });
            HamrStepState state2 = PumpStep(session, host, 2, simDt: 1.0 / 60.0);
            state2.Events.Should().Contain(e => e.Contains("Unsupported:") && e.Contains("camera_rig"));
            state2.Events.Should().Contain(e => e.Contains("Unsupported:") && e.Contains("reshoot"));
            state2.Events.Should().Contain(e => e.Contains("Unsupported:") && e.Contains("extra_cameras"));
            state2.ExtraCameraClips.Should().BeNull();
            state2.ReshootOutputs.Should().BeNull();
        }

        [Test]
        public void CameraHost_ReceivesRigBatchAndReshoot_AndSerializesOutputsInStateJson()
        {
            var actor = new MinimalTestActor();
            var host = new CameraMockHost(actor);
            HamrSession session = CreateSession(host, HamrCaptureMode.VideoAndFrame, enableVideoEncoding: true);

            session.BeginSession();
            PumpUntilPhase(session, host, HamrSessionPhase.IdleWaitingForCommand, simDt: 1.0 / 60.0);

            WriteStepCommand(1, new HamrStepCommand
            {
                DurationS = 0.25,
                CaptureFps = 10.0,
                CaptureMode = HamrCaptureMode.VideoAndFrame,
                CameraRig = new HamrCameraRigDto
                {
                    Name = "main_drone",
                    Mode = "host_rig",
                    RigId = "patron_drone",
                    DroneId = 7,
                    FovDeg = 60f,
                    Keyframes = new List<HamrCameraKeyframeDto>
                    {
                        new HamrCameraKeyframeDto
                        {
                            TimeSec = 0.0,
                            Position = new[] { 0f, 10f, -15f },
                            LookAt = new[] { 0f, 1f, 0f },
                            FovDeg = 55f,
                            Ease = "smoothstep"
                        }
                    }
                },
                ExtraCameras = new List<HamrCameraRigDto>
                {
                    new HamrCameraRigDto { Name = "overhead", Mode = "free", Position = new[] { 0f, 40f, 0f } },
                    new HamrCameraRigDto { Name = "chase/close", Mode = "chase", TargetContenderId = 2, DistanceM = 8f }
                },
                Reshoot = new HamrReshootRequestDto
                {
                    TakeId = "take_0",
                    FromTick = 0,
                    ToTick = 10,
                    Fps = 12,
                    Cameras = new List<HamrCameraRigDto>
                    {
                        new HamrCameraRigDto { Name = "replay_orbit", Mode = "orbit", DistanceM = 18f }
                    }
                }
            });

            HamrStepState state1 = PumpStep(session, host, 1, simDt: 1.0 / 60.0);

            host.LastCameraRig.Should().NotBeNull();
            host.LastCameraRig!.Name.Should().Be("main_drone");
            host.LastCameraRig.Mode.Should().Be("host_rig");
            host.LastCameraRig.RigId.Should().Be("patron_drone");
            host.LastCameraRig.DroneId.Should().Be(7);
            host.LastCameraRig.Keyframes.Should().ContainSingle(k => k.Ease == "smoothstep");

            host.LastReshootRequest.Should().NotBeNull();
            host.LastReshootRequest!.TakeId.Should().Be("take_0");
            host.LastReshootOutputDir.Should().Be(Path.Combine(_tempDir, "reshoots"));

            host.BatchCaptureCallCount.Should().BeGreaterThanOrEqualTo(2);

            state1.ExtraCameraClips.Should().NotBeNull().And.HaveCount(2);
            state1.ExtraCameraClips![0].Camera.Should().Be("overhead");
            state1.ExtraCameraClips[0].FramePath.Should().NotBeNull();
            File.Exists(state1.ExtraCameraClips[0].FramePath!).Should().BeTrue();
            state1.ExtraCameraClips[0].FrameCount.Should().BeGreaterThan(0);

            state1.ExtraCameraClips[1].Camera.Should().Be("chase_close");
            state1.ExtraCameraClips[1].FramePath.Should().NotBeNull();
            File.Exists(state1.ExtraCameraClips[1].FramePath!).Should().BeTrue();

            state1.ReshootOutputs.Should().NotBeNull().And.ContainSingle();
            state1.ReshootOutputs![0].Camera.Should().Be("replay_orbit");
            state1.ReshootOutputs[0].FrameCount.Should().Be(11);

            string rawJson = File.ReadAllText(Path.Combine(_tempDir, "state_0001.json"));
            rawJson.Should().Contain("\"extra_camera_clips\"");
            rawJson.Should().Contain("\"reshoot_outputs\"");
            rawJson.Should().Contain("\"replay_orbit\"");

            // Step 2: failed reshoot surfaces error in events without crashing.
            host.NextReshootResult = HamrReshootResult.Fail("missing rewind buffer");
            WriteStepCommand(2, new HamrStepCommand
            {
                DurationS = 0.0,
                CaptureMode = HamrCaptureMode.None,
                Reshoot = new HamrReshootRequestDto { TakeId = "gone" }
            });
            HamrStepState state2 = PumpStep(session, host, 2, simDt: 1.0 / 60.0);
            state2.Events.Should().Contain(e => e.Contains("Reshoot failed:") && e.Contains("missing rewind buffer"));
            state2.ReshootOutputs.Should().BeNull();
        }

        [Test]
        public void MultiSeatCameraHost_ResolvesCapabilityAndInvokesSetCameraRigAndReshoot()
        {
            var actor = new MinimalTestActor();
            var host = new MultiSeatCameraMockHost(actor);
            var options = new HamrSessionOptions(_tempDir)
            {
                InitialSettleFrames = 1,
                WindowEndSettleFrames = 1,
                EnableVideoEncoding = false,
                DefaultCaptureMode = HamrCaptureMode.FrameOnly,
                PrivilegedSeatIds = { "p1" }
            };
            var session = new HamrSession(host, options, EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));

            session.BeginSession();
            PumpUntilPhase(session, host, HamrSessionPhase.IdleWaitingForCommand, simDt: 1.0 / 60.0);

            string seatDir = session.GetSeatDir("p1");
            HamrSession.WriteJsonAtomic(Path.Combine(seatDir, "cmd_0001.json"), new HamrStepCommand
            {
                DurationS = 0.0,
                CameraRig = new HamrCameraRigDto { Name = "p1_cam", Mode = "look_at", TargetHandle = "42" },
                ExtraCameras = new List<HamrCameraRigDto>
                {
                    new HamrCameraRigDto { Name = "side", Mode = "free" }
                },
                Reshoot = new HamrReshootRequestDto { TakeId = "ms_take" }
            });

            session.StepProcessFrame(1.0 / 60.0);
            PumpUntilPhase(session, host, HamrSessionPhase.IdleWaitingForCommand, simDt: 1.0 / 60.0);

            host.LastCameraRig.Should().NotBeNull();
            host.LastCameraRig!.Name.Should().Be("p1_cam");
            host.LastReshootOutputDir.Should().Be(Path.Combine(seatDir, "reshoots"));
            host.BatchCaptureCallCount.Should().Be(1);

            string statePath = Path.Combine(seatDir, "state_0001.json");
            HamrStepState state = JsonSerializer.Deserialize<HamrStepState>(
                File.ReadAllText(statePath),
                HamrJson.SerializerOptions)!;
            state.ExtraCameraClips.Should().ContainSingle(c => c.Camera == "side" && c.FrameCount == 1);
            state.ReshootOutputs.Should().ContainSingle(c => c.Camera == "ms_cam");
        }

        private HamrSession CreateSession(IHamrHost host, HamrCaptureMode defaultCaptureMode, bool enableVideoEncoding = false)
        {
            var options = new HamrSessionOptions(_tempDir)
            {
                InitialSettleFrames = 1,
                WindowEndSettleFrames = 1,
                EnableVideoEncoding = enableVideoEncoding,
                DefaultCaptureMode = defaultCaptureMode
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

        private static readonly byte[] FakePngBytes = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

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

        private sealed class CameraMockHost : IHamrHost, IHamrCameraHost, ITestTickHost
        {
            private readonly MinimalTestActor _actor;
            public IEinheri Actor => _actor;
            public SmartObjectOntology? Ontology => null;

            public HamrCameraRigDto? LastCameraRig { get; private set; }
            public HamrReshootRequestDto? LastReshootRequest { get; private set; }
            public string? LastReshootOutputDir { get; private set; }
            public int BatchCaptureCallCount { get; private set; }
            public HamrReshootResult? NextReshootResult { get; set; }

            public CameraMockHost(MinimalTestActor actor) => _actor = actor;

            public void SetCameraRig(HamrCameraRigDto? rig) => LastCameraRig = rig;

            public IReadOnlyList<byte[]?> CaptureCameraBatchPng(IReadOnlyList<HamrCameraRigDto> rigs)
            {
                BatchCaptureCallCount++;
                var results = new List<byte[]?>(rigs.Count);
                for (int i = 0; i < rigs.Count; i++)
                {
                    results.Add(FakePngBytes);
                }
                return results;
            }

            public HamrReshootResult Reshoot(HamrReshootRequestDto request, string outputDir)
            {
                LastReshootRequest = request;
                LastReshootOutputDir = outputDir;
                if (NextReshootResult.HasValue)
                {
                    return NextReshootResult.Value;
                }
                return HamrReshootResult.Ok(new List<HamrCameraClipDto>
                {
                    new HamrCameraClipDto
                    {
                        Camera = request.Cameras != null && request.Cameras.Count > 0 && !string.IsNullOrWhiteSpace(request.Cameras[0].Name)
                            ? request.Cameras[0].Name!
                            : "reshoot",
                        ClipPath = Path.Combine(outputDir, "replay.mp4"),
                        FramePath = Path.Combine(outputDir, "replay.png"),
                        FrameCount = 11
                    }
                });
            }

            public void ApplyDevOp(HamrDevOp op) { }
            public void SetCamera(float? yawDeg, float? pitchDeg, string? mode) { }
            public void SyncPauseState(bool paused) { }
            public void FlushRender() { }
            public string? CaptureFramePng(string outPath)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
                File.WriteAllBytes(outPath, FakePngBytes);
                return outPath;
            }
            public void DrainCollisions(List<HamrCollisionEvent> destination) { }
            public void DrainEvents(List<string> destination) { }
            public void RequestQuit(int exitCode) { }
            public void TickWorld(double simDt) => _actor.Advance(simDt);
        }

        private sealed class MultiSeatCameraMockHost : IMultiSeatHamrHost, IHamrCameraHost, ITestTickHost
        {
            private readonly MinimalTestActor _actor;
            private readonly IHamrSeat[] _seats;

            public HamrCameraRigDto? LastCameraRig { get; private set; }
            public string? LastReshootOutputDir { get; private set; }
            public int BatchCaptureCallCount { get; private set; }

            public IReadOnlyList<IHamrSeat> Seats => _seats;
            public SmartObjectOntology? Ontology => null;

            public MultiSeatCameraMockHost(MinimalTestActor actor)
            {
                _actor = actor;
                _seats = new IHamrSeat[] { new StubSeat("p1", actor) };
            }

            public void SetCameraRig(HamrCameraRigDto? rig) => LastCameraRig = rig;

            public IReadOnlyList<byte[]?> CaptureCameraBatchPng(IReadOnlyList<HamrCameraRigDto> rigs)
            {
                BatchCaptureCallCount++;
                var results = new List<byte[]?>(rigs.Count);
                for (int i = 0; i < rigs.Count; i++)
                {
                    results.Add(FakePngBytes);
                }
                return results;
            }

            public HamrReshootResult Reshoot(HamrReshootRequestDto request, string outputDir)
            {
                LastReshootOutputDir = outputDir;
                return HamrReshootResult.Ok(new List<HamrCameraClipDto>
                {
                    new HamrCameraClipDto { Camera = "ms_cam", FrameCount = 1 }
                });
            }

            public void SyncPauseState(bool paused) { }
            public void FlushRender() { }
            public void AdvanceSimulationTick(double simDt) => _actor.Advance(simDt);
            public void OnSeatStatusChanged(string seatId, HamrSeatStatus status) { }
            public void RequestQuit(int exitCode) { }
            public void TickWorld(double simDt) { }

            private sealed class StubSeat : IHamrSeat
            {
                public string SeatId { get; }
                public IEinheri Actor { get; }
                public IHamrRichTelemetryHost? RichTelemetry => null;

                public StubSeat(string seatId, IEinheri actor)
                {
                    SeatId = seatId;
                    Actor = actor;
                }

                public void ApplyDevOp(HamrDevOp op) { }
                public void SetCamera(float? yawDeg, float? pitchDeg, string? mode) { }
                public string? CaptureFramePng(string outPath) => null;
                public void DrainCollisions(List<HamrCollisionEvent> destination) { }
                public void DrainEvents(List<string> destination) { }
            }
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
