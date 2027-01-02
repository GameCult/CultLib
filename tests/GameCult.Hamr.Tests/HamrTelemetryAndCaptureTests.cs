using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using FluentAssertions;
using GameCult.Einherjar;
using GameCult.Einherjar.Policy;
using NUnit.Framework;

namespace GameCult.Hamr.Tests
{
    [TestFixture]
    public sealed class HamrTelemetryAndCaptureTests
    {
        private string _tempDir = string.Empty;

        private enum DoorState { Closed, Open }
        private enum DoorVerb { OpenDoor }

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "hamr-e8a-tests-" + Guid.NewGuid().ToString("N"));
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
        public void CaptureModeNone_SkipsAllVisualWork_AndFrameOnlyCapturesOneEndPngWithoutFfmpeg()
        {
            var actor = new TelemetryActor();
            var host = new TelemetryRichHost(actor, BuildTestOntology());
            var recorder = new FfmpegFrameRecorder(probeOnInit: false);
            var options = new HamrSessionOptions(_tempDir)
            {
                DefaultCaptureMode = HamrCaptureMode.None,
                InitialSettleFrames = 6,
                WindowEndSettleFrames = 4,
                EnableVideoEncoding = true
            };

            var session = new HamrSession(host, options, recorder: recorder);
            session.BeginSession();

            // CaptureMode.None finalizes initial settle immediately (0 settle frames, 0 FlushRender, 0 PNGs, 0 FFmpeg probe)
            session.Phase.Should().Be(HamrSessionPhase.IdleWaitingForCommand);
            host.FlushRenderCalls.Should().Be(0);
            host.CaptureFrameCalls.Should().Be(0);
            recorder.HasProbed.Should().BeFalse();

            HamrReadyState ready = ReadJson<HamrReadyState>(Path.Combine(_tempDir, "ready.json"));
            ready.DefaultCaptureMode.Should().Be(HamrCaptureMode.None);
            ready.FramePath.Should().BeNull();
            ready.FfmpegProbed.Should().BeFalse();
            ready.FfmpegAvailable.Should().BeFalse();
            ready.SchemaPath.Should().NotBeNullOrEmpty();
            File.Exists(ready.SchemaPath!).Should().BeTrue();

            // Step 1: default CaptureMode.None -> 0 captures, 0 flushes, 0 frames_0001 dir, 0 settle frames
            WriteCommand(1, new HamrStepCommand { DurationS = 0.5, Mode = HamrMode.Intent, Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold } });
            session.StepProcessFrame(1.0 / 60.0);
            session.Phase.Should().Be(HamrSessionPhase.RunningWindow);

            for (int i = 0; i < 30 && session.Phase == HamrSessionPhase.RunningWindow; i++)
            {
                actor.StepClock(1.0 / 60.0);
                session.StepSimulationTick(1.0 / 60.0);
                session.StepProcessFrame(1.0 / 60.0);
            }

            session.Phase.Should().Be(HamrSessionPhase.IdleWaitingForCommand);
            host.FlushRenderCalls.Should().Be(0);
            host.CaptureFrameCalls.Should().Be(0);
            Directory.Exists(Path.Combine(_tempDir, "frames_0001")).Should().BeFalse();
            recorder.HasProbed.Should().BeFalse();

            HamrStepState state1 = ReadJson<HamrStepState>(Path.Combine(_tempDir, "state_0001.json"));
            state1.LastFramePath.Should().BeNull();
            state1.ClipPath.Should().BeNull();
            state1.WindowDigest.Should().NotBeNull();
            state1.WindowDigest!.Ticks.Should().Be(30);

            // Step 2: explicit FrameOnly -> 1 end-of-window PNG, 0 mid-window sequence frames, 0 FFmpeg probe
            WriteCommand(2, new HamrStepCommand
            {
                DurationS = 0.5,
                CaptureMode = HamrCaptureMode.FrameOnly,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }
            });
            session.StepProcessFrame(1.0 / 60.0);
            for (int i = 0; i < 30 && session.Phase == HamrSessionPhase.RunningWindow; i++)
            {
                actor.StepClock(1.0 / 60.0);
                session.StepSimulationTick(1.0 / 60.0);
                session.StepProcessFrame(1.0 / 60.0);
            }
            // FrameOnly honors WindowEndSettleFrames
            session.Phase.Should().Be(HamrSessionPhase.SettlingWindowEnd);
            for (int i = 0; i < 4; i++)
            {
                session.StepProcessFrame(1.0 / 60.0);
            }

            session.Phase.Should().Be(HamrSessionPhase.IdleWaitingForCommand);
            host.FlushRenderCalls.Should().Be(1);
            host.CaptureFrameCalls.Should().Be(1);
            Directory.Exists(Path.Combine(_tempDir, "frames_0002")).Should().BeFalse();
            recorder.HasProbed.Should().BeFalse();

            HamrStepState state2 = ReadJson<HamrStepState>(Path.Combine(_tempDir, "state_0002.json"));
            state2.LastFramePath.Should().NotBeNullOrEmpty();
            state2.ClipPath.Should().BeNull();

            // Step 3: explicit VideoAndFrame triggers lazy FFmpeg probe on demand
            WriteCommand(3, new HamrStepCommand
            {
                DurationS = 0.0,
                CaptureMode = HamrCaptureMode.VideoAndFrame
            });
            session.StepProcessFrame(1.0 / 60.0);
            recorder.HasProbed.Should().BeTrue();
        }

        [Test]
        public void ReadyJson_VideoAndFrame_ProbesFfmpegAndReportsActualAvailability()
        {
            var actor = new TelemetryActor();
            var host = new TelemetryRichHost(actor, BuildTestOntology());
            var lazyRecorder = new FfmpegFrameRecorder(probeOnInit: false);
            var options = new HamrSessionOptions(_tempDir)
            {
                DefaultCaptureMode = HamrCaptureMode.VideoAndFrame,
                InitialSettleFrames = 1,
                EnableVideoEncoding = true
            };

            string? originalPath = Environment.GetEnvironmentVariable("PATH");
            string emptyBinDir = Path.Combine(_tempDir, "empty-path");
            Directory.CreateDirectory(emptyBinDir);
            try
            {
                Environment.SetEnvironmentVariable("PATH", emptyBinDir);
                var session = new HamrSession(host, options, recorder: lazyRecorder);
                session.BeginSession();
                session.StepProcessFrame(1.0 / 60.0);

                session.Phase.Should().Be(HamrSessionPhase.IdleWaitingForCommand);
                lazyRecorder.HasProbed.Should().BeTrue();
                lazyRecorder.IsAvailable.Should().BeFalse();

                HamrReadyState ready = ReadJson<HamrReadyState>(Path.Combine(_tempDir, "ready.json"));
                ready.FfmpegProbed.Should().BeTrue();
                ready.FfmpegAvailable.Should().BeFalse();
            }
            finally
            {
                Environment.SetEnvironmentVariable("PATH", originalPath);
            }
        }

        [Test]
        public void BreakWhen_PythonicOperators_LevelDefault_AndMinElapsedEdgeLatch()
        {
            var actor = new TelemetryActor { Health = 1.0f };
            var host = new TelemetryRichHost(actor, null);
            var options = new HamrSessionOptions(_tempDir) { DefaultCaptureMode = HamrCaptureMode.None };
            var session = new HamrSession(host, options);
            session.BeginSession();

            // 1. Level-triggered default with Pythonic 'and' / 'not' fires immediately when already true
            actor.Health = 0.3f;
            WriteCommand(1, new HamrStepCommand
            {
                DurationS = 2.0,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold },
                BreakWhen = new List<HamrBreakRuleDto>
                {
                    new HamrBreakRuleDto { Name = "low_hp_level", When = "self.health < 0.5 and not False" }
                }
            });
            session.StepProcessFrame(1.0 / 60.0);
            actor.StepClock(0.1);
            session.StepSimulationTick(0.1);
            session.Phase.Should().Be(HamrSessionPhase.IdleWaitingForCommand);

            HamrStepState state1 = ReadJson<HamrStepState>(Path.Combine(_tempDir, "state_0001.json"));
            state1.WindowEndReason.Should().Be(HamrWindowEndReason.BreakWhen);
            state1.BreakRuleTriggered.Should().Be("low_hp_level");

            // 2. on_edge=true with min_elapsed_s=0.5: rising edge at t=0.1 MUST be latched and fire at t=0.5 (never swallowed!)
            actor.Health = 1.0f;
            WriteCommand(2, new HamrStepCommand
            {
                DurationS = 2.0,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold },
                BreakWhen = new List<HamrBreakRuleDto>
                {
                    new HamrBreakRuleDto
                    {
                        Name = "latched_edge",
                        When = "self.health < 0.5 and not (self.health > 0.8)",
                        OnEdge = true,
                        MinElapsedS = 0.5f
                    }
                }
            });
            session.StepProcessFrame(1.0 / 60.0);
            session.Phase.Should().Be(HamrSessionPhase.RunningWindow);

            // Tick 1 (t=0.1): health drops -> rising edge happens BEFORE min_elapsed_s=0.5
            actor.Health = 0.3f;
            actor.StepClock(0.1);
            session.StepSimulationTick(0.1);
            session.Phase.Should().Be(HamrSessionPhase.RunningWindow);

            // Ticks 2..4 (t=0.2..0.4): still below min_elapsed_s
            for (int t = 2; t <= 4; t++)
            {
                actor.StepClock(0.1);
                session.StepSimulationTick(0.1);
                session.Phase.Should().Be(HamrSessionPhase.RunningWindow);
            }

            // Tick 5 (t=0.5): latched rising edge MUST fire now
            actor.StepClock(0.1);
            session.StepSimulationTick(0.1);
            session.Phase.Should().Be(HamrSessionPhase.IdleWaitingForCommand);

            HamrStepState state2 = ReadJson<HamrStepState>(Path.Combine(_tempDir, "state_0002.json"));
            state2.WindowEndReason.Should().Be(HamrWindowEndReason.BreakWhen);
            state2.BreakRuleTriggered.Should().Be("latched_edge");
            state2.WindowDigest!.SimDurationS.Should().BeApproximately(0.5, 1e-3);

            // 3. on_edge=true with min_elapsed_s=0.5: false -> true -> false BEFORE min_elapsed_s MUST clear latch and NOT fire
            actor.Health = 1.0f;
            WriteCommand(3, new HamrStepCommand
            {
                DurationS = 0.8,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold },
                BreakWhen = new List<HamrBreakRuleDto>
                {
                    new HamrBreakRuleDto
                    {
                        Name = "transient_edge",
                        When = "self.health < 0.5",
                        OnEdge = true,
                        MinElapsedS = 0.5f
                    }
                }
            });
            session.StepProcessFrame(1.0 / 60.0);
            session.Phase.Should().Be(HamrSessionPhase.RunningWindow);

            // Tick 1 (t=0.1): dips below 0.5 (rising edge latched)
            actor.Health = 0.3f;
            actor.StepClock(0.1);
            session.StepSimulationTick(0.1);
            session.Phase.Should().Be(HamrSessionPhase.RunningWindow);

            // Tick 2 (t=0.2): recovers above 0.5 before min_elapsed_s (latch MUST clear)
            actor.Health = 0.9f;
            for (int t = 2; t <= 8; t++)
            {
                actor.StepClock(0.1);
                session.StepSimulationTick(0.1);
            }
            session.Phase.Should().Be(HamrSessionPhase.IdleWaitingForCommand);

            HamrStepState state3 = ReadJson<HamrStepState>(Path.Combine(_tempDir, "state_0003.json"));
            state3.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
            state3.BreakRuleTriggered.Should().BeNull();
        }

        [Test]
        public void WindowAccumulator_TracksKinematics_ScalarRanges_BranchDwell_BearingDeg_AndEventCap()
        {
            // Verify right-handed Y-up default: Cross(forward, UnitY) = (-fz, 0, fx)
            // Godot-style forward (0, 0, -1): right is +X -> +90, left is -X -> -90
            HamrWindowAccumulator.ComputeBearingDeg(-Vector3.UnitZ, -Vector3.UnitZ).Should().BeApproximately(0f, 1e-2f);
            HamrWindowAccumulator.ComputeBearingDeg(-Vector3.UnitZ, Vector3.UnitX).Should().BeApproximately(90f, 1e-2f);
            HamrWindowAccumulator.ComputeBearingDeg(-Vector3.UnitZ, -Vector3.UnitX).Should().BeApproximately(-90f, 1e-2f);
            MathF.Abs(HamrWindowAccumulator.ComputeBearingDeg(-Vector3.UnitZ, Vector3.UnitZ)).Should().BeApproximately(180f, 1e-2f);

            // Right-handed with forward (0, 0, +1): +X is to the LEFT (-90), -X is to the RIGHT (+90)
            HamrWindowAccumulator.ComputeBearingDeg(Vector3.UnitZ, Vector3.UnitX).Should().BeApproximately(-90f, 1e-2f);
            HamrWindowAccumulator.ComputeBearingDeg(Vector3.UnitZ, -Vector3.UnitX).Should().BeApproximately(90f, 1e-2f);

            // Explicit left-handed Y-up (Unity): forward (0, 0, +1) -> +X is +90, -X is -90
            HamrWindowAccumulator.ComputeBearingDeg(Vector3.UnitZ, Vector3.UnitZ, leftHanded: true).Should().BeApproximately(0f, 1e-2f);
            HamrWindowAccumulator.ComputeBearingDeg(Vector3.UnitZ, Vector3.UnitX, leftHanded: true).Should().BeApproximately(90f, 1e-2f);
            HamrWindowAccumulator.ComputeBearingDeg(Vector3.UnitZ, -Vector3.UnitX, leftHanded: true).Should().BeApproximately(-90f, 1e-2f);
            MathF.Abs(HamrWindowAccumulator.ComputeBearingDeg(Vector3.UnitZ, -Vector3.UnitZ, leftHanded: true)).Should().BeApproximately(180f, 1e-2f);

            const string policySrc = """
                rule engage:
                    hold()
                rule idle:
                    hold()
                """;
            PythonicPolicyParser.TryCompile(policySrc, out CompiledPolicy policy, out _).Should().BeTrue();

            // Use right-handed default with forward = -UnitZ (Godot convention: +X is right, -X is left)
            var acc = new HamrWindowAccumulator(leftHanded: false);
            var host = new TelemetryRichHost(new TelemetryActor(), null);

            // Hostile directly to the right (+X) when facing -Z
            var hostile = new EinheriContact(
                handleId: 9001UL,
                kind: EinheriContactKind.HostileCombatant,
                flags: EinheriContactFlags.Visible | EinheriContactFlags.CanEngage,
                position: new Vector3(10f, 0f, 0f));
            var contacts = new[] { hostile };

            // Tick 1: start at (0,0,0), hp=1.0, heat=0.2, branch 0
            var obs1 = new EinheriObservation(
                new EinheriTickContext(1u, 0.5f, 0.5f, 1u, 1u, 1),
                new EinheriSelfState(new Vector3(0f, 0f, 0f), Vector3.Zero, -Vector3.UnitZ, healthRatio: 1.0f, heatOrResourceLoad: 0.2f),
                contacts);
            // Also verify O(1) bearing normalization on extreme finite floats (no infinite loop!)
            host.PendingStructuredEvents.Add(new HamrDigestEventDto { SimTimeS = 0.5, Kind = "huge_bearing_1", BearingDeg = 1e20f });
            host.PendingStructuredEvents.Add(new HamrDigestEventDto { SimTimeS = 0.5, Kind = "huge_bearing_2", BearingDeg = float.MaxValue });
            acc.RecordTick(in obs1, 0.5, activeLeafBranchIndex: 0, richHost: host);

            // Tick 2: move to (3,0,0), take damage (hp=0.6), overheat (heat=0.9), blocked on left (-X), branch 1
            var blockedFeedback = EinheriExecutionFeedback.Blocked(
                TacticalIntentKind.MoveTo,
                targetHandle: 0UL,
                failureReason: EinheriFailureReason.Obstructed,
                blockerDirection: -Vector3.UnitX,
                blockerDistanceM: 2.5f,
                blockerHandle: 77UL);
            var obs2 = new EinheriObservation(
                new EinheriTickContext(2u, 0.5f, 1.0f, 1u, 1u, 1),
                new EinheriSelfState(new Vector3(3f, 0f, 0f), Vector3.Zero, -Vector3.UnitZ, healthRatio: 0.6f, heatOrResourceLoad: 0.9f),
                contacts,
                EinheriZonePressure.None,
                blockedFeedback);
            // Queue 40 host events to verify MaxDigestEvents cap & events_dropped
            for (int i = 0; i < 40; i++)
            {
                host.PendingStructuredEvents.Add(new HamrDigestEventDto { SimTimeS = 1.0, Kind = $"ev_{i}" });
            }
            acc.RecordTick(in obs2, 0.5, activeLeafBranchIndex: 1, richHost: host);

            // Tick 3: move back to (0,0,4) -> path = 3 + 5 = 8, net displacement = 4
            var obs3 = new EinheriObservation(
                new EinheriTickContext(3u, 0.5f, 1.5f, 1u, 1u, 1),
                new EinheriSelfState(new Vector3(0f, 0f, 4f), Vector3.Zero, -Vector3.UnitZ, healthRatio: 0.7f, heatOrResourceLoad: 0.5f),
                ReadOnlySpan<EinheriContact>.Empty);
            acc.RecordTick(in obs3, 0.5, activeLeafBranchIndex: 1, richHost: host);

            HamrWindowDigestDto digest = acc.BuildDigest(policy);
            digest.Ticks.Should().Be(3);
            digest.SimDurationS.Should().BeApproximately(1.5, 1e-3);
            digest.PathDistanceM.Should().BeApproximately(8.0f, 1e-3f);
            digest.NetDisplacementM.Should().BeApproximately(4.0f, 1e-3f);
            digest.AvgSpeed.Should().BeApproximately(8.0f / 1.5f, 1e-2f);
            digest.Health.Start.Should().BeApproximately(1.0f, 1e-3f);
            digest.Health.Min.Should().BeApproximately(0.6f, 1e-3f);
            digest.Health.Max.Should().BeApproximately(1.0f, 1e-3f);
            digest.Health.End.Should().BeApproximately(0.7f, 1e-3f);
            digest.Health.Delta.Should().BeApproximately(-0.3f, 1e-3f);
            digest.HeatOrResource.Max.Should().BeApproximately(0.9f, 1e-3f);
            digest.PeakHostileCount.Should().Be(1);
            digest.MinHostileDistM.Should().BeApproximately(7.0f, 1e-3f);
            digest.BlockedTimeS.Should().BeApproximately(0.5f, 1e-3f);
            digest.BranchDwellS["engage"].Should().BeApproximately(0.5f, 1e-3f);
            digest.BranchDwellS["idle"].Should().BeApproximately(1.0f, 1e-3f);

            digest.NotableEvents.Should().HaveCount(HamrWindowAccumulator.MaxDigestEvents);
            digest.EventsDropped.Should().BeGreaterThan(0);

            HamrDigestEventDto huge1 = digest.NotableEvents.First(e => e.Kind == "huge_bearing_1");
            huge1.BearingDeg.Should().NotBeNull();
            MathF.Abs(huge1.BearingDeg!.Value).Should().BeLessThanOrEqualTo(180f);

            HamrDigestEventDto huge2 = digest.NotableEvents.First(e => e.Kind == "huge_bearing_2");
            huge2.BearingDeg.Should().NotBeNull();
            MathF.Abs(huge2.BearingDeg!.Value).Should().BeLessThanOrEqualTo(180f);

            HamrDigestEventDto dmg = digest.NotableEvents.First(e => e.Kind == "damage_taken");
            dmg.SubjectHandle.Should().Be(9001UL);
            dmg.BearingDeg.Should().BeApproximately(90f, 1e-2f);
            dmg.Delta.Should().BeApproximately(-0.4f, 1e-3f);

            HamrDigestEventDto blk = digest.NotableEvents.First(e => e.Kind == "blocked_started");
            blk.BearingDeg.Should().BeApproximately(-90f, 1e-2f);
            blk.SubjectHandle.Should().Be(77UL);
        }

        [Test]
        public void RichTelemetryHost_EnforcesFogOfWar_SanitizesDescriptors_AndSerializesLootCategory()
        {
            var actor = new TelemetryActor();
            actor.Contacts.Add(new EinheriContact(
                handleId: 5001UL,
                kind: EinheriContactKind.LootDrop,
                flags: EinheriContactFlags.Visible,
                position: new Vector3(5f, 0f, 0f),
                valueScore: 1f,
                lootCategory: EinheriLootFilter.Weapon));

            var host = new TelemetryRichHost(actor, BuildTestOntology());
            // Secret unsensed contact 9999 exists in host world, NOT in actor's sensed observation!
            host.DescriptorsByHandle[5001UL] = new HamrContactDescriptor
            {
                DisplayName = "Plasma Rifle",
                Category = "weapon",
                Tags = Enumerable.Range(0, 12).Select(i => $"tag_{i}").ToList(),
                Stats = Enumerable.Range(0, 16).ToDictionary(i => $"stat_{i}", i => i == 0 ? float.NaN : (i == 1 ? float.PositiveInfinity : (float)i))
            };
            host.DescriptorsByHandle[9999UL] = new HamrContactDescriptor { DisplayName = "HiddenBoss" };

            var session = new HamrSession(host, new HamrSessionOptions(_tempDir) { DefaultCaptureMode = HamrCaptureMode.None });
            session.BeginSession();

            // Fog-of-War: DescribeContact MUST ONLY be called for sensed handle 5001, NEVER for unsensed 9999
            host.DescribedHandles.Should().Contain(5001UL);
            host.DescribedHandles.Should().NotContain(9999UL);

            string rawJson = File.ReadAllText(Path.Combine(_tempDir, "state_0000.json"));
            rawJson.Should().Contain("\"loot_category\": \"weapon\"");

            HamrStepState state0 = ReadJson<HamrStepState>(Path.Combine(_tempDir, "state_0000.json"));
            state0.ObservationSummary!.Self.Descriptor.Should().NotBeNull();
            state0.ObservationSummary.Self.Descriptor!.DisplayName.Should().Be("TestRover");

            HamrContactDto lootDto = state0.ObservationSummary.Contacts.Single(c => c.HandleId == 5001UL);
            lootDto.LootCategory.Should().Be(EinheriLootFilter.Weapon);
            lootDto.Descriptor.Should().NotBeNull();
            lootDto.Descriptor!.Tags!.Count.Should().Be(HamrContactDescriptor.MaxTags);
            lootDto.Descriptor.Stats!.Count.Should().Be(HamrContactDescriptor.MaxStats);
            lootDto.Descriptor.Stats["stat_0"].Should().Be(0f);
            lootDto.Descriptor.Stats["stat_1"].Should().Be(0f);
        }

        [Test]
        public void SchemaJson_MatchesCompilerAndOntology_EveryEntryCompiles()
        {
            var actor = new TelemetryActor();
            var host = new TelemetryRichHost(actor, BuildTestOntology());
            var session = new HamrSession(host, new HamrSessionOptions(_tempDir) { DefaultCaptureMode = HamrCaptureMode.None });
            session.BeginSession();

            HamrReadyState ready = ReadJson<HamrReadyState>(Path.Combine(_tempDir, "ready.json"));
            HamrSchemaDto schema = ReadJson<HamrSchemaDto>(ready.SchemaPath!);

            schema.Sensors.Should().NotBeEmpty();
            schema.Functions.Should().NotBeEmpty();
            schema.IntentKinds.Should().Contain("move_to");
            schema.LootFilters.Should().Contain("weapon");
            schema.CaptureModes.Should().ContainInOrder("none", "frame_only", "video_and_frame");
            schema.OntologyArchetypes.Should().HaveCount(1);
            schema.OntologyArchetypes[0].Name.Should().Be("DoorVerb");
            schema.OntologyArchetypes[0].Affordances.Single().Name.Should().Be("open_door");

            foreach (HamrSensorSchemaDto s in schema.Sensors)
            {
                if (!s.PolicyOnly)
                {
                    PolicyExpressionCompiler.TryCompileStandalone(s.Name, out _, out PolicyCompileError err)
                        .Should().BeTrue($"schema sensor '{s.Name}' failed: {err}");
                }
            }
            foreach (HamrFunctionSchemaDto fn in schema.Functions)
            {
                string expr = $"{fn.Name}({string.Join(", ", Enumerable.Repeat("0", fn.Arity))})";
                PolicyExpressionCompiler.TryCompileStandalone(expr, out _, out PolicyCompileError err)
                    .Should().BeTrue($"schema function '{expr}' failed: {err}");
            }
        }

        [Test]
        public void PolicyContinuationAcrossWindows_ResetsWindowTelemetry_PreservesCumulativeTotals()
        {
            var actor = new TelemetryActor { Health = 1.0f };
            var host = new TelemetryRichHost(actor, null);
            var session = new HamrSession(host, new HamrSessionOptions(_tempDir) { DefaultCaptureMode = HamrCaptureMode.None });
            session.BeginSession();

            const string src = """
                rule low_hp(when=self.health < 0.5):
                    retreat_and_repair(position=(0, 0, 0))
                rule healthy:
                    hold()
                """;

            // Window 1: compile policy, run 4 ticks (2 healthy, then 2 low_hp -> 1 branch switch)
            WriteCommand(1, new HamrStepCommand { DurationS = 0.4, Mode = HamrMode.Policy, PolicySource = src });
            session.StepProcessFrame(1.0 / 60.0);
            for (int t = 0; t < 4; t++)
            {
                if (t == 2) actor.Health = 0.2f;
                actor.StepClock(0.1);
                session.StepSimulationTick(0.1);
            }
            session.Phase.Should().Be(HamrSessionPhase.IdleWaitingForCommand);

            HamrStepState s1 = ReadJson<HamrStepState>(Path.Combine(_tempDir, "state_0001.json"));
            s1.PolicyTelemetry.Should().NotBeNull();
            s1.PolicyTelemetry!.TicksEvaluated.Should().Be(4u);
            s1.PolicyTelemetry.TotalTicksEvaluated.Should().Be(4u);
            s1.PolicyTelemetry.BranchSwitches.Should().Be(1u);
            s1.PolicyTelemetry.TotalBranchSwitches.Should().Be(1u);

            // Window 2: continue existing policy (no Policy / PolicySource payload), run 3 ticks in low_hp
            WriteCommand(2, new HamrStepCommand { DurationS = 0.3, Mode = HamrMode.Policy });
            session.StepProcessFrame(1.0 / 60.0);
            for (int t = 0; t < 3; t++)
            {
                actor.StepClock(0.1);
                session.StepSimulationTick(0.1);
            }
            session.Phase.Should().Be(HamrSessionPhase.IdleWaitingForCommand);

            HamrStepState s2 = ReadJson<HamrStepState>(Path.Combine(_tempDir, "state_0002.json"));
            s2.PolicyTelemetry!.TicksEvaluated.Should().Be(3u);
            s2.PolicyTelemetry.TotalTicksEvaluated.Should().Be(7u);
            s2.PolicyTelemetry.BranchSwitches.Should().Be(0u);
            s2.PolicyTelemetry.TotalBranchSwitches.Should().Be(1u);
            HamrPolicyBranchTelemetryDto lowHp = s2.PolicyTelemetry.Branches.Single(b => b.Name == "low_hp");
            lowHp.WindowActivations.Should().Be(0u);
            lowHp.Activations.Should().Be(1u);
            lowHp.WindowActiveTimeS.Should().BeGreaterThan(0f);
            lowHp.ActiveTimeS.Should().BeGreaterThan(lowHp.WindowActiveTimeS);
        }

        private static SmartObjectOntology BuildTestOntology()
        {
            var b = new SmartObjectOntologyBuilder();
            SmartObjectArchetype<DoorVerb> doorArch = b.DefineArchetype<DoorVerb>(interactionRange: 2.5f);
            StateVar<DoorState> door = doorArch.AddStateVar<DoorState>();
            doorArch.AddAffordance(
                DoorVerb.OpenDoor,
                when: door.Is(DoorState.Closed),
                then: door.Set(DoorState.Open),
                requiredCapabilities: EinheriCapabilities.InteractObjective);
            return b.Build();
        }

        private void WriteCommand(int step, HamrStepCommand cmd)
        {
            HamrSession.WriteJsonAtomic(Path.Combine(_tempDir, $"cmd_{step:D4}.json"), cmd);
        }

        private static T ReadJson<T>(string path)
        {
            string raw = File.ReadAllText(path, HamrJson.Utf8NoBom);
            return JsonSerializer.Deserialize<T>(raw, HamrJson.SerializerOptions)!;
        }

        private sealed class TelemetryActor : IEinheri
        {
            public uint Tick { get; private set; }
            public float Elapsed { get; private set; }
            public float Health { get; set; } = 1.0f;
            public List<EinheriContact> Contacts { get; } = new List<EinheriContact>();

            public EinheriCapabilities Capabilities => EinheriCapabilities.StandardGround;
            public IEinheriMotionModel? MotionModel => null;

            public void StepClock(double dt)
            {
                Tick++;
                Elapsed += (float)dt;
            }

            public EinheriObservation Observe()
            {
                return new EinheriObservation(
                    new EinheriTickContext(Tick, 1f / 60f, Elapsed, 10u, 1u, 42),
                    new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitZ, healthRatio: Health),
                    Contacts.ToArray());
            }

            public EinheriAffordanceEstimate EstimateAffordance(in TacticalIntent intent) => EinheriAffordanceEstimate.Full;
            public EinheriExecutionFeedback Execute(in TacticalIntent intent) => EinheriExecutionFeedback.Accepted(intent.Kind, intent.TargetHandle);
        }

        private sealed class TelemetryRichHost : IHamrHost, IHamrRichTelemetryHost
        {
            public TelemetryActor ActorImpl { get; }
            public IEinheri Actor => ActorImpl;
            public SmartObjectOntology? Ontology { get; }
            public int FlushRenderCalls { get; private set; }
            public int CaptureFrameCalls { get; private set; }
            public Dictionary<ulong, HamrContactDescriptor> DescriptorsByHandle { get; } = new Dictionary<ulong, HamrContactDescriptor>();
            public List<ulong> DescribedHandles { get; } = new List<ulong>();
            public List<HamrDigestEventDto> PendingStructuredEvents { get; } = new List<HamrDigestEventDto>();

            public TelemetryRichHost(TelemetryActor actor, SmartObjectOntology? ontology)
            {
                ActorImpl = actor;
                Ontology = ontology;
            }

            public void ApplyDevOp(HamrDevOp op) { }
            public void SetCamera(float? yawDeg, float? pitchDeg, string? mode) { }
            public void SyncPauseState(bool paused) { }
            public void FlushRender() { FlushRenderCalls++; }

            public string? CaptureFramePng(string outPath)
            {
                CaptureFrameCalls++;
                File.WriteAllBytes(outPath, new byte[] { 0x89, 0x50, 0x4E, 0x47 });
                return outPath;
            }

            public void DrainCollisions(List<HamrCollisionEvent> destination) { }
            public void DrainEvents(List<string> destination) { }
            public void RequestQuit(int exitCode) { }

            public HamrContactDescriptor? DescribeSelf() => new HamrContactDescriptor
            {
                DisplayName = "TestRover",
                Category = "rover"
            };

            public HamrContactDescriptor? DescribeContact(ulong handleId)
            {
                DescribedHandles.Add(handleId);
                return DescriptorsByHandle.TryGetValue(handleId, out HamrContactDescriptor? d) ? d : null;
            }

            public void DrainStructuredEvents(List<HamrDigestEventDto> eventsOut)
            {
                if (PendingStructuredEvents.Count > 0)
                {
                    eventsOut.AddRange(PendingStructuredEvents);
                    PendingStructuredEvents.Clear();
                }
            }
        }
    }
}
