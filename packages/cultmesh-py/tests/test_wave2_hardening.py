from __future__ import annotations

from datetime import UTC, datetime, timedelta
import socket
import time
import unittest

from cultcache_py import define_database_entry_type
from cultnet_py import (
    CultNetClientAuthorityScope,
    CultNetSimulationConsensusOptions,
    compute_simulation_claim_hash,
    simulation_observation,
)
from cultmesh_py import (
    LOCAL_DEVELOPMENT,
    AuthorityResolver,
    AuthorityRoute,
    CultMesh,
    CultMeshAuthorityLease,
    CultMeshAuthorityLeaseCatalog,
    CultMeshGameSessionOptions,
    CultMeshHmacAuthorityLeaseVerifier,
    CultMeshLocalServer,
    CultMeshPeerCard,
    CultMeshPeerCatalog,
    CultMeshSimulationFact,
    is_protected_endpoint,
)


class Wave2PythonHardeningTests(unittest.TestCase):
    def test_game_session_wires_fail_closed_authority_resolver_and_verifies_signed_leases(self) -> None:
        node = CultMesh.create_node(runtime_id="session-auth-host")
        verifier = CultMeshHmacAuthorityLeaseVerifier({"odin": b"secret-key"})
        leases = CultMeshAuthorityLeaseCatalog(
            signature_verifier=verifier.verify,
            require_verified_signatures=False,
        )
        now = datetime.now(UTC)
        unsigned_lease = CultMeshAuthorityLease(
            lease_id="lease:peer-a",
            verse_id="local",
            peer_id="peer-a",
            roles=("shard-primary",),
            valid_from=now - timedelta(seconds=5),
            expires_at=now + timedelta(seconds=60),
            issuer_runtime_id="odin",
        )
        leases.upsert(unsigned_lease)
        peer = CultMeshPeerCard(
            peer_id="peer-a",
            verse_id="local",
            endpoints=("rudp://127.0.0.1:3075",),
            roles=("shard-primary",),
            authority_lease_id="lease:peer-a",
        )
        peers = CultMeshPeerCatalog()
        peers.upsert(peer)

        # Session's AuthorityResolver enforces signature verification fail-closed even if catalog alone allows unsigned.
        session = CultMesh.create_game_session(
            node,
            CultMeshGameSessionOptions(
                peer_catalog=peers,
                authority_leases=leases,
            ),
        )
        self.assertIsInstance(session.authority_resolver, AuthorityResolver)
        self.assertFalse(session.is_peer_authorized(peer, "shard-primary", at=now))
        self.assertEqual(session.authorized_peers("local", "shard-primary", at=now), [])
        with self.assertRaises(PermissionError):
            session.require_peer_authorized(peer, "shard-primary", at=now)

        # Issuing a valid HMAC-signed lease authorizes the peer.
        leases.upsert(verifier.issue(unsigned_lease))
        self.assertTrue(session.is_peer_authorized(peer, "shard-primary", at=now))
        self.assertEqual(session.authorized_peers("local", "shard-primary", at=now), [peer])

    def test_game_session_mutations_fail_closed_without_verified_authority_lease(self) -> None:
        note_doc = define_database_entry_type(
            "mesh.fail_closed",
            [("body", 0)],
            schema_id="mesh.fail_closed.v1",
        )
        node = CultMesh.create_node(runtime_id="untrusted-client")
        node.register_document(note_doc)
        default_session = CultMesh.create_game_session(
            node,
            CultMeshGameSessionOptions(
                client_authority_scopes=(
                    CultNetClientAuthorityScope(
                        "untrusted-client",
                        schema_ids=("mesh.fail_closed.v1",),
                        key_prefix="input:untrusted-client",
                    ),
                ),
            ),
        )
        obs = simulation_observation(
            message_id="obs-denied",
            witness_runtime_id="untrusted-client",
            shard_id="arena",
            shard_epoch=1,
            frame=1,
            subject_id="bob",
            claim_kind="hit",
            claim_hash=compute_simulation_claim_hash("hit", "alice", "bob", "frame:1"),
        ).to_wire()
        candidate = {
            "shardId": "arena",
            "shardEpoch": 1,
            "frame": 1,
            "subjectId": "bob",
            "claimKind": "hit",
            "claimHash": "hash-denied",
            "witnessCount": 1,
            "supportWeight": 1.0,
            "totalWeight": 1.0,
            "confidence": 1.0,
            "hasQuorum": True,
        }
        shard_log = {
            "schemaVersion": "cultnet.shard_log_response.v0",
            "messageId": "log-denied",
            "shardId": "arena",
            "shardEpoch": 1,
            "entries": [],
            "resyncRequired": False,
        }

        with self.assertRaises(PermissionError):
            default_session.predict(note_doc, "input:untrusted-client:pos", {"body": "x"})
        with self.assertRaises(PermissionError):
            default_session.submit_observation_candidates(obs)
        with self.assertRaises(PermissionError):
            default_session.submit_observation(obs)
        with self.assertRaises(PermissionError):
            default_session.submit_and_commit(obs)
        with self.assertRaises(PermissionError):
            default_session.commit_quorum_candidates([candidate])
        with self.assertRaises(PermissionError):
            default_session.apply_shard_log_response(shard_log)

    def test_caller_shard_id_cannot_mask_unauthorized_payload_shards(self) -> None:
        node = CultMesh.create_node(runtime_id="scoped-authority-host")
        verifier = CultMeshHmacAuthorityLeaseVerifier({"odin": b"secret-key"})
        leases = CultMeshAuthorityLeaseCatalog(signature_verifier=verifier.verify, require_verified_signatures=True)
        now = datetime.now(UTC)
        scoped_peer = CultMeshPeerCard(
            peer_id="scoped-authority-host",
            verse_id="local",
            endpoints=("rudp://127.0.0.1:0",),
            roles=("shard-primary", "simulation-observer", "simulation-authority"),
            shard_ids=("authorized-shard",),
            authority_lease_id="lease:scoped",
        )
        leases.upsert(verifier.issue(CultMeshAuthorityLease(
            lease_id="lease:scoped",
            verse_id="local",
            peer_id="scoped-authority-host",
            roles=("shard-primary", "simulation-observer", "simulation-authority"),
            shard_ids=("authorized-shard",),
            issuer_runtime_id="odin",
            valid_from=now - timedelta(minutes=1),
            expires_at=now + timedelta(minutes=10),
        )))
        session = CultMesh.create_game_session(
            node,
            CultMeshGameSessionOptions(
                authority_leases=leases,
                local_peer=scoped_peer,
                consensus_options=CultNetSimulationConsensusOptions(minimum_witnesses=1),
            ),
        )
        unauth_obs = simulation_observation(
            message_id="obs-unauth-shard",
            witness_runtime_id="scoped-authority-host",
            shard_id="unauthorized-shard",
            shard_epoch=1,
            frame=1,
            subject_id="bob",
            claim_kind="hit",
            claim_hash=compute_simulation_claim_hash("hit", "alice", "bob", "frame:1"),
        ).to_wire()
        unauth_candidate = {
            "shardId": "unauthorized-shard",
            "shardEpoch": 1,
            "frame": 1,
            "subjectId": "bob",
            "claimKind": "hit",
            "claimHash": "hash-unauth",
            "witnessCount": 1,
            "supportWeight": 1.0,
            "totalWeight": 1.0,
            "confidence": 1.0,
            "hasQuorum": True,
        }
        unauth_log = {
            "schemaVersion": "cultnet.shard_log_response.v0",
            "messageId": "log-unauth",
            "shardId": "unauthorized-shard",
            "shardEpoch": 1,
            "entries": [],
            "resyncRequired": False,
        }

        with self.assertRaises(PermissionError):
            session.submit_observation_candidates(unauth_obs, shard_id="authorized-shard")
        with self.assertRaises(PermissionError):
            session.submit_observation(unauth_obs, shard_id="authorized-shard")
        with self.assertRaises(PermissionError):
            session.submit_and_commit(unauth_obs, shard_id="authorized-shard")
        with self.assertRaises(PermissionError):
            session.commit_quorum_candidates([unauth_candidate], shard_id="authorized-shard")
        with self.assertRaises(PermissionError):
            session.apply_shard_log_response(unauth_log, shard_id="authorized-shard")

    def test_double_predict_before_rollback_preserves_original_authoritative_previous_value(self) -> None:
        note_doc = define_database_entry_type(
            "mesh.double_predict",
            [("body", 0)],
            schema_id="mesh.double_predict.v1",
        )
        node = CultMesh.create_node(runtime_id="client-double-predict")
        node.register_document(note_doc)
        node.put(note_doc, "input:client-double-predict:pos", {"body": "authoritative-origin"})

        verifier = CultMeshHmacAuthorityLeaseVerifier({"odin": b"secret-key"})
        leases = CultMeshAuthorityLeaseCatalog(signature_verifier=verifier.verify, require_verified_signatures=True)
        now = datetime.now(UTC)
        local_peer = CultMeshPeerCard(
            peer_id="client-double-predict",
            verse_id="local",
            endpoints=("rudp://127.0.0.1:0",),
            roles=("client-prediction",),
            authority_lease_id="lease:client-double-predict",
        )
        leases.upsert(verifier.issue(CultMeshAuthorityLease(
            lease_id="lease:client-double-predict",
            verse_id="local",
            peer_id="client-double-predict",
            roles=("client-prediction",),
            valid_from=now - timedelta(seconds=5),
            expires_at=now + timedelta(seconds=60),
            issuer_runtime_id="odin",
        )))

        session = CultMesh.create_game_session(
            node,
            CultMeshGameSessionOptions(
                authority_leases=leases,
                local_peer=local_peer,
                client_authority_scopes=(
                    CultNetClientAuthorityScope(
                        "client-double-predict",
                        schema_ids=("mesh.double_predict.v1",),
                        key_prefix="input:client-double-predict",
                    ),
                )
            ),
        )

        first = session.predict(note_doc, "input:client-double-predict:pos", {"body": "pred-1"})
        second = session.predict(note_doc, "input:client-double-predict:pos", {"body": "pred-2"})
        self.assertEqual(first.previous_value, {"body": "authoritative-origin"})
        self.assertEqual(second.previous_value, {"body": "authoritative-origin"})
        self.assertTrue(second.had_previous_value)
        self.assertEqual(node.get_required(note_doc, "input:client-double-predict:pos")["body"], "pred-2")

        rolled_back = session.rollback_prediction(second)
        self.assertIsNotNone(rolled_back)
        assert rolled_back is not None
        self.assertEqual(rolled_back.value, {"body": "authoritative-origin"})
        self.assertEqual(
            node.get_required(note_doc, "input:client-double-predict:pos")["body"],
            "authoritative-origin",
        )

        # Also check predicting a brand-new key twice still deletes on rollback.
        session.predict(note_doc, "input:client-double-predict:fresh", {"body": "fresh-1"})
        fresh2 = session.predict(note_doc, "input:client-double-predict:fresh", {"body": "fresh-2"})
        self.assertFalse(fresh2.had_previous_value)
        session.rollback_prediction(fresh2)
        self.assertIsNone(node.get(note_doc, "input:client-double-predict:fresh"))

    def test_committed_fact_ids_are_bounded_by_max_committed_fact_ids(self) -> None:
        node = CultMesh.create_node(runtime_id="fact-bound-host")
        verifier = CultMeshHmacAuthorityLeaseVerifier({"odin": b"secret-key"})
        leases = CultMeshAuthorityLeaseCatalog(signature_verifier=verifier.verify, require_verified_signatures=True)
        now = datetime.now(UTC)
        local_peer = CultMeshPeerCard(
            peer_id="fact-bound-host",
            verse_id="local",
            endpoints=("rudp://127.0.0.1:0",),
            roles=("simulation-authority",),
            authority_lease_id="lease:fact-bound-host",
        )
        leases.upsert(verifier.issue(CultMeshAuthorityLease(
            lease_id="lease:fact-bound-host",
            verse_id="local",
            peer_id="fact-bound-host",
            roles=("simulation-authority",),
            valid_from=now - timedelta(seconds=5),
            expires_at=now + timedelta(seconds=60),
            issuer_runtime_id="odin",
        )))
        session = CultMesh.create_game_session(
            node,
            CultMeshGameSessionOptions(
                authority_leases=leases,
                local_peer=local_peer,
                max_committed_fact_ids=3,
                consensus_options=CultNetSimulationConsensusOptions(minimum_witnesses=1, quorum_ratio=1.0),
            ),
        )
        for i in range(5):
            candidate = {
                "shardId": "arena",
                "shardEpoch": 1,
                "frame": i,
                "subjectId": f"subj-{i}",
                "claimKind": "hit",
                "claimHash": f"hash-{i}",
                "witnessCount": 1,
                "supportWeight": 1.0,
                "totalWeight": 1.0,
                "confidence": 1.0,
                "hasQuorum": True,
            }
            commits = session.commit_quorum_candidates([candidate])
            self.assertEqual(len(commits), 1)
        self.assertEqual(len(session._committed_fact_ids), 3)
        oldest_expected = CultMeshSimulationFact.compute_fact_id({
            "shardId": "arena",
            "shardEpoch": 1,
            "frame": 2,
            "subjectId": "subj-2",
            "claimKind": "hit",
            "claimHash": "hash-2",
        })
        self.assertIn(oldest_expected, session._committed_fact_ids)

    def test_tcp_server_enforces_max_connections_bound(self) -> None:
        node = CultMesh.create_node(runtime_id="tcp-cap-host")
        server = CultMeshLocalServer(node=node, host="127.0.0.1", port=0, enable_rudp=False, max_connections=2).start()
        conns: list[socket.socket] = []
        try:
            for _ in range(2):
                s = socket.create_connection(("127.0.0.1", server.port), timeout=2.0)
                conns.append(s)
            # Give accept loop a brief moment to acquire the 2 slots.
            time.sleep(0.05)

            # A 3rd concurrent TCP connection must be closed immediately by the server rather than spawning a thread.
            extra = socket.create_connection(("127.0.0.1", server.port), timeout=2.0)
            try:
                extra.settimeout(1.0)
                data = extra.recv(64)
                self.assertEqual(data, b"")
            except ConnectionResetError:
                pass
            finally:
                extra.close()

            # Closing one live connection frees its slot for a new connection.
            conns.pop().close()
            time.sleep(0.05)
            replacement = socket.create_connection(("127.0.0.1", server.port), timeout=2.0)
            conns.append(replacement)
        finally:
            for s in conns:
                try:
                    s.close()
                except OSError:
                    pass
            server.stop()

    def test_authority_module_exports_and_exact_protected_scheme_allowlist(self) -> None:
        for allowed in (
            "wss://host:443/mesh",
            "https://host:443/mesh",
            "quic://host:9000",
            "cultnet-quic://host:9000",
            "cultnet+quic://host:9000",
            "cultmesh-state+quic://host:9000",
        ):
            self.assertTrue(is_protected_endpoint(allowed), allowed)

        for rejected in (
            "ws://host:80/mesh",
            "http://host:80/mesh",
            "evil-quic://host:9000",
            "http+quic://host:9000",
            "quic-fake://host:9000",
            "myquic://host:9000",
        ):
            self.assertFalse(is_protected_endpoint(rejected), rejected)

        trust = CultMesh.create_authority_trust_policy(LOCAL_DEVELOPMENT)
        route = AuthorityRoute("auth-1", "ws://127.0.0.1:9/mesh")
        verified = CultMesh.verify_authority_route("verse-1", route, trust, 1_000)
        self.assertTrue(verified.is_local_development)


if __name__ == "__main__":
    unittest.main()
