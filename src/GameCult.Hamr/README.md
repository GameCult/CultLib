# GameCult.Hamr

Chunked **pause-step-record-act** harness that lets multimodal AI agents (and automated playtest scripts) play, inspect, and audit any game exposing [`GameCult.Einherjar`](../GameCult.Einherjar/README.md)'s `IEinheri` contract.

---

## Why bother? (The skeptical case)

Anyone can wire a script that screenshots a game every few seconds, sends the image to a vision model, and holds `W` + `D` + `Mouse1` for three seconds.

We tried that first in *Rust to Dust*. It fails in predictable ways:

1. **Open-loop steering is drunk.** Holding a raw steer/throttle vector for 2–4 seconds overshoots corners, slams into buildings, and misses moving targets. The model spends 80% of its turns fighting the controls instead of playing the game.
2. **No structured failure signal.** When the vehicle wedges on a curb or can't fire because a wall blocks LOS, the model only sees a static clip and guesses why.
3. **Every game rebuilds the same glue.** File IPC, simulation pausing, `ffmpeg` piping, frame pacing, and bespoke steering helpers get copy-pasted per project (our first prototype was ~1,000 lines of game-specific harness code).

### Hamr's thesis

**Let the vision model make human-level tactical decisions and judge what it sees on screen; let `IEinheri` execute those decisions closed-loop at 60/30 Hz.**

Because your game already implements `IEinheri` for its own NPCs (via [`GameCult.Einherjar`](../GameCult.Einherjar/README.md)), Hamr adds a thin ~200-line `IHamrHost` wrapper on top—no duplicate steering, no game-specific `ffmpeg` plumbing, and the exact same tactical vocabulary across every GameCult game.

---

## Four modes in one harness

Every Hamr step (`cmd_NNNN.json`) runs the simulation for `duration_s`, records a video clip (`clip_NNNN.mp4`) plus a final frame (`frame_NNNN.png`), pauses the simulation again, and writes structured telemetry (`state_NNNN.json`).

| Mode | Who drives the actor during the window? | When to use it |
|---|---|---|
| **`intent`** | The external agent picks a `TacticalIntent` (`move_to`, `engage_target`, `orbit_or_flank`, `loot_nearest`, `retreat_and_repair`, `interact_objective`, etc.) and `IEinheri.Execute` runs it closed-loop every sim tick. | Active AI playtesting: the vision model reads the clip + contact handles and issues tactical orders without babysitting steering. |
| **`brain`** | A registered `IEinherjarBrain` (`goap`, `utility`, `behaviortree`, or a game-specific brain) drives the actor autonomously for `duration_s`. | Autonomous combat/traversal sweeps, watching how bots behave in live play, or fast-forwarding between visual inspections. |
| **`policy`** | An ad-hoc reactive `EinherjarPolicyBrain` compiled from JSON `policy` (`vars`, priority `branches`, `hysteresis`, `min_dwell_s`, `cooldown_s`, `interrupt`). | Rapid NPC/boss iteration, conditional multi-phase behaviors, and reactive playtesting without recompiling game code. |
| **`raw`** | Direct `EinheriRawInput` (`throttle`, `steer`, `strafe`, `vertical`, `fire`, `boost`) via `TacticalIntentKind.RawOverride`. Flagged `is_raw_probe: true` in `state_NNNN.json`. | Low-level physics probes (testing reverse speed caps, jump arcs, recoil, or collision edges). |

### Test-only `dev_ops` stay out of `IEinheri`

Playtests occasionally need to teleport to a landmark, swap vehicles/hulls, or reset a match. Those live exclusively on `HamrStepCommand.DevOps` -> `IHamrHost.ApplyDevOp(HamrDevOp)` (`teleport`, `swap_archetype`, `reset`, `custom_op`). They never leak onto `IEinheri`, so production NPC brains can never call cheat operations.

---

## How the loop works

```text
  External Agent / src/GameCult.Hamr/tools/hamr_step.py   Game Process (HamrSession + IHamrHost)
  ───────────────────────────────────           ──────────────────────────────────────
                                         ◄───── writes ready.json + state_0000.json + frame_0000.png
                                                (simulation paused, waiting for cmd_0001.json)

  writes cmd_0001.json (atomic rename)   ─────► reads cmd_0001.json
                                                applies dev_ops + camera override
                                                unpauses sim for duration_s
                                                every sim tick: Observe() -> Brain/Intent -> Execute()
                                                captures PNG frames -> pipes to ffmpeg
                                                pauses sim, flushes clip_0001.mp4 + frame_0001.png
                                         ◄───── writes state_0001.json (atomic rename)
  inspects clip_0001.mp4 + state_0001.json
  decides next step (or sends quit: true)
```

Each `state_NNNN.json` includes:
- `observation_summary`: actor self-state (`position`, `velocity`, `health_ratio`, `heat_or_resource_load`, etc.), zone pressure, and the top-N sensed `contacts` with their `handle_id`, `kind`, `position`, `is_live_sensed`, `position_uncertainty_m`, `archetype_name`, `active_states`, and `available_affordances`.
- `affordance_estimate`: SayCan confidence and limiting reason for the active intent.
- `execution_feedback`: PDDLStream-style status (`accepted`, `in_progress`, `completed`, `blocked`, `invalid_handle`, `unsupported`) plus `failure_reason`, `blocker_direction`, `blocker_distance_m`, `blocker_handle`, and `is_terminal`.
- `window_end_reason` (`duration_elapsed`, `break_when`, `branch_interrupt`, `policy_compile_error`, `zero_duration`), `break_rule_triggered`, `interrupt_branch`, and `policy_telemetry`.
- `collision_events`, `events`, `avg_fps`, `clip_path`, and `last_frame_path`.

---

## How to use it

### 1. Implement `IHamrHost` in your game client

```csharp
using System.Collections.Generic;
using GameCult.Einherjar;
using GameCult.Hamr;

public sealed class MyGameHamrHost : IHamrHost
{
    public IEinheri Actor { get; }
    public SmartObjectOntology? Ontology { get; }

    public void ApplyDevOp(HamrDevOp op) { /* teleport, swap_archetype, reset, custom_op */ }
    public void SetCamera(float? yawDeg, float? pitchDeg, string? mode) { /* chase / free / orbit */ }
    public void SyncPauseState(bool paused) { /* pause/unpause simulation */ }
    public void FlushRender() { /* sync transforms before viewport readback */ }
    public string? CaptureFramePng(string outPath) { /* save viewport PNG, or null if headless */ }
    public void DrainCollisions(List<HamrCollisionEvent> destination) { /* drain step collisions */ }
    public void DrainEvents(List<string> destination) { /* drain combat/HUD/log events */ }
    public void RequestQuit(int exitCode) { /* dispose adapter & exit engine cleanly */ }
}
```

Wire `HamrSession` into your game's main loop:
- Construct `new HamrSession(host, new HamrSessionOptions(sessionDir), EinherjarRegistry.Default)` when launched with `--hamr <dir>`.
- Call `session.BeginSession()` once the match and local actor are initialized (pauses the host, settles initial frames, and writes `ready.json`).
- Call `session.StepSimulationTick(simDt)` inside your fixed simulation step (only while `!session.IsSimulationPaused`).
- Call `session.StepProcessFrame(realDt)` each render frame (polls for `cmd_NNNN.json`, captures frames at `capture_fps`, muxes `clip_NNNN.mp4`, and writes `state_NNNN.json`).

### 2. Drive a running game with `src/GameCult.Hamr/tools/hamr_step.py`

```bash
# Inspect session schema (sensors, functions, actions, ontology) without advancing step
python src/GameCult.Hamr/tools/hamr_step.py --session-dir ./hamr_run --schema

# Let the built-in GOAP brain drive for 4 simulated seconds and record clip_0001.mp4
python src/GameCult.Hamr/tools/hamr_step.py --session-dir ./hamr_run --mode brain --brain goap --duration 4.0

# Issue an explicit tactical intent against a contact handle from state_0001.json
python src/GameCult.Hamr/tools/hamr_step.py --session-dir ./hamr_run --mode intent \
  --intent engage_target --target-handle 42 --duration 3.0

# Trigger a game-specific affordance by canonical snake_case name
python src/GameCult.Hamr/tools/hamr_step.py --session-dir ./hamr_run --mode intent \
  --intent interact_objective --target-handle 99 --affordance dock_station --duration 4.0

# Teleport + inspect a landmark with a camera override (0s = instant snapshot)
python src/GameCult.Hamr/tools/hamr_step.py --session-dir ./hamr_run --teleport 120 15 -40 \
  --look-yaw-deg 45 --look-pitch-deg -15 --duration 0

# Low-level physics probe (explicitly flagged is_raw_probe: true)
python src/GameCult.Hamr/tools/hamr_step.py --session-dir ./hamr_run --mode raw --throttle 1.0 --steer -0.4 --duration 2.0

# Ad-hoc reactive policy (JSON or Pythonic DSL) with an early-exit break_when interrupt
python src/GameCult.Hamr/tools/hamr_step.py --session-dir ./hamr_run --policy-file ./boss_policy.json \
  --break-when '{"name":"low_hp","when":"self.health < 0.25","on_edge":true}' --duration 10.0

python src/GameCult.Hamr/tools/hamr_step.py --session-dir ./hamr_run --policy-py ./boss_policy.py \
  --no-video --duration 10.0

# Visionless telemetry step (skip PNG/MP4 capture; --no-capture is equivalent to --capture none)
python src/GameCult.Hamr/tools/hamr_step.py --session-dir ./hamr_run --mode brain --brain goap --no-capture --duration 2.0

# Shut the game down cleanly
python src/GameCult.Hamr/tools/hamr_step.py --session-dir ./hamr_run --quit
```

Useful CLI flags on `hamr_step.py`:
- `--schema`: Prints `schema.json` from `ready.json` and exits `0` without advancing a step.
- `--policy-py <path>`: Compiles an indentation-scoped Pythonic policy file (`policy_source`) in `policy` mode (mutually exclusive with `--policy-file` / `--policy-json`).
- `--no-capture` (alias `--headless-telemetry`): Shorthand for `--capture none` (visionless telemetry only).
- `--no-video`: Shorthand for `--capture frame_only` (captures 1 final PNG, skips FFmpeg muxing).
- `--auto-hold` / `--auto-hold-until <sim_time_s>`: Hold across shorter peer windows in multi-seat sessions until this seat's duration elapses or a wake interrupt/alert fires.

### 3. Policy mode & cross-mode `break_when` interrupts

- **Transactional compilation:** `cmd.Policy` and `cmd.BreakWhen` compile *before* `ApplyDevOp`, `SetCamera`, `FlushRender`, or unpausing. Invalid expressions or unresolved `affordance_name` values preserve the previous valid policy, keep the host paused, and emit `window_end_reason: "policy_compile_error"` with `policy_telemetry.compile_error`.
- **Resume vs reset:** Sending `mode: "policy"` without a `policy` payload resumes the live policy brain (preserving hysteresis, dwell, and cooldown timers; `dev_ops` with `reset: true` resets it). Switching to `intent`, `brain`, or `raw` clears it.
- **Cross-mode `break_when`:** Accepts a single expression string, a rule object (`name`/`label`, `when`, `min_elapsed_s`, `on_edge`), or an array of up to 8 rules across *any* mode (`intent`, `brain`, `raw`, or `policy`). `on_edge: true` samples its baseline on `preObs` *after* `dev_ops` run so teleports, heals, and resets never poison edge detection.

### 4. Multi-seat synchronized sessions (`IMultiSeatHamrHost` + `IHamrSeat`)

`HamrSession` also supports deterministic 1..N synchronized multi-seat matches via `new HamrSession(IMultiSeatHamrHost host, HamrSessionOptions options, ...)`:

- **Simultaneous ticking:** Each seat implements `IHamrSeat` (`SeatId`, `Actor`, `RichTelemetry`, `ApplyDevOp`, `SetCamera`, `CaptureFramePng`, `DrainCollisions`, `DrainEvents`). In multi-seat hosts, `IHamrSeat.Actor.Execute` stages/applies that seat's input without advancing the shared world clock; `IMultiSeatHamrHost.AdvanceSimulationTick(simDt)` advances the shared world once per tick after all seats execute in deterministic `Seats` registration order.
- **Sandboxed per-seat IPC layout:** Root `<session-dir>/ready.json` publishes only public seat metadata (`is_multi_seat: true`, `seats: [...]`). Each seat gets an isolated `<session-dir>/seats/<seatId>/` directory containing its own self-contained `ready.json` (`seats` omitted), `schema.json`, `cmd_NNNN.json`, `state_NNNN.json`, `frame_NNNN.png`, and `clip_NNNN.mp4`—safe to bind-mount individually into sandboxed agent containers.
- **Barrier sync, `Min` duration, and `peer_window_ended` fog-of-war:** `HamrSession` waits until all non-holding `Active` seats submit `cmd_NNNN.json`, compiles all policies/rules transactionally before executing anything, and runs for `Min(requested durations, holding remaining durations)` (optionally clamped by `MaxWindowDurationSec`). When one seat triggers `break_when`, `branch_interrupt`, `host_alert`, a shorter `duration_s`, or a `policy_compile_error`, peers receive opaque `window_end_reason: "peer_window_ended"` with zero leaked peer rule names, branch names, alert names, or compile diagnostics.
- **Per-seat cadence skip (`auto_hold` / `auto_hold_until_s`) & contiguous per-seat step indexing:** A seat can submit `"auto_hold": true` (relative to `duration_s`) or `"auto_hold_until_s": <sim_time_s>` (absolute target, mutually exclusive with `duration_s`) to keep executing across shorter peer sub-windows without blocking intermediate barriers. While holding, its `HamrWindowAccumulator`, `PolicyTelemetry`, `break_when` edge latches, and video/extra-camera capture continue seamlessly; `state_NNNN.json`, `frame_NNNN.png`, and `clip_NNNN.mp4` are emitted only when that seat wakes, using contiguous per-seat step indices (`cmd_0001 -> state_0001 -> cmd_0002`, even if peers ran 20 sub-windows underneath). Note: `auto_hold_until_s` snaps deltas `<= 1e-6s` to `0.0` (`zero_duration`); because `EinheriTickContext.ElapsedTimeSec` is float32, ULP rounding at `t >= 256s` can add at most 1 simulation tick after fractional wakes.
- **Opt-in host wake alerts (`IHamrAlertSeat`):** Any `IHamrSeat` (or legacy `IHamrHost`) may optionally implement `IHamrAlertSeat` (`TryConsumeWakeAlert(out string? alertName)`) to wake an active or holding seat immediately with `window_end_reason: "host_alert"` and `alert_triggered: "<name>"` (whitespace normalizes to `"host_alert"`; peers see only opaque `peer_window_ended` with null `alert_triggered`). Priority on the same tick is `BranchInterrupt -> BreakWhen -> HostAlert`, and alerts are always consumed on the same tick (logged to `events` as `host_alert:<name>` if preempted) so no phantom tick-1 wake occurs on the next window.
- **Timeout & quit policies (`HamrSessionOptions`):**
  - `SeatCommandTimeoutSec` (`<= 0` waits up to `IdleTimeoutSec`) + `SeatTimeoutPolicy` (`HoldOnce` injects a 1-step deterministic Hold without shrinking peer duration and restores `Active` on step N+1; `Forfeit` marks the seat `Forfeited`, invokes `OnSeatStatusChanged`, emits its terminal snapshot once, stops blocking future barriers or receiving subsequent snapshots, and exits when all seats forfeit). Holding seats never time out or forfeit while holding.
  - `SeatQuitPolicy` (`SeatDisconnect` disconnects only the quitting seat after its final snapshot and exits when the last active seat quits; `TerminateSession` exits immediately for all seats when any seat sends `quit: true`). A seat's malformed JSON or sustained read lock forfeits only that offending seat without triggering `TerminateSession` on healthy peers.
- **Privilege isolation & path/artifact options (`HamrSessionOptions`):**
  - `PrivilegedSeatIds` & `IHamrPrivilegedSeat` (`AllowDirectorOps`): In single-seat mode the sole seat defaults to privileged. In multi-seat mode, seats default to **non-privileged** unless listed in `PrivilegedSeatIds` or implementing `IHamrPrivilegedSeat` with `AllowDirectorOps == true`. Unprivileged seats are rejected (`Unauthorized:`) from `scenario`, `rewind`, `cues`, `camera_rig`, `reshoot`, `extra_cameras`, `bookmark`, and all `dev_ops` (`teleport`, `swap_archetype`, `reset`, `custom_op`, `custom_payload`), and global `take_id` / `bookmarks` are omitted from unprivileged `state_NNNN.json` snapshots.
  - `ScenarioBaseDir`: When set, `scenario_path` must be relative and resolve inside `ScenarioBaseDir` (rejecting reparse points inside it); `..` traversal, drive-relative paths, NTFS alternate data streams (`:`), and NUL bytes are always rejected.
  - `KeepFramePngs`: When `false` (default), raw `frames_NNNN/` PNG directories are cleaned up at window end (after MP4 muxing or when video encoding is disabled); set `true` to retain raw frames alongside `clip_NNNN.mp4`.

```bash
# List seats from a multi-seat session root
python src/GameCult.Hamr/tools/hamr_step.py --session-dir ./hamr_arena --list-seats

# Drive a specific seat from the session root
python src/GameCult.Hamr/tools/hamr_step.py --session-dir ./hamr_arena --seat alpha --mode brain --brain goap --duration 4.0

# Hold a strategic seat for 15s (relative) or until t=60s (absolute) while tactical seats run shorter sub-windows underneath
python src/GameCult.Hamr/tools/hamr_step.py --session-dir ./hamr_arena --seat strategic --mode brain --brain goap --duration 15.0 --auto-hold
python src/GameCult.Hamr/tools/hamr_step.py --session-dir ./hamr_arena --seat strategic --mode brain --brain goap --auto-hold-until 60.0

# Drive a bind-mounted sandboxed seat directory directly
python src/GameCult.Hamr/tools/hamr_step.py --seat-dir /mnt/seat_alpha --mode intent --intent hold --duration 2.0
```

Every clip in the session directory (`clip_0001.mp4`, `clip_0002.mp4`, ...) can be concatenated directly with `ffmpeg -f concat` into a full playthrough video.

---

## Tradeoffs and when *not* to use Hamr

- **Don't use Hamr for deterministic unit tests.** Test your `IEinheri` adapter and brains directly in headless .NET tests; Hamr is for live rendered playtesting, visual audits, and agentic exploration.
- **File-based IPC is not real-time.** Atomic `cmd_NNNN.json` / `state_NNNN.json` handshakes trade sub-millisecond RPC latency for zero socket-lifecycle bugs, trivial debugging, and self-contained replayable session folders.
- **Video muxing requires `ffmpeg` on `PATH`.** When video encoding is enabled with `VideoAndFrame` capture at startup, `HamrSession` probes `ffmpeg -version` and emits `"ffmpeg_probed": true` with the probed `"ffmpeg_available"` boolean in `ready.json`. When video probing is deferred (`DefaultCaptureMode` is `None`/`FrameOnly`, or `EnableVideoEncoding` is `false`), `ready.json` emits `"ffmpeg_probed": false, "ffmpeg_available": false` without spawning `ffmpeg`. If `ffmpeg` is absent (or `CaptureFramePng` returns `null` in headless mode), `HamrSession` degrades cleanly—`ready.json` reports `"ffmpeg_available": false` and steps still emit `state_NNNN.json` (and `frame_NNNN.png` when rendered).
- **Dependencies:** `GameCult.Hamr` targets `netstandard2.1` and depends only on `GameCult.Einherjar` and `System.Text.Json 8.0.5`.
