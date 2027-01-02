#!/usr/bin/env python3
"""Drive one chunked pause-step-record-act cycle for a GameCult.Hamr host."""

from __future__ import annotations

import argparse
import json
import math
import os
import re
import stat
import sys
import time
from pathlib import Path

INTENT_CHOICES = (
    "hold",
    "move_to",
    "engage_target",
    "attack_structure",
    "loot_nearest",
    "retreat_and_repair",
    "orbit_or_flank",
    "interact_objective",
)


_SEAT_ID_RE = re.compile(r"^[A-Za-z0-9_-]{1,32}$")
_WINDOWS_RESERVED_DEVICE_RE = re.compile(r"^(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$", re.IGNORECASE)
_MAX_SCHEMA_BYTES = 4 * 1024 * 1024


def _validate_seat_id(seat_id: str) -> str:
    if not _SEAT_ID_RE.fullmatch(seat_id) or _WINDOWS_RESERVED_DEVICE_RE.fullmatch(seat_id):
        raise ValueError(
            f"Invalid --seat '{seat_id}'; must match ^[A-Za-z0-9_-]{{1,32}}$ and not be a Windows reserved device name"
        )
    return seat_id


def _next_step_index(target_dir: Path) -> int:
    highest = 0
    for pattern, regex in (
        ("state_*.json", r"state_(\d+)\.json"),
        ("cmd_*.json", r"cmd_(\d+)\.json"),
    ):
        for p in target_dir.glob(pattern):
            m = re.fullmatch(regex, p.name)
            if m:
                highest = max(highest, int(m.group(1)))
    return highest + 1


def _check_prior_terminal_state(state_path: Path) -> str | None:
    m = re.fullmatch(r"state_(\d+)\.json", state_path.name)
    if not m:
        return None
    target_step = int(m.group(1))
    best_step = -1
    best_path: Path | None = None
    for p in state_path.parent.glob("state_*.json"):
        pm = re.fullmatch(r"state_(\d+)\.json", p.name)
        if pm:
            step = int(pm.group(1))
            if step < target_step and step > best_step:
                best_step = step
                best_path = p
    if best_path is None:
        return None
    try:
        prev = json.loads(best_path.read_text(encoding="utf-8-sig"))
    except (OSError, json.JSONDecodeError, UnicodeDecodeError):
        return None
    if not isinstance(prev, dict):
        return None
    seat_status = str(prev.get("seat_status") or "").lower()
    if prev.get("quit") is True or seat_status in ("forfeited", "quit"):
        return (
            f"Session/seat already terminated at {best_path.name} "
            f"(quit={prev.get('quit')}, seat_status={prev.get('seat_status')!r}); "
            f"{state_path.name} will never arrive."
        )
    return None


def _read_bounded_json(path: Path, max_bytes: int | None) -> dict:
    if path.is_symlink():
        raise ValueError(f"Refusing symlink JSON path: {path}")
    if max_bytes is not None:
        if not path.is_file():
            raise ValueError(f"Expected regular file for JSON path: {path}")
        open_flags = (
            os.O_RDONLY
            | getattr(os, "O_BINARY", 0)
            | getattr(os, "O_NOFOLLOW", 0)
            | getattr(os, "O_NONBLOCK", 0)
        )
        fd = os.open(os.fspath(path), open_flags)
        try:
            st = os.fstat(fd)
            if not stat.S_ISREG(st.st_mode):
                raise ValueError(f"Expected regular file for JSON path: {path}")
        except BaseException:
            os.close(fd)
            raise
        with os.fdopen(fd, "rb") as f:
            raw_bytes = f.read(max_bytes + 1)
        if len(raw_bytes) > max_bytes:
            raise ValueError(f"JSON file '{path}' exceeds maximum size of {max_bytes} bytes")
        parsed = json.loads(raw_bytes.decode("utf-8-sig"))
    else:
        parsed = json.loads(path.read_text(encoding="utf-8-sig"))
    if isinstance(parsed, dict):
        return parsed
    raise ValueError(f"Expected JSON object, got {type(parsed).__name__}")


def _wait_json(path: Path, timeout_s: float, max_bytes: int | None = None) -> dict:
    deadline = time.monotonic() + timeout_s
    bad_since: float | None = None
    bad_count = 0
    last_err = ""
    while True:
        if path.is_symlink():
            raise ValueError(f"Refusing symlink JSON path: {path}")
        if path.is_file():
            try:
                return _read_bounded_json(path, max_bytes)
            except (OSError, json.JSONDecodeError, UnicodeDecodeError, ValueError) as exc:
                last_err = str(exc)
            now = time.monotonic()
            if bad_since is None:
                bad_since = now
            bad_count += 1
            if bad_count >= 10 and (now - bad_since) >= min(0.5, max(0.0, timeout_s)):
                raise ValueError(f"Persistent invalid JSON in {path}: {last_err}")
        elif path.exists():
            raise ValueError(f"Expected regular file for JSON path: {path}")
        else:
            bad_since = None
            bad_count = 0
            terminal_msg = _check_prior_terminal_state(path)
            if terminal_msg is not None:
                raise RuntimeError(terminal_msg)
        if time.monotonic() >= deadline:
            break
        time.sleep(0.05)
    raise TimeoutError(f"Timed out after {timeout_s:.1f}s waiting for {path}")


def _write_json_atomic(path: Path, payload: dict) -> None:
    text = json.dumps(payload, indent=2, allow_nan=False) + "\n"
    tmp = path.parent / f"{path.name}.{os.getpid()}.{id(payload)}.tmp"
    max_attempts = 6
    try:
        for attempt in range(max_attempts):
            try:
                tmp.write_text(text, encoding="utf-8")
                os.replace(tmp, path)
                return
            except PermissionError:
                if attempt + 1 >= max_attempts:
                    raise
                time.sleep(0.01)
    finally:
        try:
            if tmp.exists():
                tmp.unlink()
        except OSError:
            pass


def _validate_finite(name: str, val: float | None) -> float | None:
    if val is None:
        return None
    f = float(val)
    if not math.isfinite(f):
        raise ValueError(f"--{name} must be finite, got {val!r}")
    return f


def _validate_vec(name: str, vals: list[float] | None) -> list[float] | None:
    if vals is None:
        return None
    if len(vals) not in (2, 3):
        raise ValueError(f"--{name} requires 2 (X Z) or 3 (X Y Z) coordinates, got {len(vals)}")
    out: list[float] = []
    for v in vals:
        f = float(v)
        if not math.isfinite(f):
            raise ValueError(f"--{name} coordinates must be finite, got {v!r}")
        out.append(f)
    return out


def main() -> int:
    ap = argparse.ArgumentParser(description="Send one command step to a GameCult.Hamr session.")
    dir_group = ap.add_mutually_exclusive_group(required=True)
    dir_group.add_argument("--session-dir", default=None, help="Session directory containing ready.json / cmd_NNNN.json")
    dir_group.add_argument("--seat-dir", default=None, help="Direct sandboxed per-seat directory (<session-dir>/seats/<seat_id>)")
    ap.add_argument("--seat", default=None, help="Seat identifier inside a multi-seat --session-dir (resolves to <session-dir>/seats/<seat>)")
    ap.add_argument("--list-seats", action="store_true", help="Print the seats array from root ready.json and exit 0")
    ap.add_argument("--schema", action="store_true", help="Print session schema.json from ready.json and exit 0 without advancing step")
    ap.add_argument("--step", type=int, default=None, help="Explicit 1-based step index (default: auto)")
    ap.add_argument("--cmd-json", default=None, help="Raw JSON command object")
    ap.add_argument("--cmd-file", default=None, help="Path to JSON command file")

    ap.add_argument("--mode", choices=("intent", "brain", "raw", "policy"), default=None, help="Execution mode")
    ap.add_argument("--intent", choices=INTENT_CHOICES, default=None, help="Tactical intent kind")
    ap.add_argument("--target-handle", type=int, default=None, help="Target contact handle (ulong)")
    ap.add_argument("--pos", type=float, nargs="+", default=None, metavar="COORD", help="Target world position: X Y Z (or X Z)")
    ap.add_argument("--affordance", default=None, help="Canonical affordance wire name resolved by host ontology")
    ap.add_argument("--brain", default=None, help="Registered brain ID or architecture (e.g., goap, utility, behaviortree)")
    ap.add_argument("--policy-json", default=None, help="Reactive policy DSL JSON object string")
    ap.add_argument("--policy-file", default=None, help="Path to reactive policy DSL JSON file")
    ap.add_argument("--policy-py", default=None, help="Path to reactive policy Pythonic DSL file")
    ap.add_argument("--break-when", action="append", default=None, help="Early-exit break_when expression (level-triggered default) or JSON rule object (repeatable, <= 8)")
    ap.add_argument("--break-when-edge", action="append", default=None, help="Early-exit rising-edge break_when expression (emits {when, on_edge: true}; repeatable)")

    # Raw physics probe escape hatch
    ap.add_argument("--throttle", type=float, default=None, help="Raw forward throttle [-1, 1]")
    ap.add_argument("--steer", type=float, default=None, help="Raw steer axis [-1, 1]")
    ap.add_argument("--strafe", type=float, default=None, help="Raw strafe axis [-1, 1]")
    ap.add_argument("--vertical", type=float, default=None, help="Raw vertical thrust [-1, 1]")
    ap.add_argument("--fire", action="store_true", help="Raw primary fire trigger")
    ap.add_argument("--boost", action="store_true", help="Raw boost auxiliary action flag")

    # Test-only DevOps (applied via IHamrHost.ApplyDevOp, never IEinheri)
    ap.add_argument("--teleport", type=float, nargs="+", default=None, metavar="COORD", help="DevOp teleport: X Y Z (or X Z)")
    ap.add_argument("--swap-archetype", default=None, help="DevOp archetype/hull swap identifier")
    ap.add_argument("--reset", action="store_true", help="DevOp actor/world reset")
    ap.add_argument("--custom-op", default=None, help="DevOp custom operation name")
    ap.add_argument("--custom-payload", default=None, help="DevOp custom payload string")

    # Window & camera controls
    ap.add_argument("--duration", type=float, default=None, help="Simulated duration in seconds")
    ap.add_argument("--auto-hold", action="store_true", help="Hold across shorter peer windows until this seat's own duration elapses or an alert/interrupt wakes it")
    ap.add_argument("--auto-hold-until", type=float, default=None, help="Absolute sim_time_s target to hold until across peer windows (mutually exclusive with --duration)")
    ap.add_argument("--capture-fps", type=float, default=None, help="Capture FPS (default 10)")
    capture_group = ap.add_mutually_exclusive_group()
    capture_group.add_argument(
        "--capture",
        choices=("none", "frame_only", "video_and_frame"),
        default=None,
        help="Visual capture mode for this step",
    )
    capture_group.add_argument(
        "--no-capture",
        "--headless-telemetry",
        dest="no_capture",
        action="store_true",
        help="Shorthand for --capture none (visionless telemetry)",
    )
    capture_group.add_argument(
        "--no-video",
        action="store_true",
        help="Shorthand for --capture frame_only (1 end PNG, skip FFmpeg)",
    )
    ap.add_argument("--look-yaw-deg", type=float, default=None, help="Camera yaw override in degrees")
    ap.add_argument("--look-pitch-deg", type=float, default=None, help="Camera pitch override in degrees")
    ap.add_argument("--camera-mode", default=None, help="Host camera mode override")
    ap.add_argument("--quit", action="store_true", help="Request clean host exit after this step")
    ap.add_argument("--timeout", type=float, default=60.0, help="Wait timeout in seconds")
    args = ap.parse_args()

    pos = _validate_vec("pos", args.pos)
    teleport = _validate_vec("teleport", args.teleport)
    _validate_finite("duration", args.duration)
    _validate_finite("auto-hold-until", args.auto_hold_until)
    _validate_finite("capture-fps", args.capture_fps)
    _validate_finite("look-yaw-deg", args.look_yaw_deg)
    _validate_finite("look-pitch-deg", args.look_pitch_deg)
    _validate_finite("throttle", args.throttle)
    _validate_finite("steer", args.steer)
    _validate_finite("strafe", args.strafe)
    _validate_finite("vertical", args.vertical)
    _validate_finite("timeout", args.timeout)
    if args.timeout < 0:
        print(f"Error: --timeout must be non-negative, got {args.timeout}.", file=sys.stderr)
        return 2
    if args.step is not None and args.step <= 0:
        print(f"Error: --step must be >= 1, got {args.step}.", file=sys.stderr)
        return 2
    if args.target_handle is not None and (args.target_handle < 0 or args.target_handle > 0xFFFFFFFFFFFFFFFF):
        print(f"Error: --target-handle must be a uint64 in [0, 18446744073709551615], got {args.target_handle}.", file=sys.stderr)
        return 2

    if args.seat_dir is not None:
        if args.seat is not None:
            print("Error: --seat cannot be combined with --seat-dir.", file=sys.stderr)
            return 2
        if args.list_seats:
            print("Error: --list-seats requires --session-dir (root manifest), not --seat-dir.", file=sys.stderr)
            return 2
        target_dir = Path(args.seat_dir).resolve()
        if not target_dir.is_dir():
            print(f"Error: seat directory '{target_dir}' does not exist.", file=sys.stderr)
            return 2
    else:
        session_dir = Path(args.session_dir).resolve()
        if args.list_seats:
            if not session_dir.is_dir():
                print(f"Error: session directory '{session_dir}' does not exist.", file=sys.stderr)
                return 2
            root_ready = _wait_json(session_dir / "ready.json", args.timeout)
            seats = root_ready.get("seats") if isinstance(root_ready.get("seats"), list) else []
            print(json.dumps(seats, indent=2))
            return 0
        if args.seat is not None:
            seat_id = _validate_seat_id(args.seat)
            target_dir = session_dir / "seats" / seat_id
            if not target_dir.is_dir():
                root_ready_path = session_dir / "ready.json"
                avail_hint = ""
                if root_ready_path.is_file():
                    try:
                        root_ready = json.loads(root_ready_path.read_text(encoding="utf-8-sig"))
                        if isinstance(root_ready, dict) and isinstance(root_ready.get("seats"), list):
                            avail = [s.get("seat_id", "?") for s in root_ready["seats"] if isinstance(s, dict)]
                            avail_hint = f" (available: {', '.join(avail)})"
                    except (OSError, json.JSONDecodeError, UnicodeDecodeError):
                        pass
                print(f"Error: seat directory '{target_dir}' does not exist{avail_hint}.", file=sys.stderr)
                return 2
        else:
            if not session_dir.is_dir():
                print(f"Error: session directory '{session_dir}' does not exist.", file=sys.stderr)
                return 2
            target_dir = session_dir

    ready = _wait_json(target_dir / "ready.json", args.timeout)

    if args.schema:
        schema_path_raw = ready.get("schema_path")
        local_schema = target_dir / "schema.json"
        schema_path = local_schema
        if isinstance(schema_path_raw, str) and schema_path_raw:
            has_drive = (
                len(schema_path_raw) >= 2
                and schema_path_raw[0].isascii()
                and schema_path_raw[0].isalpha()
                and schema_path_raw[1] == ":"
            )
            raw_no_drive = schema_path_raw[2:] if has_drive else schema_path_raw
            if ":" not in raw_no_drive and "\0" not in schema_path_raw:
                resolved_root = target_dir.resolve()
                raw_candidate = Path(schema_path_raw)
                if not raw_candidate.is_absolute():
                    raw_candidate = target_dir / raw_candidate
                try:
                    candidate = raw_candidate.resolve()
                    candidate.relative_to(resolved_root)
                    is_contained = candidate != resolved_root
                except (OSError, ValueError):
                    is_contained = False
                if (
                    is_contained
                    and not raw_candidate.is_symlink()
                    and not candidate.is_symlink()
                    and candidate.is_file()
                ):
                    schema_path = candidate
        schema = _wait_json(schema_path, args.timeout, max_bytes=_MAX_SCHEMA_BYTES)
        print(json.dumps(schema, indent=2))
        return 0

    if ready.get("is_multi_seat") and isinstance(ready.get("seats"), list):
        avail = [s.get("seat_id", "?") for s in ready["seats"] if isinstance(s, dict)]
        print(
            f"Error: '{target_dir}' is a multi-seat session root. Pass --seat <seat_id> "
            f"(available: {', '.join(avail)}) or target a seat directory with --seat-dir.",
            file=sys.stderr,
        )
        return 2

    if args.cmd_file:
        cmd = json.loads(Path(args.cmd_file).read_text(encoding="utf-8-sig"))
    elif args.cmd_json:
        cmd = json.loads(args.cmd_json)
    else:
        cmd = {}
    if not isinstance(cmd, dict):
        raise ValueError("Command JSON root must be an object")

    has_policy_flags = bool(args.policy_json or args.policy_file or args.policy_py)
    has_raw_flags = any(
        v is not None for v in (args.throttle, args.steer, args.strafe, args.vertical)
    ) or args.fire or args.boost
    has_intent_flags = any(
        v is not None for v in (args.intent, args.target_handle, pos, args.affordance)
    )

    if sum(bool(x) for x in (args.policy_json, args.policy_file, args.policy_py)) > 1:
        raise ValueError("Cannot combine --policy-py, --policy-file, and --policy-json")

    if args.policy_py and cmd.get("policy") is not None:
        raise ValueError("Cannot combine --policy-py with 'policy' in --cmd-json/--cmd-file")
    if (args.policy_file or args.policy_json) and cmd.get("policy_source") is not None:
        raise ValueError("Cannot combine --policy-file/--policy-json with 'policy_source' in --cmd-json/--cmd-file")

    if args.policy_file:
        cmd["policy"] = json.loads(Path(args.policy_file).read_text(encoding="utf-8-sig"))
    elif args.policy_json:
        cmd["policy"] = json.loads(args.policy_json)
    elif args.policy_py:
        cmd["policy_source"] = Path(args.policy_py).read_text(encoding="utf-8-sig")

    if cmd.get("policy") is not None and cmd.get("policy_source") is not None:
        raise ValueError("Command cannot specify both 'policy' and 'policy_source'")

    if args.break_when or args.break_when_edge:
        existing_breaks = cmd.get("break_when")
        if existing_breaks is None:
            break_list: list = []
        elif isinstance(existing_breaks, list):
            break_list = list(existing_breaks)
        else:
            break_list = [existing_breaks]
        for entry in args.break_when or []:
            stripped = entry.strip()
            if stripped.startswith("{"):
                break_list.append(json.loads(stripped))
            elif stripped.startswith("["):
                parsed_list = json.loads(stripped)
                if isinstance(parsed_list, list):
                    break_list.extend(parsed_list)
                else:
                    break_list.append(parsed_list)
            else:
                break_list.append(entry)
        for edge_expr in args.break_when_edge or []:
            break_list.append({"when": edge_expr, "on_edge": True})
        cmd["break_when"] = break_list

    if args.mode is not None:
        cmd["mode"] = args.mode
    elif "mode" not in cmd:
        if has_policy_flags:
            cmd["mode"] = "policy"
        elif has_raw_flags and not has_intent_flags and args.brain is None:
            cmd["mode"] = "raw"
        elif args.brain is not None:
            cmd["mode"] = "brain"
        elif has_intent_flags:
            cmd["mode"] = "intent"

    if args.brain is not None:
        cmd["brain_id"] = args.brain

    if has_intent_flags:
        intent = cmd.get("intent") if isinstance(cmd.get("intent"), dict) else {}
        if args.intent is not None:
            intent["kind"] = args.intent
        if args.target_handle is not None:
            intent["target_handle"] = args.target_handle
        if pos is not None:
            intent["position"] = pos
        if args.affordance is not None:
            intent["affordance_name"] = args.affordance
        cmd["intent"] = intent

    if has_raw_flags or cmd.get("mode") == "raw":
        raw = cmd.get("raw") if isinstance(cmd.get("raw"), dict) else {}
        if args.throttle is not None:
            raw["throttle"] = args.throttle
        if args.steer is not None:
            raw["steer"] = args.steer
        if args.strafe is not None:
            raw["strafe"] = args.strafe
        if args.vertical is not None:
            raw["vertical"] = args.vertical
        if args.fire:
            raw["fire"] = True
            raw["primary_fire"] = 1.0
        if args.boost:
            raw["boost"] = True
            raw["action_mask"] = int(raw.get("action_mask") or 0) | 1
        cmd["raw"] = raw

    dev_ops = list(cmd.get("dev_ops") or [])
    if any(v is not None for v in (teleport, args.swap_archetype, args.custom_op, args.custom_payload)) or args.reset:
        op: dict = {}
        if teleport is not None:
            op["teleport"] = teleport
        if args.swap_archetype is not None:
            op["swap_archetype"] = args.swap_archetype
        if args.reset:
            op["reset"] = True
        if args.custom_op is not None:
            op["custom_op"] = args.custom_op
        if args.custom_payload is not None:
            op["custom_payload"] = args.custom_payload
        dev_ops.append(op)
    if dev_ops:
        cmd["dev_ops"] = dev_ops

    if args.auto_hold_until is not None and args.duration is not None:
        raise ValueError("Cannot combine --auto-hold-until with --duration")
    if args.auto_hold_until is not None and cmd.get("duration_s") is not None:
        raise ValueError("Cannot combine --auto-hold-until with 'duration_s' in --cmd-json/--cmd-file")
    if args.duration is not None and cmd.get("auto_hold_until_s") is not None:
        raise ValueError("Cannot combine --duration with 'auto_hold_until_s' in --cmd-json/--cmd-file")

    if args.auto_hold:
        cmd["auto_hold"] = True
    if args.auto_hold_until is not None:
        cmd["auto_hold_until_s"] = args.auto_hold_until

    if cmd.get("duration_s") is not None and cmd.get("auto_hold_until_s") is not None:
        raise ValueError("Command cannot specify both 'duration_s' and 'auto_hold_until_s'")

    has_auto_hold_until = cmd.get("auto_hold_until_s") is not None
    duration_s = 0.0 if (args.quit and args.duration is None and not has_auto_hold_until) else args.duration
    if duration_s is not None:
        cmd["duration_s"] = duration_s
    if args.capture_fps is not None:
        cmd["capture_fps"] = args.capture_fps
    if args.capture is not None:
        cmd["capture_mode"] = args.capture
    elif args.no_capture:
        cmd["capture_mode"] = "none"
    elif args.no_video:
        cmd["capture_mode"] = "frame_only"
    if args.look_yaw_deg is not None:
        cmd["look_yaw_deg"] = args.look_yaw_deg
    if args.look_pitch_deg is not None:
        cmd["look_pitch_deg"] = args.look_pitch_deg
    if args.camera_mode is not None:
        cmd["camera_mode"] = args.camera_mode
    if args.quit:
        cmd["quit"] = True

    step = args.step if args.step is not None else _next_step_index(target_dir)
    cmd_path = target_dir / f"cmd_{step:04d}.json"
    state_path = target_dir / f"state_{step:04d}.json"
    _write_json_atomic(cmd_path, cmd)
    state = _wait_json(state_path, args.timeout)

    if state.get("clip_path"):
        print(f"CLIP: {state['clip_path']}")
    if state.get("last_frame_path"):
        print(f"FRAME: {state['last_frame_path']}")
    print(json.dumps(state, indent=2))
    return 0


if __name__ == "__main__":
    sys.exit(main())
