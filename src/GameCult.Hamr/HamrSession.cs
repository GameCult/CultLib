using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using GameCult.Einherjar;
using GameCult.Einherjar.Policy;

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

        /// <summary>Paused and polling <c>cmd_NNNN.json</c> for active seats.</summary>
        IdleWaitingForCommand = 2,

        /// <summary>Simulation unpaused and executing the active command window.</summary>
        RunningWindow = 3,

        /// <summary>Simulation paused at window end, settling final render frames before writing <c>state_NNNN.json</c>.</summary>
        SettlingWindowEnd = 4,

        /// <summary>Session finished (quit, forfeit, or idle timeout).</summary>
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

        /// <summary>Default visual capture mode when <see cref="HamrStepCommand.CaptureMode"/> is omitted.</summary>
        public HamrCaptureMode DefaultCaptureMode { get; set; } = HamrCaptureMode.VideoAndFrame;

        /// <summary>
        /// When false (default), actor-relative bearings use right-handed Y-up coordinates (Godot / <see cref="System.Numerics"/>).
        /// Set to true for left-handed Y-up hosts such as Unity.
        /// </summary>
        public bool LeftHandedCoordinates { get; set; } = false;

        /// <summary>Timeout in milliseconds for <c>ffmpeg</c> clip muxing.</summary>
        public int FfmpegTimeoutMs { get; set; } = 30_000;

        /// <summary>
        /// Per-step barrier timeout in seconds while waiting for remaining active seats in a multi-seat session.
        /// Values &lt;= 0 wait up to <see cref="IdleTimeoutSec"/>.
        /// </summary>
        public double SeatCommandTimeoutSec { get; set; } = 0.0;

        /// <summary>
        /// Policy applied to active seats that fail to submit before <see cref="SeatCommandTimeoutSec"/> elapses.
        /// </summary>
        public HamrSeatTimeoutPolicy SeatTimeoutPolicy { get; set; } = HamrSeatTimeoutPolicy.HoldOnce;

        /// <summary>
        /// Policy applied when a seat submits <c>quit: true</c> in a multi-seat session.
        /// </summary>
        public HamrSeatQuitPolicy SeatQuitPolicy { get; set; } = HamrSeatQuitPolicy.SeatDisconnect;

        /// <summary>
        /// Optional upper bound in seconds on any synchronized window duration. Values &lt;= 0 leave duration unclamped.
        /// </summary>
        public double MaxWindowDurationSec { get; set; } = 0.0;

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
    /// Deterministic pause-step-record-act session state machine driving either a legacy single-seat
    /// <see cref="IHamrHost"/> or a synchronized multi-seat <see cref="IMultiSeatHamrHost"/> over
    /// file-based IPC (<c>ready.json</c>, <c>cmd_NNNN.json</c>, <c>state_NNNN.json</c>).
    /// </summary>
    public sealed class HamrSession
    {
        private readonly IMultiSeatHamrHost _host;
        private readonly IHamrDirectorHost? _directorHost;
        private readonly IHamrRewindHost? _rewindHost;
        private readonly IHamrCameraHost? _cameraHost;
        private readonly bool _isMultiSeat;
        private readonly List<SeatRuntime> _seats;
        private readonly string[] _seatIds;
        private readonly HamrSessionOptions _options;
        private readonly EinherjarRegistry _brains;
        private readonly FfmpegFrameRecorder _recorder;

        private int _settleFramesRemaining;
        private int _nextStepIndex = 1;
        private double _idleElapsedSec;
        private double _barrierWaitElapsedSec;
        private bool _sessionQuitAfterWindow;

        private double _windowDurationSimSec;
        private double _windowSimElapsedSec;
        private int _windowRenderFrames;
        private long _windowWallStartTicks;

        private readonly struct CompiledBreakRule
        {
            public readonly string Name;
            public readonly CompiledExpression Expr;
            public readonly float MinElapsedS;
            public readonly bool OnEdge;

            public CompiledBreakRule(string name, in CompiledExpression expr, float minElapsedS, bool onEdge)
            {
                Name = name;
                Expr = expr;
                MinElapsedS = minElapsedS;
                OnEdge = onEdge;
            }
        }

        private sealed class SingleSeatHostAdapter : IMultiSeatHamrHost, IHamrSeat
        {
            private readonly IHamrHost _legacy;
            private readonly IHamrSeat[] _seats;

            public SingleSeatHostAdapter(IHamrHost legacy)
            {
                _legacy = legacy;
                _seats = new IHamrSeat[] { this };
            }

            public string SeatId => "default";
            public IEinheri Actor => _legacy.Actor;
            public IHamrRichTelemetryHost? RichTelemetry => _legacy as IHamrRichTelemetryHost;
            public IHamrDirectorHost? DirectorHost => _legacy as IHamrDirectorHost;
            public IHamrRewindHost? RewindHost => _legacy as IHamrRewindHost;
            public IHamrCameraHost? CameraHost => _legacy as IHamrCameraHost;
            public IReadOnlyList<IHamrSeat> Seats => _seats;
            public SmartObjectOntology? Ontology => _legacy.Ontology;

            public void ApplyDevOp(HamrDevOp op) => _legacy.ApplyDevOp(op);
            public void SetCamera(float? yawDeg, float? pitchDeg, string? mode) => _legacy.SetCamera(yawDeg, pitchDeg, mode);
            public string? CaptureFramePng(string outPath) => _legacy.CaptureFramePng(outPath);
            public void DrainCollisions(List<HamrCollisionEvent> destination) => _legacy.DrainCollisions(destination);
            public void DrainEvents(List<string> destination) => _legacy.DrainEvents(destination);
            public void SyncPauseState(bool paused) => _legacy.SyncPauseState(paused);
            public void FlushRender() => _legacy.FlushRender();
            public void AdvanceSimulationTick(double simDt) { }
            public void OnSeatStatusChanged(string seatId, HamrSeatStatus status) { }
            public void RequestQuit(int exitCode) => _legacy.RequestQuit(exitCode);
        }

        private sealed class SeatRuntime
        {
            public readonly IHamrSeat HostSeat;
            public readonly string SeatId;
            public readonly string SeatDir;
            public readonly HamrWindowAccumulator WindowAccumulator;

            public HamrSeatStatus Status = HamrSeatStatus.Active;
            public int CmdReadErrorCount;

            public HamrStepCommand? PendingCommand;
            public string? PendingLoadError;
            public string? PendingTimeoutMessage;
            public bool SubmittedThisStep;
            public bool RequestedQuitThisStep;
            public double? RequestedDurationS;
            public bool TriggeredThisTick;

            public HamrMode ActiveMode = HamrMode.Intent;
            public string? ActiveBrainId;
            public IEinherjarBrain? ActiveBrain;
            public bool ResetBrainOnNextTick;
            public EinherjarPolicyBrain? ActivePolicyBrain;
            public bool ResetPolicyOnNextTick;
            public TacticalIntent ConfiguredIntent = TacticalIntent.Hold();
            public EinheriRawInput ConfiguredRawInput = EinheriRawInput.None;
            public TacticalIntentKind ActiveIntentKind = TacticalIntentKind.Hold;

            public readonly List<CompiledBreakRule> ActiveBreakRules = new List<CompiledBreakRule>(PolicyExpressionCompiler.MaxBreakRules);
            public readonly bool[] PrevBreakTruth = new bool[PolicyExpressionCompiler.MaxBreakRules];
            public readonly bool[] PendingBreakEdge = new bool[PolicyExpressionCompiler.MaxBreakRules];
            public HamrWindowEndReason WindowEndReason = HamrWindowEndReason.ZeroDuration;
            public HamrCaptureMode ActiveCaptureMode = HamrCaptureMode.VideoAndFrame;
            public string? BreakRuleTriggered;
            public string? InterruptBranch;

            public readonly List<string> TelemetryPathScratch = new List<string>(PolicyExpressionCompiler.MaxBranches);
            public readonly Dictionary<string, float> TelemetryVarsScratch = new Dictionary<string, float>(PolicyExpressionCompiler.MaxVars);
            public readonly List<PolicyBranchTelemetry> TelemetryBranchesScratch = new List<PolicyBranchTelemetry>(PolicyExpressionCompiler.MaxBranches);

            public double WindowCaptureFps = 10.0;
            public double WindowCaptureIntervalSec = 0.1;
            public double WindowNextCaptureSimSec;
            public string WindowFramesDir = string.Empty;
            public int WindowFrameIndex;

            public EinheriAffordanceEstimate LastAffordanceEstimate = EinheriAffordanceEstimate.Full;
            public EinheriExecutionFeedback LastFeedback = EinheriExecutionFeedback.None;
            public EinheriObservationSummary? LatestSummary;
            public double LatestSimTimeS;
            public uint LatestTickIndex;

            public readonly List<HamrCollisionEvent> WindowCollisions = new List<HamrCollisionEvent>(32);
            public readonly List<string> WindowEvents = new List<string>(16);

            public readonly List<HamrCameraRigDto> WindowExtraCameras = new List<HamrCameraRigDto>();
            public readonly List<ExtraCameraRuntime> WindowExtraCameraStates = new List<ExtraCameraRuntime>();
            public List<HamrCameraClipDto>? WindowExtraCameraClips;
            public List<HamrCameraClipDto>? WindowReshootOutputs;

            public SeatRuntime(IHamrSeat hostSeat, string seatDir, HamrWindowAccumulator windowAccumulator)
            {
                HostSeat = hostSeat;
                SeatId = hostSeat.SeatId;
                SeatDir = seatDir;
                WindowAccumulator = windowAccumulator;
            }

            public void ClearPendingBarrierState()
            {
                PendingCommand = null;
                PendingLoadError = null;
                PendingTimeoutMessage = null;
                SubmittedThisStep = false;
                RequestedQuitThisStep = false;
                RequestedDurationS = null;
                TriggeredThisTick = false;
                WindowExtraCameras.Clear();
                WindowExtraCameraStates.Clear();
                WindowExtraCameraClips = null;
                WindowReshootOutputs = null;
            }

            public void ResetActiveExecutionState()
            {
                ActiveMode = HamrMode.Intent;
                ActiveBrain = null;
                ActiveBrainId = null;
                ResetBrainOnNextTick = false;
                ActivePolicyBrain = null;
                ResetPolicyOnNextTick = false;
                ConfiguredIntent = TacticalIntent.Hold();
                ConfiguredRawInput = EinheriRawInput.None;
                ActiveIntentKind = TacticalIntentKind.Hold;
                ActiveBreakRules.Clear();
                Array.Clear(PrevBreakTruth, 0, PrevBreakTruth.Length);
                Array.Clear(PendingBreakEdge, 0, PendingBreakEdge.Length);
                BreakRuleTriggered = null;
                InterruptBranch = null;
                WindowAccumulator.Reset();
            }
        }

        private sealed class ExtraCameraRuntime
        {
            public readonly string Name;
            public readonly string CameraDir;
            public readonly string FramesDir;
            public int FrameCount;

            public ExtraCameraRuntime(string name, string cameraDir, string framesDir)
            {
                Name = name;
                CameraDir = cameraDir;
                FramesDir = framesDir;
            }
        }

        /// <summary>Current lifecycle phase of the session.</summary>
        public HamrSessionPhase Phase { get; private set; } = HamrSessionPhase.WaitingForHost;

        /// <summary>True when the simulation should remain paused between command windows.</summary>
        public bool IsSimulationPaused { get; private set; } = true;

        /// <summary>1-based index of the next expected <c>cmd_NNNN.json</c> file.</summary>
        public int NextStepIndex => _nextStepIndex;

        /// <summary>Resolved root session directory path.</summary>
        public string SessionDir => _options.SessionDir;

        /// <summary>True when initialized via <see cref="IMultiSeatHamrHost"/>; false for legacy <see cref="IHamrHost"/>.</summary>
        public bool IsMultiSeat => _isMultiSeat;

        /// <summary>Ordered seat identifiers registered in this session.</summary>
        public IReadOnlyList<string> SeatIds => _seatIds;

        /// <summary>
        /// Returns the isolated IPC directory for <paramref name="seatId"/>.
        /// </summary>
        public string GetSeatDir(string seatId)
        {
            if (string.IsNullOrEmpty(seatId))
            {
                throw new ArgumentException("Seat ID cannot be empty.", nameof(seatId));
            }
            for (int i = 0; i < _seats.Count; i++)
            {
                if (string.Equals(_seats[i].SeatId, seatId, StringComparison.Ordinal))
                {
                    return _seats[i].SeatDir;
                }
            }
            throw new ArgumentException($"Unknown seat_id '{seatId}'.", nameof(seatId));
        }

        /// <summary>
        /// Validates that <paramref name="seatId"/> matches <c>^[A-Za-z0-9_-]{1,32}$</c>.
        /// </summary>
        public static bool IsValidSeatId(string? seatId)
        {
            if (string.IsNullOrEmpty(seatId) || seatId!.Length > 32)
            {
                return false;
            }
            for (int i = 0; i < seatId.Length; i++)
            {
                char c = seatId[i];
                bool ok = (c >= 'A' && c <= 'Z') ||
                          (c >= 'a' && c <= 'z') ||
                          (c >= '0' && c <= '9') ||
                          c == '_' ||
                          c == '-';
                if (!ok)
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Initializes a legacy single-seat <see cref="HamrSession"/> bound to <paramref name="host"/>.
        /// </summary>
        public HamrSession(
            IHamrHost host,
            HamrSessionOptions options,
            EinherjarRegistry? brains = null,
            FfmpegFrameRecorder? recorder = null)
            : this(
                new SingleSeatHostAdapter(host ?? throw new ArgumentNullException(nameof(host))),
                options,
                brains,
                recorder,
                isMultiSeat: false)
        {
        }

        /// <summary>
        /// Initializes a synchronized multi-seat <see cref="HamrSession"/> bound to <paramref name="host"/>.
        /// </summary>
        public HamrSession(
            IMultiSeatHamrHost host,
            HamrSessionOptions options,
            EinherjarRegistry? brains = null,
            FfmpegFrameRecorder? recorder = null)
            : this(
                host ?? throw new ArgumentNullException(nameof(host)),
                options,
                brains,
                recorder,
                isMultiSeat: true)
        {
        }

        private HamrSession(
            IMultiSeatHamrHost host,
            HamrSessionOptions options,
            EinherjarRegistry? brains,
            FfmpegFrameRecorder? recorder,
            bool isMultiSeat)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            if (_host is SingleSeatHostAdapter singleAdapter)
            {
                _directorHost = singleAdapter.DirectorHost;
                _rewindHost = singleAdapter.RewindHost;
                _cameraHost = singleAdapter.CameraHost;
            }
            else
            {
                _directorHost = _host as IHamrDirectorHost;
                _rewindHost = _host as IHamrRewindHost;
                _cameraHost = _host as IHamrCameraHost;
            }
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _brains = brains ?? EinherjarRegistry.Default;
            _isMultiSeat = isMultiSeat;

            IReadOnlyList<IHamrSeat> hostSeats = _host.Seats;
            if (hostSeats == null || hostSeats.Count == 0)
            {
                throw new ArgumentException("Host must provide at least one seat.", nameof(host));
            }

            var seenSeatIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _seats = new List<SeatRuntime>(hostSeats.Count);
            _seatIds = new string[hostSeats.Count];

            for (int i = 0; i < hostSeats.Count; i++)
            {
                IHamrSeat seat = hostSeats[i];
                if (seat == null)
                {
                    throw new ArgumentException($"Seat at index {i} is null.", nameof(host));
                }
                if (seat.Actor == null)
                {
                    throw new ArgumentException($"Seat '{seat.SeatId}' at index {i} has a null Actor.", nameof(host));
                }
                if (!IsValidSeatId(seat.SeatId))
                {
                    throw new ArgumentException(
                        $"Seat ID '{seat.SeatId}' is invalid; must match ^[A-Za-z0-9_-]{{1,32}}$.",
                        nameof(host));
                }
                if (!seenSeatIds.Add(seat.SeatId))
                {
                    throw new ArgumentException(
                        $"Duplicate seat_id '{seat.SeatId}' (case-insensitive collision).",
                        nameof(host));
                }

                string seatDir = _isMultiSeat
                    ? Path.Combine(_options.SessionDir, "seats", seat.SeatId)
                    : _options.SessionDir;
                _seats.Add(new SeatRuntime(
                    seat,
                    seatDir,
                    new HamrWindowAccumulator(_options.LeftHandedCoordinates)));
                _seatIds[i] = seat.SeatId;
            }

            Directory.CreateDirectory(_options.SessionDir);
            bool probeFfmpegOnInit = _options.EnableVideoEncoding &&
                _options.DefaultCaptureMode == HamrCaptureMode.VideoAndFrame;
            _recorder = recorder ?? new FfmpegFrameRecorder(
                probeOnInit: probeFfmpegOnInit,
                timeoutMs: _options.FfmpegTimeoutMs);
        }

        private HamrCaptureMode ResolveCaptureMode(HamrCaptureMode? requested)
        {
            HamrCaptureMode mode = requested ?? _options.DefaultCaptureMode;
            if (mode == HamrCaptureMode.VideoAndFrame && !_options.EnableVideoEncoding)
            {
                return HamrCaptureMode.FrameOnly;
            }
            return mode;
        }

        /// <summary>
        /// Transitions from <see cref="HamrSessionPhase.WaitingForHost"/> into initial settling,
        /// pausing the host and flushing render state (unless <see cref="HamrSessionOptions.DefaultCaptureMode"/>
        /// is <see cref="HamrCaptureMode.None"/>).
        /// </summary>
        public void BeginSession()
        {
            if (Phase != HamrSessionPhase.WaitingForHost)
            {
                return;
            }

            HamrCaptureMode initialCapture = ResolveCaptureMode(null);
            for (int i = 0; i < _seats.Count; i++)
            {
                _seats[i].ActiveCaptureMode = initialCapture;
            }

            if (initialCapture != HamrCaptureMode.None)
            {
                _host.FlushRender();
            }
            IsSimulationPaused = true;
            _host.SyncPauseState(paused: true);
            _settleFramesRemaining = initialCapture == HamrCaptureMode.None
                ? 0
                : Math.Max(0, _options.InitialSettleFrames);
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
                        for (int i = 0; i < _seats.Count; i++)
                        {
                            _seats[i].WindowEvents.Add($"Idle timeout ({_options.IdleTimeoutSec:F0}s) reached; exiting cleanly.");
                        }
                        Phase = HamrSessionPhase.Done;
                        _host.RequestQuit(0);
                        return;
                    }

                    int activeCount = 0;
                    int submittedCount = 0;
                    for (int i = 0; i < _seats.Count; i++)
                    {
                        SeatRuntime seat = _seats[i];
                        if (seat.Status != HamrSeatStatus.Active)
                        {
                            continue;
                        }
                        activeCount++;

                        if (!seat.SubmittedThisStep)
                        {
                            string cmdPath = Path.Combine(seat.SeatDir, $"cmd_{_nextStepIndex:D4}.json");
                            if (File.Exists(cmdPath) &&
                                TryLoadCommand(seat, cmdPath, out HamrStepCommand cmd, out string? loadError))
                            {
                                seat.PendingCommand = cmd;
                                seat.PendingLoadError = loadError;
                                seat.SubmittedThisStep = true;
                            }
                        }

                        if (seat.SubmittedThisStep)
                        {
                            submittedCount++;
                        }
                    }

                    if (activeCount == 0)
                    {
                        Phase = HamrSessionPhase.Done;
                        _host.RequestQuit(0);
                        return;
                    }

                    if (submittedCount == activeCount)
                    {
                        BeginSynchronizedCommands();
                        return;
                    }

                    bool shouldTrackBarrierTimeout = submittedCount > 0 ||
                        (_isMultiSeat && _options.SeatTimeoutPolicy == HamrSeatTimeoutPolicy.Forfeit);
                    if (shouldTrackBarrierTimeout && _options.SeatCommandTimeoutSec > 0.0)
                    {
                        _barrierWaitElapsedSec += dt;
                        if (_barrierWaitElapsedSec >= _options.SeatCommandTimeoutSec)
                        {
                            int remainingActive = 0;
                            for (int i = 0; i < _seats.Count; i++)
                            {
                                SeatRuntime seat = _seats[i];
                                if (seat.Status != HamrSeatStatus.Active)
                                {
                                    continue;
                                }

                                if (seat.SubmittedThisStep)
                                {
                                    remainingActive++;
                                    continue;
                                }

                                if (_options.SeatTimeoutPolicy == HamrSeatTimeoutPolicy.HoldOnce)
                                {
                                    seat.Status = HamrSeatStatus.TimedOutHold;
                                    seat.PendingCommand = new HamrStepCommand
                                    {
                                        Mode = HamrMode.Intent,
                                        Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold },
                                        DurationS = null
                                    };
                                    seat.PendingLoadError = null;
                                    seat.PendingTimeoutMessage =
                                        $"Seat '{seat.SeatId}' command timeout ({_options.SeatCommandTimeoutSec:F1}s); holding for step {_nextStepIndex}.";
                                }
                                else
                                {
                                    seat.Status = HamrSeatStatus.Forfeited;
                                    seat.PendingCommand = null;
                                    seat.PendingLoadError = null;
                                    seat.PendingTimeoutMessage =
                                        $"Seat '{seat.SeatId}' command timeout ({_options.SeatCommandTimeoutSec:F1}s); forfeited.";
                                    _host.OnSeatStatusChanged(seat.SeatId, HamrSeatStatus.Forfeited);
                                }
                            }

                            if (remainingActive == 0)
                            {
                                Phase = HamrSessionPhase.Done;
                                _host.RequestQuit(0);
                                return;
                            }

                            BeginSynchronizedCommands();
                        }
                    }
                    break;
                }

                case HamrSessionPhase.RunningWindow:
                {
                    _windowRenderFrames++;
                    for (int i = 0; i < _seats.Count; i++)
                    {
                        SeatRuntime seat = _seats[i];
                        if (seat.ActiveCaptureMode == HamrCaptureMode.VideoAndFrame &&
                            _windowSimElapsedSec >= seat.WindowNextCaptureSimSec)
                        {
                            Directory.CreateDirectory(seat.WindowFramesDir);
                            string seqPath = Path.Combine(seat.WindowFramesDir, $"f_{seat.WindowFrameIndex:D4}.png");
                            if (seat.HostSeat.CaptureFramePng(seqPath) != null)
                            {
                                seat.WindowFrameIndex++;
                            }
                            if (_cameraHost != null && seat.WindowExtraCameras.Count > 0)
                            {
                                CaptureExtraCameraSequenceFrame(seat);
                            }
                            while (seat.WindowNextCaptureSimSec <= _windowSimElapsedSec)
                            {
                                seat.WindowNextCaptureSimSec += seat.WindowCaptureIntervalSec;
                            }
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
        /// Steps one synchronized simulation tick while <see cref="Phase"/> is <see cref="HamrSessionPhase.RunningWindow"/>:
        /// (1) Observe -&gt; Decide -&gt; EstimateAffordance -&gt; Execute for every seat in registration order;
        /// (2) Advance shared world once via <see cref="IMultiSeatHamrHost.AdvanceSimulationTick"/>;
        /// (3) Drain collisions/events, observe post-step state, record telemetry, and evaluate interrupts/break rules symmetrically.
        /// </summary>
        public void StepSimulationTick(double simDt)
        {
            if (Phase != HamrSessionPhase.RunningWindow)
            {
                return;
            }

            double dt = double.IsFinite(simDt) && simDt > 0.0 ? simDt : 0.0;

            // Pass 1: Observe, decide, estimate affordance, and stage/execute intent for every seat in registration order.
            for (int i = 0; i < _seats.Count; i++)
            {
                SeatRuntime seat = _seats[i];
                EinheriObservation preObs = seat.HostSeat.Actor.Observe();
                RefreshObservationMetadata(seat, in preObs);

                TacticalIntent intent;
                if (seat.Status != HamrSeatStatus.Active)
                {
                    intent = TacticalIntent.Hold();
                }
                else
                {
                    switch (seat.ActiveMode)
                    {
                        case HamrMode.Brain:
                        {
                            if (seat.ActiveBrain == null)
                            {
                                intent = TacticalIntent.Hold();
                                break;
                            }
                            if (seat.ResetBrainOnNextTick)
                            {
                                seat.ActiveBrain.Reset(preObs.Tick.MatchSeed, preObs.Tick.ActorId, preObs.Tick.TeamId);
                                seat.ResetBrainOnNextTick = false;
                            }
                            intent = seat.ActiveBrain.Decide(in preObs);
                            break;
                        }

                        case HamrMode.Raw:
                            intent = TacticalIntent.RawOverride(seat.ConfiguredRawInput);
                            break;

                        case HamrMode.Policy:
                        {
                            if (seat.ActivePolicyBrain == null)
                            {
                                intent = TacticalIntent.Hold();
                                break;
                            }
                            if (seat.ResetPolicyOnNextTick)
                            {
                                seat.ActivePolicyBrain.Reset(preObs.Tick.MatchSeed, preObs.Tick.ActorId, preObs.Tick.TeamId);
                                seat.ResetPolicyOnNextTick = false;
                            }
                            seat.ActivePolicyBrain.SetWindowTiming(
                                (float)_windowSimElapsedSec,
                                (float)Math.Max(0.0, _windowDurationSimSec - _windowSimElapsedSec));
                            intent = seat.ActivePolicyBrain.Decide(in preObs);
                            break;
                        }

                        default:
                            intent = seat.ConfiguredIntent;
                            break;
                    }
                }

                seat.ActiveIntentKind = intent.Kind;
                seat.LastAffordanceEstimate = seat.HostSeat.Actor.EstimateAffordance(in intent);
                seat.LastFeedback = seat.HostSeat.Actor.Execute(in intent);
            }

            // Pass 2: Advance shared world once per tick.
            _host.AdvanceSimulationTick(dt);
            _windowSimElapsedSec += dt;

            // Pass 3: Drain collisions/events, observe postObs, record telemetry, and evaluate interrupts/break rules symmetrically.
            bool anyEarlyTrigger = false;
            float elapsedF = (float)_windowSimElapsedSec;
            float remainingF = (float)Math.Max(0.0, _windowDurationSimSec - _windowSimElapsedSec);

            for (int i = 0; i < _seats.Count; i++)
            {
                SeatRuntime seat = _seats[i];
                seat.TriggeredThisTick = false;

                seat.HostSeat.DrainCollisions(seat.WindowCollisions);
                seat.HostSeat.DrainEvents(seat.WindowEvents);

                EinheriObservation postObs = seat.HostSeat.Actor.Observe();
                RefreshObservationMetadata(seat, in postObs);
                if (_isMultiSeat && postObs.LastFeedback.Status != EinheriIntentStatus.None)
                {
                    seat.LastFeedback = postObs.LastFeedback;
                }

                int activeLeafIdx = seat.Status == HamrSeatStatus.Active &&
                                    seat.ActiveMode == HamrMode.Policy &&
                                    seat.ActivePolicyBrain != null
                    ? seat.ActivePolicyBrain.ActiveLeafIndex
                    : -1;
                seat.WindowAccumulator.RecordTick(in postObs, dt, activeLeafIdx, seat.HostSeat.RichTelemetry);

                if (seat.Status == HamrSeatStatus.Active &&
                    seat.ActiveMode == HamrMode.Policy &&
                    seat.ActivePolicyBrain != null &&
                    seat.ActivePolicyBrain.ConsumePendingInterrupt(out string? interruptBranch))
                {
                    seat.WindowEndReason = HamrWindowEndReason.BranchInterrupt;
                    seat.InterruptBranch = interruptBranch;
                    seat.BreakRuleTriggered = null;
                    seat.TriggeredThisTick = true;
                    anyEarlyTrigger = true;
                    continue;
                }

                if (seat.Status == HamrSeatStatus.Active && seat.ActiveBreakRules.Count > 0)
                {
                    PolicySenseCache postSense = PolicySenseCache.Build(in postObs);
                    var breakCtx = new PolicyEvalContext(
                        in postObs,
                        in postSense,
                        PolicyContactSlot.Missing,
                        ReadOnlySpan<float>.Empty,
                        seat.ActivePolicyBrain?.ActiveBranchMask ?? 0UL,
                        elapsedF,
                        remainingF);

                    for (int r = 0; r < seat.ActiveBreakRules.Count; r++)
                    {
                        CompiledBreakRule rule = seat.ActiveBreakRules[r];
                        bool truth = PolicyExpressionVm.EvaluateBool(in rule.Expr, in breakCtx);
                        bool prev = seat.PrevBreakTruth[r];
                        seat.PrevBreakTruth[r] = truth;

                        // Latch rising edges occurring before min_elapsed_s while the predicate stays true;
                        // clear the latch if the predicate returns false before min_elapsed_s is reached.
                        if (rule.OnEdge)
                        {
                            if (!prev && truth)
                            {
                                seat.PendingBreakEdge[r] = true;
                            }
                            else if (!truth)
                            {
                                seat.PendingBreakEdge[r] = false;
                            }
                        }

                        bool triggered = rule.OnEdge ? seat.PendingBreakEdge[r] : truth;
                        if (_windowSimElapsedSec + 1e-6 >= rule.MinElapsedS && triggered)
                        {
                            seat.PendingBreakEdge[r] = false;
                            seat.WindowEndReason = HamrWindowEndReason.BreakWhen;
                            seat.BreakRuleTriggered = rule.Name;
                            seat.InterruptBranch = null;
                            seat.TriggeredThisTick = true;
                            anyEarlyTrigger = true;
                            break;
                        }
                    }
                }
            }

            if (anyEarlyTrigger)
            {
                for (int i = 0; i < _seats.Count; i++)
                {
                    SeatRuntime seat = _seats[i];
                    if (!seat.TriggeredThisTick)
                    {
                        seat.WindowEndReason = HamrWindowEndReason.PeerWindowEnded;
                        seat.BreakRuleTriggered = null;
                        seat.InterruptBranch = null;
                    }
                }
                PauseForWindowEnd();
                return;
            }

            if (_windowSimElapsedSec + 1e-6 >= _windowDurationSimSec)
            {
                for (int i = 0; i < _seats.Count; i++)
                {
                    SeatRuntime seat = _seats[i];
                    if (_isMultiSeat &&
                        seat.RequestedDurationS.HasValue &&
                        seat.RequestedDurationS.Value > _windowDurationSimSec + 1e-6)
                    {
                        seat.WindowEndReason = HamrWindowEndReason.PeerWindowEnded;
                    }
                    else
                    {
                        seat.WindowEndReason = HamrWindowEndReason.DurationElapsed;
                    }
                    seat.BreakRuleTriggered = null;
                    seat.InterruptBranch = null;
                }
                PauseForWindowEnd();
            }
        }

        private void PauseForWindowEnd()
        {
            IsSimulationPaused = true;
            _host.SyncPauseState(paused: true);

            bool anyCapture = false;
            for (int i = 0; i < _seats.Count; i++)
            {
                if (_seats[i].ActiveCaptureMode != HamrCaptureMode.None)
                {
                    anyCapture = true;
                    break;
                }
            }

            if (!anyCapture)
            {
                _settleFramesRemaining = 0;
                FinalizeWindow();
                return;
            }

            _settleFramesRemaining = Math.Max(0, _options.WindowEndSettleFrames);
            Phase = HamrSessionPhase.SettlingWindowEnd;
            if (_settleFramesRemaining == 0)
            {
                FinalizeWindow();
            }
        }

        private void FinalizeInitialSettle()
        {
            var registeredBrains = new List<string>();
            IReadOnlyList<EinherjarBrainDescriptor> descriptors = _brains.GetDescriptors();
            for (int i = 0; i < descriptors.Count; i++)
            {
                registeredBrains.Add(descriptors[i].WireName);
            }

            var registeredAffordances = new List<string>();
            if (_host.Ontology != null)
            {
                _host.Ontology.GetAllAffordanceWireNames(registeredAffordances);
            }

            HamrSchemaDto schemaObj = BuildSchema(registeredBrains);
            HamrCaptureMode initialMode = ResolveCaptureMode(null);
            List<HamrSeatReadySummary>? rootSeats = _isMultiSeat
                ? new List<HamrSeatReadySummary>(_seats.Count)
                : null;
            double rootSimTimeS = 0.0;
            uint rootTickIndex = 0;

            for (int i = 0; i < _seats.Count; i++)
            {
                SeatRuntime seat = _seats[i];
                Directory.CreateDirectory(seat.SeatDir);

                EinheriObservation obs = seat.HostSeat.Actor.Observe();
                RefreshObservationMetadata(seat, in obs);
                seat.HostSeat.DrainCollisions(seat.WindowCollisions);
                seat.HostSeat.DrainEvents(seat.WindowEvents);

                string? savedFrame = null;
                if (initialMode != HamrCaptureMode.None)
                {
                    string framePath = Path.Combine(seat.SeatDir, "frame_0000.png");
                    savedFrame = seat.HostSeat.CaptureFramePng(framePath);
                }

                string statePath = Path.Combine(seat.SeatDir, "state_0000.json");
                HamrStepState stateObj = BuildStateSnapshot(
                    seat,
                    step: 0,
                    avgFps: 0.0,
                    clipPath: null,
                    lastFramePath: savedFrame,
                    quit: false,
                    includeWindowDigest: false);
                WriteJsonAtomic(statePath, stateObj);

                string schemaPath = Path.Combine(seat.SeatDir, "schema.json");
                WriteJsonAtomic(schemaPath, schemaObj);

                string readyPath = Path.Combine(seat.SeatDir, "ready.json");
                var readyObj = new HamrReadyState
                {
                    Step = 0,
                    SimTimeS = stateObj.SimTimeS,
                    TickIndex = stateObj.TickIndex,
                    ActorId = obs.Tick.ActorId,
                    Capabilities = (uint)seat.HostSeat.Actor.Capabilities,
                    StatePath = statePath,
                    FramePath = savedFrame,
                    FfmpegAvailable = _recorder.IsAvailable,
                    CaptureWidth = _options.CaptureWidth,
                    CaptureHeight = _options.CaptureHeight,
                    RegisteredBrains = registeredBrains,
                    RegisteredAffordances = registeredAffordances,
                    DefaultCaptureMode = initialMode,
                    SchemaPath = schemaPath,
                    SeatId = _isMultiSeat ? seat.SeatId : null,
                    IsMultiSeat = _isMultiSeat,
                    Seats = null
                };
                WriteJsonAtomic(readyPath, readyObj);

                if (_isMultiSeat)
                {
                    if (i == 0)
                    {
                        rootSimTimeS = stateObj.SimTimeS;
                        rootTickIndex = stateObj.TickIndex;
                    }
                    rootSeats!.Add(new HamrSeatReadySummary
                    {
                        SeatId = seat.SeatId,
                        ActorId = obs.Tick.ActorId,
                        TeamId = obs.Tick.TeamId,
                        Capabilities = (uint)seat.HostSeat.Actor.Capabilities,
                        SeatDir = seat.SeatDir,
                        ReadyPath = readyPath,
                        StatePath = statePath,
                        SchemaPath = schemaPath,
                        FramePath = savedFrame
                    });
                }

                seat.WindowCollisions.Clear();
                seat.WindowEvents.Clear();
            }

            if (_isMultiSeat)
            {
                string rootSchemaPath = Path.Combine(_options.SessionDir, "schema.json");
                WriteJsonAtomic(rootSchemaPath, schemaObj);

                var rootReady = new HamrReadyState
                {
                    Step = 0,
                    SimTimeS = rootSimTimeS,
                    TickIndex = rootTickIndex,
                    ActorId = 0,
                    Capabilities = 0,
                    StatePath = string.Empty,
                    FramePath = null,
                    FfmpegAvailable = _recorder.IsAvailable,
                    CaptureWidth = _options.CaptureWidth,
                    CaptureHeight = _options.CaptureHeight,
                    RegisteredBrains = registeredBrains,
                    RegisteredAffordances = registeredAffordances,
                    DefaultCaptureMode = initialMode,
                    SchemaPath = rootSchemaPath,
                    SeatId = null,
                    IsMultiSeat = true,
                    Seats = rootSeats
                };
                WriteJsonAtomic(Path.Combine(_options.SessionDir, "ready.json"), rootReady);
            }

            _idleElapsedSec = 0.0;
            _barrierWaitElapsedSec = 0.0;
            Phase = HamrSessionPhase.IdleWaitingForCommand;
        }

        private HamrSchemaDto BuildSchema(List<string> registeredBrains)
        {
            PolicySchemaDescriptor policySchema = PolicySchema.Describe();

            var sensors = new List<HamrSensorSchemaDto>(policySchema.Sensors.Count);
            for (int i = 0; i < policySchema.Sensors.Count; i++)
            {
                PolicySensorDescriptor s = policySchema.Sensors[i];
                sensors.Add(new HamrSensorSchemaDto
                {
                    Name = s.Name,
                    Namespace = s.Namespace,
                    Property = s.Property,
                    PolicyOnly = s.PolicyOnly
                });
            }

            var functions = new List<HamrFunctionSchemaDto>(policySchema.Functions.Count);
            for (int i = 0; i < policySchema.Functions.Count; i++)
            {
                PolicyFunctionDescriptor f = policySchema.Functions[i];
                functions.Add(new HamrFunctionSchemaDto
                {
                    Name = f.Name,
                    Arity = f.Arity
                });
            }

            var archetypesDto = new List<HamrOntologyArchetypeSchemaDto>();
            if (_host.Ontology != null)
            {
                var archSchemas = new List<SmartObjectArchetypeSchema>();
                _host.Ontology.Describe(archSchemas);
                for (int i = 0; i < archSchemas.Count; i++)
                {
                    SmartObjectArchetypeSchema arch = archSchemas[i];
                    var varsDto = new List<HamrOntologyStateVarSchemaDto>(arch.StateVars.Count);
                    for (int v = 0; v < arch.StateVars.Count; v++)
                    {
                        SmartObjectStateVarSchema sv = arch.StateVars[v];
                        varsDto.Add(new HamrOntologyStateVarSchemaDto
                        {
                            Name = sv.Name,
                            Values = new List<string>(sv.Values)
                        });
                    }

                    var affsDto = new List<HamrOntologyAffordanceSchemaDto>(arch.Affordances.Count);
                    for (int a = 0; a < arch.Affordances.Count; a++)
                    {
                        SmartObjectAffordanceSchema aff = arch.Affordances[a];
                        affsDto.Add(new HamrOntologyAffordanceSchemaDto
                        {
                            Name = aff.Name,
                            RequiredCapabilities = aff.RequiredCapabilities
                        });
                    }

                    archetypesDto.Add(new HamrOntologyArchetypeSchemaDto
                    {
                        Name = arch.Name,
                        InteractionRange = arch.InteractionRange,
                        StateVars = varsDto,
                        Affordances = affsDto
                    });
                }
            }

            return new HamrSchemaDto
            {
                Sensors = sensors,
                Functions = functions,
                IntentKinds = new List<string>(policySchema.IntentKinds),
                LootFilters = new List<string>(policySchema.LootFilters),
                FirePolicies = new List<string>(policySchema.FirePolicies),
                RegisteredBrains = new List<string>(registeredBrains),
                CaptureModes = new List<string> { "none", "frame_only", "video_and_frame" },
                OntologyArchetypes = archetypesDto
            };
        }

        private static bool TryLoadCommand(SeatRuntime seat, string cmdPath, out HamrStepCommand cmd, out string? loadError)
        {
            loadError = null;
            try
            {
                string raw = File.ReadAllText(cmdPath, HamrJson.Utf8NoBom);
                cmd = JsonSerializer.Deserialize<HamrStepCommand>(raw, HamrJson.SerializerOptions)
                    ?? new HamrStepCommand();
                seat.CmdReadErrorCount = 0;
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is JsonException)
            {
                seat.CmdReadErrorCount++;
                if (seat.CmdReadErrorCount >= 15)
                {
                    loadError = $"Failed reading '{cmdPath}': {ex.Message}";
                    cmd = new HamrStepCommand { Quit = true, DurationS = 0.0 };
                    return true;
                }
                cmd = null!;
                return false;
            }
        }

        private void BeginSynchronizedCommands()
        {
            _idleElapsedSec = 0.0;
            _barrierWaitElapsedSec = 0.0;

            int stepIdx = _nextStepIndex;
            int seatCount = _seats.Count;

            for (int i = 0; i < seatCount; i++)
            {
                SeatRuntime seat = _seats[i];
                seat.WindowCollisions.Clear();
                seat.WindowEvents.Clear();
                seat.BreakRuleTriggered = null;
                seat.InterruptBranch = null;
                if (!string.IsNullOrEmpty(seat.PendingLoadError))
                {
                    seat.WindowEvents.Add(seat.PendingLoadError!);
                }
                if (!string.IsNullOrEmpty(seat.PendingTimeoutMessage))
                {
                    seat.WindowEvents.Add(seat.PendingTimeoutMessage!);
                }
            }

            // Transactional compilation across ALL submitted active seats BEFORE any DevOp, camera, render flush, or unpausing.
            var resolvedModes = new HamrMode[seatCount];
            var newlyCompiledPolicies = new CompiledPolicy?[seatCount];
            var compiledBreaks = new List<CompiledBreakRule>?[seatCount];
            var compileErrors = new string?[seatCount];
            bool anyCompileError = false;

            for (int i = 0; i < seatCount; i++)
            {
                SeatRuntime seat = _seats[i];
                if (seat.Status != HamrSeatStatus.Active || !seat.SubmittedThisStep || seat.PendingCommand == null)
                {
                    resolvedModes[i] = HamrMode.Intent;
                    continue;
                }

                HamrStepCommand cmd = seat.PendingCommand;
                HamrMode resolvedMode = ResolveTargetMode(seat, cmd);
                resolvedModes[i] = resolvedMode;

                string? compileError = null;
                if (cmd.Policy != null && cmd.PolicySource != null)
                {
                    compileError = "HamrStepCommand cannot specify both 'policy' and 'policy_source'.";
                }
                else if (resolvedMode == HamrMode.Policy)
                {
                    if (cmd.Policy != null)
                    {
                        if (!cmd.Policy.TryToPolicySpec(_host.Ontology, out EinherjarPolicySpec policySpec, out PolicyCompileError specErr))
                        {
                            compileError = specErr.ToString();
                        }
                        else if (!EinherjarPolicyCompiler.TryCompile(policySpec, out CompiledPolicy compiled, out PolicyCompileError compErr))
                        {
                            compileError = compErr.ToString();
                        }
                        else
                        {
                            newlyCompiledPolicies[i] = compiled;
                        }
                    }
                    else if (cmd.PolicySource != null)
                    {
                        if (!PythonicPolicyParser.TryCompile(cmd.PolicySource, out CompiledPolicy compiled, out PolicyCompileError compErr, _host.Ontology))
                        {
                            compileError = compErr.ToString();
                        }
                        else
                        {
                            newlyCompiledPolicies[i] = compiled;
                        }
                    }
                    else if (seat.ActivePolicyBrain == null)
                    {
                        compileError = "HamrMode.Policy requested with no active policy; supply 'policy' or 'policy_source' payload.";
                    }
                }

                if (compileError == null && cmd.BreakWhen != null && cmd.BreakWhen.Count > 0)
                {
                    if (cmd.BreakWhen.Count > PolicyExpressionCompiler.MaxBreakRules)
                    {
                        compileError = $"break_when defines {cmd.BreakWhen.Count} rules, exceeding limit {PolicyExpressionCompiler.MaxBreakRules}.";
                    }
                    else
                    {
                        var seatBreaks = new List<CompiledBreakRule>(cmd.BreakWhen.Count);
                        for (int r = 0; r < cmd.BreakWhen.Count; r++)
                        {
                            HamrBreakRuleDto ruleDto = cmd.BreakWhen[r];
                            string ruleName = ruleDto.GetEffectiveName(r);
                            float minElapsed = ruleDto.MinElapsedS ?? 0f;
                            if (!float.IsFinite(minElapsed) || minElapsed < 0f)
                            {
                                compileError = $"break_when[{ruleName}] min_elapsed_s must be finite and non-negative.";
                                break;
                            }
                            if (!PolicyExpressionCompiler.TryCompileStandalone(
                                    ruleDto.When,
                                    out CompiledExpression breakExpr,
                                    out PolicyCompileError bErr,
                                    $"break_when[{ruleName}]"))
                            {
                                compileError = bErr.ToString();
                                break;
                            }
                            seatBreaks.Add(new CompiledBreakRule(ruleName, in breakExpr, minElapsed, ruleDto.OnEdge ?? false));
                        }
                        if (compileError == null)
                        {
                            compiledBreaks[i] = seatBreaks;
                        }
                    }
                }

                if (compileError != null)
                {
                    compileErrors[i] = compileError;
                    anyCompileError = true;
                }
            }

            // Compute requested durations and quit flags for all participating active seats.
            double minDurationS = double.PositiveInfinity;
            bool anyRequestedQuit = false;
            int survivingActiveSeats = 0;

            for (int i = 0; i < seatCount; i++)
            {
                SeatRuntime seat = _seats[i];
                if (seat.Status == HamrSeatStatus.Active && seat.SubmittedThisStep && seat.PendingCommand != null)
                {
                    HamrStepCommand cmd = seat.PendingCommand;
                    double reqDur = cmd.DurationS.HasValue && double.IsFinite(cmd.DurationS.Value)
                        ? Math.Max(0.0, cmd.DurationS.Value)
                        : (cmd.Quit ? 0.0 : 1.0);
                    if (_options.MaxWindowDurationSec > 0.0 && double.IsFinite(_options.MaxWindowDurationSec))
                    {
                        reqDur = Math.Min(reqDur, _options.MaxWindowDurationSec);
                    }
                    seat.RequestedDurationS = reqDur;
                    seat.RequestedQuitThisStep = cmd.Quit;
                    if (reqDur < minDurationS)
                    {
                        minDurationS = reqDur;
                    }
                    if (cmd.Quit)
                    {
                        anyRequestedQuit = true;
                    }
                    else
                    {
                        survivingActiveSeats++;
                    }
                }
                else
                {
                    seat.RequestedDurationS = null;
                    seat.RequestedQuitThisStep = false;
                    if (seat.Status == HamrSeatStatus.TimedOutHold)
                    {
                        survivingActiveSeats++;
                    }
                }
            }

            if (!_isMultiSeat)
            {
                _sessionQuitAfterWindow = _seats[0].RequestedQuitThisStep;
            }
            else if (_options.SeatQuitPolicy == HamrSeatQuitPolicy.TerminateSession)
            {
                _sessionQuitAfterWindow = anyRequestedQuit;
            }
            else
            {
                _sessionQuitAfterWindow = survivingActiveSeats == 0;
            }

            if (anyCompileError)
            {
                // Preserve prior valid modes, policies, and simulation pause state across all seats.
                for (int i = 0; i < seatCount; i++)
                {
                    SeatRuntime seat = _seats[i];
                    string? err = compileErrors[i];

                    if (seat.RequestedQuitThisStep)
                    {
                        seat.Status = HamrSeatStatus.Quit;
                        _host.OnSeatStatusChanged(seat.SeatId, HamrSeatStatus.Quit);
                    }

                    bool seatQuit = _sessionQuitAfterWindow || seat.RequestedQuitThisStep;
                    if (err != null)
                    {
                        seat.WindowEvents.Add($"Policy compile error: {err}");
                        seat.WindowEndReason = HamrWindowEndReason.PolicyCompileError;
                    }
                    else
                    {
                        seat.WindowEndReason = HamrWindowEndReason.PeerWindowEnded;
                    }
                    seat.BreakRuleTriggered = null;
                    seat.InterruptBranch = null;

                    string errStatePath = Path.Combine(seat.SeatDir, $"state_{stepIdx:D4}.json");
                    HamrStepState errState = BuildStateSnapshot(
                        seat,
                        stepIdx,
                        avgFps: 0.0,
                        clipPath: null,
                        lastFramePath: null,
                        quit: seatQuit,
                        compileErrorOverride: err,
                        suppressPolicyTelemetry: err == null,
                        includeWindowDigest: false);
                    WriteJsonAtomic(errStatePath, errState);

                    if (seat.Status == HamrSeatStatus.TimedOutHold)
                    {
                        seat.Status = HamrSeatStatus.Active;
                    }
                    seat.ClearPendingBarrierState();
                }

                _nextStepIndex++;
                if (_sessionQuitAfterWindow)
                {
                    Phase = HamrSessionPhase.Done;
                    _host.RequestQuit(0);
                }
                return;
            }

            double windowDurationS = double.IsFinite(minDurationS) ? minDurationS : 0.0;

            // Resolve capture modes and probe ffmpeg lazily if any seat requests VideoAndFrame.
            // Inactive seats (TimedOutHold / Forfeited / Quit / non-submitted) always resolve to None
            // so they never force FlushRender, SettlingWindowEnd, CaptureFramePng, or FFmpeg muxing.
            bool anyCapture = false;
            bool anyVideo = false;
            for (int i = 0; i < seatCount; i++)
            {
                SeatRuntime seat = _seats[i];
                if (seat.Status == HamrSeatStatus.Active && seat.SubmittedThisStep && seat.PendingCommand != null)
                {
                    seat.ActiveCaptureMode = ResolveCaptureMode(seat.PendingCommand.CaptureMode);
                }
                else
                {
                    seat.ActiveCaptureMode = HamrCaptureMode.None;
                }
                if (seat.ActiveCaptureMode != HamrCaptureMode.None)
                {
                    anyCapture = true;
                }
                if (seat.ActiveCaptureMode == HamrCaptureMode.VideoAndFrame)
                {
                    anyVideo = true;
                }
            }

            if (anyVideo)
            {
                _recorder.EnsureProbed();
            }

            // Apply optional Director & Rewind operations in deterministic registration order BEFORE DevOps/SetCamera/preObs.
            bool resetExecutionState = false;
            for (int i = 0; i < seatCount; i++)
            {
                SeatRuntime seat = _seats[i];
                if (seat.Status != HamrSeatStatus.Active || !seat.SubmittedThisStep || seat.PendingCommand == null)
                {
                    continue;
                }

                HamrStepCommand cmd = seat.PendingCommand;
                bool hasScenario = !string.IsNullOrWhiteSpace(cmd.ScenarioPath) ||
                                   (cmd.Scenario.HasValue &&
                                    cmd.Scenario.Value.ValueKind != JsonValueKind.Null &&
                                    cmd.Scenario.Value.ValueKind != JsonValueKind.Undefined);
                if (hasScenario)
                {
                    if (_directorHost == null)
                    {
                        seat.WindowEvents.Add("Unsupported: host does not implement IHamrDirectorHost for 'scenario'.");
                    }
                    else
                    {
                        HamrDirectorResult res = _directorHost.ApplyScenario(cmd.ScenarioPath, cmd.Scenario);
                        if (!res.Succeeded)
                        {
                            seat.WindowEvents.Add($"ApplyScenario failed: {res.Error ?? "unknown error"}");
                        }
                        else
                        {
                            resetExecutionState = true;
                        }
                    }
                }

                if (cmd.Rewind != null)
                {
                    if (_rewindHost == null)
                    {
                        seat.WindowEvents.Add("Unsupported: host does not implement IHamrRewindHost for 'rewind'.");
                    }
                    else
                    {
                        HamrRewindResult res = _rewindHost.Rewind(cmd.Rewind);
                        if (!res.Succeeded)
                        {
                            seat.WindowEvents.Add($"Rewind failed: {res.Error ?? "unknown error"}");
                        }
                        else
                        {
                            resetExecutionState = true;
                        }
                    }
                }

                if (cmd.Cues != null && cmd.Cues.Count > 0)
                {
                    if (_directorHost == null)
                    {
                        seat.WindowEvents.Add("Unsupported: host does not implement IHamrDirectorHost for 'cues'.");
                    }
                    else
                    {
                        HamrDirectorResult res = _directorHost.ScheduleCues(cmd.Cues);
                        if (!res.Succeeded)
                        {
                            seat.WindowEvents.Add($"ScheduleCues failed: {res.Error ?? "unknown error"}");
                        }
                    }
                }
            }

            if (resetExecutionState)
            {
                for (int s = 0; s < seatCount; s++)
                {
                    _seats[s].ResetActiveExecutionState();
                    HamrStepCommand? seatCmd = _seats[s].PendingCommand;
                    if (seatCmd != null && !HasExplicitModeOrPayload(seatCmd))
                    {
                        resolvedModes[s] = HamrMode.Intent;
                    }
                }
            }

            // Apply per-seat DevOps in deterministic registration order (propagating Reset to all seats).
            for (int i = 0; i < seatCount; i++)
            {
                SeatRuntime seat = _seats[i];
                if (seat.Status != HamrSeatStatus.Active || seat.PendingCommand?.DevOps == null)
                {
                    continue;
                }
                List<HamrDevOp> devOps = seat.PendingCommand.DevOps;
                for (int d = 0; d < devOps.Count; d++)
                {
                    HamrDevOp op = devOps[d];
                    if (op == null)
                    {
                        continue;
                    }
                    seat.HostSeat.ApplyDevOp(op);
                    if (op.Reset)
                    {
                        for (int s = 0; s < seatCount; s++)
                        {
                            _seats[s].ResetBrainOnNextTick = true;
                            _seats[s].ResetPolicyOnNextTick = true;
                        }
                    }
                }
            }

            // Apply per-seat SetCamera, CameraRig, Reshoot, and ExtraCameras in deterministic registration order.
            for (int i = 0; i < seatCount; i++)
            {
                SeatRuntime seat = _seats[i];
                HamrStepCommand? cmd = seat.Status == HamrSeatStatus.Active ? seat.PendingCommand : null;
                if (cmd != null &&
                    (cmd.LookYawDeg.HasValue || cmd.LookPitchDeg.HasValue || !string.IsNullOrWhiteSpace(cmd.CameraMode)))
                {
                    seat.HostSeat.SetCamera(cmd.LookYawDeg, cmd.LookPitchDeg, cmd.CameraMode);
                }

                if (cmd?.CameraRig != null)
                {
                    if (_cameraHost == null)
                    {
                        seat.WindowEvents.Add("Unsupported: host does not implement IHamrCameraHost for 'camera_rig'.");
                    }
                    else
                    {
                        _cameraHost.SetCameraRig(cmd.CameraRig);
                    }
                }

                if (cmd?.Reshoot != null)
                {
                    if (_cameraHost == null)
                    {
                        seat.WindowEvents.Add("Unsupported: host does not implement IHamrCameraHost for 'reshoot'.");
                    }
                    else
                    {
                        string reshootDir = Path.Combine(seat.SeatDir, "reshoots");
                        HamrReshootResult res = _cameraHost.Reshoot(cmd.Reshoot, reshootDir);
                        if (!res.Succeeded)
                        {
                            seat.WindowEvents.Add($"Reshoot failed: {res.Error ?? "unknown error"}");
                        }
                        if (res.Outputs != null && res.Outputs.Count > 0)
                        {
                            seat.WindowReshootOutputs = new List<HamrCameraClipDto>(res.Outputs);
                        }
                    }
                }

                seat.WindowExtraCameras.Clear();
                seat.WindowExtraCameraStates.Clear();
                seat.WindowExtraCameraClips = null;
                if (cmd?.ExtraCameras != null && cmd.ExtraCameras.Count > 0)
                {
                    if (_cameraHost == null)
                    {
                        seat.WindowEvents.Add("Unsupported: host does not implement IHamrCameraHost for 'extra_cameras'.");
                    }
                    else if (seat.ActiveCaptureMode != HamrCaptureMode.None)
                    {
                        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        for (int c = 0; c < cmd.ExtraCameras.Count; c++)
                        {
                            HamrCameraRigDto rig = cmd.ExtraCameras[c];
                            if (rig == null)
                            {
                                continue;
                            }
                            string camName = SanitizeUniqueCameraName(rig.Name, c, seenNames);
                            string camDir = Path.Combine(seat.SeatDir, "cameras", camName);
                            string framesDir = Path.Combine(camDir, $"frames_{stepIdx:D4}");
                            seat.WindowExtraCameras.Add(rig);
                            seat.WindowExtraCameraStates.Add(new ExtraCameraRuntime(camName, camDir, framesDir));
                        }
                    }
                }
            }

            if (anyCapture)
            {
                _host.FlushRender();
            }

            // Observe preObs, configure modes/payloads, and sample on_edge baselines per seat.
            for (int i = 0; i < seatCount; i++)
            {
                SeatRuntime seat = _seats[i];
                EinheriObservation preObs = seat.HostSeat.Actor.Observe();
                RefreshObservationMetadata(seat, in preObs);

                if (seat.Status == HamrSeatStatus.Active && seat.SubmittedThisStep && seat.PendingCommand != null)
                {
                    ConfigureModeAndPayload(
                        seat,
                        seat.PendingCommand,
                        resolvedModes[i],
                        newlyCompiledPolicies[i],
                        preObs.Self.PreferredRange);
                    seat.ActivePolicyBrain?.BeginWindowTelemetry();
                }
                else
                {
                    seat.ActiveIntentKind = TacticalIntentKind.Hold;
                }

                seat.WindowAccumulator.Reset();
                seat.ActiveBreakRules.Clear();
                Array.Clear(seat.PrevBreakTruth, 0, seat.PrevBreakTruth.Length);
                Array.Clear(seat.PendingBreakEdge, 0, seat.PendingBreakEdge.Length);

                List<CompiledBreakRule>? seatBreaks = compiledBreaks[i];
                if (seatBreaks != null && seatBreaks.Count > 0)
                {
                    seat.ActiveBreakRules.AddRange(seatBreaks);
                    // Sample on_edge baselines AFTER ApplyDevOp so teleports/heals/resets do not poison edge state.
                    PolicySenseCache preSense = PolicySenseCache.Build(in preObs);
                    var preBreakCtx = new PolicyEvalContext(
                        in preObs,
                        in preSense,
                        PolicyContactSlot.Missing,
                        ReadOnlySpan<float>.Empty,
                        seat.ActivePolicyBrain?.ActiveBranchMask ?? 0UL,
                        windowElapsedSec: 0f,
                        windowRemainingSec: (float)windowDurationS);
                    for (int r = 0; r < seat.ActiveBreakRules.Count; r++)
                    {
                        CompiledBreakRule rule = seat.ActiveBreakRules[r];
                        seat.PrevBreakTruth[r] = rule.OnEdge && PolicyExpressionVm.EvaluateBool(in rule.Expr, in preBreakCtx);
                    }
                }
            }

            if (windowDurationS <= 0.0)
            {
                for (int i = 0; i < seatCount; i++)
                {
                    SeatRuntime seat = _seats[i];
                    if (seat.Status != HamrSeatStatus.Active)
                    {
                        TacticalIntent holdIntent = TacticalIntent.Hold();
                        seat.ActiveIntentKind = holdIntent.Kind;
                        seat.LastAffordanceEstimate = seat.HostSeat.Actor.EstimateAffordance(in holdIntent);
                    }
                    else if (seat.ActiveMode == HamrMode.Intent)
                    {
                        seat.ActiveIntentKind = seat.ConfiguredIntent.Kind;
                        seat.LastAffordanceEstimate = seat.HostSeat.Actor.EstimateAffordance(in seat.ConfiguredIntent);
                    }
                    else if (seat.ActiveMode == HamrMode.Raw)
                    {
                        TacticalIntent rawIntent = TacticalIntent.RawOverride(seat.ConfiguredRawInput);
                        seat.ActiveIntentKind = rawIntent.Kind;
                        seat.LastAffordanceEstimate = seat.HostSeat.Actor.EstimateAffordance(in rawIntent);
                    }
                    else
                    {
                        TacticalIntent holdIntent = TacticalIntent.Hold();
                        seat.ActiveIntentKind = holdIntent.Kind;
                        seat.LastAffordanceEstimate = seat.HostSeat.Actor.EstimateAffordance(in holdIntent);
                    }

                    seat.WindowEndReason = _isMultiSeat &&
                                           seat.RequestedDurationS.HasValue &&
                                           seat.RequestedDurationS.Value > 1e-6
                        ? HamrWindowEndReason.PeerWindowEnded
                        : HamrWindowEndReason.ZeroDuration;
                    seat.BreakRuleTriggered = null;
                    seat.InterruptBranch = null;

                    seat.HostSeat.DrainCollisions(seat.WindowCollisions);
                    seat.HostSeat.DrainEvents(seat.WindowEvents);

                    string? savedFrame = null;
                    if (seat.ActiveCaptureMode != HamrCaptureMode.None)
                    {
                        string framePath = Path.Combine(seat.SeatDir, $"frame_{stepIdx:D4}.png");
                        savedFrame = seat.HostSeat.CaptureFramePng(framePath);
                        if (_cameraHost != null && seat.WindowExtraCameras.Count > 0)
                        {
                            CaptureAndSaveExtraCameraFrames(seat, stepIdx, muxClips: false);
                        }
                    }

                    if (seat.RequestedQuitThisStep)
                    {
                        seat.Status = HamrSeatStatus.Quit;
                        _host.OnSeatStatusChanged(seat.SeatId, HamrSeatStatus.Quit);
                    }

                    if (_rewindHost != null && !string.IsNullOrWhiteSpace(seat.PendingCommand?.Bookmark))
                    {
                        _rewindHost.RecordBookmark(seat.PendingCommand!.Bookmark!.Trim());
                    }

                    bool seatQuit = _sessionQuitAfterWindow || seat.RequestedQuitThisStep;
                    string statePath = Path.Combine(seat.SeatDir, $"state_{stepIdx:D4}.json");
                    HamrStepState stateObj = BuildStateSnapshot(
                        seat,
                        stepIdx,
                        avgFps: 0.0,
                        clipPath: null,
                        lastFramePath: savedFrame,
                        quit: seatQuit,
                        includeWindowDigest: false);
                    WriteJsonAtomic(statePath, stateObj);

                    if (seat.Status == HamrSeatStatus.TimedOutHold)
                    {
                        seat.Status = HamrSeatStatus.Active;
                    }
                    seat.ClearPendingBarrierState();
                }

                _nextStepIndex++;
                if (_sessionQuitAfterWindow)
                {
                    Phase = HamrSessionPhase.Done;
                    _host.RequestQuit(0);
                }
                return;
            }

            _windowDurationSimSec = windowDurationS;
            _windowSimElapsedSec = 0.0;
            _windowRenderFrames = 0;
            _windowWallStartTicks = Stopwatch.GetTimestamp();

            for (int i = 0; i < seatCount; i++)
            {
                SeatRuntime seat = _seats[i];
                seat.WindowEndReason = HamrWindowEndReason.DurationElapsed;
                seat.BreakRuleTriggered = null;
                seat.InterruptBranch = null;

                HamrStepCommand? cmd = seat.Status == HamrSeatStatus.Active ? seat.PendingCommand : null;
                double requestedFps = cmd != null && cmd.CaptureFps.HasValue && double.IsFinite(cmd.CaptureFps.Value)
                    ? cmd.CaptureFps.Value
                    : _options.DefaultCaptureFps;
                seat.WindowCaptureFps = Math.Clamp(requestedFps, 1.0, 120.0);
                seat.WindowCaptureIntervalSec = 1.0 / seat.WindowCaptureFps;
                seat.WindowNextCaptureSimSec = 0.0;
                seat.WindowFramesDir = Path.Combine(seat.SeatDir, $"frames_{stepIdx:D4}");
                seat.WindowFrameIndex = 0;
            }

            IsSimulationPaused = false;
            _host.SyncPauseState(paused: false);
            Phase = HamrSessionPhase.RunningWindow;
        }

        private static bool HasExplicitModeOrPayload(HamrStepCommand cmd)
        {
            return cmd.Mode.HasValue ||
                   cmd.Policy != null ||
                   cmd.PolicySource != null ||
                   cmd.Raw != null ||
                   !string.IsNullOrWhiteSpace(cmd.BrainId) ||
                   cmd.Intent != null;
        }

        private static HamrMode ResolveTargetMode(SeatRuntime seat, HamrStepCommand cmd)
        {
            if (cmd.Mode.HasValue)
            {
                return cmd.Mode.Value;
            }
            if (cmd.Policy != null || cmd.PolicySource != null)
            {
                return HamrMode.Policy;
            }
            if (cmd.Raw != null)
            {
                return HamrMode.Raw;
            }
            if (!string.IsNullOrWhiteSpace(cmd.BrainId))
            {
                return HamrMode.Brain;
            }
            if (cmd.Intent != null)
            {
                return HamrMode.Intent;
            }
            return seat.ActiveMode;
        }

        private void ConfigureModeAndPayload(
            SeatRuntime seat,
            HamrStepCommand cmd,
            HamrMode resolvedMode,
            CompiledPolicy? newlyCompiledPolicy,
            float preferredRange)
        {
            seat.ActiveMode = resolvedMode;

            switch (seat.ActiveMode)
            {
                case HamrMode.Policy:
                {
                    seat.ActiveBrain = null;
                    seat.ActiveBrainId = null;
                    if (newlyCompiledPolicy != null)
                    {
                        seat.ActivePolicyBrain = new EinherjarPolicyBrain(newlyCompiledPolicy);
                        seat.ResetPolicyOnNextTick = true;
                        seat.ActiveIntentKind = TacticalIntentKind.Hold;
                    }
                    break;
                }

                case HamrMode.Brain:
                {
                    seat.ActivePolicyBrain = null;
                    seat.ResetPolicyOnNextTick = false;
                    string requestedBrain = string.IsNullOrWhiteSpace(cmd.BrainId)
                        ? (seat.ActiveBrainId ?? EinherjarBrains.Goap.WireName)
                        : cmd.BrainId!.Trim();
                    if (_brains.TryResolveWireName(requestedBrain, out EinherjarBrainDescriptor? desc) && desc != null)
                    {
                        if (seat.ActiveBrain == null || !string.Equals(seat.ActiveBrainId, desc.WireName, StringComparison.Ordinal))
                        {
                            seat.ActiveBrain = desc.Factory();
                            seat.ActiveBrainId = desc.WireName;
                            seat.ResetBrainOnNextTick = true;
                            seat.ActiveIntentKind = TacticalIntentKind.Hold;
                        }
                    }
                    else
                    {
                        seat.WindowEvents.Add($"Unknown brain_id '{requestedBrain}'; falling back to Hold.");
                        seat.ActiveBrain = null;
                        seat.ActiveBrainId = requestedBrain;
                        seat.ActiveIntentKind = TacticalIntentKind.Hold;
                    }
                    break;
                }

                case HamrMode.Raw:
                    seat.ActivePolicyBrain = null;
                    seat.ResetPolicyOnNextTick = false;
                    seat.ActiveBrain = null;
                    seat.ActiveBrainId = null;
                    seat.ConfiguredRawInput = cmd.Raw != null ? cmd.Raw.ToRawInput() : EinheriRawInput.None;
                    seat.ActiveIntentKind = TacticalIntentKind.RawOverride;
                    break;

                default:
                    seat.ActivePolicyBrain = null;
                    seat.ResetPolicyOnNextTick = false;
                    seat.ActiveBrain = null;
                    seat.ActiveBrainId = null;
                    if (cmd.Intent != null)
                    {
                        seat.ConfiguredIntent = cmd.Intent.ToTacticalIntent(
                            _host.Ontology,
                            preferredRange,
                            out string? unresolvedAffordance);
                        if (unresolvedAffordance != null)
                        {
                            seat.WindowEvents.Add($"Unresolved affordance '{unresolvedAffordance}'.");
                        }
                    }
                    else
                    {
                        seat.ConfiguredIntent = TacticalIntent.Hold();
                    }
                    seat.ActiveIntentKind = seat.ConfiguredIntent.Kind;
                    break;
            }
        }

        private void FinalizeWindow()
        {
            int stepIdx = _nextStepIndex;
            double wallSec = (Stopwatch.GetTimestamp() - _windowWallStartTicks) / (double)Stopwatch.Frequency;
            double avgFps = wallSec > 0.001 ? _windowRenderFrames / wallSec : 0.0;

            for (int i = 0; i < _seats.Count; i++)
            {
                SeatRuntime seat = _seats[i];
                string? savedFrame = null;
                if (seat.ActiveCaptureMode != HamrCaptureMode.None)
                {
                    string lastFramePath = Path.Combine(seat.SeatDir, $"frame_{stepIdx:D4}.png");
                    savedFrame = seat.HostSeat.CaptureFramePng(lastFramePath);
                    if (_cameraHost != null && seat.WindowExtraCameras.Count > 0)
                    {
                        bool muxExtraClips = seat.ActiveCaptureMode == HamrCaptureMode.VideoAndFrame &&
                                             _options.EnableVideoEncoding &&
                                             _recorder.IsAvailable;
                        CaptureAndSaveExtraCameraFrames(seat, stepIdx, muxExtraClips);
                    }
                }

                string? clipPath = null;
                if (seat.ActiveCaptureMode == HamrCaptureMode.VideoAndFrame &&
                    seat.WindowFrameIndex > 0 &&
                    _options.EnableVideoEncoding &&
                    _recorder.IsAvailable)
                {
                    string candidateClip = Path.Combine(seat.SeatDir, $"clip_{stepIdx:D4}.mp4");
                    if (_recorder.TryMuxFramesToMp4(seat.WindowFramesDir, seat.WindowCaptureFps, candidateClip, out string? error))
                    {
                        clipPath = candidateClip;
                    }
                    else if (!string.IsNullOrEmpty(error))
                    {
                        seat.WindowEvents.Add(error!);
                    }
                }
                else if (seat.WindowFrameIndex == 0 &&
                         !string.IsNullOrEmpty(seat.WindowFramesDir) &&
                         Directory.Exists(seat.WindowFramesDir))
                {
                    try
                    {
                        Directory.Delete(seat.WindowFramesDir, recursive: false);
                    }
                    catch
                    {
                    }
                }

                seat.HostSeat.DrainCollisions(seat.WindowCollisions);
                seat.HostSeat.DrainEvents(seat.WindowEvents);

                if (seat.RequestedQuitThisStep)
                {
                    seat.Status = HamrSeatStatus.Quit;
                    _host.OnSeatStatusChanged(seat.SeatId, HamrSeatStatus.Quit);
                }

                if (_rewindHost != null && !string.IsNullOrWhiteSpace(seat.PendingCommand?.Bookmark))
                {
                    _rewindHost.RecordBookmark(seat.PendingCommand!.Bookmark!.Trim());
                }

                bool seatQuit = _sessionQuitAfterWindow || seat.RequestedQuitThisStep;
                string statePath = Path.Combine(seat.SeatDir, $"state_{stepIdx:D4}.json");
                HamrStepState stateObj = BuildStateSnapshot(
                    seat,
                    stepIdx,
                    avgFps,
                    clipPath,
                    savedFrame,
                    seatQuit,
                    includeWindowDigest: true);
                WriteJsonAtomic(statePath, stateObj);

                if (seat.Status == HamrSeatStatus.TimedOutHold)
                {
                    seat.Status = HamrSeatStatus.Active;
                }
                seat.ClearPendingBarrierState();
            }

            _nextStepIndex++;
            _idleElapsedSec = 0.0;
            _barrierWaitElapsedSec = 0.0;

            if (_sessionQuitAfterWindow)
            {
                Phase = HamrSessionPhase.Done;
                _host.RequestQuit(0);
                return;
            }

            Phase = HamrSessionPhase.IdleWaitingForCommand;
        }

        private static void RefreshObservationMetadata(SeatRuntime seat, in EinheriObservation obs)
        {
            seat.LatestSummary = obs.ToSummary();
            seat.LatestSimTimeS = obs.Tick.ElapsedTimeSec;
            seat.LatestTickIndex = obs.Tick.Tick;
        }

        private HamrStepState BuildStateSnapshot(
            SeatRuntime seat,
            int step,
            double avgFps,
            string? clipPath,
            string? lastFramePath,
            bool quit,
            string? compileErrorOverride = null,
            bool suppressPolicyTelemetry = false,
            bool includeWindowDigest = false)
        {
            HamrObservationSummaryDto? obsDto = seat.LatestSummary != null
                ? HamrObservationSummaryDto.From(seat.LatestSummary, _host.Ontology, _options.MaxObservationContacts)
                : null;

            // Fog-of-War invariant: only query this seat's RichTelemetry.DescribeContact for handles
            // already present in this seat's sensor-gated observation_summary.contacts list.
            IHamrRichTelemetryHost? richHost = seat.HostSeat.RichTelemetry;
            if (obsDto != null && richHost != null)
            {
                obsDto.Self.Descriptor = HamrContactDescriptor.Sanitize(richHost.DescribeSelf());
                for (int i = 0; i < obsDto.Contacts.Count; i++)
                {
                    HamrContactDto c = obsDto.Contacts[i];
                    c.Descriptor = HamrContactDescriptor.Sanitize(richHost.DescribeContact(c.HandleId));
                }
            }

            HamrPolicyTelemetryDto? policyTelemetry = null;
            if (!string.IsNullOrEmpty(compileErrorOverride))
            {
                policyTelemetry = new HamrPolicyTelemetryDto
                {
                    CompileError = compileErrorOverride
                };
            }
            else if (!suppressPolicyTelemetry &&
                     seat.SubmittedThisStep &&
                     seat.ActiveMode == HamrMode.Policy &&
                     seat.ActivePolicyBrain != null)
            {
                seat.ActivePolicyBrain.CopyTelemetry(
                    seat.TelemetryPathScratch,
                    seat.TelemetryVarsScratch,
                    seat.TelemetryBranchesScratch);
                var branchesDto = new List<HamrPolicyBranchTelemetryDto>(seat.TelemetryBranchesScratch.Count);
                for (int i = 0; i < seat.TelemetryBranchesScratch.Count; i++)
                {
                    PolicyBranchTelemetry bt = seat.TelemetryBranchesScratch[i];
                    branchesDto.Add(new HamrPolicyBranchTelemetryDto
                    {
                        Name = bt.Name,
                        Active = bt.IsActive,
                        Latched = bt.HysteresisLatched,
                        Activations = bt.Activations,
                        ActiveTimeS = MathF.Round(bt.ActiveTimeSec, 4),
                        WindowActivations = bt.WindowActivations,
                        WindowActiveTimeS = MathF.Round(bt.WindowActiveTimeSec, 4),
                        DwellRemainingS = MathF.Round(bt.DwellRemainingSec, 4),
                        CooldownRemainingS = MathF.Round(bt.CooldownRemainingSec, 4)
                    });
                }

                policyTelemetry = new HamrPolicyTelemetryDto
                {
                    PolicyName = seat.ActivePolicyBrain.Policy.Name,
                    ActiveBranch = seat.ActivePolicyBrain.ActiveLeafBranchName,
                    ActivePath = new List<string>(seat.TelemetryPathScratch),
                    LastInterruptBranch = seat.ActivePolicyBrain.LastInterruptBranchName,
                    Vars = new Dictionary<string, float>(seat.TelemetryVarsScratch, StringComparer.Ordinal),
                    Branches = branchesDto,
                    TicksEvaluated = seat.ActivePolicyBrain.WindowTicksEvaluated,
                    TotalTicksEvaluated = seat.ActivePolicyBrain.TicksEvaluated,
                    BranchSwitches = seat.ActivePolicyBrain.WindowBranchSwitches,
                    TotalBranchSwitches = seat.ActivePolicyBrain.BranchSwitches
                };
            }

            HamrWindowDigestDto? digest = includeWindowDigest && seat.WindowAccumulator.Ticks > 0
                ? seat.WindowAccumulator.BuildDigest(seat.ActiveMode == HamrMode.Policy ? seat.ActivePolicyBrain?.Policy : null)
                : null;

            string? takeId = _rewindHost?.ActiveTakeId;
            List<HamrBookmarkDto>? bookmarks = null;
            if (_rewindHost != null)
            {
                IReadOnlyList<HamrBookmarkDto> hostBookmarks = _rewindHost.Bookmarks;
                if (hostBookmarks != null && hostBookmarks.Count > 0)
                {
                    bookmarks = new List<HamrBookmarkDto>(hostBookmarks);
                }
            }

            return new HamrStepState
            {
                Step = step,
                SimTimeS = Math.Round(seat.LatestSimTimeS, 4),
                TickIndex = seat.LatestTickIndex,
                Mode = seat.ActiveMode,
                IsRawProbe = seat.ActiveMode == HamrMode.Raw,
                ActiveBrainId = seat.ActiveMode == HamrMode.Brain ? seat.ActiveBrainId : null,
                ActiveIntentKind = seat.ActiveIntentKind,
                AffordanceEstimate = HamrAffordanceEstimateDto.From(in seat.LastAffordanceEstimate),
                ExecutionFeedback = HamrExecutionFeedbackDto.From(in seat.LastFeedback),
                ObservationSummary = obsDto,
                CollisionEvents = new List<HamrCollisionEvent>(seat.WindowCollisions),
                Events = new List<string>(seat.WindowEvents),
                AvgFps = Math.Round(avgFps, 2),
                ClipPath = clipPath,
                LastFramePath = lastFramePath,
                Quit = quit,
                WindowEndReason = seat.WindowEndReason,
                BreakRuleTriggered = seat.BreakRuleTriggered,
                InterruptBranch = seat.InterruptBranch,
                PolicyTelemetry = policyTelemetry,
                WindowDigest = digest,
                SeatId = _isMultiSeat ? seat.SeatId : null,
                SeatStatus = _isMultiSeat ? seat.Status : (HamrSeatStatus?)null,
                TakeId = takeId,
                Bookmarks = bookmarks,
                ExtraCameraClips = seat.WindowExtraCameraClips != null && seat.WindowExtraCameraClips.Count > 0
                    ? new List<HamrCameraClipDto>(seat.WindowExtraCameraClips)
                    : null,
                ReshootOutputs = seat.WindowReshootOutputs != null && seat.WindowReshootOutputs.Count > 0
                    ? new List<HamrCameraClipDto>(seat.WindowReshootOutputs)
                    : null
            };
        }

        private void CaptureExtraCameraSequenceFrame(SeatRuntime seat)
        {
            if (_cameraHost == null || seat.WindowExtraCameras.Count == 0)
            {
                return;
            }

            IReadOnlyList<byte[]?> batch = _cameraHost.CaptureCameraBatchPng(seat.WindowExtraCameras);
            if (batch == null)
            {
                return;
            }

            int count = Math.Min(batch.Count, seat.WindowExtraCameraStates.Count);
            for (int c = 0; c < count; c++)
            {
                byte[]? pngBytes = batch[c];
                if (pngBytes == null || pngBytes.Length == 0)
                {
                    continue;
                }
                ExtraCameraRuntime cam = seat.WindowExtraCameraStates[c];
                Directory.CreateDirectory(cam.FramesDir);
                string seqPath = Path.Combine(cam.FramesDir, $"f_{cam.FrameCount:D4}.png");
                File.WriteAllBytes(seqPath, pngBytes);
                cam.FrameCount++;
            }
        }

        private void CaptureAndSaveExtraCameraFrames(SeatRuntime seat, int stepIdx, bool muxClips)
        {
            if (_cameraHost == null || seat.WindowExtraCameras.Count == 0)
            {
                return;
            }

            IReadOnlyList<byte[]?> batch = _cameraHost.CaptureCameraBatchPng(seat.WindowExtraCameras);
            var outputs = new List<HamrCameraClipDto>(seat.WindowExtraCameraStates.Count);

            for (int c = 0; c < seat.WindowExtraCameraStates.Count; c++)
            {
                ExtraCameraRuntime cam = seat.WindowExtraCameraStates[c];
                string? framePath = null;
                byte[]? pngBytes = batch != null && c < batch.Count ? batch[c] : null;
                if (pngBytes != null && pngBytes.Length > 0)
                {
                    Directory.CreateDirectory(cam.CameraDir);
                    string candidateFrame = Path.Combine(cam.CameraDir, $"frame_{stepIdx:D4}.png");
                    File.WriteAllBytes(candidateFrame, pngBytes);
                    framePath = candidateFrame;
                }

                string? clipPath = null;
                if (muxClips && cam.FrameCount > 0)
                {
                    string candidateClip = Path.Combine(cam.CameraDir, $"clip_{stepIdx:D4}.mp4");
                    if (_recorder.TryMuxFramesToMp4(cam.FramesDir, seat.WindowCaptureFps, candidateClip, out string? error))
                    {
                        clipPath = candidateClip;
                    }
                    else if (!string.IsNullOrEmpty(error))
                    {
                        seat.WindowEvents.Add($"Extra camera '{cam.Name}': {error}");
                    }
                }
                else if (cam.FrameCount == 0 && Directory.Exists(cam.FramesDir))
                {
                    try
                    {
                        Directory.Delete(cam.FramesDir, recursive: false);
                    }
                    catch
                    {
                    }
                }

                int totalFrames = cam.FrameCount > 0 ? cam.FrameCount : (framePath != null ? 1 : 0);
                outputs.Add(new HamrCameraClipDto
                {
                    Camera = cam.Name,
                    ClipPath = clipPath,
                    FramePath = framePath,
                    FrameCount = totalFrames
                });
            }

            if (outputs.Count > 0)
            {
                seat.WindowExtraCameraClips = outputs;
            }
        }

        private static string SanitizeUniqueCameraName(string? rawName, int index, HashSet<string> seenNames)
        {
            string trimmed = string.IsNullOrWhiteSpace(rawName) ? $"cam_{index}" : rawName!.Trim();
            char[] buffer = new char[Math.Min(trimmed.Length, 48)];
            int len = 0;
            for (int i = 0; i < trimmed.Length && len < buffer.Length; i++)
            {
                char ch = trimmed[i];
                bool ok = (ch >= 'A' && ch <= 'Z') ||
                          (ch >= 'a' && ch <= 'z') ||
                          (ch >= '0' && ch <= '9') ||
                          ch == '_' ||
                          ch == '-';
                buffer[len++] = ok ? ch : '_';
            }

            string baseName = len > 0 ? new string(buffer, 0, len) : $"cam_{index}";
            string candidate = baseName;
            int suffix = 2;
            while (!seenNames.Add(candidate))
            {
                candidate = $"{baseName}_{suffix}";
                suffix++;
            }
            return candidate;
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
