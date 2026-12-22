using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using GameCult.Einherjar;

namespace GameCult.Hamr
{
    /// <summary>
    /// Lifecycle phase of a <see cref="HamrSession"/>.
    /// </summary>
    public enum HamrSessionPhase : byte
    {
        /// <summary>Waiting for host initialization via <see cref="HamrSession.BeginSession"/>.</summary>
        WaitingForHost = 0,

        /// <summary>Settling initial render frames before emitting <c>ready.json</c>.</summary>
        SettlingInitial = 1,

        /// <summary>Paused and polling <c>session_dir/cmd_NNNN.json</c>.</summary>
        IdleWaitingForCommand = 2,

        /// <summary>Simulation unpaused and executing the active command window.</summary>
        RunningWindow = 3,

        /// <summary>Simulation paused at window end, settling final render frames before writing <c>state_NNNN.json</c>.</summary>
        SettlingWindowEnd = 4,

        /// <summary>Session finished (quit or idle timeout).</summary>
        Done = 5
    }

    /// <summary>
    /// Configuration options for <see cref="HamrSession"/>.
    /// </summary>
    public sealed class HamrSessionOptions
    {
        /// <summary>Directory used for <c>ready.json</c>, <c>cmd_NNNN.json</c>, <c>state_NNNN.json</c>, and captures.</summary>
        public string SessionDir { get; }

        /// <summary>Number of render frames to wait before capturing <c>frame_0000.png</c> and <c>ready.json</c>.</summary>
        public int InitialSettleFrames { get; set; } = 6;

        /// <summary>Number of render frames to wait after pausing a window before finalizing <c>state_NNNN.json</c>.</summary>
        public int WindowEndSettleFrames { get; set; } = 2;

        /// <summary>Idle timeout in seconds while waiting for a command before requesting clean exit.</summary>
        public double IdleTimeoutSec { get; set; } = 600.0;

        /// <summary>Maximum number of top contacts included in <see cref="HamrStepState.ObservationSummary"/>.</summary>
        public int MaxObservationContacts { get; set; } = 16;

        /// <summary>Default frame capture rate in Hz when omitted from <see cref="HamrStepCommand.CaptureFps"/>.</summary>
        public double DefaultCaptureFps { get; set; } = 10.0;

        /// <summary>Nominal capture width reported in <c>ready.json</c>.</summary>
        public int CaptureWidth { get; set; } = 960;

        /// <summary>Nominal capture height reported in <c>ready.json</c>.</summary>
        public int CaptureHeight { get; set; } = 540;

        /// <summary>Whether to probe and invoke <c>ffmpeg</c> to mux frame sequences into MP4 clips.</summary>
        public bool EnableVideoEncoding { get; set; } = true;

        /// <summary>Timeout in milliseconds for <c>ffmpeg</c> clip muxing.</summary>
        public int FfmpegTimeoutMs { get; set; } = 30_000;

        /// <summary>
        /// Initializes <see cref="HamrSessionOptions"/> with <paramref name="sessionDir"/>.
        /// </summary>
        public HamrSessionOptions(string sessionDir)
        {
            if (string.IsNullOrWhiteSpace(sessionDir))
            {
                throw new ArgumentException("Session directory cannot be empty.", nameof(sessionDir));
            }
            SessionDir = Path.GetFullPath(sessionDir);
        }
    }

    /// <summary>
    /// Deterministic pause-step-record-act session state machine driving an <see cref="IHamrHost"/>
    /// over file-based IPC (<c>ready.json</c>, <c>cmd_NNNN.json</c>, <c>state_NNNN.json</c>).
    /// </summary>
    public sealed class HamrSession
    {
        private readonly IHamrHost _host;
        private readonly HamrSessionOptions _options;
        private readonly EinherjarRegistry _brains;
        private readonly FfmpegFrameRecorder _recorder;

        private int _settleFramesRemaining;
        private int _nextStepIndex = 1;
        private double _idleElapsedSec;
        private int _cmdReadErrorCount;

        private HamrMode _activeMode = HamrMode.Intent;
        private string? _activeBrainId;
        private IEinherjarBrain? _activeBrain;
        private bool _resetBrainOnNextTick;
        private TacticalIntent _configuredIntent = TacticalIntent.Hold();
        private EinheriRawInput _configuredRawInput = EinheriRawInput.None;
        private TacticalIntentKind _activeIntentKind = TacticalIntentKind.Hold;
        private bool _activeQuit;

        private double _windowDurationSimSec;
        private double _windowSimElapsedSec;
        private double _windowCaptureFps = 10.0;
        private double _windowCaptureIntervalSec = 0.1;
        private double _windowNextCaptureSimSec;
        private string _windowFramesDir = string.Empty;
        private int _windowFrameIndex;
        private int _windowRenderFrames;
        private long _windowWallStartTicks;

        private EinheriAffordanceEstimate _lastAffordanceEstimate = EinheriAffordanceEstimate.Full;
        private EinheriExecutionFeedback _lastFeedback = EinheriExecutionFeedback.None;
        private EinheriObservationSummary? _latestSummary;
        private double _latestSimTimeS;
        private uint _latestTickIndex;

        private readonly List<HamrCollisionEvent> _windowCollisions = new List<HamrCollisionEvent>(32);
        private readonly List<string> _windowEvents = new List<string>(16);

        /// <summary>Current lifecycle phase of the session.</summary>
        public HamrSessionPhase Phase { get; private set; } = HamrSessionPhase.WaitingForHost;

        /// <summary>True when the simulation should remain paused between command windows.</summary>
        public bool IsSimulationPaused { get; private set; } = true;

        /// <summary>1-based index of the next expected <c>cmd_NNNN.json</c> file.</summary>
        public int NextStepIndex => _nextStepIndex;

        /// <summary>Resolved session directory path.</summary>
        public string SessionDir => _options.SessionDir;

        /// <summary>
        /// Initializes a <see cref="HamrSession"/> bound to <paramref name="host"/>.
        /// </summary>
        public HamrSession(
            IHamrHost host,
            HamrSessionOptions options,
            EinherjarRegistry? brains = null,
            FfmpegFrameRecorder? recorder = null)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _brains = brains ?? EinherjarRegistry.Default;
            Directory.CreateDirectory(_options.SessionDir);
            _recorder = recorder ?? new FfmpegFrameRecorder(
                probeOnInit: _options.EnableVideoEncoding,
                timeoutMs: _options.FfmpegTimeoutMs);
        }

        /// <summary>
        /// Transitions from <see cref="HamrSessionPhase.WaitingForHost"/> into initial settling,
        /// pausing the host and flushing render state.
        /// </summary>
        public void BeginSession()
        {
            if (Phase != HamrSessionPhase.WaitingForHost)
            {
                return;
            }

            _host.FlushRender();
            IsSimulationPaused = true;
            _host.SyncPauseState(paused: true);
            _settleFramesRemaining = Math.Max(0, _options.InitialSettleFrames);
            Phase = HamrSessionPhase.SettlingInitial;

            if (_settleFramesRemaining == 0)
            {
                FinalizeInitialSettle();
            }
        }

        /// <summary>
        /// Advances the session state machine by one render/process frame.
        /// Call from the host frame loop (e.g. <c>_Process</c> or <c>Update</c>).
        /// </summary>
        public void StepProcessFrame(double realDt)
        {
            double dt = double.IsFinite(realDt) && realDt > 0.0 ? realDt : 0.0;

            switch (Phase)
            {
                case HamrSessionPhase.WaitingForHost:
                    BeginSession();
                    break;

                case HamrSessionPhase.SettlingInitial:
                    _settleFramesRemaining--;
                    if (_settleFramesRemaining <= 0)
                    {
                        FinalizeInitialSettle();
                    }
                    break;

                case HamrSessionPhase.IdleWaitingForCommand:
                {
                    _idleElapsedSec += dt;
                    if (_options.IdleTimeoutSec > 0.0 && _idleElapsedSec >= _options.IdleTimeoutSec)
                    {
                        _windowEvents.Add($"Idle timeout ({_options.IdleTimeoutSec:F0}s) reached; exiting cleanly.");
                        Phase = HamrSessionPhase.Done;
                        _host.RequestQuit(0);
                        return;
                    }

                    string cmdPath = Path.Combine(_options.SessionDir, $"cmd_{_nextStepIndex:D4}.json");
                    if (!File.Exists(cmdPath))
                    {
                        return;
                    }
                    if (!TryLoadCommand(cmdPath, out HamrStepCommand cmd, out string? loadError))
                    {
                        return;
                    }

                    BeginCommand(cmd, loadError);
                    break;
                }

                case HamrSessionPhase.RunningWindow:
                {
                    _windowRenderFrames++;
                    if (_windowSimElapsedSec >= _windowNextCaptureSimSec)
                    {
                        Directory.CreateDirectory(_windowFramesDir);
                        string seqPath = Path.Combine(_windowFramesDir, $"f_{_windowFrameIndex:D4}.png");
                        if (_host.CaptureFramePng(seqPath) != null)
                        {
                            _windowFrameIndex++;
                        }
                        while (_windowNextCaptureSimSec <= _windowSimElapsedSec)
                        {
                            _windowNextCaptureSimSec += _windowCaptureIntervalSec;
                        }
                    }
                    break;
                }

                case HamrSessionPhase.SettlingWindowEnd:
                    _settleFramesRemaining--;
                    if (_settleFramesRemaining <= 0)
                    {
                        FinalizeWindow();
                    }
                    break;
            }
        }

        /// <summary>
        /// Steps one simulation tick while <see cref="Phase"/> is <see cref="HamrSessionPhase.RunningWindow"/>,
        /// driving <see cref="IEinheri.Observe"/> -&gt; brain/intent/raw -&gt; <see cref="IEinheri.EstimateAffordance"/>
        /// -&gt; <see cref="IEinheri.Execute"/>.
        /// </summary>
        public void StepSimulationTick(double simDt)
        {
            if (Phase != HamrSessionPhase.RunningWindow)
            {
                return;
            }

            double dt = double.IsFinite(simDt) && simDt > 0.0 ? simDt : 0.0;
            EinheriObservation obs = _host.Actor.Observe();
            RefreshObservationMetadata(in obs);

            TacticalIntent intent;
            switch (_activeMode)
            {
                case HamrMode.Brain:
                {
                    if (_activeBrain == null)
                    {
                        intent = TacticalIntent.Hold();
                        break;
                    }
                    if (_resetBrainOnNextTick)
                    {
                        _activeBrain.Reset(obs.Tick.MatchSeed, obs.Tick.ActorId, obs.Tick.TeamId);
                        _resetBrainOnNextTick = false;
                    }
                    intent = _activeBrain.Decide(in obs);
                    break;
                }

                case HamrMode.Raw:
                    intent = TacticalIntent.RawOverride(_configuredRawInput);
                    break;

                default:
                    intent = _configuredIntent;
                    break;
            }

            _activeIntentKind = intent.Kind;
            _lastAffordanceEstimate = _host.Actor.EstimateAffordance(in intent);
            _lastFeedback = _host.Actor.Execute(in intent);

            _host.DrainCollisions(_windowCollisions);
            _host.DrainEvents(_windowEvents);

            _windowSimElapsedSec += dt;
            if (_windowSimElapsedSec + 1e-6 >= _windowDurationSimSec)
            {
                IsSimulationPaused = true;
                _host.SyncPauseState(paused: true);
                _settleFramesRemaining = Math.Max(0, _options.WindowEndSettleFrames);
                Phase = HamrSessionPhase.SettlingWindowEnd;
            }
        }

        private void FinalizeInitialSettle()
        {
            EinheriObservation obs = _host.Actor.Observe();
            RefreshObservationMetadata(in obs);
            _host.DrainCollisions(_windowCollisions);
            _host.DrainEvents(_windowEvents);

            string framePath = Path.Combine(_options.SessionDir, "frame_0000.png");
            string? savedFrame = _host.CaptureFramePng(framePath);
            string statePath = Path.Combine(_options.SessionDir, "state_0000.json");

            HamrStepState stateObj = BuildStateSnapshot(
                step: 0,
                avgFps: 0.0,
                clipPath: null,
                lastFramePath: savedFrame,
                quit: false);
            WriteJsonAtomic(statePath, stateObj);

            var registeredBrains = new List<string>();
            IReadOnlyList<EinherjarBrainDescriptor> descriptors = _brains.GetDescriptors();
            for (int i = 0; i < descriptors.Count; i++)
            {
                registeredBrains.Add(descriptors[i].Id);
            }

            var registeredAffordances = new List<string>();
            if (_host.Affordances != null)
            {
                for (int slot = 0; slot < _host.Affordances.Count; slot++)
                {
                    if (_host.Affordances.TryGetName(slot, out string name))
                    {
                        registeredAffordances.Add(name);
                    }
                }
            }

            var readyObj = new HamrReadyState
            {
                Step = 0,
                SimTimeS = stateObj.SimTimeS,
                TickIndex = stateObj.TickIndex,
                ActorId = obs.Tick.ActorId,
                Capabilities = (uint)_host.Actor.Capabilities,
                StatePath = statePath,
                FramePath = savedFrame,
                FfmpegAvailable = _recorder.IsAvailable,
                CaptureWidth = _options.CaptureWidth,
                CaptureHeight = _options.CaptureHeight,
                RegisteredBrains = registeredBrains,
                RegisteredAffordances = registeredAffordances
            };
            WriteJsonAtomic(Path.Combine(_options.SessionDir, "ready.json"), readyObj);

            _windowCollisions.Clear();
            _windowEvents.Clear();
            _idleElapsedSec = 0.0;
            Phase = HamrSessionPhase.IdleWaitingForCommand;
        }

        private bool TryLoadCommand(string cmdPath, out HamrStepCommand cmd, out string? loadError)
        {
            loadError = null;
            try
            {
                string raw = File.ReadAllText(cmdPath, HamrJson.Utf8NoBom);
                cmd = JsonSerializer.Deserialize<HamrStepCommand>(raw, HamrJson.SerializerOptions)
                    ?? new HamrStepCommand();
                _cmdReadErrorCount = 0;
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is JsonException)
            {
                _cmdReadErrorCount++;
                if (_cmdReadErrorCount >= 15)
                {
                    loadError = $"Failed reading '{cmdPath}': {ex.Message}";
                    cmd = new HamrStepCommand { Quit = true, DurationS = 0.0 };
                    return true;
                }
                cmd = null!;
                return false;
            }
        }

        private void BeginCommand(HamrStepCommand cmd, string? loadError = null)
        {
            _idleElapsedSec = 0.0;
            _windowCollisions.Clear();
            _windowEvents.Clear();
            if (!string.IsNullOrEmpty(loadError))
            {
                _windowEvents.Add(loadError!);
            }
            _activeQuit = cmd.Quit;

            int stepIdx = _nextStepIndex;
            double durationS = cmd.DurationS.HasValue && double.IsFinite(cmd.DurationS.Value)
                ? Math.Max(0.0, cmd.DurationS.Value)
                : (cmd.Quit ? 0.0 : 1.0);

            if (cmd.DevOps != null)
            {
                for (int i = 0; i < cmd.DevOps.Count; i++)
                {
                    HamrDevOp op = cmd.DevOps[i];
                    if (op == null)
                    {
                        continue;
                    }
                    _host.ApplyDevOp(op);
                    if (op.Reset)
                    {
                        _resetBrainOnNextTick = true;
                    }
                }
            }

            if (cmd.LookYawDeg.HasValue || cmd.LookPitchDeg.HasValue || !string.IsNullOrWhiteSpace(cmd.CameraMode))
            {
                _host.SetCamera(cmd.LookYawDeg, cmd.LookPitchDeg, cmd.CameraMode);
            }

            _host.FlushRender();

            EinheriObservation preObs = _host.Actor.Observe();
            RefreshObservationMetadata(in preObs);
            ConfigureModeAndPayload(cmd, preObs.Self.PreferredRange);

            if (durationS <= 0.0)
            {
                if (_activeMode == HamrMode.Intent)
                {
                    _activeIntentKind = _configuredIntent.Kind;
                    _lastAffordanceEstimate = _host.Actor.EstimateAffordance(in _configuredIntent);
                }
                else if (_activeMode == HamrMode.Raw)
                {
                    TacticalIntent rawIntent = TacticalIntent.RawOverride(_configuredRawInput);
                    _activeIntentKind = rawIntent.Kind;
                    _lastAffordanceEstimate = _host.Actor.EstimateAffordance(in rawIntent);
                }
                else
                {
                    TacticalIntent holdIntent = TacticalIntent.Hold();
                    _activeIntentKind = holdIntent.Kind;
                    _lastAffordanceEstimate = _host.Actor.EstimateAffordance(in holdIntent);
                }

                _host.DrainCollisions(_windowCollisions);
                _host.DrainEvents(_windowEvents);

                string framePath = Path.Combine(_options.SessionDir, $"frame_{stepIdx:D4}.png");
                string? savedFrame = _host.CaptureFramePng(framePath);
                string statePath = Path.Combine(_options.SessionDir, $"state_{stepIdx:D4}.json");
                HamrStepState stateObj = BuildStateSnapshot(
                    stepIdx,
                    avgFps: 0.0,
                    clipPath: null,
                    lastFramePath: savedFrame,
                    quit: cmd.Quit);
                WriteJsonAtomic(statePath, stateObj);

                _nextStepIndex++;
                if (cmd.Quit)
                {
                    Phase = HamrSessionPhase.Done;
                    _host.RequestQuit(0);
                }
                return;
            }

            _windowDurationSimSec = durationS;
            _windowSimElapsedSec = 0.0;
            double requestedFps = cmd.CaptureFps.HasValue && double.IsFinite(cmd.CaptureFps.Value)
                ? cmd.CaptureFps.Value
                : _options.DefaultCaptureFps;
            _windowCaptureFps = Math.Clamp(requestedFps, 1.0, 120.0);
            _windowCaptureIntervalSec = 1.0 / _windowCaptureFps;
            _windowNextCaptureSimSec = 0.0;
            _windowFramesDir = Path.Combine(_options.SessionDir, $"frames_{stepIdx:D4}");
            _windowFrameIndex = 0;
            _windowRenderFrames = 0;
            _windowWallStartTicks = Stopwatch.GetTimestamp();

            IsSimulationPaused = false;
            _host.SyncPauseState(paused: false);
            Phase = HamrSessionPhase.RunningWindow;
        }

        private void ConfigureModeAndPayload(HamrStepCommand cmd, float preferredRange)
        {
            HamrMode resolvedMode;
            if (cmd.Mode.HasValue)
            {
                resolvedMode = cmd.Mode.Value;
            }
            else if (cmd.Raw != null)
            {
                resolvedMode = HamrMode.Raw;
            }
            else if (!string.IsNullOrWhiteSpace(cmd.BrainId))
            {
                resolvedMode = HamrMode.Brain;
            }
            else if (cmd.Intent != null)
            {
                resolvedMode = HamrMode.Intent;
            }
            else
            {
                resolvedMode = _activeMode;
            }

            _activeMode = resolvedMode;

            switch (_activeMode)
            {
                case HamrMode.Brain:
                {
                    string requestedBrain = string.IsNullOrWhiteSpace(cmd.BrainId)
                        ? (_activeBrainId ?? "einherjar.goap")
                        : cmd.BrainId!.Trim();
                    if (TryResolveBrainDescriptor(requestedBrain, out EinherjarBrainDescriptor? desc) && desc != null)
                    {
                        if (_activeBrain == null || !string.Equals(_activeBrainId, desc.Id, StringComparison.Ordinal))
                        {
                            _activeBrain = desc.Factory();
                            _activeBrainId = desc.Id;
                            _resetBrainOnNextTick = true;
                            _activeIntentKind = TacticalIntentKind.Hold;
                        }
                    }
                    else
                    {
                        _windowEvents.Add($"Unknown brain_id '{requestedBrain}'; falling back to Hold.");
                        _activeBrain = null;
                        _activeBrainId = requestedBrain;
                        _activeIntentKind = TacticalIntentKind.Hold;
                    }
                    break;
                }

                case HamrMode.Raw:
                    _activeBrain = null;
                    _activeBrainId = null;
                    _configuredRawInput = cmd.Raw != null ? cmd.Raw.ToRawInput() : EinheriRawInput.None;
                    _activeIntentKind = TacticalIntentKind.RawOverride;
                    break;

                default:
                    _activeBrain = null;
                    _activeBrainId = null;
                    if (cmd.Intent != null)
                    {
                        _configuredIntent = cmd.Intent.ToTacticalIntent(
                            _host.Affordances,
                            preferredRange,
                            out string? unresolvedAffordance);
                        if (unresolvedAffordance != null)
                        {
                            _windowEvents.Add($"Unresolved affordance '{unresolvedAffordance}'.");
                        }
                    }
                    else
                    {
                        _configuredIntent = TacticalIntent.Hold();
                    }
                    _activeIntentKind = _configuredIntent.Kind;
                    break;
            }
        }

        private bool TryResolveBrainDescriptor(string requested, out EinherjarBrainDescriptor? descriptor)
        {
            if (_brains.TryGetDescriptor(requested, out descriptor) && descriptor != null)
            {
                return true;
            }

            IReadOnlyList<EinherjarBrainDescriptor> all = _brains.GetDescriptors();
            for (int i = 0; i < all.Count; i++)
            {
                if (string.Equals(all[i].Id, requested, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(all[i].Architecture, requested, StringComparison.OrdinalIgnoreCase))
                {
                    descriptor = all[i];
                    return true;
                }
            }

            string prefixed = "einherjar." + requested;
            for (int i = 0; i < all.Count; i++)
            {
                if (string.Equals(all[i].Id, prefixed, StringComparison.OrdinalIgnoreCase))
                {
                    descriptor = all[i];
                    return true;
                }
            }

            descriptor = null;
            return false;
        }

        private void FinalizeWindow()
        {
            int stepIdx = _nextStepIndex;
            string lastFramePath = Path.Combine(_options.SessionDir, $"frame_{stepIdx:D4}.png");
            string? savedFrame = _host.CaptureFramePng(lastFramePath);

            double wallSec = (Stopwatch.GetTimestamp() - _windowWallStartTicks) / (double)Stopwatch.Frequency;
            double avgFps = wallSec > 0.001 ? _windowRenderFrames / wallSec : 0.0;

            string? clipPath = null;
            if (_windowFrameIndex > 0 && _options.EnableVideoEncoding && _recorder.IsAvailable)
            {
                string candidateClip = Path.Combine(_options.SessionDir, $"clip_{stepIdx:D4}.mp4");
                if (_recorder.TryMuxFramesToMp4(_windowFramesDir, _windowCaptureFps, candidateClip, out string? error))
                {
                    clipPath = candidateClip;
                }
                else if (!string.IsNullOrEmpty(error))
                {
                    _windowEvents.Add(error!);
                }
            }

            _host.DrainCollisions(_windowCollisions);
            _host.DrainEvents(_windowEvents);

            string statePath = Path.Combine(_options.SessionDir, $"state_{stepIdx:D4}.json");
            HamrStepState stateObj = BuildStateSnapshot(stepIdx, avgFps, clipPath, savedFrame, _activeQuit);
            WriteJsonAtomic(statePath, stateObj);

            _nextStepIndex++;
            _idleElapsedSec = 0.0;

            if (_activeQuit)
            {
                Phase = HamrSessionPhase.Done;
                _host.RequestQuit(0);
                return;
            }

            Phase = HamrSessionPhase.IdleWaitingForCommand;
        }

        private void RefreshObservationMetadata(in EinheriObservation obs)
        {
            _latestSummary = obs.ToSummary();
            _latestSimTimeS = obs.Tick.ElapsedTimeSec;
            _latestTickIndex = obs.Tick.Tick;
        }

        private HamrStepState BuildStateSnapshot(
            int step,
            double avgFps,
            string? clipPath,
            string? lastFramePath,
            bool quit)
        {
            HamrObservationSummaryDto? obsDto = _latestSummary != null
                ? HamrObservationSummaryDto.From(_latestSummary, _host.Affordances, _options.MaxObservationContacts)
                : null;

            return new HamrStepState
            {
                Step = step,
                SimTimeS = Math.Round(_latestSimTimeS, 4),
                TickIndex = _latestTickIndex,
                Mode = _activeMode,
                IsRawProbe = _activeMode == HamrMode.Raw,
                ActiveBrainId = _activeMode == HamrMode.Brain ? _activeBrainId : null,
                ActiveIntentKind = _activeIntentKind,
                AffordanceEstimate = HamrAffordanceEstimateDto.From(in _lastAffordanceEstimate),
                ExecutionFeedback = HamrExecutionFeedbackDto.From(in _lastFeedback),
                ObservationSummary = obsDto,
                CollisionEvents = new List<HamrCollisionEvent>(_windowCollisions),
                Events = new List<string>(_windowEvents),
                AvgFps = Math.Round(avgFps, 2),
                ClipPath = clipPath,
                LastFramePath = lastFramePath,
                Quit = quit
            };
        }

        /// <summary>
        /// Writes <paramref name="payload"/> atomically using a <c>.tmp</c> staging file followed by rename/replace.
        /// </summary>
        public static void WriteJsonAtomic<T>(string path, T payload)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tmpPath = path + ".tmp";
            string json = JsonSerializer.Serialize(payload, HamrJson.SerializerOptions) + Environment.NewLine;
            try
            {
                File.WriteAllText(tmpPath, json, HamrJson.Utf8NoBom);
                if (File.Exists(path))
                {
                    File.Replace(tmpPath, path, destinationBackupFileName: null);
                }
                else
                {
                    try
                    {
                        File.Move(tmpPath, path);
                    }
                    catch (IOException) when (File.Exists(path))
                    {
                        File.Replace(tmpPath, path, destinationBackupFileName: null);
                    }
                }
            }
            catch
            {
                try
                {
                    if (File.Exists(tmpPath))
                    {
                        File.Delete(tmpPath);
                    }
                }
                catch
                {
                }
                throw;
            }
        }
    }
}
