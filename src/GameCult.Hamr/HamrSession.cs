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
        private readonly IHamrRichTelemetryHost? _richHost;
        private readonly HamrSessionOptions _options;
        private readonly EinherjarRegistry _brains;
        private readonly FfmpegFrameRecorder _recorder;
        private readonly HamrWindowAccumulator _windowAccumulator;

        private int _settleFramesRemaining;
        private int _nextStepIndex = 1;
        private double _idleElapsedSec;
        private int _cmdReadErrorCount;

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

        private HamrMode _activeMode = HamrMode.Intent;
        private string? _activeBrainId;
        private IEinherjarBrain? _activeBrain;
        private bool _resetBrainOnNextTick;
        private EinherjarPolicyBrain? _activePolicyBrain;
        private bool _resetPolicyOnNextTick;
        private TacticalIntent _configuredIntent = TacticalIntent.Hold();
        private EinheriRawInput _configuredRawInput = EinheriRawInput.None;
        private TacticalIntentKind _activeIntentKind = TacticalIntentKind.Hold;
        private bool _activeQuit;

        private readonly List<CompiledBreakRule> _activeBreakRules = new List<CompiledBreakRule>(PolicyExpressionCompiler.MaxBreakRules);
        private readonly bool[] _prevBreakTruth = new bool[PolicyExpressionCompiler.MaxBreakRules];
        private readonly bool[] _pendingBreakEdge = new bool[PolicyExpressionCompiler.MaxBreakRules];
        private HamrWindowEndReason _windowEndReason = HamrWindowEndReason.ZeroDuration;
        private HamrCaptureMode _activeCaptureMode = HamrCaptureMode.VideoAndFrame;
        private string? _schemaPath;
        private string? _breakRuleTriggered;
        private string? _interruptBranch;

        private readonly List<string> _telemetryPathScratch = new List<string>(PolicyExpressionCompiler.MaxBranches);
        private readonly Dictionary<string, float> _telemetryVarsScratch = new Dictionary<string, float>(PolicyExpressionCompiler.MaxVars);
        private readonly List<PolicyBranchTelemetry> _telemetryBranchesScratch = new List<PolicyBranchTelemetry>(PolicyExpressionCompiler.MaxBranches);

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
            _richHost = host as IHamrRichTelemetryHost;
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _brains = brains ?? EinherjarRegistry.Default;
            _windowAccumulator = new HamrWindowAccumulator(_options.LeftHandedCoordinates);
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

            _activeCaptureMode = ResolveCaptureMode(null);
            if (_activeCaptureMode != HamrCaptureMode.None)
            {
                _host.FlushRender();
            }
            IsSimulationPaused = true;
            _host.SyncPauseState(paused: true);
            _settleFramesRemaining = _activeCaptureMode == HamrCaptureMode.None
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
                    if (_activeCaptureMode == HamrCaptureMode.VideoAndFrame &&
                        _windowSimElapsedSec >= _windowNextCaptureSimSec)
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

                case HamrMode.Policy:
                {
                    if (_activePolicyBrain == null)
                    {
                        intent = TacticalIntent.Hold();
                        break;
                    }
                    if (_resetPolicyOnNextTick)
                    {
                        _activePolicyBrain.Reset(obs.Tick.MatchSeed, obs.Tick.ActorId, obs.Tick.TeamId);
                        _resetPolicyOnNextTick = false;
                    }
                    _activePolicyBrain.SetWindowTiming(
                        (float)_windowSimElapsedSec,
                        (float)Math.Max(0.0, _windowDurationSimSec - _windowSimElapsedSec));
                    intent = _activePolicyBrain.Decide(in obs);
                    break;
                }

                default:
                    intent = _configuredIntent;
                    break;
            }

            _activeIntentKind = intent.Kind;
            _lastAffordanceEstimate = _host.Actor.EstimateAffordance(in intent);
            _lastFeedback = _host.Actor.Execute(in intent);

            _host.DrainCollisions(_windowCollisions);
            _host.DrainEvents(_windowEvents);

            int activeLeafIdx = _activeMode == HamrMode.Policy && _activePolicyBrain != null
                ? _activePolicyBrain.ActiveLeafIndex
                : -1;
            _windowAccumulator.RecordTick(in obs, dt, activeLeafIdx, _richHost);

            _windowSimElapsedSec += dt;

            if (_activeMode == HamrMode.Policy &&
                _activePolicyBrain != null &&
                _activePolicyBrain.ConsumePendingInterrupt(out string? interruptBranch))
            {
                _windowEndReason = HamrWindowEndReason.BranchInterrupt;
                _interruptBranch = interruptBranch;
                PauseForWindowEnd();
                return;
            }

            if (_activeBreakRules.Count > 0)
            {
                EinheriObservation postObs = _host.Actor.Observe();
                RefreshObservationMetadata(in postObs);
                PolicySenseCache postSense = PolicySenseCache.Build(in postObs);
                float elapsedF = (float)_windowSimElapsedSec;
                float remainingF = (float)Math.Max(0.0, _windowDurationSimSec - _windowSimElapsedSec);
                var breakCtx = new PolicyEvalContext(
                    in postObs,
                    in postSense,
                    PolicyContactSlot.Missing,
                    ReadOnlySpan<float>.Empty,
                    _activePolicyBrain?.ActiveBranchMask ?? 0UL,
                    elapsedF,
                    remainingF);

                for (int i = 0; i < _activeBreakRules.Count; i++)
                {
                    CompiledBreakRule rule = _activeBreakRules[i];
                    bool truth = PolicyExpressionVm.EvaluateBool(in rule.Expr, in breakCtx);
                    bool prev = _prevBreakTruth[i];
                    _prevBreakTruth[i] = truth;

                    // Latch rising edges occurring before min_elapsed_s while the predicate stays true;
                    // clear the latch if the predicate returns false before min_elapsed_s is reached.
                    if (rule.OnEdge)
                    {
                        if (!prev && truth)
                        {
                            _pendingBreakEdge[i] = true;
                        }
                        else if (!truth)
                        {
                            _pendingBreakEdge[i] = false;
                        }
                    }

                    bool triggered = rule.OnEdge ? _pendingBreakEdge[i] : truth;
                    if (_windowSimElapsedSec + 1e-6 >= rule.MinElapsedS && triggered)
                    {
                        _pendingBreakEdge[i] = false;
                        _windowEndReason = HamrWindowEndReason.BreakWhen;
                        _breakRuleTriggered = rule.Name;
                        PauseForWindowEnd();
                        return;
                    }
                }
            }

            if (_windowSimElapsedSec + 1e-6 >= _windowDurationSimSec)
            {
                _windowEndReason = HamrWindowEndReason.DurationElapsed;
                PauseForWindowEnd();
            }
        }

        private void PauseForWindowEnd()
        {
            IsSimulationPaused = true;
            _host.SyncPauseState(paused: true);
            if (_activeCaptureMode == HamrCaptureMode.None)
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
            EinheriObservation obs = _host.Actor.Observe();
            RefreshObservationMetadata(in obs);
            _host.DrainCollisions(_windowCollisions);
            _host.DrainEvents(_windowEvents);

            HamrCaptureMode initialMode = ResolveCaptureMode(null);
            string? savedFrame = null;
            if (initialMode != HamrCaptureMode.None)
            {
                string framePath = Path.Combine(_options.SessionDir, "frame_0000.png");
                savedFrame = _host.CaptureFramePng(framePath);
            }
            string statePath = Path.Combine(_options.SessionDir, "state_0000.json");

            HamrStepState stateObj = BuildStateSnapshot(
                step: 0,
                avgFps: 0.0,
                clipPath: null,
                lastFramePath: savedFrame,
                quit: false,
                includeWindowDigest: false);
            WriteJsonAtomic(statePath, stateObj);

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

            string schemaPath = Path.Combine(_options.SessionDir, "schema.json");
            HamrSchemaDto schemaObj = BuildSchema(registeredBrains);
            WriteJsonAtomic(schemaPath, schemaObj);
            _schemaPath = schemaPath;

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
                RegisteredAffordances = registeredAffordances,
                DefaultCaptureMode = initialMode,
                SchemaPath = schemaPath
            };
            WriteJsonAtomic(Path.Combine(_options.SessionDir, "ready.json"), readyObj);

            _windowCollisions.Clear();
            _windowEvents.Clear();
            _idleElapsedSec = 0.0;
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

            int stepIdx = _nextStepIndex;
            double durationS = cmd.DurationS.HasValue && double.IsFinite(cmd.DurationS.Value)
                ? Math.Max(0.0, cmd.DurationS.Value)
                : (cmd.Quit ? 0.0 : 1.0);

            HamrMode resolvedMode = ResolveTargetMode(cmd);

            // Transactional compilation BEFORE any DevOp, camera, render flush, or unpausing.
            CompiledPolicy? newlyCompiledPolicy = null;
            List<CompiledBreakRule>? compiledBreaks = null;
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
                        newlyCompiledPolicy = compiled;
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
                        newlyCompiledPolicy = compiled;
                    }
                }
                else if (_activePolicyBrain == null)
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
                    compiledBreaks = new List<CompiledBreakRule>(cmd.BreakWhen.Count);
                    for (int i = 0; i < cmd.BreakWhen.Count; i++)
                    {
                        HamrBreakRuleDto ruleDto = cmd.BreakWhen[i];
                        string ruleName = ruleDto.GetEffectiveName(i);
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
                        compiledBreaks.Add(new CompiledBreakRule(ruleName, in breakExpr, minElapsed, ruleDto.OnEdge ?? false));
                    }
                }
            }

            if (compileError != null)
            {
                // Preserve prior valid mode, policy, and simulation pause state.
                _windowEvents.Add($"Policy compile error: {compileError}");
                _windowEndReason = HamrWindowEndReason.PolicyCompileError;
                _breakRuleTriggered = null;
                _interruptBranch = null;

                string errStatePath = Path.Combine(_options.SessionDir, $"state_{stepIdx:D4}.json");
                HamrStepState errState = BuildStateSnapshot(
                    stepIdx,
                    avgFps: 0.0,
                    clipPath: null,
                    lastFramePath: null,
                    quit: cmd.Quit,
                    compileErrorOverride: compileError);
                WriteJsonAtomic(errStatePath, errState);

                _nextStepIndex++;
                if (cmd.Quit)
                {
                    Phase = HamrSessionPhase.Done;
                    _host.RequestQuit(0);
                }
                return;
            }

            _activeQuit = cmd.Quit;
            _activeCaptureMode = ResolveCaptureMode(cmd.CaptureMode);
            if (_activeCaptureMode == HamrCaptureMode.VideoAndFrame)
            {
                _recorder.EnsureProbed();
            }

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
                        _resetPolicyOnNextTick = true;
                    }
                }
            }

            if (cmd.LookYawDeg.HasValue || cmd.LookPitchDeg.HasValue || !string.IsNullOrWhiteSpace(cmd.CameraMode))
            {
                _host.SetCamera(cmd.LookYawDeg, cmd.LookPitchDeg, cmd.CameraMode);
            }

            if (_activeCaptureMode != HamrCaptureMode.None)
            {
                _host.FlushRender();
            }

            EinheriObservation preObs = _host.Actor.Observe();
            RefreshObservationMetadata(in preObs);
            ConfigureModeAndPayload(cmd, resolvedMode, newlyCompiledPolicy, preObs.Self.PreferredRange);
            _activePolicyBrain?.BeginWindowTelemetry();
            _windowAccumulator.Reset();

            _activeBreakRules.Clear();
            Array.Clear(_prevBreakTruth, 0, _prevBreakTruth.Length);
            Array.Clear(_pendingBreakEdge, 0, _pendingBreakEdge.Length);
            if (compiledBreaks != null && compiledBreaks.Count > 0)
            {
                _activeBreakRules.AddRange(compiledBreaks);
                // Sample on_edge baselines AFTER ApplyDevOp so teleports/heals/resets do not poison edge state.
                PolicySenseCache preSense = PolicySenseCache.Build(in preObs);
                var preBreakCtx = new PolicyEvalContext(
                    in preObs,
                    in preSense,
                    PolicyContactSlot.Missing,
                    ReadOnlySpan<float>.Empty,
                    _activePolicyBrain?.ActiveBranchMask ?? 0UL,
                    windowElapsedSec: 0f,
                    windowRemainingSec: (float)durationS);
                for (int i = 0; i < _activeBreakRules.Count; i++)
                {
                    CompiledBreakRule rule = _activeBreakRules[i];
                    _prevBreakTruth[i] = rule.OnEdge && PolicyExpressionVm.EvaluateBool(in rule.Expr, in preBreakCtx);
                }
            }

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

                _windowEndReason = HamrWindowEndReason.ZeroDuration;
                _breakRuleTriggered = null;
                _interruptBranch = null;

                _host.DrainCollisions(_windowCollisions);
                _host.DrainEvents(_windowEvents);

                string? savedFrame = null;
                if (_activeCaptureMode != HamrCaptureMode.None)
                {
                    string framePath = Path.Combine(_options.SessionDir, $"frame_{stepIdx:D4}.png");
                    savedFrame = _host.CaptureFramePng(framePath);
                }
                string statePath = Path.Combine(_options.SessionDir, $"state_{stepIdx:D4}.json");
                HamrStepState stateObj = BuildStateSnapshot(
                    stepIdx,
                    avgFps: 0.0,
                    clipPath: null,
                    lastFramePath: savedFrame,
                    quit: cmd.Quit,
                    includeWindowDigest: false);
                WriteJsonAtomic(statePath, stateObj);

                _nextStepIndex++;
                if (cmd.Quit)
                {
                    Phase = HamrSessionPhase.Done;
                    _host.RequestQuit(0);
                }
                return;
            }

            _windowEndReason = HamrWindowEndReason.DurationElapsed;
            _breakRuleTriggered = null;
            _interruptBranch = null;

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

        private HamrMode ResolveTargetMode(HamrStepCommand cmd)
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
            return _activeMode;
        }

        private void ConfigureModeAndPayload(
            HamrStepCommand cmd,
            HamrMode resolvedMode,
            CompiledPolicy? newlyCompiledPolicy,
            float preferredRange)
        {
            _activeMode = resolvedMode;

            switch (_activeMode)
            {
                case HamrMode.Policy:
                {
                    _activeBrain = null;
                    _activeBrainId = null;
                    if (newlyCompiledPolicy != null)
                    {
                        _activePolicyBrain = new EinherjarPolicyBrain(newlyCompiledPolicy);
                        _resetPolicyOnNextTick = true;
                        _activeIntentKind = TacticalIntentKind.Hold;
                    }
                    break;
                }

                case HamrMode.Brain:
                {
                    _activePolicyBrain = null;
                    _resetPolicyOnNextTick = false;
                    string requestedBrain = string.IsNullOrWhiteSpace(cmd.BrainId)
                        ? (_activeBrainId ?? EinherjarBrains.Goap.WireName)
                        : cmd.BrainId!.Trim();
                    if (_brains.TryResolveWireName(requestedBrain, out EinherjarBrainDescriptor? desc) && desc != null)
                    {
                        if (_activeBrain == null || !string.Equals(_activeBrainId, desc.WireName, StringComparison.Ordinal))
                        {
                            _activeBrain = desc.Factory();
                            _activeBrainId = desc.WireName;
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
                    _activePolicyBrain = null;
                    _resetPolicyOnNextTick = false;
                    _activeBrain = null;
                    _activeBrainId = null;
                    _configuredRawInput = cmd.Raw != null ? cmd.Raw.ToRawInput() : EinheriRawInput.None;
                    _activeIntentKind = TacticalIntentKind.RawOverride;
                    break;

                default:
                    _activePolicyBrain = null;
                    _resetPolicyOnNextTick = false;
                    _activeBrain = null;
                    _activeBrainId = null;
                    if (cmd.Intent != null)
                    {
                        _configuredIntent = cmd.Intent.ToTacticalIntent(
                            _host.Ontology,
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

        private void FinalizeWindow()
        {
            int stepIdx = _nextStepIndex;
            string? savedFrame = null;
            if (_activeCaptureMode != HamrCaptureMode.None)
            {
                string lastFramePath = Path.Combine(_options.SessionDir, $"frame_{stepIdx:D4}.png");
                savedFrame = _host.CaptureFramePng(lastFramePath);
            }

            double wallSec = (Stopwatch.GetTimestamp() - _windowWallStartTicks) / (double)Stopwatch.Frequency;
            double avgFps = wallSec > 0.001 ? _windowRenderFrames / wallSec : 0.0;

            string? clipPath = null;
            if (_activeCaptureMode == HamrCaptureMode.VideoAndFrame &&
                _windowFrameIndex > 0 &&
                _options.EnableVideoEncoding &&
                _recorder.IsAvailable)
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
            HamrStepState stateObj = BuildStateSnapshot(
                stepIdx,
                avgFps,
                clipPath,
                savedFrame,
                _activeQuit,
                includeWindowDigest: true);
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
            bool quit,
            string? compileErrorOverride = null,
            bool includeWindowDigest = false)
        {
            HamrObservationSummaryDto? obsDto = _latestSummary != null
                ? HamrObservationSummaryDto.From(_latestSummary, _host.Ontology, _options.MaxObservationContacts)
                : null;

            // Fog-of-War invariant: only query _richHost.DescribeContact for handles already present
            // in the sensor-gated observation_summary.contacts list.
            if (obsDto != null && _richHost != null)
            {
                obsDto.Self.Descriptor = HamrContactDescriptor.Sanitize(_richHost.DescribeSelf());
                for (int i = 0; i < obsDto.Contacts.Count; i++)
                {
                    HamrContactDto c = obsDto.Contacts[i];
                    c.Descriptor = HamrContactDescriptor.Sanitize(_richHost.DescribeContact(c.HandleId));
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
            else if (_activeMode == HamrMode.Policy && _activePolicyBrain != null)
            {
                _activePolicyBrain.CopyTelemetry(_telemetryPathScratch, _telemetryVarsScratch, _telemetryBranchesScratch);
                var branchesDto = new List<HamrPolicyBranchTelemetryDto>(_telemetryBranchesScratch.Count);
                for (int i = 0; i < _telemetryBranchesScratch.Count; i++)
                {
                    PolicyBranchTelemetry bt = _telemetryBranchesScratch[i];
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
                    PolicyName = _activePolicyBrain.Policy.Name,
                    ActiveBranch = _activePolicyBrain.ActiveLeafBranchName,
                    ActivePath = new List<string>(_telemetryPathScratch),
                    LastInterruptBranch = _activePolicyBrain.LastInterruptBranchName,
                    Vars = new Dictionary<string, float>(_telemetryVarsScratch, StringComparer.Ordinal),
                    Branches = branchesDto,
                    TicksEvaluated = _activePolicyBrain.WindowTicksEvaluated,
                    TotalTicksEvaluated = _activePolicyBrain.TicksEvaluated,
                    BranchSwitches = _activePolicyBrain.WindowBranchSwitches,
                    TotalBranchSwitches = _activePolicyBrain.BranchSwitches
                };
            }

            HamrWindowDigestDto? digest = includeWindowDigest && _windowAccumulator.Ticks > 0
                ? _windowAccumulator.BuildDigest(_activeMode == HamrMode.Policy ? _activePolicyBrain?.Policy : null)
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
                Quit = quit,
                WindowEndReason = _windowEndReason,
                BreakRuleTriggered = _breakRuleTriggered,
                InterruptBranch = _interruptBranch,
                PolicyTelemetry = policyTelemetry,
                WindowDigest = digest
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
