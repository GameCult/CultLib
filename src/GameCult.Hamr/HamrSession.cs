using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using GameCult.Einherjar;
using GameCult.Einherjar.Policy;
using Microsoft.Win32.SafeHandles;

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
        /// Seat IDs explicitly granted director/rewind/camera-rig/global-reset privilege in multi-seat mode.
        /// Single-seat mode defaults to privileged; multi-seat seats not listed here (and not implementing
        /// <see cref="IHamrPrivilegedSeat"/> with <c>AllowDirectorOps == true</c>) default to non-privileged.
        /// </summary>
        public ISet<string> PrivilegedSeatIds { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Optional base directory constraining <see cref="HamrStepCommand.ScenarioPath"/>.
        /// When set, rooted paths and escapes outside this directory are rejected; <c>..</c> segments are always rejected.
        /// </summary>
        public string? ScenarioBaseDir { get; set; }

        /// <summary>
        /// When true, retains raw <c>frames_NNNN/</c> PNG sequences at window end (alongside <c>clip_NNNN.mp4</c>);
        /// when false (default), cleans them up at window end (after MP4 muxing or when video encoding is disabled).
        /// </summary>
        public bool KeepFramePngs { get; set; } = false;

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

        private const double DurationEpsilon = 1e-6;
        private const double CmdIoErrorTimeoutSec = 2.0;
        private const int MaxCommandFileBytes = 2 * 1024 * 1024;
        private const int MaxMalformedCommandRetries = 15;

        /// <summary>
        /// Maximum consecutive policy/command compile failures before a seat in multi-seat mode is forfeited.
        /// </summary>
        public const int MaxConsecutivePolicyCompileErrors = 15;

        /// <summary>
        /// Maximum number of window events recorded per seat per step before truncating.
        /// </summary>
        public const int MaxWindowEventsPerStep = 256;

        private double _windowDurationSimSec;
        private double _windowSimElapsedSec;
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
            public IHamrAlertSeat? AlertSeat => _legacy as IHamrAlertSeat;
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
            public readonly IHamrAlertSeat? AlertSeat;
            public readonly string SeatId;
            public readonly string SeatDir;
            public readonly HamrWindowAccumulator WindowAccumulator;
            public readonly bool IsPrivileged;

            public HamrSeatStatus Status = HamrSeatStatus.Active;
            public bool NeedsTerminalSnapshot;
            public int NextStepIndex = 1;
            public int CmdReadErrorCount;
            public int ConsecutivePolicyCompileErrors;
            public long CmdIoErrorStartTicks;

            public HamrStepCommand? PendingCommand;
            public string? PendingLoadError;
            public string? PendingTimeoutMessage;
            public bool SubmittedThisStep;
            public bool RequestedQuitThisStep;
            public bool TriggeredThisTick;

            public double WindowTargetDurationS;
            public double WindowSimElapsedSec;
            public double RemainingDurationS => Math.Max(0.0, WindowTargetDurationS - WindowSimElapsedSec);
            public bool HoldAcrossPeerWindows;
            public bool IsHoldingCadence;
            public bool HasActiveWindow;
            public bool WakeAtWindowEnd;
            public string? WindowBookmark;
            public int WindowRenderFrames;
            public long WindowWallTicks;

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
            public string? AlertTriggered;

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
            public bool WindowEventsTruncated;
            public readonly List<string> DrainEventsScratch = new List<string>(16);

            public readonly List<HamrCameraRigDto> WindowExtraCameras = new List<HamrCameraRigDto>();
            public readonly List<ExtraCameraRuntime> WindowExtraCameraStates = new List<ExtraCameraRuntime>();
            public List<HamrCameraClipDto>? WindowExtraCameraClips;
            public List<HamrCameraClipDto>? WindowReshootOutputs;

            public SeatRuntime(IHamrSeat hostSeat, string seatDir, HamrWindowAccumulator windowAccumulator, bool isPrivileged)
            {
                HostSeat = hostSeat;
                AlertSeat = hostSeat is SingleSeatHostAdapter singleAdapter
                    ? singleAdapter.AlertSeat
                    : hostSeat as IHamrAlertSeat;
                SeatId = hostSeat.SeatId;
                SeatDir = seatDir;
                WindowAccumulator = windowAccumulator;
                IsPrivileged = isPrivileged;
            }

            public void ClearBarrierSubmissionState()
            {
                PendingCommand = null;
                PendingLoadError = null;
                PendingTimeoutMessage = null;
                SubmittedThisStep = false;
                RequestedQuitThisStep = false;
                TriggeredThisTick = false;
                WakeAtWindowEnd = false;
            }

            public void ClearCompletedWindowState(bool cleanupFrameDir = false)
            {
                if (cleanupFrameDir)
                {
                    if (!string.IsNullOrEmpty(WindowFramesDir) && Directory.Exists(WindowFramesDir))
                    {
                        TryDeleteDirectory(WindowFramesDir);
                    }
                    for (int i = 0; i < WindowExtraCameraStates.Count; i++)
                    {
                        string extraDir = WindowExtraCameraStates[i].FramesDir;
                        if (!string.IsNullOrEmpty(extraDir) && Directory.Exists(extraDir))
                        {
                            TryDeleteDirectory(extraDir);
                        }
                    }
                }
                WindowTargetDurationS = 0.0;
                WindowSimElapsedSec = 0.0;
                HoldAcrossPeerWindows = false;
                IsHoldingCadence = false;
                HasActiveWindow = false;
                WindowBookmark = null;
                WindowRenderFrames = 0;
                WindowWallTicks = 0L;
                WindowNextCaptureSimSec = 0.0;
                WindowFramesDir = string.Empty;
                WindowFrameIndex = 0;
                WindowExtraCameras.Clear();
                WindowExtraCameraStates.Clear();
                WindowExtraCameraClips = null;
                WindowReshootOutputs = null;
                ActiveBreakRules.Clear();
                Array.Clear(PrevBreakTruth, 0, PrevBreakTruth.Length);
                Array.Clear(PendingBreakEdge, 0, PendingBreakEdge.Length);
                BreakRuleTriggered = null;
                InterruptBranch = null;
                AlertTriggered = null;
                WindowCollisions.Clear();
                ClearWindowEvents();
                WindowAccumulator.Reset();
            }

            public void ClearWindowEvents()
            {
                WindowEvents.Clear();
                WindowEventsTruncated = false;
            }

            public void AddWindowEvent(string? message)
            {
                if (string.IsNullOrEmpty(message) || WindowEventsTruncated)
                {
                    return;
                }
                if (WindowEvents.Count < MaxWindowEventsPerStep)
                {
                    WindowEvents.Add(message!);
                    return;
                }
                WindowEvents[MaxWindowEventsPerStep - 1] = "... (truncated)";
                WindowEventsTruncated = true;
            }

            public void DrainHostEvents()
            {
                DrainEventsScratch.Clear();
                HostSeat.DrainEvents(DrainEventsScratch);
                for (int i = 0; i < DrainEventsScratch.Count; i++)
                {
                    AddWindowEvent(DrainEventsScratch[i]);
                }
                DrainEventsScratch.Clear();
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
                AlertTriggered = null;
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
            return GetSeatRuntime(seatId).SeatDir;
        }

        /// <summary>
        /// Returns the 1-based index of the next expected <c>cmd_NNNN.json</c> / <c>state_NNNN.json</c>
        /// file for <paramref name="seatId"/>.
        /// </summary>
        public int GetSeatNextStepIndex(string seatId)
        {
            return GetSeatRuntime(seatId).NextStepIndex;
        }

        /// <summary>
        /// Returns true when <paramref name="seatId"/> is currently holding across peer windows
        /// via <c>auto_hold</c> or <c>auto_hold_until_s</c>.
        /// </summary>
        public bool IsSeatHolding(string seatId)
        {
            return GetSeatRuntime(seatId).IsHoldingCadence;
        }

        private SeatRuntime GetSeatRuntime(string seatId)
        {
            if (string.IsNullOrEmpty(seatId))
            {
                throw new ArgumentException("Seat ID cannot be empty.", nameof(seatId));
            }
            for (int i = 0; i < _seats.Count; i++)
            {
                if (string.Equals(_seats[i].SeatId, seatId, StringComparison.Ordinal))
                {
                    return _seats[i];
                }
            }
            throw new ArgumentException($"Unknown seat_id '{seatId}'.", nameof(seatId));
        }

        /// <summary>
        /// Validates that <paramref name="seatId"/> matches <c>^[A-Za-z0-9_-]{1,32}$</c>
        /// and is not a Windows reserved device name.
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
            return !IsWindowsReservedDeviceName(seatId);
        }

        private static bool IsWindowsReservedDeviceName(string name)
        {
            if (name.Length == 3)
            {
                return string.Equals(name, "CON", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(name, "PRN", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(name, "AUX", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(name, "NUL", StringComparison.OrdinalIgnoreCase);
            }
            if (name.Length == 4)
            {
                char d = name[3];
                if (d >= '1' && d <= '9')
                {
                    return name.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                           name.StartsWith("LPT", StringComparison.OrdinalIgnoreCase);
                }
            }
            return false;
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
                        $"Seat ID '{seat.SeatId}' is invalid; must match ^[A-Za-z0-9_-]{{1,32}}$ and must not be a Windows reserved device name.",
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
                bool isPrivileged = !_isMultiSeat
                    || (seat is IHamrPrivilegedSeat priv && priv.AllowDirectorOps)
                    || _options.PrivilegedSeatIds.Contains(seat.SeatId);
                _seats.Add(new SeatRuntime(
                    seat,
                    seatDir,
                    new HamrWindowAccumulator(_options.LeftHandedCoordinates),
                    isPrivileged));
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
                            _seats[i].AddWindowEvent($"Idle timeout ({_options.IdleTimeoutSec:F0}s) reached; exiting cleanly.");
                        }
                        Phase = HamrSessionPhase.Done;
                        _host.RequestQuit(0);
                        return;
                    }

                    int awaitingCommandCount = 0;
                    int submittedCount = 0;
                    int holdingCount = 0;
                    bool anyNewlyFailedCommand = false;
                    for (int i = 0; i < _seats.Count; i++)
                    {
                        SeatRuntime seat = _seats[i];
                        if (seat.Status != HamrSeatStatus.Active)
                        {
                            continue;
                        }
                        if (seat.IsHoldingCadence)
                        {
                            holdingCount++;
                            continue;
                        }

                        if (!seat.SubmittedThisStep)
                        {
                            string cmdPath = Path.Combine(seat.SeatDir, $"cmd_{seat.NextStepIndex:D4}.json");
                            if (File.Exists(cmdPath) &&
                                TryLoadCommand(seat, cmdPath, out HamrStepCommand? cmd, out string? loadError, out bool commandLoadFailed))
                            {
                                if (commandLoadFailed)
                                {
                                    seat.Status = HamrSeatStatus.Forfeited;
                                    seat.NeedsTerminalSnapshot = true;
                                    seat.PendingCommand = null;
                                    seat.PendingLoadError = loadError;
                                    seat.SubmittedThisStep = false;
                                    anyNewlyFailedCommand = true;
                                    _host.OnSeatStatusChanged(seat.SeatId, HamrSeatStatus.Forfeited);
                                    continue;
                                }
                                seat.PendingCommand = cmd;
                                seat.PendingLoadError = loadError;
                                seat.SubmittedThisStep = true;
                            }
                        }

                        awaitingCommandCount++;
                        if (seat.SubmittedThisStep)
                        {
                            submittedCount++;
                        }
                    }

                    if (awaitingCommandCount == 0 && holdingCount == 0)
                    {
                        if (anyNewlyFailedCommand)
                        {
                            _sessionQuitAfterWindow = true;
                            FinalizePendingTerminalSnapshots();
                            _nextStepIndex++;
                        }
                        Phase = HamrSessionPhase.Done;
                        _host.RequestQuit(0);
                        return;
                    }

                    if (anyNewlyFailedCommand)
                    {
                        FinalizePendingTerminalSnapshots();
                    }

                    if (submittedCount == awaitingCommandCount)
                    {
                        BeginSynchronizedCommands();
                        return;
                    }

                    bool shouldTrackBarrierTimeout = submittedCount > 0 ||
                        holdingCount > 0 ||
                        (_isMultiSeat && _options.SeatTimeoutPolicy == HamrSeatTimeoutPolicy.Forfeit);
                    if (shouldTrackBarrierTimeout && _options.SeatCommandTimeoutSec > 0.0)
                    {
                        _barrierWaitElapsedSec += dt;
                        if (_barrierWaitElapsedSec >= _options.SeatCommandTimeoutSec)
                        {
                            int remainingActive = 0;
                            bool anyNewlyForfeited = false;
                            for (int i = 0; i < _seats.Count; i++)
                            {
                                SeatRuntime seat = _seats[i];
                                if (seat.Status != HamrSeatStatus.Active)
                                {
                                    continue;
                                }

                                if (seat.IsHoldingCadence || seat.SubmittedThisStep)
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
                                        $"Seat '{seat.SeatId}' command timeout ({_options.SeatCommandTimeoutSec:F1}s); holding for step {seat.NextStepIndex}.";
                                }
                                else
                                {
                                    seat.Status = HamrSeatStatus.Forfeited;
                                    seat.NeedsTerminalSnapshot = true;
                                    seat.PendingCommand = null;
                                    seat.PendingLoadError = null;
                                    seat.PendingTimeoutMessage =
                                        $"Seat '{seat.SeatId}' command timeout ({_options.SeatCommandTimeoutSec:F1}s); forfeited.";
                                    anyNewlyForfeited = true;
                                    _host.OnSeatStatusChanged(seat.SeatId, HamrSeatStatus.Forfeited);
                                }
                            }

                            if (remainingActive == 0)
                            {
                                if (anyNewlyForfeited)
                                {
                                    _sessionQuitAfterWindow = true;
                                    FinalizePendingTerminalSnapshots();
                                    _nextStepIndex++;
                                }
                                Phase = HamrSessionPhase.Done;
                                _host.RequestQuit(0);
                                return;
                            }

                            if (anyNewlyForfeited)
                            {
                                FinalizePendingTerminalSnapshots();
                            }

                            BeginSynchronizedCommands();
                        }
                    }
                    break;
                }

                case HamrSessionPhase.RunningWindow:
                {
                    for (int i = 0; i < _seats.Count; i++)
                    {
                        SeatRuntime seat = _seats[i];
                        if (seat.Status == HamrSeatStatus.Forfeited || seat.Status == HamrSeatStatus.Quit)
                        {
                            continue;
                        }
                        seat.WindowRenderFrames++;
                        if (seat.ActiveCaptureMode == HamrCaptureMode.VideoAndFrame &&
                            seat.WindowSimElapsedSec >= seat.WindowNextCaptureSimSec)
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
                            double interval = seat.WindowCaptureIntervalSec;
                            if (interval > 0.0 && double.IsFinite(interval))
                            {
                                double steps = Math.Floor((seat.WindowSimElapsedSec - seat.WindowNextCaptureSimSec) / interval) + 1.0;
                                double next = seat.WindowNextCaptureSimSec + steps * interval;
                                seat.WindowNextCaptureSimSec = (!double.IsFinite(next) || next <= seat.WindowNextCaptureSimSec || next <= seat.WindowSimElapsedSec)
                                    ? double.PositiveInfinity
                                    : next;
                            }
                            else
                            {
                                seat.WindowNextCaptureSimSec = double.PositiveInfinity;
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
                if (seat.Status == HamrSeatStatus.Forfeited || seat.Status == HamrSeatStatus.Quit)
                {
                    TacticalIntent holdIntent = TacticalIntent.Hold();
                    seat.ActiveIntentKind = holdIntent.Kind;
                    seat.HostSeat.Actor.Execute(in holdIntent);
                    continue;
                }
                EinheriObservation preObs = seat.HostSeat.Actor.Observe();
                RefreshObservationMetadata(seat, in preObs);

                TacticalIntent intent;
                if (seat.Status != HamrSeatStatus.Active || !seat.HasActiveWindow)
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
                                (float)seat.WindowSimElapsedSec,
                                (float)seat.RemainingDurationS);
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
            for (int i = 0; i < _seats.Count; i++)
            {
                if (_seats[i].HasActiveWindow)
                {
                    _seats[i].WindowSimElapsedSec += dt;
                }
            }

            // Pass 3: Drain collisions/events, observe postObs, record telemetry, and evaluate interrupts/break rules/alerts symmetrically.
            bool anyEarlyTrigger = false;

            for (int i = 0; i < _seats.Count; i++)
            {
                SeatRuntime seat = _seats[i];
                seat.TriggeredThisTick = false;

                if (seat.Status == HamrSeatStatus.Forfeited || seat.Status == HamrSeatStatus.Quit)
                {
                    continue;
                }

                seat.HostSeat.DrainCollisions(seat.WindowCollisions);
                seat.DrainHostEvents();

                EinheriObservation postObs = seat.HostSeat.Actor.Observe();
                RefreshObservationMetadata(seat, in postObs);
                if (_isMultiSeat && postObs.LastFeedback.Status != EinheriIntentStatus.None)
                {
                    seat.LastFeedback = postObs.LastFeedback;
                }

                int activeLeafIdx = seat.Status == HamrSeatStatus.Active &&
                                    seat.HasActiveWindow &&
                                    seat.ActiveMode == HamrMode.Policy &&
                                    seat.ActivePolicyBrain != null
                    ? seat.ActivePolicyBrain.ActiveLeafIndex
                    : -1;
                seat.WindowAccumulator.RecordTick(in postObs, dt, activeLeafIdx, seat.HostSeat.RichTelemetry);

                if (seat.Status == HamrSeatStatus.Active &&
                    seat.HasActiveWindow &&
                    seat.ActiveMode == HamrMode.Policy &&
                    seat.ActivePolicyBrain != null &&
                    seat.ActivePolicyBrain.ConsumePendingInterrupt(out string? interruptBranch))
                {
                    seat.WindowEndReason = HamrWindowEndReason.BranchInterrupt;
                    seat.InterruptBranch = interruptBranch;
                    seat.BreakRuleTriggered = null;
                    seat.AlertTriggered = null;
                    seat.TriggeredThisTick = true;
                    anyEarlyTrigger = true;
                }

                if (!seat.TriggeredThisTick &&
                    seat.Status == HamrSeatStatus.Active &&
                    seat.ActiveBreakRules.Count > 0)
                {
                    PolicySenseCache postSense = PolicySenseCache.Build(in postObs);
                    var breakCtx = new PolicyEvalContext(
                        in postObs,
                        in postSense,
                        PolicyContactSlot.Missing,
                        ReadOnlySpan<float>.Empty,
                        seat.ActivePolicyBrain?.ActiveBranchMask ?? 0UL,
                        (float)seat.WindowSimElapsedSec,
                        (float)seat.RemainingDurationS);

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
                        if (seat.WindowSimElapsedSec + DurationEpsilon >= rule.MinElapsedS && triggered)
                        {
                            seat.PendingBreakEdge[r] = false;
                            seat.WindowEndReason = HamrWindowEndReason.BreakWhen;
                            seat.BreakRuleTriggered = rule.Name;
                            seat.InterruptBranch = null;
                            seat.AlertTriggered = null;
                            seat.TriggeredThisTick = true;
                            anyEarlyTrigger = true;
                            break;
                        }
                    }
                }

                if (seat.Status == HamrSeatStatus.Active &&
                    seat.AlertSeat != null &&
                    seat.AlertSeat.TryConsumeWakeAlert(out string? alertName))
                {
                    string normalizedAlert = string.IsNullOrWhiteSpace(alertName) ? "host_alert" : alertName!.Trim();
                    if (!seat.TriggeredThisTick)
                    {
                        seat.WindowEndReason = HamrWindowEndReason.HostAlert;
                        seat.AlertTriggered = normalizedAlert;
                        seat.BreakRuleTriggered = null;
                        seat.InterruptBranch = null;
                        seat.TriggeredThisTick = true;
                        anyEarlyTrigger = true;
                    }
                    else
                    {
                        seat.AddWindowEvent($"host_alert:{normalizedAlert}");
                    }
                }
            }

            if (anyEarlyTrigger || _windowSimElapsedSec + DurationEpsilon >= _windowDurationSimSec)
            {
                for (int i = 0; i < _seats.Count; i++)
                {
                    SeatRuntime seat = _seats[i];
                    if (seat.TriggeredThisTick)
                    {
                        seat.WakeAtWindowEnd = true;
                        seat.IsHoldingCadence = false;
                    }
                    else if (seat.Status == HamrSeatStatus.Forfeited || seat.Status == HamrSeatStatus.Quit)
                    {
                        if (seat.NeedsTerminalSnapshot)
                        {
                            seat.WindowEndReason = anyEarlyTrigger
                                ? HamrWindowEndReason.PeerWindowEnded
                                : HamrWindowEndReason.DurationElapsed;
                            seat.BreakRuleTriggered = null;
                            seat.InterruptBranch = null;
                            seat.AlertTriggered = null;
                            seat.WakeAtWindowEnd = true;
                        }
                        else
                        {
                            seat.WakeAtWindowEnd = false;
                        }
                        seat.IsHoldingCadence = false;
                    }
                    else if (seat.Status != HamrSeatStatus.Active)
                    {
                        seat.WindowEndReason = anyEarlyTrigger
                            ? HamrWindowEndReason.PeerWindowEnded
                            : HamrWindowEndReason.DurationElapsed;
                        seat.BreakRuleTriggered = null;
                        seat.InterruptBranch = null;
                        seat.AlertTriggered = null;
                        seat.WakeAtWindowEnd = true;
                        seat.IsHoldingCadence = false;
                    }
                    else if (seat.HasActiveWindow &&
                             seat.WindowSimElapsedSec + DurationEpsilon >= seat.WindowTargetDurationS)
                    {
                        seat.WindowEndReason = HamrWindowEndReason.DurationElapsed;
                        seat.BreakRuleTriggered = null;
                        seat.InterruptBranch = null;
                        seat.AlertTriggered = null;
                        seat.WakeAtWindowEnd = true;
                        seat.IsHoldingCadence = false;
                    }
                    else if (seat.HoldAcrossPeerWindows && !_sessionQuitAfterWindow)
                    {
                        seat.WakeAtWindowEnd = false;
                        seat.IsHoldingCadence = true;
                    }
                    else
                    {
                        seat.WindowEndReason = _isMultiSeat
                            ? HamrWindowEndReason.PeerWindowEnded
                            : HamrWindowEndReason.DurationElapsed;
                        seat.BreakRuleTriggered = null;
                        seat.InterruptBranch = null;
                        seat.AlertTriggered = null;
                        seat.WakeAtWindowEnd = true;
                        seat.IsHoldingCadence = false;
                    }
                }
                PauseForWindowEnd();
            }
        }

        private void PauseForWindowEnd()
        {
            IsSimulationPaused = true;
            _host.SyncPauseState(paused: true);

            long elapsedWallTicks = Math.Max(0L, Stopwatch.GetTimestamp() - _windowWallStartTicks);
            bool anyCapture = false;
            for (int i = 0; i < _seats.Count; i++)
            {
                SeatRuntime seat = _seats[i];
                seat.WindowWallTicks += elapsedWallTicks;
                if (seat.WakeAtWindowEnd && seat.ActiveCaptureMode != HamrCaptureMode.None)
                {
                    anyCapture = true;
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
            if (_options.EnableVideoEncoding && initialMode == HamrCaptureMode.VideoAndFrame)
            {
                _recorder.EnsureProbed();
            }
            bool ffmpegProbed = _recorder.HasProbed;
            bool ffmpegAvailable = ffmpegProbed && _recorder.IsAvailable;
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
                seat.DrainHostEvents();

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
                    FfmpegAvailable = ffmpegAvailable,
                    FfmpegProbed = ffmpegProbed,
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
                seat.ClearWindowEvents();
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
                    FfmpegAvailable = ffmpegAvailable,
                    FfmpegProbed = ffmpegProbed,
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

        private static bool TryLoadCommand(
            SeatRuntime seat,
            string cmdPath,
            out HamrStepCommand? cmd,
            out string? loadError,
            out bool commandLoadFailed)
        {
            loadError = null;
            commandLoadFailed = false;
            try
            {
                FileAttributes attrs = File.GetAttributes(cmdPath);
                if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                {
                    loadError = $"Failed reading '{cmdPath}': command path cannot be a reparse point, symlink, or directory.";
                    cmd = null;
                    commandLoadFailed = true;
                    return true;
                }

                if (!TryOpenRegularCommandStream(cmdPath, out FileStream? fs, out string? nonRegularError))
                {
                    loadError = nonRegularError;
                    cmd = null;
                    commandLoadFailed = true;
                    return true;
                }

                string raw;
                using (fs!)
                {
                    if (fs!.CanSeek && fs.Length > MaxCommandFileBytes)
                    {
                        loadError = $"Failed reading '{cmdPath}': command file exceeds maximum size of {MaxCommandFileBytes} bytes.";
                        cmd = null;
                        commandLoadFailed = true;
                        return true;
                    }

                    int initialCap = fs.CanSeek && fs.Length > 0 && fs.Length <= MaxCommandFileBytes
                        ? (int)fs.Length
                        : 4096;
                    byte[] buffer = new byte[Math.Min(MaxCommandFileBytes + 1, Math.Max(initialCap, 1))];
                    int totalRead = 0;
                    while (true)
                    {
                        if (totalRead >= buffer.Length)
                        {
                            if (buffer.Length > MaxCommandFileBytes)
                            {
                                loadError = $"Failed reading '{cmdPath}': command file exceeds maximum size of {MaxCommandFileBytes} bytes.";
                                cmd = null;
                                commandLoadFailed = true;
                                return true;
                            }
                            int nextSize = Math.Min(MaxCommandFileBytes + 1, buffer.Length * 2);
                            Array.Resize(ref buffer, nextSize);
                        }
                        int n = fs.Read(buffer, totalRead, buffer.Length - totalRead);
                        if (n <= 0)
                        {
                            break;
                        }
                        totalRead += n;
                        if (totalRead > MaxCommandFileBytes)
                        {
                            loadError = $"Failed reading '{cmdPath}': command file exceeds maximum size of {MaxCommandFileBytes} bytes.";
                            cmd = null;
                            commandLoadFailed = true;
                            return true;
                        }
                    }

                    using var ms = new MemoryStream(buffer, 0, totalRead, writable: false);
                    using var sr = new StreamReader(ms, HamrJson.Utf8NoBom, detectEncodingFromByteOrderMarks: true);
                    raw = sr.ReadToEnd();
                }
                cmd = JsonSerializer.Deserialize<HamrStepCommand>(raw, HamrJson.SerializerOptions)
                    ?? new HamrStepCommand();
                seat.CmdReadErrorCount = 0;
                seat.CmdIoErrorStartTicks = 0L;
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                long nowTicks = Stopwatch.GetTimestamp();
                if (seat.CmdIoErrorStartTicks == 0L)
                {
                    seat.CmdIoErrorStartTicks = nowTicks;
                }
                double elapsedSec = (nowTicks - seat.CmdIoErrorStartTicks) / (double)Stopwatch.Frequency;
                if (elapsedSec >= CmdIoErrorTimeoutSec)
                {
                    loadError = $"Failed reading '{cmdPath}': {ex.Message}";
                    cmd = null;
                    commandLoadFailed = true;
                    return true;
                }
                cmd = null;
                return false;
            }
            catch (JsonException ex)
            {
                seat.CmdIoErrorStartTicks = 0L;
                seat.CmdReadErrorCount++;
                if (seat.CmdReadErrorCount >= MaxMalformedCommandRetries)
                {
                    loadError = $"Failed reading '{cmdPath}': {ex.Message}";
                    cmd = null;
                    commandLoadFailed = true;
                    return true;
                }
                cmd = null;
                return false;
            }
        }

        private static bool TryOpenRegularCommandStream(
            string cmdPath,
            out FileStream? stream,
            out string? nonRegularError)
        {
            stream = null;
            nonRegularError = null;

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                string extPath = WindowsExtendedPath(cmdPath);
                IntPtr rawHandle = NativeMethods.CreateFileW(
                    extPath,
                    NativeMethods.GenericRead,
                    NativeMethods.FileShareAll,
                    IntPtr.Zero,
                    NativeMethods.OpenExisting,
                    NativeMethods.FileAttributeNormal | NativeMethods.FileFlagOpenReparsePoint,
                    IntPtr.Zero);
                if (rawHandle == new IntPtr(-1))
                {
                    int err = Marshal.GetLastWin32Error();
                    throw MapWin32OpenError(err, cmdPath);
                }

                var safeHandle = new SafeFileHandle(rawHandle, ownsHandle: true);
                try
                {
                    if (!NativeMethods.GetFileInformationByHandle(safeHandle, out NativeMethods.ByHandleFileInformation info))
                    {
                        nonRegularError = $"Failed reading '{cmdPath}': unable to verify command file handle attributes.";
                        safeHandle.Dispose();
                        return false;
                    }

                    if ((info.FileAttributes & (NativeMethods.FileAttributeReparsePoint | NativeMethods.FileAttributeDirectory)) != 0)
                    {
                        nonRegularError = $"Failed reading '{cmdPath}': command path cannot be a reparse point or directory.";
                        safeHandle.Dispose();
                        return false;
                    }

                    uint fileType = NativeMethods.GetFileType(safeHandle);
                    if (fileType != NativeMethods.FileTypeDisk)
                    {
                        nonRegularError = $"Failed reading '{cmdPath}': command file must be a regular disk file (type 0x{fileType:X}).";
                        safeHandle.Dispose();
                        return false;
                    }

                    stream = new FileStream(safeHandle, FileAccess.Read, bufferSize: 4096, isAsync: false);
                    return true;
                }
                catch
                {
                    safeHandle.Dispose();
                    throw;
                }
            }

            if (!TryGetUnixSafeReadOpenFlags(out int flags))
            {
                nonRegularError = $"Failed reading '{cmdPath}': unsupported Unix platform/architecture for safe command open.";
                return false;
            }

            int fd = NativeMethods.UnixOpen(cmdPath, flags, 0);
            if (fd < 0)
            {
                int errno = Marshal.GetLastWin32Error();
                if (IsUnixNonRegularOrSymlinkOpenErrno(errno))
                {
                    nonRegularError = $"Failed reading '{cmdPath}': command path is not a regular non-symlink file (errno {errno}).";
                    return false;
                }
                if (errno == 13 || errno == 1) // EACCES / EPERM
                {
                    throw new UnauthorizedAccessException($"Access denied opening '{cmdPath}' (errno {errno}).");
                }
                throw new IOException($"Failed opening '{cmdPath}' (errno {errno}).");
            }

            var unixHandle = new SafeFileHandle(new IntPtr(fd), ownsHandle: true);
            try
            {
                if (!TryVerifyUnixRegularFile(fd, out uint stMode))
                {
                    nonRegularError = $"Failed reading '{cmdPath}': command file must be a regular file (st_mode=0x{stMode:X}).";
                    unixHandle.Dispose();
                    return false;
                }

                stream = new FileStream(unixHandle, FileAccess.Read, bufferSize: 4096, isAsync: false);
                return true;
            }
            catch
            {
                unixHandle.Dispose();
                throw;
            }
        }

        private static string WindowsExtendedPath(string path)
        {
            string full = Path.GetFullPath(path);
            if (full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal))
            {
                return full;
            }
            if (full.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return string.Concat(@"\\?\UNC\", full.Substring(2));
            }
            return string.Concat(@"\\?\", full);
        }

        private static Exception MapWin32OpenError(int err, string path)
        {
            string message = new Win32Exception(err).Message;
            switch (err)
            {
                case NativeMethods.ErrorFileNotFound:
                    return new FileNotFoundException(message, path);
                case NativeMethods.ErrorPathNotFound:
                    return new DirectoryNotFoundException(message);
                case NativeMethods.ErrorAccessDenied:
                    return new UnauthorizedAccessException(message);
                default:
                    return new IOException(message, unchecked((int)(0x80070000 | (uint)err)));
            }
        }

        private static bool TryGetUnixSafeReadOpenFlags(out int flags)
        {
            const int oRdOnly = 0;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                const int darwinNoFollow = 0x00000100;
                const int darwinNonBlock = 0x00000004;
                const int darwinCloExec = 0x01000000;
                flags = oRdOnly | darwinNoFollow | darwinNonBlock | darwinCloExec;
                return true;
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                const int linuxNonBlock = 0x00000800; // octal 00004000
                const int linuxCloExec = 0x00080000;  // octal 02000000
                Architecture arch = RuntimeInformation.ProcessArchitecture;
                int linuxNoFollow;
                if (arch == Architecture.Arm64 ||
                    arch == Architecture.Arm ||
                    arch == (Architecture)7 || // Armv6
                    arch == (Architecture)8)   // Ppc64le
                {
                    linuxNoFollow = 0x00008000; // octal 0100000
                }
                else if (arch == Architecture.X64 ||
                         arch == Architecture.X86 ||
                         arch == (Architecture)5 || // S390x
                         arch == (Architecture)6 || // LoongArch64
                         arch == (Architecture)9)   // RiscV64
                {
                    linuxNoFollow = 0x00020000; // octal 0400000
                }
                else
                {
                    flags = 0;
                    return false;
                }

                flags = oRdOnly | linuxNoFollow | linuxNonBlock | linuxCloExec;
                return true;
            }

            flags = 0;
            return false;
        }

        private static bool IsUnixNonRegularOrSymlinkOpenErrno(int errno)
        {
            if (errno == 6 || errno == 20 || errno == 21) // ENXIO, ENOTDIR, EISDIR
            {
                return true;
            }
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                return errno == 40; // ELOOP on Linux
            }
            return errno == 62 || errno == 31; // ELOOP or EMLINK on macOS / BSD
        }

        private static bool TryVerifyUnixRegularFile(int fd, out uint stMode)
        {
            stMode = 0;
            byte[] statBuf = new byte[256];
            Architecture arch = RuntimeInformation.ProcessArchitecture;

            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                if (arch != Architecture.X64 && arch != Architecture.Arm64)
                {
                    return false;
                }
                int rc = arch == Architecture.X64
                    ? NativeMethods.UnixFstatInode64(fd, statBuf)
                    : NativeMethods.UnixFstat(fd, statBuf);
                if (rc != 0)
                {
                    return false;
                }
                stMode = BitConverter.ToUInt16(statBuf, 4);
                return (stMode & NativeMethods.UnixModeTypeMask) == NativeMethods.UnixModeRegularFile;
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                bool isAsmGeneric64 = arch == Architecture.Arm64 ||
                                      arch == (Architecture)6 || // LoongArch64
                                      arch == (Architecture)9;   // RiscV64
                if (arch != Architecture.X64 && !isAsmGeneric64)
                {
                    return false;
                }

                int rc;
                try
                {
                    rc = NativeMethods.UnixFstat(fd, statBuf);
                }
                catch (EntryPointNotFoundException)
                {
                    int statVer = isAsmGeneric64 ? 0 : 1;
                    rc = NativeMethods.UnixFxstat(statVer, fd, statBuf);
                }
                if (rc != 0)
                {
                    return false;
                }

                stMode = arch == Architecture.X64
                    ? BitConverter.ToUInt32(statBuf, 24)
                    : BitConverter.ToUInt32(statBuf, 16);
                return (stMode & NativeMethods.UnixModeTypeMask) == NativeMethods.UnixModeRegularFile;
            }

            return false;
        }

        private void FinalizePendingTerminalSnapshots()
        {
            for (int i = 0; i < _seats.Count; i++)
            {
                SeatRuntime seat = _seats[i];
                if (!seat.NeedsTerminalSnapshot)
                {
                    continue;
                }

                seat.WindowCollisions.Clear();
                seat.ClearWindowEvents();
                if (!string.IsNullOrEmpty(seat.PendingLoadError))
                {
                    seat.AddWindowEvent(seat.PendingLoadError!);
                }
                if (!string.IsNullOrEmpty(seat.PendingTimeoutMessage))
                {
                    seat.AddWindowEvent(seat.PendingTimeoutMessage!);
                }
                seat.WindowEndReason = HamrWindowEndReason.ZeroDuration;
                seat.BreakRuleTriggered = null;
                seat.InterruptBranch = null;
                seat.AlertTriggered = null;

                FinalizeWakingSeat(
                    seat,
                    allowCaptureAndMux: false,
                    includeWindowDigest: false,
                    drainTrailingEvents: false);
            }
        }

        private void BeginSynchronizedCommands()
        {
            int seatCount = _seats.Count;

            for (int i = 0; i < seatCount; i++)
            {
                SeatRuntime seat = _seats[i];
                if (!seat.IsHoldingCadence)
                {
                    seat.WindowCollisions.Clear();
                    seat.ClearWindowEvents();
                    seat.BreakRuleTriggered = null;
                    seat.InterruptBranch = null;
                    seat.AlertTriggered = null;
                }
                if (!string.IsNullOrEmpty(seat.PendingLoadError))
                {
                    seat.AddWindowEvent(seat.PendingLoadError!);
                }
                if (!string.IsNullOrEmpty(seat.PendingTimeoutMessage))
                {
                    seat.AddWindowEvent(seat.PendingTimeoutMessage!);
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
                if (cmd.DurationS.HasValue && cmd.AutoHoldUntilS.HasValue)
                {
                    compileError = "HamrStepCommand cannot specify both 'duration_s' and 'auto_hold_until_s'.";
                }
                else if (cmd.AutoHoldUntilS.HasValue && (!double.IsFinite(cmd.AutoHoldUntilS.Value) || cmd.AutoHoldUntilS.Value < 0.0))
                {
                    compileError = "HamrStepCommand 'auto_hold_until_s' must be finite and non-negative.";
                }
                else if (cmd.Policy != null && cmd.PolicySource != null)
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
                else if (resolvedMode == HamrMode.Brain)
                {
                    string requestedBrain = string.IsNullOrWhiteSpace(cmd.BrainId)
                        ? (seat.ActiveBrainId ?? EinherjarBrains.Goap.WireName)
                        : cmd.BrainId!.Trim();
                    if (!_brains.TryResolveWireName(requestedBrain, out EinherjarBrainDescriptor? desc) || desc == null)
                    {
                        compileError = $"Unknown brain_id '{requestedBrain}'.";
                    }
                }
                else if (resolvedMode == HamrMode.Intent &&
                         cmd.Intent != null &&
                         !string.IsNullOrWhiteSpace(cmd.Intent.AffordanceName))
                {
                    string trimmedAff = cmd.Intent.AffordanceName!.Trim();
                    if (_host.Ontology == null || !_host.Ontology.TryResolveAffordanceWireName(trimmedAff, out _))
                    {
                        compileError = $"Unresolved affordance '{trimmedAff}'.";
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
                    seat.ConsecutivePolicyCompileErrors++;
                }
                else
                {
                    seat.ConsecutivePolicyCompileErrors = 0;
                }
            }

            // Compute quit flags for all participating active and holding seats.
            bool anyRequestedQuit = false;
            int survivingActiveSeats = 0;

            for (int i = 0; i < seatCount; i++)
            {
                SeatRuntime seat = _seats[i];
                if (seat.Status == HamrSeatStatus.Active && seat.SubmittedThisStep && seat.PendingCommand != null)
                {
                    seat.RequestedQuitThisStep = seat.PendingCommand.Quit;
                    if (seat.RequestedQuitThisStep)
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
                    seat.RequestedQuitThisStep = false;
                    if ((seat.Status == HamrSeatStatus.Active && seat.IsHoldingCadence) ||
                        seat.Status == HamrSeatStatus.TimedOutHold)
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
                if (_sessionQuitAfterWindow)
                {
                    bool needFlush = false;
                    for (int i = 0; i < seatCount; i++)
                    {
                        SeatRuntime s = _seats[i];
                        if (s.IsHoldingCadence &&
                            s.WindowAccumulator.Ticks > 0 &&
                            s.ActiveCaptureMode != HamrCaptureMode.None)
                        {
                            needFlush = true;
                            break;
                        }
                    }
                    if (needFlush)
                    {
                        _host.FlushRender();
                    }

                    // Session is terminating: flush and finalize all participating seats.
                    for (int i = 0; i < seatCount; i++)
                    {
                        SeatRuntime seat = _seats[i];
                        if ((seat.Status == HamrSeatStatus.Forfeited || seat.Status == HamrSeatStatus.Quit) &&
                            !seat.NeedsTerminalSnapshot)
                        {
                            seat.ClearBarrierSubmissionState();
                            continue;
                        }
                        if (seat.IsHoldingCadence)
                        {
                            bool hadTicks = seat.WindowAccumulator.Ticks > 0;
                            seat.WindowEndReason = HamrWindowEndReason.PeerWindowEnded;
                            seat.BreakRuleTriggered = null;
                            seat.InterruptBranch = null;
                            seat.AlertTriggered = null;
                            FinalizeWakingSeat(
                                seat,
                                allowCaptureAndMux: hadTicks,
                                includeWindowDigest: hadTicks,
                                drainTrailingEvents: hadTicks,
                                compileErrorOverride: null,
                                suppressPolicyTelemetry: false);
                            continue;
                        }

                        string? err = compileErrors[i];
                        if (err != null)
                        {
                            seat.AddWindowEvent($"Policy compile error: {err}");
                            seat.WindowEndReason = HamrWindowEndReason.PolicyCompileError;
                        }
                        else
                        {
                            seat.WindowEndReason = HamrWindowEndReason.PeerWindowEnded;
                        }
                        seat.BreakRuleTriggered = null;
                        seat.InterruptBranch = null;
                        seat.AlertTriggered = null;

                        FinalizeWakingSeat(
                            seat,
                            allowCaptureAndMux: false,
                            includeWindowDigest: false,
                            drainTrailingEvents: false,
                            compileErrorOverride: err,
                            suppressPolicyTelemetry: err == null);
                    }

                    _nextStepIndex++;
                    Phase = HamrSessionPhase.Done;
                    _host.RequestQuit(0);
                    return;
                }

                // Non-terminating compile error: in multi-seat mode, reject ONLY the offending seat(s)
                // without consuming healthy peer seats' step indices or clearing their staged barrier commands.
                // Also forfeit any multi-seat offender that hits MaxConsecutivePolicyCompileErrors so it
                // cannot starve peers, bypass timeouts, or flood disk with state_NNNN.json snapshots.
                bool anyRemainingSeat = false;
                for (int i = 0; i < seatCount; i++)
                {
                    SeatRuntime seat = _seats[i];
                    if (compileErrors[i] != null &&
                        _isMultiSeat &&
                        seat.Status == HamrSeatStatus.Active &&
                        seat.ConsecutivePolicyCompileErrors >= MaxConsecutivePolicyCompileErrors)
                    {
                        seat.Status = HamrSeatStatus.Forfeited;
                        seat.NeedsTerminalSnapshot = true;
                        _host.OnSeatStatusChanged(seat.SeatId, HamrSeatStatus.Forfeited);
                    }
                    if (seat.Status == HamrSeatStatus.Active || seat.Status == HamrSeatStatus.TimedOutHold)
                    {
                        anyRemainingSeat = true;
                    }
                }

                if (!anyRemainingSeat)
                {
                    _sessionQuitAfterWindow = true;
                }

                for (int i = 0; i < seatCount; i++)
                {
                    SeatRuntime seat = _seats[i];
                    if (seat.Status == HamrSeatStatus.TimedOutHold)
                    {
                        // The window was rejected transactionally before running; restore TimedOutHold to Active
                        // so the seat is not stranded in idle polling.
                        seat.Status = HamrSeatStatus.Active;
                        seat.ClearWindowEvents();
                        seat.ClearBarrierSubmissionState();
                        continue;
                    }
                    if (seat.IsHoldingCadence)
                    {
                        seat.ClearBarrierSubmissionState();
                        continue;
                    }

                    string? err = compileErrors[i];
                    if (err != null)
                    {
                        seat.AddWindowEvent($"Policy compile error: {err}");
                        if (seat.Status == HamrSeatStatus.Forfeited)
                        {
                            seat.AddWindowEvent(
                                $"Seat '{seat.SeatId}' exceeded {MaxConsecutivePolicyCompileErrors} consecutive policy compile errors; forfeited.");
                        }
                        seat.WindowEndReason = HamrWindowEndReason.PolicyCompileError;
                        seat.BreakRuleTriggered = null;
                        seat.InterruptBranch = null;
                        seat.AlertTriggered = null;

                        FinalizeWakingSeat(
                            seat,
                            allowCaptureAndMux: false,
                            includeWindowDigest: false,
                            drainTrailingEvents: false,
                            compileErrorOverride: err,
                            suppressPolicyTelemetry: false);
                    }
                    else if (!_isMultiSeat)
                    {
                        seat.WindowEndReason = HamrWindowEndReason.PeerWindowEnded;
                        seat.BreakRuleTriggered = null;
                        seat.InterruptBranch = null;
                        seat.AlertTriggered = null;

                        FinalizeWakingSeat(
                            seat,
                            allowCaptureAndMux: false,
                            includeWindowDigest: false,
                            drainTrailingEvents: false,
                            compileErrorOverride: null,
                            suppressPolicyTelemetry: true);
                    }
                    // Healthy multi-seat peers keep SubmittedThisStep, PendingCommand, and NextStepIndex intact!
                }

                if (!anyRemainingSeat)
                {
                    _nextStepIndex++;
                    Phase = HamrSessionPhase.Done;
                    _host.RequestQuit(0);
                    return;
                }

                if (!_isMultiSeat)
                {
                    _nextStepIndex++;
                }
                return;
            }

            // Reset timeout accumulators strictly AFTER all submitted commands compile cleanly.
            _idleElapsedSec = 0.0;
            _barrierWaitElapsedSec = 0.0;

            var wasHoldingBeforeReset = new bool[seatCount];
            for (int i = 0; i < seatCount; i++)
            {
                wasHoldingBeforeReset[i] = _seats[i].IsHoldingCadence;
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
                bool hasScenarioPath = !string.IsNullOrWhiteSpace(cmd.ScenarioPath);
                bool hasScenarioInline = cmd.Scenario.HasValue &&
                                         cmd.Scenario.Value.ValueKind != JsonValueKind.Null &&
                                         cmd.Scenario.Value.ValueKind != JsonValueKind.Undefined;
                if (hasScenarioPath || hasScenarioInline)
                {
                    string? safeScenarioPath = null;
                    string? pathErr = null;
                    if (!seat.IsPrivileged)
                    {
                        seat.AddWindowEvent($"Unauthorized: seat '{seat.SeatId}' lacks director privilege for 'scenario'.");
                    }
                    else if (_directorHost == null)
                    {
                        seat.AddWindowEvent("Unsupported: host does not implement IHamrDirectorHost for 'scenario'.");
                    }
                    else if (hasScenarioPath &&
                             !TryValidateScenarioPath(cmd.ScenarioPath, _options.ScenarioBaseDir, out safeScenarioPath, out pathErr))
                    {
                        seat.AddWindowEvent($"Invalid scenario_path: {pathErr}");
                    }
                    else
                    {
                        string? resolvedPath = hasScenarioPath ? safeScenarioPath : null;
                        HamrDirectorResult res = _directorHost.ApplyScenario(resolvedPath, cmd.Scenario);
                        if (!res.Succeeded)
                        {
                            seat.AddWindowEvent($"ApplyScenario failed: {res.Error ?? "unknown error"}");
                        }
                        else
                        {
                            resetExecutionState = true;
                        }
                    }
                }

                if (cmd.Rewind != null)
                {
                    if (!seat.IsPrivileged)
                    {
                        seat.AddWindowEvent($"Unauthorized: seat '{seat.SeatId}' lacks director privilege for 'rewind'.");
                    }
                    else if (_rewindHost == null)
                    {
                        seat.AddWindowEvent("Unsupported: host does not implement IHamrRewindHost for 'rewind'.");
                    }
                    else
                    {
                        HamrRewindResult res = _rewindHost.Rewind(cmd.Rewind);
                        if (!res.Succeeded)
                        {
                            seat.AddWindowEvent($"Rewind failed: {res.Error ?? "unknown error"}");
                        }
                        else
                        {
                            resetExecutionState = true;
                        }
                    }
                }

                if (cmd.Cues != null && cmd.Cues.Count > 0)
                {
                    if (!seat.IsPrivileged)
                    {
                        seat.AddWindowEvent($"Unauthorized: seat '{seat.SeatId}' lacks director privilege for 'cues'.");
                    }
                    else if (_directorHost == null)
                    {
                        seat.AddWindowEvent("Unsupported: host does not implement IHamrDirectorHost for 'cues'.");
                    }
                    else
                    {
                        HamrDirectorResult res = _directorHost.ScheduleCues(cmd.Cues);
                        if (!res.Succeeded)
                        {
                            seat.AddWindowEvent($"ScheduleCues failed: {res.Error ?? "unknown error"}");
                        }
                    }
                }
            }

            if (resetExecutionState)
            {
                for (int s = 0; s < seatCount; s++)
                {
                    _seats[s].ResetActiveExecutionState();
                    _seats[s].ClearCompletedWindowState(cleanupFrameDir: !_options.KeepFramePngs);
                    _seats[s].ActiveCaptureMode = HamrCaptureMode.None;
                    HamrStepCommand? seatCmd = _seats[s].PendingCommand;
                    if (seatCmd != null && !HasExplicitModeOrPayload(seatCmd))
                    {
                        resolvedModes[s] = HamrMode.Intent;
                    }
                }
            }

            // Apply per-seat DevOps in deterministic registration order (propagating Reset to all seats only when privileged).
            for (int i = 0; i < seatCount; i++)
            {
                SeatRuntime seat = _seats[i];
                if (seat.Status != HamrSeatStatus.Active || seat.PendingCommand?.DevOps == null)
                {
                    continue;
                }
                List<HamrDevOp> devOps = seat.PendingCommand.DevOps;
                if (!seat.IsPrivileged)
                {
                    bool anyNonNull = false;
                    bool sawReset = false;
                    bool sawTeleport = false;
                    bool sawSwap = false;
                    bool sawCustom = false;
                    for (int d = 0; d < devOps.Count; d++)
                    {
                        HamrDevOp op = devOps[d];
                        if (op == null)
                        {
                            continue;
                        }
                        anyNonNull = true;
                        if (op.Reset)
                        {
                            sawReset = true;
                        }
                        else if (op.Teleport != null)
                        {
                            sawTeleport = true;
                        }
                        else if (!string.IsNullOrWhiteSpace(op.SwapArchetype))
                        {
                            sawSwap = true;
                        }
                        else if (!string.IsNullOrWhiteSpace(op.CustomOp))
                        {
                            sawCustom = true;
                        }
                        if (sawReset && sawTeleport && sawSwap && sawCustom)
                        {
                            break;
                        }
                    }
                    if (anyNonNull)
                    {
                        if (sawReset || sawTeleport || sawSwap || sawCustom)
                        {
                            var kinds = new List<string>(4);
                            if (sawReset) kinds.Add("reset");
                            if (sawTeleport) kinds.Add("teleport");
                            if (sawSwap) kinds.Add("swap_archetype");
                            if (sawCustom) kinds.Add("custom_op");
                            seat.AddWindowEvent(
                                $"Unauthorized: seat '{seat.SeatId}' lacks director privilege for dev_ops ({string.Join(", ", kinds)}).");
                        }
                        else
                        {
                            seat.AddWindowEvent(
                                $"Unauthorized: seat '{seat.SeatId}' lacks director privilege for dev_ops.");
                        }
                    }
                    continue;
                }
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
                            if (_seats[s].IsHoldingCadence)
                            {
                                _seats[s].ClearCompletedWindowState(cleanupFrameDir: !_options.KeepFramePngs);
                                _seats[s].ActiveCaptureMode = HamrCaptureMode.None;
                            }
                        }
                    }
                }
            }

            // Resolve capture modes and probe ffmpeg lazily AFTER Scenario/Rewind and DevOps so reset holding seats
            // are cleanly wiped before capture flags are computed.
            bool anyCapture = false;
            bool anyVideo = false;
            for (int i = 0; i < seatCount; i++)
            {
                SeatRuntime seat = _seats[i];
                if (seat.IsHoldingCadence)
                {
                    // Preserve ActiveCaptureMode from the start of the holding window.
                }
                else if (seat.Status == HamrSeatStatus.Active && seat.SubmittedThisStep && seat.PendingCommand != null)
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

            // Apply per-seat SetCamera, CameraRig, Reshoot, and ExtraCameras in deterministic registration order.
            for (int i = 0; i < seatCount; i++)
            {
                SeatRuntime seat = _seats[i];
                HamrStepCommand? cmd = seat.Status == HamrSeatStatus.Active ? seat.PendingCommand : null;
                if (cmd != null &&
                    (cmd.LookYawDeg.HasValue || cmd.LookPitchDeg.HasValue || !string.IsNullOrWhiteSpace(cmd.CameraMode)))
                {
                    float? safeYaw = null;
                    if (cmd.LookYawDeg.HasValue)
                    {
                        if (float.IsFinite(cmd.LookYawDeg.Value))
                        {
                            safeYaw = cmd.LookYawDeg.Value;
                        }
                        else
                        {
                            seat.AddWindowEvent("Ignored non-finite look_yaw_deg.");
                        }
                    }

                    float? safePitch = null;
                    if (cmd.LookPitchDeg.HasValue)
                    {
                        if (float.IsFinite(cmd.LookPitchDeg.Value))
                        {
                            safePitch = cmd.LookPitchDeg.Value;
                        }
                        else
                        {
                            seat.AddWindowEvent("Ignored non-finite look_pitch_deg.");
                        }
                    }

                    if (safeYaw.HasValue || safePitch.HasValue || !string.IsNullOrWhiteSpace(cmd.CameraMode))
                    {
                        seat.HostSeat.SetCamera(safeYaw, safePitch, cmd.CameraMode);
                    }
                }

                if (cmd?.CameraRig != null)
                {
                    if (!seat.IsPrivileged)
                    {
                        seat.AddWindowEvent($"Unauthorized: seat '{seat.SeatId}' lacks director privilege for 'camera_rig'.");
                    }
                    else if (_cameraHost == null)
                    {
                        seat.AddWindowEvent("Unsupported: host does not implement IHamrCameraHost for 'camera_rig'.");
                    }
                    else
                    {
                        _cameraHost.SetCameraRig(cmd.CameraRig);
                    }
                }

                if (cmd?.Reshoot != null)
                {
                    if (!seat.IsPrivileged)
                    {
                        seat.AddWindowEvent($"Unauthorized: seat '{seat.SeatId}' lacks director privilege for 'reshoot'.");
                    }
                    else if (_cameraHost == null)
                    {
                        seat.AddWindowEvent("Unsupported: host does not implement IHamrCameraHost for 'reshoot'.");
                    }
                    else
                    {
                        string reshootDir = Path.Combine(seat.SeatDir, "reshoots");
                        HamrReshootResult res = _cameraHost.Reshoot(cmd.Reshoot, reshootDir);
                        if (!res.Succeeded)
                        {
                            seat.AddWindowEvent($"Reshoot failed: {res.Error ?? "unknown error"}");
                        }
                        if (res.Outputs != null && res.Outputs.Count > 0)
                        {
                            seat.WindowReshootOutputs = new List<HamrCameraClipDto>(res.Outputs);
                        }
                    }
                }

                if (!seat.IsHoldingCadence)
                {
                    seat.WindowExtraCameras.Clear();
                    seat.WindowExtraCameraStates.Clear();
                    seat.WindowExtraCameraClips = null;
                    if (cmd?.ExtraCameras != null && cmd.ExtraCameras.Count > 0)
                    {
                        if (!seat.IsPrivileged)
                        {
                            seat.AddWindowEvent($"Unauthorized: seat '{seat.SeatId}' lacks director privilege for 'extra_cameras'.");
                        }
                        else if (_cameraHost == null)
                        {
                            seat.AddWindowEvent("Unsupported: host does not implement IHamrCameraHost for 'extra_cameras'.");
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
                                string framesDir = Path.Combine(camDir, $"frames_{seat.NextStepIndex:D4}");
                                seat.WindowExtraCameras.Add(rig);
                                seat.WindowExtraCameraStates.Add(new ExtraCameraRuntime(camName, camDir, framesDir));
                            }
                        }
                    }
                }
            }

            if (anyCapture)
            {
                _host.FlushRender();
            }

            // Observe preObs, resolve target durations & minDurationS, configure modes/payloads, and sample on_edge baselines per seat.
            double minDurationS = double.PositiveInfinity;
            for (int i = 0; i < seatCount; i++)
            {
                SeatRuntime seat = _seats[i];
                if (seat.Status == HamrSeatStatus.Forfeited || seat.Status == HamrSeatStatus.Quit)
                {
                    continue;
                }
                EinheriObservation preObs = seat.HostSeat.Actor.Observe();
                RefreshObservationMetadata(seat, in preObs);

                if (seat.IsHoldingCadence)
                {
                    double rem = seat.RemainingDurationS;
                    if (rem < minDurationS)
                    {
                        minDurationS = rem;
                    }
                    continue;
                }

                if (seat.Status == HamrSeatStatus.Active && seat.SubmittedThisStep && seat.PendingCommand != null)
                {
                    HamrStepCommand cmd = seat.PendingCommand;
                    double reqDur;
                    if (cmd.AutoHoldUntilS.HasValue)
                    {
                        double rawDelta = cmd.AutoHoldUntilS.Value - seat.LatestSimTimeS;
                        reqDur = rawDelta <= DurationEpsilon ? 0.0 : rawDelta;
                    }
                    else
                    {
                        reqDur = cmd.DurationS.HasValue && double.IsFinite(cmd.DurationS.Value)
                            ? Math.Max(0.0, cmd.DurationS.Value)
                            : (cmd.Quit ? 0.0 : 1.0);
                    }

                    if (_options.MaxWindowDurationSec > 0.0 && double.IsFinite(_options.MaxWindowDurationSec))
                    {
                        reqDur = Math.Min(reqDur, _options.MaxWindowDurationSec);
                    }

                    seat.WindowTargetDurationS = reqDur;
                    seat.WindowSimElapsedSec = 0.0;
                    seat.HoldAcrossPeerWindows = cmd.AutoHold || cmd.AutoHoldUntilS.HasValue;
                    seat.HasActiveWindow = true;
                    seat.WindowBookmark = !string.IsNullOrWhiteSpace(cmd.Bookmark) ? cmd.Bookmark!.Trim() : null;
                    seat.WindowRenderFrames = 0;
                    seat.WindowWallTicks = 0L;
                    seat.AlertTriggered = null;

                    double defaultFps = double.IsFinite(_options.DefaultCaptureFps) ? _options.DefaultCaptureFps : 10.0;
                    double requestedFps = cmd.CaptureFps.HasValue && double.IsFinite(cmd.CaptureFps.Value)
                        ? cmd.CaptureFps.Value
                        : defaultFps;
                    seat.WindowCaptureFps = Math.Clamp(requestedFps, 1.0, 120.0);
                    seat.WindowCaptureIntervalSec = 1.0 / seat.WindowCaptureFps;
                    seat.WindowNextCaptureSimSec = 0.0;
                    seat.WindowFramesDir = Path.Combine(seat.SeatDir, $"frames_{seat.NextStepIndex:D4}");
                    seat.WindowFrameIndex = 0;

                    if (reqDur < minDurationS)
                    {
                        minDurationS = reqDur;
                    }

                    ConfigureModeAndPayload(
                        seat,
                        cmd,
                        resolvedModes[i],
                        newlyCompiledPolicies[i],
                        preObs.Self.PreferredRange);
                    seat.ActivePolicyBrain?.BeginWindowTelemetry();
                }
                else
                {
                    seat.WindowTargetDurationS = 0.0;
                    seat.WindowSimElapsedSec = 0.0;
                    seat.HoldAcrossPeerWindows = false;
                    seat.HasActiveWindow = false;
                    seat.WindowBookmark = null;
                    seat.WindowRenderFrames = 0;
                    seat.WindowWallTicks = 0L;
                    seat.AlertTriggered = null;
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
                        windowRemainingSec: (float)seat.WindowTargetDurationS);
                    for (int r = 0; r < seat.ActiveBreakRules.Count; r++)
                    {
                        CompiledBreakRule rule = seat.ActiveBreakRules[r];
                        seat.PrevBreakTruth[r] = rule.OnEdge && PolicyExpressionVm.EvaluateBool(in rule.Expr, in preBreakCtx);
                    }
                }
            }

            double windowDurationS = double.IsFinite(minDurationS) ? minDurationS : 0.0;

            if (windowDurationS <= 0.0)
            {
                for (int i = 0; i < seatCount; i++)
                {
                    SeatRuntime seat = _seats[i];
                    if ((seat.Status == HamrSeatStatus.Forfeited || seat.Status == HamrSeatStatus.Quit) &&
                        !seat.NeedsTerminalSnapshot)
                    {
                        seat.ClearBarrierSubmissionState();
                        continue;
                    }
                    if (seat.Status == HamrSeatStatus.Active &&
                        seat.HoldAcrossPeerWindows &&
                        seat.RemainingDurationS > DurationEpsilon &&
                        !_sessionQuitAfterWindow)
                    {
                        seat.IsHoldingCadence = true;
                        seat.ClearBarrierSubmissionState();
                        continue;
                    }

                    if (seat.WindowAccumulator.Ticks > 0)
                    {
                        seat.WindowEndReason = seat.HasActiveWindow && seat.RemainingDurationS <= DurationEpsilon
                            ? HamrWindowEndReason.DurationElapsed
                            : HamrWindowEndReason.PeerWindowEnded;
                        seat.BreakRuleTriggered = null;
                        seat.InterruptBranch = null;
                        seat.AlertTriggered = null;

                        FinalizeWakingSeat(
                            seat,
                            allowCaptureAndMux: true,
                            includeWindowDigest: true,
                            drainTrailingEvents: true);
                    }
                    else
                    {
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
                                               ((seat.HasActiveWindow && seat.WindowTargetDurationS > DurationEpsilon) ||
                                                (wasHoldingBeforeReset[i] && !seat.SubmittedThisStep))
                            ? HamrWindowEndReason.PeerWindowEnded
                            : HamrWindowEndReason.ZeroDuration;
                        seat.BreakRuleTriggered = null;
                        seat.InterruptBranch = null;
                        seat.AlertTriggered = null;

                        FinalizeWakingSeat(
                            seat,
                            allowCaptureAndMux: true,
                            includeWindowDigest: false,
                            drainTrailingEvents: true);
                    }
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
            _windowWallStartTicks = Stopwatch.GetTimestamp();

            for (int i = 0; i < seatCount; i++)
            {
                SeatRuntime seat = _seats[i];
                if (!seat.IsHoldingCadence)
                {
                    seat.WindowEndReason = HamrWindowEndReason.DurationElapsed;
                    seat.BreakRuleTriggered = null;
                    seat.InterruptBranch = null;
                    seat.AlertTriggered = null;
                }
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
                        seat.AddWindowEvent($"Unknown brain_id '{requestedBrain}'; falling back to Hold.");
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
                            seat.AddWindowEvent($"Unresolved affordance '{unresolvedAffordance}'.");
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

        private void FinalizeWakingSeat(
            SeatRuntime seat,
            bool allowCaptureAndMux,
            bool includeWindowDigest,
            bool drainTrailingEvents,
            string? compileErrorOverride = null,
            bool suppressPolicyTelemetry = false)
        {
            if ((seat.Status == HamrSeatStatus.Forfeited || seat.Status == HamrSeatStatus.Quit) &&
                !seat.NeedsTerminalSnapshot)
            {
                seat.ClearCompletedWindowState(cleanupFrameDir: !_options.KeepFramePngs);
                seat.ClearBarrierSubmissionState();
                return;
            }

            int seatStepIdx = seat.NextStepIndex;
            bool hadAccumulatedTicks = seat.WindowAccumulator.Ticks > 0;
            double wallSec = seat.WindowWallTicks / (double)Stopwatch.Frequency;
            double avgFps = (includeWindowDigest || hadAccumulatedTicks) && wallSec > 0.001
                ? seat.WindowRenderFrames / wallSec
                : 0.0;

            string? savedFrame = null;
            string? clipPath = null;
            if (allowCaptureAndMux)
            {
                if (seat.ActiveCaptureMode != HamrCaptureMode.None)
                {
                    string lastFramePath = Path.Combine(seat.SeatDir, $"frame_{seatStepIdx:D4}.png");
                    savedFrame = seat.HostSeat.CaptureFramePng(lastFramePath);
                    if (_cameraHost != null && seat.WindowExtraCameras.Count > 0)
                    {
                        bool muxExtraClips = seat.ActiveCaptureMode == HamrCaptureMode.VideoAndFrame &&
                                             (includeWindowDigest || hadAccumulatedTicks) &&
                                             _options.EnableVideoEncoding &&
                                             _recorder.IsAvailable;
                        CaptureAndSaveExtraCameraFrames(seat, seatStepIdx, muxExtraClips);
                    }
                }

                if (seat.ActiveCaptureMode == HamrCaptureMode.VideoAndFrame &&
                    seat.WindowFrameIndex > 0 &&
                    _options.EnableVideoEncoding &&
                    _recorder.IsAvailable)
                {
                    string candidateClip = Path.Combine(seat.SeatDir, $"clip_{seatStepIdx:D4}.mp4");
                    if (_recorder.TryMuxFramesToMp4(seat.WindowFramesDir, seat.WindowCaptureFps, candidateClip, out string? error))
                    {
                        clipPath = candidateClip;
                    }
                    else if (!string.IsNullOrEmpty(error))
                    {
                        seat.AddWindowEvent(error!);
                    }
                }
                if (!_options.KeepFramePngs &&
                    !string.IsNullOrEmpty(seat.WindowFramesDir) &&
                    Directory.Exists(seat.WindowFramesDir))
                {
                    TryDeleteDirectory(seat.WindowFramesDir);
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
            }

            if (drainTrailingEvents)
            {
                seat.HostSeat.DrainCollisions(seat.WindowCollisions);
                seat.DrainHostEvents();
            }

            if (seat.RequestedQuitThisStep && seat.Status != HamrSeatStatus.Forfeited)
            {
                seat.Status = HamrSeatStatus.Quit;
                _host.OnSeatStatusChanged(seat.SeatId, HamrSeatStatus.Quit);
            }

            if (!string.IsNullOrWhiteSpace(seat.WindowBookmark))
            {
                if (!seat.IsPrivileged)
                {
                    seat.AddWindowEvent($"Unauthorized: seat '{seat.SeatId}' lacks director privilege for 'bookmark'.");
                }
                else if (_rewindHost != null)
                {
                    _rewindHost.RecordBookmark(seat.WindowBookmark!);
                }
            }

            bool seatQuit = _sessionQuitAfterWindow || seat.RequestedQuitThisStep;
            string statePath = Path.Combine(seat.SeatDir, $"state_{seatStepIdx:D4}.json");
            HamrStepState stateObj = BuildStateSnapshot(
                seat,
                seatStepIdx,
                avgFps,
                clipPath,
                savedFrame,
                seatQuit,
                compileErrorOverride: compileErrorOverride,
                suppressPolicyTelemetry: suppressPolicyTelemetry,
                includeWindowDigest: includeWindowDigest || hadAccumulatedTicks);
            WriteJsonAtomic(statePath, stateObj);

            seat.NeedsTerminalSnapshot = false;
            seat.NextStepIndex++;
            if (seat.Status == HamrSeatStatus.TimedOutHold)
            {
                seat.Status = HamrSeatStatus.Active;
            }
            seat.ClearCompletedWindowState(cleanupFrameDir: !_options.KeepFramePngs);
            seat.ClearBarrierSubmissionState();
        }

        private void FinalizeWindow()
        {
            try
            {
                for (int i = 0; i < _seats.Count; i++)
                {
                    SeatRuntime seat = _seats[i];
                    if ((seat.Status == HamrSeatStatus.Forfeited || seat.Status == HamrSeatStatus.Quit) &&
                        !seat.NeedsTerminalSnapshot)
                    {
                        seat.ClearBarrierSubmissionState();
                        continue;
                    }
                    if (!seat.WakeAtWindowEnd)
                    {
                        seat.HostSeat.DrainCollisions(seat.WindowCollisions);
                        seat.DrainHostEvents();
                        seat.ClearBarrierSubmissionState();
                        continue;
                    }

                    FinalizeWakingSeat(
                        seat,
                        allowCaptureAndMux: true,
                        includeWindowDigest: true,
                        drainTrailingEvents: true);
                }
            }
            finally
            {
                _nextStepIndex++;
                _idleElapsedSec = 0.0;
                _barrierWaitElapsedSec = 0.0;

                if (_sessionQuitAfterWindow)
                {
                    Phase = HamrSessionPhase.Done;
                    _host.RequestQuit(0);
                }
                else
                {
                    Phase = HamrSessionPhase.IdleWaitingForCommand;
                }
            }
        }

        private static void RefreshObservationMetadata(SeatRuntime seat, in EinheriObservation obs)
        {
            seat.LatestSummary = obs.ToSummary();
            seat.LatestSimTimeS = double.IsFinite(obs.Tick.ElapsedTimeSec) ? obs.Tick.ElapsedTimeSec : 0.0;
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
                     seat.HasActiveWindow &&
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
                        ActiveTimeS = float.IsFinite(bt.ActiveTimeSec) ? MathF.Round(bt.ActiveTimeSec, 4) : 0f,
                        WindowActivations = bt.WindowActivations,
                        WindowActiveTimeS = float.IsFinite(bt.WindowActiveTimeSec) ? MathF.Round(bt.WindowActiveTimeSec, 4) : 0f,
                        DwellRemainingS = float.IsFinite(bt.DwellRemainingSec) ? MathF.Round(bt.DwellRemainingSec, 4) : 0f,
                        CooldownRemainingS = float.IsFinite(bt.CooldownRemainingSec) ? MathF.Round(bt.CooldownRemainingSec, 4) : 0f
                    });
                }

                var safeVars = new Dictionary<string, float>(seat.TelemetryVarsScratch.Count, StringComparer.Ordinal);
                foreach (KeyValuePair<string, float> kv in seat.TelemetryVarsScratch)
                {
                    safeVars[kv.Key] = HamrJson.SanitizeFinite(kv.Value);
                }

                policyTelemetry = new HamrPolicyTelemetryDto
                {
                    PolicyName = seat.ActivePolicyBrain.Policy.Name,
                    ActiveBranch = seat.ActivePolicyBrain.ActiveLeafBranchName,
                    ActivePath = new List<string>(seat.TelemetryPathScratch),
                    LastInterruptBranch = seat.ActivePolicyBrain.LastInterruptBranchName,
                    Vars = safeVars,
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

            string? takeId = seat.IsPrivileged ? _rewindHost?.ActiveTakeId : null;
            List<HamrBookmarkDto>? bookmarks = null;
            if (seat.IsPrivileged && _rewindHost != null)
            {
                IReadOnlyList<HamrBookmarkDto> hostBookmarks = _rewindHost.Bookmarks;
                if (hostBookmarks != null && hostBookmarks.Count > 0)
                {
                    bookmarks = new List<HamrBookmarkDto>(hostBookmarks);
                }
            }

            var sanitizedCollisions = new List<HamrCollisionEvent>(seat.WindowCollisions.Count);
            for (int i = 0; i < seat.WindowCollisions.Count; i++)
            {
                HamrCollisionEvent ev = seat.WindowCollisions[i];
                if (ev != null)
                {
                    sanitizedCollisions.Add(ev.SanitizedCopy());
                }
            }

            double safeSimTime = double.IsFinite(seat.LatestSimTimeS) ? Math.Round(seat.LatestSimTimeS, 4) : 0.0;
            double safeAvgFps = double.IsFinite(avgFps) ? Math.Round(avgFps, 2) : 0.0;

            return new HamrStepState
            {
                Step = step,
                SimTimeS = safeSimTime,
                TickIndex = seat.LatestTickIndex,
                Mode = seat.ActiveMode,
                IsRawProbe = seat.ActiveMode == HamrMode.Raw,
                ActiveBrainId = seat.ActiveMode == HamrMode.Brain ? seat.ActiveBrainId : null,
                ActiveIntentKind = seat.ActiveIntentKind,
                AffordanceEstimate = HamrAffordanceEstimateDto.From(in seat.LastAffordanceEstimate),
                ExecutionFeedback = HamrExecutionFeedbackDto.From(in seat.LastFeedback),
                ObservationSummary = obsDto,
                CollisionEvents = sanitizedCollisions,
                Events = new List<string>(seat.WindowEvents),
                AvgFps = safeAvgFps,
                ClipPath = clipPath,
                LastFramePath = lastFramePath,
                Quit = quit,
                WindowEndReason = seat.WindowEndReason,
                BreakRuleTriggered = seat.BreakRuleTriggered,
                InterruptBranch = seat.InterruptBranch,
                AlertTriggered = seat.AlertTriggered,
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
                        seat.AddWindowEvent($"Extra camera '{cam.Name}': {error}");
                    }
                }
                if (!_options.KeepFramePngs && Directory.Exists(cam.FramesDir))
                {
                    TryDeleteDirectory(cam.FramesDir);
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
            if (IsWindowsReservedDeviceName(baseName))
            {
                baseName = $"cam_{baseName}";
            }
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
        /// Validates a command <c>scenario_path</c>, rejecting drive-relative paths, <c>..</c> traversal segments,
        /// and rooted or escaping paths when <paramref name="baseDir"/> is configured.
        /// </summary>
        public static bool TryValidateScenarioPath(
            string? scenarioPath,
            string? baseDir,
            out string? resolvedPath,
            out string? error)
        {
            resolvedPath = null;
            error = null;
            if (string.IsNullOrWhiteSpace(scenarioPath))
            {
                return true;
            }

            string raw = scenarioPath!.Trim();
            if (raw.IndexOf('\0') >= 0)
            {
                error = "scenario_path contains invalid NUL character.";
                return false;
            }

            bool hasDrivePrefix = raw.Length >= 2 &&
                                  ((raw[0] >= 'A' && raw[0] <= 'Z') || (raw[0] >= 'a' && raw[0] <= 'z')) &&
                                  raw[1] == ':';
            if (hasDrivePrefix && (raw.Length == 2 || (raw[2] != '\\' && raw[2] != '/')))
            {
                error = $"scenario_path '{raw}' must not be a drive-relative path.";
                return false;
            }

            string pathWithoutDrive = hasDrivePrefix ? raw.Substring(2) : raw;
            if (pathWithoutDrive.IndexOf(':') >= 0)
            {
                error = $"scenario_path '{raw}' must not contain ':' (alternate data streams are not allowed).";
                return false;
            }
            string[] segments = pathWithoutDrive.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < segments.Length; i++)
            {
                if (string.Equals(segments[i], "..", StringComparison.Ordinal))
                {
                    error = $"scenario_path '{raw}' must not contain '..' path traversal.";
                    return false;
                }
            }

            if (!string.IsNullOrWhiteSpace(baseDir))
            {
                if (Path.IsPathRooted(raw))
                {
                    error = $"scenario_path '{raw}' must be relative when ScenarioBaseDir is configured.";
                    return false;
                }

                string fullBase = Path.GetFullPath(baseDir!);
                string baseWithSep = fullBase.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal) ||
                                     fullBase.EndsWith(Path.AltDirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                    ? fullBase
                    : fullBase + Path.DirectorySeparatorChar;
                string fullTarget = Path.GetFullPath(Path.Combine(fullBase, raw));
                StringComparison cmp = Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                if (!fullTarget.StartsWith(baseWithSep, cmp))
                {
                    error = $"scenario_path '{raw}' escapes ScenarioBaseDir.";
                    return false;
                }

                string relativeResolved = fullTarget.Substring(baseWithSep.Length);
                string[] targetSegments = relativeResolved.Split(
                    new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                    StringSplitOptions.RemoveEmptyEntries);
                string probe = baseWithSep;
                for (int i = 0; i < targetSegments.Length; i++)
                {
                    probe = Path.Combine(probe, targetSegments[i]);
                    try
                    {
                        FileAttributes attrs = File.GetAttributes(probe);
                        if ((attrs & FileAttributes.ReparsePoint) != 0)
                        {
                            error = $"scenario_path '{raw}' traverses a reparse point inside ScenarioBaseDir.";
                            return false;
                        }
                    }
                    catch (FileNotFoundException)
                    {
                        break;
                    }
                    catch (DirectoryNotFoundException)
                    {
                        break;
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        error = $"scenario_path '{raw}' failed path attribute check inside ScenarioBaseDir: {ex.Message}";
                        return false;
                    }
                }

                resolvedPath = fullTarget;
            }
            else
            {
                resolvedPath = raw;
            }
            return true;
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch
            {
            }
        }

        /// <summary>
        /// Writes <paramref name="payload"/> atomically using a <c>.tmp</c> staging file followed by rename/replace,
        /// retrying transient Windows sharing violations and falling back to finite float coercion if needed.
        /// </summary>
        public static void WriteJsonAtomic<T>(string path, T payload)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json;
            try
            {
                json = JsonSerializer.Serialize(payload, HamrJson.SerializerOptions) + Environment.NewLine;
            }
            catch (JsonException)
            {
                json = JsonSerializer.Serialize(payload, HamrJson.SafeSerializerOptions) + Environment.NewLine;
            }
            catch (ArgumentException)
            {
                json = JsonSerializer.Serialize(payload, HamrJson.SafeSerializerOptions) + Environment.NewLine;
            }

            string tmpPath = path + ".tmp";
            const int maxAttempts = 6;
            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                try
                {
                    File.WriteAllText(tmpPath, json, HamrJson.Utf8NoBom);
                    if (File.Exists(path))
                    {
                        File.Replace(tmpPath, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
                    }
                    else
                    {
                        try
                        {
                            File.Move(tmpPath, path);
                        }
                        catch (IOException) when (File.Exists(path))
                        {
                            File.Replace(tmpPath, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
                        }
                    }
                    return;
                }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt + 1 < maxAttempts)
                {
                    Thread.Sleep(10);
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

        private static class NativeMethods
        {
            public const uint GenericRead = 0x80000000;
            public const uint FileShareAll = 0x00000007;
            public const uint OpenExisting = 3;
            public const uint FileAttributeNormal = 0x00000080;
            public const uint FileFlagOpenReparsePoint = 0x00200000;

            public const int ErrorFileNotFound = 2;
            public const int ErrorPathNotFound = 3;
            public const int ErrorAccessDenied = 5;

            public const uint FileTypeDisk = 0x0001;
            public const uint FileAttributeDirectory = 0x00000010;
            public const uint FileAttributeReparsePoint = 0x00000400;

            public const uint UnixModeTypeMask = 0xF000;
            public const uint UnixModeRegularFile = 0x8000;

            [StructLayout(LayoutKind.Sequential)]
            public struct FileTime
            {
                public uint LowDateTime;
                public uint HighDateTime;
            }

            [StructLayout(LayoutKind.Sequential, Pack = 4)]
            public struct ByHandleFileInformation
            {
                public uint FileAttributes;
                public FileTime CreationTime;
                public FileTime LastAccessTime;
                public FileTime LastWriteTime;
                public uint VolumeSerialNumber;
                public uint FileSizeHigh;
                public uint FileSizeLow;
                public uint NumberOfLinks;
                public uint FileIndexHigh;
                public uint FileIndexLow;
            }

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern IntPtr CreateFileW(
                string lpFileName,
                uint dwDesiredAccess,
                uint dwShareMode,
                IntPtr lpSecurityAttributes,
                uint dwCreationDisposition,
                uint dwFlagsAndAttributes,
                IntPtr hTemplateFile);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern uint GetFileType(SafeFileHandle hFile);

            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool GetFileInformationByHandle(
                SafeFileHandle hFile,
                out ByHandleFileInformation lpFileInformation);

            [DllImport("libc", EntryPoint = "open", SetLastError = true)]
            public static extern int UnixOpen(
                [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname,
                int flags,
                int mode);

            [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
            public static extern int UnixFstat(int fd, [Out] byte[] buf);

            [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
            public static extern int UnixFstatInode64(int fd, [Out] byte[] buf);

            [DllImport("libc", EntryPoint = "__fxstat", SetLastError = true)]
            public static extern int UnixFxstat(int ver, int fd, [Out] byte[] buf);
        }
    }
}
