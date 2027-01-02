from __future__ import annotations

from collections import deque
from dataclasses import dataclass, field
import math
import threading
from typing import Any, Callable

DEFAULT_MAX_OBSERVATION_WEIGHT = 100.0
DEFAULT_MAX_OBSERVATIONS = 16_384


class ObservationFieldError(ValueError):
    """Raised when non-weight simulation observation fields are missing or malformed."""


class ObservationWeightError(ValueError):
    """Raised when an observation weight or resolved weight policy is invalid."""


def validate_observation_weight(
    raw_weight: Any,
    *,
    max_weight: float | None = DEFAULT_MAX_OBSERVATION_WEIGHT,
) -> float:
    """Validate an observation weight strictly, rejecting bool, None, non-numeric, overflow, non-finite, <= 0, and > max_weight."""
    if max_weight is not None:
        if isinstance(max_weight, bool) or not isinstance(max_weight, (int, float)):
            raise ObservationWeightError("max_weight must be finite and positive")
        try:
            max_value = float(max_weight)
        except OverflowError as exc:
            raise ObservationWeightError("max_weight must be finite and positive") from exc
        if not math.isfinite(max_value) or max_value <= 0.0:
            raise ObservationWeightError("max_weight must be finite and positive")
    else:
        max_value = None

    if isinstance(raw_weight, bool) or raw_weight is None or not isinstance(raw_weight, (int, float)):
        raise ObservationWeightError("Observation weight must be a finite positive number (not bool or None)")
    try:
        value = float(raw_weight)
    except OverflowError as exc:
        raise ObservationWeightError("Observation weight exceeds finite float range") from exc
    if not math.isfinite(value) or value <= 0.0:
        raise ObservationWeightError("Observation weight must be finite and positive")
    if max_value is not None and value > max_value:
        raise ObservationWeightError("Observation weight exceeds maximum allowed weight")
    return value


def validate_observation_fields(observation: dict[str, Any]) -> None:
    """Validate non-weight fields and slot delimiters on a simulation observation map."""
    if not isinstance(observation, dict):
        raise ObservationFieldError("Simulation observation must be a map")
    witness_id = str(observation.get("witnessRuntimeId") or "")
    shard_id = str(observation.get("shardId") or "")
    subject_id = str(observation.get("subjectId") or "")
    claim_kind = str(observation.get("claimKind") or "")
    claim_hash = str(observation.get("claimHash") or "")
    if not witness_id.strip():
        raise ObservationFieldError("Observation witnessRuntimeId must be non-empty")
    if not shard_id.strip():
        raise ObservationFieldError("Observation shardId must be non-empty")
    if not subject_id.strip():
        raise ObservationFieldError("Observation subjectId must be non-empty")
    if not claim_kind.strip():
        raise ObservationFieldError("Observation claimKind must be non-empty")
    if not claim_hash.strip():
        raise ObservationFieldError("Observation claimHash must be non-empty")
    if "\x1f" in shard_id or "\x1f" in subject_id or "\x1f" in claim_kind:
        raise ObservationFieldError("Observation slot identifiers cannot contain U+001F")


def validate_observation_dict(
    observation: dict[str, Any],
    *,
    max_weight: float | None = DEFAULT_MAX_OBSERVATION_WEIGHT,
) -> float:
    """Validate an observation mapping's required fields, slot delimiters, and weight admissibility."""
    validate_observation_fields(observation)
    raw_weight = observation["weight"] if "weight" in observation else 1.0
    return validate_observation_weight(raw_weight, max_weight=max_weight)


def enforce_observation_weight(
    observation_or_message: dict[str, Any] | "CultNetSimulationObservation",
    *,
    max_weight: float = DEFAULT_MAX_OBSERVATION_WEIGHT,
    weight_resolver: Callable[[dict[str, Any] | "CultNetSimulationObservation", Any | None], float] | None = None,
    peer: Any | None = None,
) -> dict[str, Any]:
    """Validate fields/weight, snapshot an isolated wire dict, and enforce server-resolved weight (anti-TOCTOU)."""
    if isinstance(observation_or_message, CultNetSimulationObservation):
        snapshot = observation_or_message.to_wire()
        validate_observation_dict(snapshot, max_weight=max_weight)
        resolver_input: dict[str, Any] | CultNetSimulationObservation = CultNetSimulationObservation.from_wire(
            snapshot,
            max_weight=max_weight,
        )
    elif isinstance(observation_or_message, dict):
        raw_obs = observation_or_message.get("observation", observation_or_message)
        if not isinstance(raw_obs, dict):
            raise ObservationFieldError("Simulation observation must be a map")
        obs_copy = dict(raw_obs)
        validate_observation_dict(obs_copy, max_weight=max_weight)
        snapshot = CultNetSimulationObservation.from_wire(obs_copy, max_weight=max_weight).to_wire()
        if "observation" in observation_or_message:
            resolver_input = {
                **{k: v for k, v in observation_or_message.items() if k != "observation"},
                "observation": dict(snapshot),
            }
        else:
            resolver_input = dict(snapshot)
    else:
        raise ObservationFieldError("Simulation observation must be a map or CultNetSimulationObservation")

    client_weight = float(snapshot["weight"])
    if weight_resolver is not None:
        resolved_raw = weight_resolver(resolver_input, peer)
        resolved_weight = validate_observation_weight(resolved_raw, max_weight=max_weight)
    else:
        resolved_weight = validate_observation_weight(1.0, max_weight=max_weight)
    if client_weight > resolved_weight:
        raise ObservationWeightError(
            f"Observation weight {client_weight} exceeds server-resolved weight {resolved_weight}"
        )
    return dict(snapshot)


@dataclass(frozen=True)
class CultNetSimulationObservation:
    witness_runtime_id: str
    shard_id: str
    shard_epoch: int
    frame: int
    subject_id: str
    claim_kind: str
    claim_hash: str
    claim_summary: str | None = None
    weight: float = 1.0
    observed_at: str = ""

    @classmethod
    def from_wire(
        cls,
        value: dict[str, Any],
        *,
        max_weight: float | None = DEFAULT_MAX_OBSERVATION_WEIGHT,
    ) -> "CultNetSimulationObservation":
        observation = value.get("observation", value)
        if not isinstance(observation, dict):
            raise ValueError("CultNet simulation observation must be a map")
        raw_weight = observation["weight"] if "weight" in observation else 1.0
        weight = validate_observation_weight(raw_weight, max_weight=max_weight)
        return cls(
            witness_runtime_id=str(observation.get("witnessRuntimeId") or ""),
            shard_id=str(observation.get("shardId") or ""),
            shard_epoch=int(observation.get("shardEpoch") or 0),
            frame=int(observation.get("frame") or 0),
            subject_id=str(observation.get("subjectId") or ""),
            claim_kind=str(observation.get("claimKind") or ""),
            claim_hash=str(observation.get("claimHash") or ""),
            claim_summary=_optional_string(observation.get("claimSummary")),
            weight=weight,
            observed_at=str(observation.get("observedAt") or ""),
        )

    def to_wire(self) -> dict[str, Any]:
        wire: dict[str, Any] = {
            "witnessRuntimeId": self.witness_runtime_id,
            "shardId": self.shard_id,
            "shardEpoch": self.shard_epoch,
            "frame": self.frame,
            "subjectId": self.subject_id,
            "claimKind": self.claim_kind,
            "claimHash": self.claim_hash,
            "weight": self.weight,
            "observedAt": self.observed_at,
        }
        if self.claim_summary is not None:
            wire["claimSummary"] = self.claim_summary
        return wire

    def to_message_wire(self, *, message_id: str) -> dict[str, Any]:
        return {
            "schemaVersion": "cultnet.simulation_observation.v0",
            "messageId": message_id,
            "observation": self.to_wire(),
        }


@dataclass(frozen=True)
class CultNetSimulationConsensusCandidate:
    shard_id: str
    shard_epoch: int
    frame: int
    subject_id: str
    claim_kind: str
    claim_hash: str
    witness_count: int
    support_weight: float
    total_weight: float
    has_quorum: bool
    confidence: float
    message_id: str = ""
    claim_summary: str | None = None

    @classmethod
    def from_wire(cls, value: dict[str, Any]) -> "CultNetSimulationConsensusCandidate":
        if value.get("schemaVersion") != "cultnet.simulation_consensus_candidate.v0":
            raise ValueError(f"Expected cultnet.simulation_consensus_candidate.v0, received {value.get('schemaVersion')!r}")
        return cls(
            message_id=str(value.get("messageId") or ""),
            shard_id=str(value.get("shardId") or ""),
            shard_epoch=int(value.get("shardEpoch") or 0),
            frame=int(value.get("frame") or 0),
            subject_id=str(value.get("subjectId") or ""),
            claim_kind=str(value.get("claimKind") or ""),
            claim_hash=str(value.get("claimHash") or ""),
            claim_summary=_optional_string(value.get("claimSummary")),
            witness_count=int(value.get("witnessCount") or 0),
            support_weight=float(value.get("supportWeight") or 0.0),
            total_weight=float(value.get("totalWeight") or 0.0),
            has_quorum=value.get("hasQuorum") is True,
            confidence=float(value.get("confidence") or 0.0),
        )

    def to_wire(self) -> dict[str, Any]:
        return {
            "schemaVersion": "cultnet.simulation_consensus_candidate.v0",
            "messageId": self.message_id,
            "shardId": self.shard_id,
            "shardEpoch": self.shard_epoch,
            "frame": self.frame,
            "subjectId": self.subject_id,
            "claimKind": self.claim_kind,
            "claimHash": self.claim_hash,
            "claimSummary": self.claim_summary,
            "witnessCount": self.witness_count,
            "supportWeight": self.support_weight,
            "totalWeight": self.total_weight,
            "hasQuorum": self.has_quorum,
            "confidence": self.confidence,
        }


@dataclass(frozen=True)
class CultNetSimulationConsensusOptions:
    minimum_witnesses: int = 1
    minimum_weight: float = 1.0
    quorum_ratio: float = 0.5
    max_observation_weight: float = DEFAULT_MAX_OBSERVATION_WEIGHT
    max_observations: int = DEFAULT_MAX_OBSERVATIONS


@dataclass
class CultNetSimulationConsensus:
    options: CultNetSimulationConsensusOptions = field(default_factory=CultNetSimulationConsensusOptions)

    def __post_init__(self) -> None:
        validate_observation_weight(self.options.max_observation_weight, max_weight=None)
        if (
            isinstance(self.options.max_observations, bool)
            or not isinstance(self.options.max_observations, int)
            or self.options.max_observations <= 0
        ):
            raise ValueError("max_observations must be a positive integer")

    def build_candidate_objects(
        self,
        observations: list[dict[str, Any] | CultNetSimulationObservation],
    ) -> list[CultNetSimulationConsensusCandidate]:
        normalized = [_raw_observation_wire(observation) for observation in observations]
        clean = _dedupe_observations(
            [
                observation
                for observation in normalized
                if _is_valid_observation(observation, self.options.max_observation_weight)
            ],
            self.options.max_observation_weight,
        )
        groups: dict[tuple[str, int, int, str, str], list[dict[str, Any]]] = {}
        for observation in clean:
            groups.setdefault(_subject_key(observation), []).append(observation)
        return [
            self._build_candidate(group)
            for _, group in sorted(groups.items(), key=lambda item: item[0])
        ]

    def build_candidates(self, observations: list[dict[str, Any] | CultNetSimulationObservation]) -> list[dict[str, Any]]:
        return [candidate.to_wire() for candidate in self.build_candidate_objects(observations)]

    def _build_candidate(self, observations: list[dict[str, Any]]) -> CultNetSimulationConsensusCandidate:
        max_weight = self.options.max_observation_weight
        weights = [_weight_of(observation, max_weight) for observation in observations]
        peak_weight = max(weights) if weights else 0.0
        raw_total_weight = sum(weights)
        normalized_total_weight = (
            sum(w / peak_weight for w in weights) if peak_weight > 0.0 else 0.0
        )
        claim_groups: dict[str, list[dict[str, Any]]] = {}
        for observation in observations:
            claim_groups.setdefault(str(observation.get("claimHash") or ""), []).append(observation)

        def _group_scores(group: list[dict[str, Any]]) -> tuple[float, float]:
            group_weights = [_weight_of(obs, max_weight) for obs in group]
            raw = sum(group_weights)
            normalized = (
                sum(w / peak_weight for w in group_weights) if peak_weight > 0.0 else 0.0
            )
            return (raw, normalized)

        claim_hash, best_observations = sorted(
            claim_groups.items(),
            key=lambda item: (-_group_scores(item[1])[1], item[0]),
        )[0]
        first = sorted(best_observations, key=lambda observation: str(observation.get("witnessRuntimeId") or ""))[0]
        raw_support_weight, normalized_support_weight = _group_scores(best_observations)
        witness_count = len({str(observation.get("witnessRuntimeId") or "") for observation in best_observations})
        confidence = (
            0.0
            if normalized_total_weight <= 0.0
            else normalized_support_weight / normalized_total_weight
        )
        report_normalized = math.isinf(raw_total_weight) or math.isinf(raw_support_weight)
        support_weight = normalized_support_weight if report_normalized else raw_support_weight
        total_weight = normalized_total_weight if report_normalized else raw_total_weight
        return CultNetSimulationConsensusCandidate(
            shard_id=str(first.get("shardId") or ""),
            shard_epoch=int(first.get("shardEpoch") or 0),
            frame=int(first.get("frame") or 0),
            subject_id=str(first.get("subjectId") or ""),
            claim_kind=str(first.get("claimKind") or ""),
            claim_hash=claim_hash,
            claim_summary=_optional_string(first.get("claimSummary")),
            witness_count=witness_count,
            support_weight=support_weight,
            total_weight=total_weight,
            has_quorum=(
                witness_count >= self.options.minimum_witnesses
                and raw_support_weight >= self.options.minimum_weight
                and normalized_total_weight > 0.0
                and confidence >= self.options.quorum_ratio
            ),
            confidence=confidence,
        )


@dataclass
class CultNetSimulationObservationHub:
    options: CultNetSimulationConsensusOptions = field(default_factory=CultNetSimulationConsensusOptions)
    observations: deque[dict[str, Any]] = field(default_factory=deque)
    max_observations: int | None = None

    def __post_init__(self) -> None:
        self._lock = threading.Lock()
        self._consensus = CultNetSimulationConsensus(self.options)
        resolved_max = self.options.max_observations if self.max_observations is None else self.max_observations
        if (
            isinstance(resolved_max, bool)
            or not isinstance(resolved_max, int)
            or resolved_max <= 0
        ):
            raise ValueError("max_observations must be a positive integer")
        self.max_observations = resolved_max
        if not isinstance(self.observations, deque):
            self.observations = deque(self.observations)
        while len(self.observations) > resolved_max:
            self.observations.popleft()
        self._candidate_subscribers: list[Callable[[CultNetSimulationConsensusCandidate], None]] = []

    def watch_candidates(
        self,
        callback: Callable[[CultNetSimulationConsensusCandidate], None],
    ) -> Callable[[], None]:
        with self._lock:
            self._candidate_subscribers.append(callback)

        def unsubscribe() -> None:
            with self._lock:
                if callback in self._candidate_subscribers:
                    self._candidate_subscribers.remove(callback)

        return unsubscribe

    def submit_candidate_objects(
        self,
        observation_or_message: dict[str, Any] | CultNetSimulationObservation,
    ) -> list[CultNetSimulationConsensusCandidate]:
        observation = _observation_wire(
            observation_or_message,
            max_weight=self.options.max_observation_weight,
        )
        validate_observation_dict(
            observation,
            max_weight=self.options.max_observation_weight,
        )
        stored = dict(observation)
        with self._lock:
            max_retained = self.max_observations if self.max_observations is not None else DEFAULT_MAX_OBSERVATIONS
            if (
                isinstance(max_retained, bool)
                or not isinstance(max_retained, int)
                or max_retained <= 0
            ):
                raise ValueError("max_observations must be a positive integer")
            while len(self.observations) >= max_retained:
                self.observations.popleft()
            self.observations.append(stored)
            snapshot = [dict(item) for item in self.observations]
            subscribers = list(self._candidate_subscribers)
        candidates = [
            candidate
            for candidate in self._consensus.build_candidate_objects(snapshot)
            if _candidate_matches_observation(candidate.to_wire(), stored)
        ]
        for candidate in candidates:
            for callback in subscribers:
                callback(candidate)
        return candidates

    def submit(self, observation_or_message: dict[str, Any] | CultNetSimulationObservation) -> list[dict[str, Any]]:
        return [candidate.to_wire() for candidate in self.submit_candidate_objects(observation_or_message)]


def _raw_observation_wire(observation_or_message: dict[str, Any] | CultNetSimulationObservation) -> dict[str, Any]:
    if isinstance(observation_or_message, CultNetSimulationObservation):
        return observation_or_message.to_wire()
    if not isinstance(observation_or_message, dict):
        raise ValueError("Simulation observation must be a map")
    observation = observation_or_message.get("observation", observation_or_message)
    if not isinstance(observation, dict):
        raise ValueError("Simulation observation must be a map")
    return dict(observation)


def _observation_wire(
    observation_or_message: dict[str, Any] | CultNetSimulationObservation,
    *,
    max_weight: float | None = DEFAULT_MAX_OBSERVATION_WEIGHT,
) -> dict[str, Any]:
    if isinstance(observation_or_message, CultNetSimulationObservation):
        wire = observation_or_message.to_wire()
        validate_observation_weight(wire["weight"], max_weight=max_weight)
        return wire
    if not isinstance(observation_or_message, dict):
        raise ValueError("Simulation observation must be a map")
    observation = observation_or_message.get("observation", observation_or_message)
    if not isinstance(observation, dict):
        raise ValueError("Simulation observation must be a map")
    return CultNetSimulationObservation.from_wire(observation, max_weight=max_weight).to_wire()


def _dedupe_observations(
    observations: list[dict[str, Any]],
    max_weight: float = DEFAULT_MAX_OBSERVATION_WEIGHT,
) -> list[dict[str, Any]]:
    groups: dict[tuple[str, str, int, int, str, str], list[dict[str, Any]]] = {}
    for observation in observations:
        groups.setdefault(_dedupe_key(observation), []).append(observation)
    return [
        sorted(group, key=lambda observation: (-_weight_of(observation, max_weight), str(observation.get("witnessRuntimeId") or "")))[0]
        for _, group in sorted(groups.items(), key=lambda item: item[0])
    ]


def _is_valid_observation(
    observation: dict[str, Any],
    max_weight: float = DEFAULT_MAX_OBSERVATION_WEIGHT,
) -> bool:
    try:
        validate_observation_dict(observation, max_weight=max_weight)
        return True
    except ValueError:
        return False


def _weight_of(
    observation: dict[str, Any],
    max_weight: float = DEFAULT_MAX_OBSERVATION_WEIGHT,
) -> float:
    raw = observation["weight"] if "weight" in observation else 1.0
    try:
        return validate_observation_weight(raw, max_weight=max_weight)
    except ValueError:
        return 0.0


def _dedupe_key(observation: dict[str, Any]) -> tuple[str, str, int, int, str, str]:
    return (
        str(observation.get("witnessRuntimeId") or ""),
        str(observation.get("shardId") or ""),
        int(observation.get("shardEpoch") or 0),
        int(observation.get("frame") or 0),
        str(observation.get("subjectId") or ""),
        str(observation.get("claimKind") or ""),
    )


def _subject_key(observation: dict[str, Any]) -> tuple[str, int, int, str, str]:
    return (
        str(observation.get("shardId") or ""),
        int(observation.get("shardEpoch") or 0),
        int(observation.get("frame") or 0),
        str(observation.get("subjectId") or ""),
        str(observation.get("claimKind") or ""),
    )


def _candidate_matches_observation(candidate: dict[str, Any], observation: dict[str, Any]) -> bool:
    return (
        candidate.get("shardId") == observation.get("shardId")
        and candidate.get("shardEpoch") == observation.get("shardEpoch")
        and candidate.get("frame") == observation.get("frame")
        and candidate.get("subjectId") == observation.get("subjectId")
        and candidate.get("claimKind") == observation.get("claimKind")
    )


def _optional_string(value: Any) -> str | None:
    if value is None:
        return None
    text = str(value)
    return text if text else None
