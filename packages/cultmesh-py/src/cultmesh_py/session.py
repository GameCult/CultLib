from __future__ import annotations

import ipaddress
from collections import OrderedDict
from dataclasses import dataclass
from datetime import datetime
from typing import TYPE_CHECKING, Any, Callable
from urllib.parse import urlsplit

from cultcache_py.documents import DocumentDefinition
from cultnet_py import (
    CultNetAppliedRecord,
    CultNetClientAuthorityScope,
    CultNetRawClient,
    CultNetShardLogResponse,
    CultNetSimulationConsensusCandidate,
    CultNetSimulationObservation,
    CultNetSimulationConsensusOptions,
    CultNetSimulationObservationHub,
    validate_observation_weight,
)

from .node import CultMeshNode
from .node import CultMeshDatabaseChange
from .simulation import (
    CultMeshSimulationFact,
    CultMeshSimulationFactCommit,
    CultMeshSimulationFactCommitter,
    simulation_fact_document,
)
from cultnet_py.cultmesh_contracts import (
    CultMeshAuthorityLeaseCatalog,
    CultMeshPeerCard,
    CultMeshPeerCatalog,
    CultMeshVerseCatalog,
)

if TYPE_CHECKING:
    from .server import CultMeshLocalServer
    from .write_authority import CultMeshRemoteWriteAuthority


@dataclass(frozen=True)
class CultMeshPrediction:
    key: str
    schema_id: str
    document: DocumentDefinition[Any]
    value: Any
    had_previous_value: bool = False
    previous_value: Any | None = None


@dataclass(frozen=True)
class CultMeshSessionChange:
    schema_id: str
    record_key: str
    change_kind: str
    value: Any | None = None


class CultMeshAuthorityResolver:
    """Fail-closed authority lease resolver for CultMeshGameSession."""

    def __init__(
        self,
        leases: CultMeshAuthorityLeaseCatalog,
        *,
        require_verified_signatures: bool = True,
    ) -> None:
        self.leases = leases
        self.require_verified_signatures = require_verified_signatures

    def is_authorized(
        self,
        peer: CultMeshPeerCard,
        role: str,
        shard_id: str | None = None,
        at: datetime | None = None,
    ) -> bool:
        if self.require_verified_signatures and self.leases.signature_verifier is None:
            return False
        if not peer.authority_lease_id:
            return False
        if self.require_verified_signatures and not self.leases.is_verified(peer.authority_lease_id):
            return False
        return self.leases.is_authorized(peer, role, shard_id=shard_id, at=at)

    def require_authorized(
        self,
        peer: CultMeshPeerCard,
        role: str,
        shard_id: str | None = None,
        at: datetime | None = None,
    ) -> None:
        if not self.is_authorized(peer, role, shard_id=shard_id, at=at):
            raise PermissionError(
                f"Peer {peer.peer_id!r} is not authorized for role {role!r} in verse {peer.verse_id!r}"
            )


AuthorityResolver = CultMeshAuthorityResolver

DEFAULT_MAX_COMMITTED_FACT_IDS = 65_536


@dataclass
class CultMeshGameSessionOptions:
    verse_catalog: CultMeshVerseCatalog | None = None
    peer_catalog: CultMeshPeerCatalog | None = None
    authority_leases: CultMeshAuthorityLeaseCatalog | None = None
    authority_resolver: AuthorityResolver | None = None
    local_peer: CultMeshPeerCard | None = None
    require_verified_authority_leases: bool = True
    max_committed_fact_ids: int = DEFAULT_MAX_COMMITTED_FACT_IDS
    consensus_options: CultNetSimulationConsensusOptions | None = None
    client_authority_scopes: tuple[CultNetClientAuthorityScope, ...] = ()
    serve_verse_discovery: bool = True
    serve_peer_exchange: bool = True
    serve_simulation_observations: bool = True
    observation_weight_resolver: Callable[[dict[str, Any] | CultNetSimulationObservation, Any | None], float] | None = None


@dataclass
class CultMeshGameSession:
    node: CultMeshNode
    options: CultMeshGameSessionOptions | None = None

    def __post_init__(self) -> None:
        options = self.options or CultMeshGameSessionOptions()
        if options.max_committed_fact_ids <= 0:
            raise ValueError("max_committed_fact_ids must be greater than zero")
        self.verse_catalog = options.verse_catalog or CultMeshVerseCatalog()
        self.peer_catalog = options.peer_catalog or CultMeshPeerCatalog()
        self.local_peer = options.local_peer
        if options.authority_leases is not None:
            self.authority_leases = options.authority_leases
        else:
            self.authority_leases = CultMeshAuthorityLeaseCatalog(
                require_verified_signatures=options.require_verified_authority_leases,
            )
        self.authority_resolver = options.authority_resolver or AuthorityResolver(
            self.authority_leases,
            require_verified_signatures=options.require_verified_authority_leases,
        )
        self.observation_hub = CultNetSimulationObservationHub(
            options.consensus_options or CultNetSimulationConsensusOptions()
        )
        self.fact_committer = CultMeshSimulationFactCommitter(self.node)
        self._max_committed_fact_ids = options.max_committed_fact_ids
        self._committed_fact_ids: OrderedDict[str, str] = OrderedDict()
        self._client_authority_scopes = tuple(options.client_authority_scopes)
        self._predictions: dict[tuple[str, str], CultMeshPrediction] = {}
        self._serve_verse_discovery = options.serve_verse_discovery
        self._serve_peer_exchange = options.serve_peer_exchange
        self._serve_simulation_observations = options.serve_simulation_observations
        self._observation_weight_resolver = options.observation_weight_resolver

    def is_peer_authorized(
        self,
        peer: CultMeshPeerCard,
        role: str,
        shard_id: str | None = None,
        at: datetime | None = None,
    ) -> bool:
        return self.authority_resolver.is_authorized(peer, role, shard_id=shard_id, at=at)

    def require_peer_authorized(
        self,
        peer: CultMeshPeerCard,
        role: str,
        shard_id: str | None = None,
        at: datetime | None = None,
    ) -> None:
        self.authority_resolver.require_authorized(peer, role, shard_id=shard_id, at=at)

    def authorized_peers(
        self,
        verse_id: str,
        role: str,
        shard_id: str | None = None,
        at: datetime | None = None,
    ) -> list[CultMeshPeerCard]:
        return [
            peer
            for peer in self.peer_catalog.find(verse_id, role)
            if self.is_peer_authorized(peer, role, shard_id=shard_id, at=at)
        ]

    def serve(
        self,
        *,
        write_authority: CultMeshRemoteWriteAuthority | None = None,
        host: str = "127.0.0.1",
        port: int = 0,
        display_name: str | None = None,
        max_snapshot_documents: int | None = None,
        max_snapshot_bytes: int | None = None,
    ) -> CultMeshLocalServer:
        from .server import CultMeshLocalServer

        return CultMeshLocalServer(
            node=self.node,
            verse_catalog=self.verse_catalog if self._serve_verse_discovery else CultMeshVerseCatalog(),
            peer_catalog=self.peer_catalog if self._serve_peer_exchange else CultMeshPeerCatalog(),
            observation_hub=self.observation_hub if self._serve_simulation_observations else None,
            observation_authorizer=(
                self._authorize_network_observation if self._serve_simulation_observations else None
            ),
            observation_weight_resolver=(
                self._observation_weight_resolver if self._serve_simulation_observations else None
            ),
            write_authority=write_authority,
            host=host,
            port=port,
            display_name=display_name,
            max_snapshot_documents=max_snapshot_documents,
            max_snapshot_bytes=max_snapshot_bytes,
        ).start()

    def _authorize_network_observation(
        self,
        message: dict[str, Any],
        peer: Any | None = None,
    ) -> None:
        """Authorizes an incoming observation against authority leases and transport identity.

        Python's ``CultMeshServerPeer`` exposes ``(endpoint, transport)`` without a
        cryptographic TLS-RPK/HMAC identity at the TCP/RUDP socket layer unless an
        ``authenticated_peer_id`` or ``authenticated_username`` attribute is attached.
        When no authenticated identity is present, authorization binds ``witnessRuntimeId``
        to concrete non-wildcard hosts listed in ``peer_catalog`` and fails closed if no
        concrete host is registered.
        """
        witness_id, obs_shard = self._observation_context(message)
        if not witness_id:
            raise PermissionError("Simulation observation witnessRuntimeId is required")
        self._require_shards_authority(
            role="simulation-observer",
            peer=None,
            peer_id=witness_id,
            caller_shard_id=None,
            payload_shard_ids={obs_shard} if obs_shard else set(),
            at=None,
        )
        if peer is not None:
            authenticated_id = (
                getattr(peer, "authenticated_peer_id", None)
                or getattr(peer, "authenticated_username", None)
            )
            if authenticated_id:
                if str(authenticated_id) != witness_id:
                    raise PermissionError(
                        f"Authenticated peer {authenticated_id!r} cannot impersonate witness {witness_id!r}"
                    )
                return
            remote_endpoint = str(getattr(peer, "endpoint", "") or "")
            remote_host = _extract_host(remote_endpoint)
            if not remote_host:
                raise PermissionError(
                    f"Transport peer {remote_endpoint!r} has no host bound for witness {witness_id!r}"
                )
            peer_card = self.peer_catalog.get(witness_id)
            if peer_card is None or not peer_card.endpoints:
                raise PermissionError(
                    f"Witness {witness_id!r} has no peer catalog endpoints bound to transport peer {remote_endpoint!r}"
                )
            advertised_hosts = {
                host
                for ep in peer_card.endpoints
                for host in [_extract_host(ep)]
                if host and not _is_wildcard_host(host)
            }
            if not advertised_hosts:
                raise PermissionError(
                    f"Witness {witness_id!r} has no concrete host endpoint bound to transport peer {remote_endpoint!r}"
                )
            if remote_host not in advertised_hosts:
                raise PermissionError(
                    f"Transport peer {remote_endpoint!r} cannot impersonate witness {witness_id!r}"
                )

    def _resolve_peer_for_authority(
        self,
        peer: CultMeshPeerCard | None = None,
        peer_id: str | None = None,
    ) -> CultMeshPeerCard | None:
        if peer is not None:
            return peer
        if peer_id:
            found = self.peer_catalog.get(peer_id)
            if found is not None:
                return found
        if self.local_peer is not None:
            return self.local_peer
        return self.peer_catalog.get(self.node.runtime_id)

    def _require_session_authority(
        self,
        *,
        role: str,
        peer: CultMeshPeerCard | None = None,
        peer_id: str | None = None,
        shard_id: str | None = None,
        at: datetime | None = None,
    ) -> None:
        target_peer = self._resolve_peer_for_authority(peer=peer, peer_id=peer_id)
        if target_peer is None:
            raise PermissionError(
                f"Runtime {self.node.runtime_id!r} has no peer card or authority lease for role {role!r}"
            )
        self.require_peer_authorized(target_peer, role, shard_id=shard_id, at=at)

    def predict(
        self,
        document: DocumentDefinition[Any],
        key: str,
        value: Any,
        *,
        peer: CultMeshPeerCard | None = None,
        role: str = "client-prediction",
        shard_id: str | None = None,
        at: datetime | None = None,
    ) -> CultMeshPrediction:
        self._require_session_authority(role=role, peer=peer, shard_id=shard_id, at=at)
        schema_id = document.catalog_entry().schema_id
        if not any(scope.matches(self.node.runtime_id, schema_id, key) for scope in self._client_authority_scopes):
            raise ValueError(
                f"Runtime {self.node.runtime_id!r} does not have client prediction authority "
                f"for schema {schema_id!r} key {key!r}"
            )
        existing = self._predictions.get((schema_id, key))
        if existing is not None:
            had_previous_value = existing.had_previous_value
            previous_value = existing.previous_value
        else:
            had_previous_value = self.node.cache.get_envelope(document, key) is not None
            previous_value = self.node.get(document, key)
        self.node.put(document, key, value)
        prediction = CultMeshPrediction(
            key=key,
            schema_id=schema_id,
            document=document,
            value=value,
            had_previous_value=had_previous_value,
            previous_value=previous_value,
        )
        self._predictions[(schema_id, key)] = prediction
        return prediction

    def pending_predictions(self) -> tuple[CultMeshPrediction, ...]:
        return tuple(
            self._predictions[key]
            for key in sorted(self._predictions)
        )

    def resimulation_inputs(self) -> tuple[CultMeshPrediction, ...]:
        return self.pending_predictions()

    def rollback_prediction(
        self,
        prediction_or_schema_id: CultMeshPrediction | str,
        key: str | None = None,
    ) -> CultMeshSessionChange | None:
        schema_id, record_key = self._prediction_identity(prediction_or_schema_id, key)
        prediction = self._predictions.pop((schema_id, record_key), None)
        if prediction is None:
            return None
        if prediction.had_previous_value:
            self.node.put(prediction.document, prediction.key, prediction.previous_value)
            value = prediction.previous_value
        else:
            self.node.delete(prediction.document, prediction.key)
            value = None
        return CultMeshSessionChange(
            schema_id=prediction.schema_id,
            record_key=prediction.key,
            change_kind="rolled_back",
            value=value,
        )

    def rollback_predictions(self) -> list[CultMeshSessionChange]:
        return [
            change
            for prediction in list(self.pending_predictions())
            for change in [self.rollback_prediction(prediction)]
            if change is not None
        ]

    def watch_candidates(
        self,
        callback: Callable[[CultNetSimulationConsensusCandidate], None],
    ) -> Callable[[], None]:
        return self.observation_hub.watch_candidates(callback)

    def watch_simulation_facts(
        self,
        callback: Callable[[CultMeshDatabaseChange], None],
    ) -> Callable[[], None]:
        return self.node.database.watch(callback, document=simulation_fact_document)

    def _require_shards_authority(
        self,
        *,
        role: str,
        peer: CultMeshPeerCard | None,
        peer_id: str | None = None,
        caller_shard_id: str | None,
        payload_shard_ids: set[str],
        at: datetime | None,
    ) -> None:
        shards: list[str] = []
        if caller_shard_id:
            shards.append(caller_shard_id)
        for candidate_shard in sorted(payload_shard_ids):
            if candidate_shard and candidate_shard not in shards:
                shards.append(candidate_shard)
        if not shards:
            self._require_session_authority(role=role, peer=peer, peer_id=peer_id, shard_id=None, at=at)
            return
        for shard in shards:
            self._require_session_authority(role=role, peer=peer, peer_id=peer_id, shard_id=shard, at=at)

    def apply_shard_log_response(
        self,
        response: dict[str, Any] | CultNetShardLogResponse,
        *,
        peer: CultMeshPeerCard | None = None,
        role: str = "shard-primary",
        shard_id: str | None = None,
        at: datetime | None = None,
    ) -> list[CultMeshSessionChange]:
        payload_shard: str | None = None
        if isinstance(response, CultNetShardLogResponse):
            payload_shard = response.shard_id or None
        elif isinstance(response, dict):
            raw_shard = response.get("shardId")
            payload_shard = str(raw_shard) if raw_shard else None
        self._require_shards_authority(
            role=role,
            peer=peer,
            caller_shard_id=shard_id,
            payload_shard_ids={payload_shard} if payload_shard else set(),
            at=at,
        )
        applied = self.node.database.apply_shard_log_response(response)
        return self._reconcile_applied(applied)

    def sync_shard_log(
        self,
        client: CultNetRawClient,
        *,
        shard_id: str,
        shard_epoch: int | None = None,
        after_sequence: int = 0,
        limit: int | None = None,
        peer: CultMeshPeerCard | None = None,
        role: str = "shard-primary",
        at: datetime | None = None,
    ) -> list[CultMeshSessionChange]:
        self._require_session_authority(role=role, peer=peer, shard_id=shard_id, at=at)
        response = client.fetch_shard_log_response(
            shard_id=shard_id,
            shard_epoch=shard_epoch,
            after_sequence=after_sequence,
            limit=limit,
        )
        return self.apply_shard_log_response(response, peer=peer, role=role, shard_id=shard_id, at=at)

    def _observation_context(
        self,
        observation_or_message: dict[str, Any] | CultNetSimulationObservation,
    ) -> tuple[str | None, str | None]:
        if isinstance(observation_or_message, CultNetSimulationObservation):
            return observation_or_message.witness_runtime_id, observation_or_message.shard_id
        payload: Any = (
            observation_or_message.to_wire()
            if hasattr(observation_or_message, "to_wire")
            else observation_or_message
        )
        if isinstance(payload, dict):
            observation = payload.get("observation", payload)
            if isinstance(observation, dict):
                witness = observation.get("witnessRuntimeId")
                shard = observation.get("shardId")
                return (str(witness) if witness else None, str(shard) if shard else None)
        return (None, None)

    def _enforce_observation_weight(
        self,
        observation_or_message: dict[str, Any] | CultNetSimulationObservation,
        peer: Any | None = None,
    ) -> None:
        max_weight = self.observation_hub.options.max_observation_weight
        if isinstance(observation_or_message, CultNetSimulationObservation):
            raw_weight: Any = observation_or_message.weight
        elif isinstance(observation_or_message, dict):
            payload = observation_or_message.get("observation", observation_or_message)
            if not isinstance(payload, dict):
                raise ValueError("Simulation observation must be a map")
            raw_weight = payload["weight"] if "weight" in payload else 1.0
        else:
            raise ValueError("Simulation observation must be a map or CultNetSimulationObservation")
        client_weight = validate_observation_weight(raw_weight, max_weight=max_weight)
        resolved_weight = (
            self._observation_weight_resolver(observation_or_message, peer)
            if self._observation_weight_resolver is not None
            else 1.0
        )
        resolved_weight = validate_observation_weight(resolved_weight, max_weight=max_weight)
        if client_weight > resolved_weight:
            raise ValueError(
                f"Observation weight {client_weight} exceeds server-resolved weight {resolved_weight}"
            )

    def submit_observation_candidates(
        self,
        observation_or_message: dict[str, Any] | CultNetSimulationObservation,
        *,
        peer: CultMeshPeerCard | None = None,
        role: str = "simulation-observer",
        shard_id: str | None = None,
        at: datetime | None = None,
    ) -> list[CultNetSimulationConsensusCandidate]:
        witness_id, obs_shard = self._observation_context(observation_or_message)
        self._require_shards_authority(
            role=role,
            peer=peer,
            peer_id=witness_id,
            caller_shard_id=shard_id,
            payload_shard_ids={obs_shard} if obs_shard else set(),
            at=at,
        )
        self._enforce_observation_weight(observation_or_message, peer)
        return self.observation_hub.submit_candidate_objects(observation_or_message)

    def submit_observation(
        self,
        observation_or_message: dict[str, Any] | CultNetSimulationObservation,
        *,
        peer: CultMeshPeerCard | None = None,
        role: str = "simulation-observer",
        shard_id: str | None = None,
        at: datetime | None = None,
    ) -> list[dict[str, Any]]:
        witness_id, obs_shard = self._observation_context(observation_or_message)
        self._require_shards_authority(
            role=role,
            peer=peer,
            peer_id=witness_id,
            caller_shard_id=shard_id,
            payload_shard_ids={obs_shard} if obs_shard else set(),
            at=at,
        )
        self._enforce_observation_weight(observation_or_message, peer)
        return self.observation_hub.submit(observation_or_message)

    def submit_and_commit(
        self,
        observation_or_message: dict[str, Any] | CultNetSimulationObservation,
        *,
        peer: CultMeshPeerCard | None = None,
        observation_role: str = "simulation-observer",
        commit_role: str = "simulation-authority",
        shard_id: str | None = None,
        at: datetime | None = None,
    ) -> list[CultMeshSimulationFactCommit]:
        witness_id, obs_shard = self._observation_context(observation_or_message)
        self._require_shards_authority(
            role=commit_role,
            peer=peer,
            peer_id=witness_id,
            caller_shard_id=shard_id,
            payload_shard_ids={obs_shard} if obs_shard else set(),
            at=at,
        )
        return self.commit_quorum_candidates(
            self.submit_observation(
                observation_or_message,
                peer=peer,
                role=observation_role,
                shard_id=shard_id,
                at=at,
            ),
            peer=peer,
            role=commit_role,
            shard_id=shard_id,
            at=at,
        )

    def commit_quorum_candidate_objects(
        self,
        candidates: list[CultNetSimulationConsensusCandidate],
        *,
        peer: CultMeshPeerCard | None = None,
        role: str = "simulation-authority",
        shard_id: str | None = None,
        at: datetime | None = None,
    ) -> list[CultMeshSimulationFactCommit]:
        return self.commit_quorum_candidates(
            [candidate.to_wire() for candidate in candidates],
            peer=peer,
            role=role,
            shard_id=shard_id,
            at=at,
        )

    def commit_quorum_candidates(
        self,
        candidates: list[dict[str, Any]],
        *,
        peer: CultMeshPeerCard | None = None,
        role: str = "simulation-authority",
        shard_id: str | None = None,
        at: datetime | None = None,
    ) -> list[CultMeshSimulationFactCommit]:
        candidate_shards: set[str] = set()
        for candidate in candidates:
            for key in ("shardId", "shard_id"):
                val = candidate.get(key)
                if val:
                    candidate_shards.add(str(val))
        self._require_shards_authority(
            role=role,
            peer=peer,
            caller_shard_id=shard_id,
            payload_shard_ids=candidate_shards,
            at=at,
        )
        commits: list[CultMeshSimulationFactCommit] = []
        for candidate in candidates:
            if not bool(candidate.get("hasQuorum")):
                continue
            fact_id = CultMeshSimulationFact.compute_fact_id(candidate)
            claim_hash = str(
                candidate.get("claimHash") if "claimHash" in candidate else candidate.get("claim_hash") or ""
            )
            if fact_id in self._committed_fact_ids:
                committed_hash = self._committed_fact_ids[fact_id]
                if committed_hash != claim_hash:
                    raise ValueError(
                        f"Simulation fact slot {fact_id!r} is already committed with claim hash "
                        f"{committed_hash!r} (cannot overwrite with {claim_hash!r})"
                    )
                self._committed_fact_ids.move_to_end(fact_id)
                continue
            key = CultMeshSimulationFact.create_record_key(candidate)
            existing = self.node.get(simulation_fact_document, key)
            if existing is not None:
                if existing.claim_hash != claim_hash:
                    raise ValueError(
                        f"Simulation fact slot {key!r} is already committed with claim hash "
                        f"{existing.claim_hash!r} (cannot overwrite with {claim_hash!r})"
                    )
                self._remember_committed_fact_id(fact_id, existing.claim_hash)
                continue
            commit = self.fact_committer.commit(candidate)
            self._remember_committed_fact_id(fact_id, commit.fact.claim_hash)
            commits.append(commit)
        return commits

    def _remember_committed_fact_id(self, fact_id: str, claim_hash: str) -> None:
        if fact_id in self._committed_fact_ids:
            self._committed_fact_ids.move_to_end(fact_id)
            return
        self._committed_fact_ids[fact_id] = claim_hash
        while len(self._committed_fact_ids) > self._max_committed_fact_ids:
            self._committed_fact_ids.popitem(last=False)

    def _reconcile_applied(self, applied: list[CultNetAppliedRecord]) -> list[CultMeshSessionChange]:
        changes: list[CultMeshSessionChange] = []
        for record in applied:
            key = (record.schema_id, record.record_key)
            change_kind = record.change_kind
            if key in self._predictions:
                del self._predictions[key]
                change_kind = "reconciled" if record.change_kind in {"added", "updated"} else "rolled_back"
            changes.append(CultMeshSessionChange(
                schema_id=record.schema_id,
                record_key=record.record_key,
                change_kind=change_kind,
                value=record.value,
            ))
        return changes

    @staticmethod
    def _prediction_identity(
        prediction_or_schema_id: CultMeshPrediction | str,
        key: str | None,
    ) -> tuple[str, str]:
        if isinstance(prediction_or_schema_id, CultMeshPrediction):
            if key is not None:
                raise ValueError("key must be omitted when rolling back a CultMeshPrediction")
            return prediction_or_schema_id.schema_id, prediction_or_schema_id.key
        if key is None:
            raise ValueError("key is required when rolling back by schema id")
        return prediction_or_schema_id, key


def _extract_host(endpoint: str) -> str:
    value = endpoint.strip()
    if not value:
        return ""
    try:
        return str(ipaddress.ip_address(value)).lower()
    except ValueError:
        pass
    parsed = urlsplit(value if "://" in value else f"//{value}")
    if parsed.hostname:
        return parsed.hostname.lower()
    authority = value.split("://", 1)[-1].split("/", 1)[0].split("?", 1)[0]
    if "@" in authority:
        authority = authority.rsplit("@", 1)[1]
    if authority.startswith("[") and "]" in authority:
        return authority[1:authority.index("]")].lower()
    return authority.rsplit(":", 1)[0].lower()


def _is_wildcard_host(host: str) -> bool:
    if host in {"*", "0.0.0.0", "::"}:
        return True
    try:
        return ipaddress.ip_address(host).is_unspecified
    except ValueError:
        return False


def _is_ephemeral_endpoint(endpoint: str) -> bool:
    value = endpoint.strip()
    if not value:
        return False
    parsed = urlsplit(value if "://" in value else f"//{value}")
    try:
        if parsed.port is not None:
            return parsed.port == 0
    except ValueError:
        pass
    authority = value.split("://", 1)[-1].split("/", 1)[0].split("?", 1)[0]
    if "@" in authority:
        authority = authority.rsplit("@", 1)[1]
    if authority.startswith("["):
        return authority.endswith("]:0")
    try:
        ipaddress.ip_address(authority)
        return False
    except ValueError:
        return authority.endswith(":0")
