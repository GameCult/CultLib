from __future__ import annotations

import base64
from datetime import UTC, datetime, timedelta
import socket
import time
import unittest

import msgpack
from cultcache_py import define_database_entry_type
from cultnet_py import (
    CultNetClientAuthorityScope,
    CultNetRudpSendOptions,
    CultNetRudpSession,
    CultNetRudpSessionOptions,
    CultNetSimulationConsensus,
    CultNetSimulationConsensusOptions,
    compute_simulation_claim_hash,
    document_put_raw,
    simulation_observation,
)
from cultnet_py.transport import decode_rudp_packet, encode_rudp_packet
from cultmesh_py import (
    LOCAL_DEVELOPMENT,
    AuthorityResolver,
    AuthorityRoute,
    CultMesh,
    CultMeshAuthorityLease,
    CultMeshAuthorityLeaseCatalog,
    CultMeshGameSessionOptions,
    CultMeshGrantAllWrites,
    CultMeshHmacAuthorityLeaseVerifier,
    CultMeshLocalServer,
    CultMeshPeerCard,
    CultMeshPeerCatalog,
    CultMeshServerPeer,
    CultMeshSimulationFact,
    P256PublicKey,
    is_loopback_endpoint,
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
            deadline = time.monotonic() + 1.0
            while server._connection_slots._value < server.max_connections and time.monotonic() < deadline:
                time.sleep(0.01)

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

    def test_lease_catalog_fail_closed_revoke_epoch_and_role_aliases(self) -> None:
        now = datetime.now(UTC)
        default_leases = CultMeshAuthorityLeaseCatalog()
        self.assertTrue(default_leases.require_verified_signatures)
        unsigned = CultMeshAuthorityLease(
            lease_id="lease:default-deny",
            verse_id="v",
            peer_id="p",
            roles=("client-predictor", "shard-primary"),
            valid_from=now - timedelta(seconds=5),
            expires_at=now + timedelta(seconds=60),
            issuer_runtime_id="odin",
            authority_epoch=2,
        )
        default_leases.upsert(unsigned)
        peer = CultMeshPeerCard(
            peer_id="p",
            verse_id="v",
            endpoints=("rudp://127.0.0.1:1234",),
            roles=("client-predictor", "shard-primary"),
            authority_lease_id="lease:default-deny",
        )
        self.assertFalse(default_leases.is_authorized(peer, "client-predictor", at=now))

        verifier = CultMeshHmacAuthorityLeaseVerifier({"odin": b"secret"})
        leases = CultMeshAuthorityLeaseCatalog(signature_verifier=verifier.verify)
        leases.upsert(verifier.issue(unsigned))
        # C# canonical roles interoperate with Python legacy roles.
        self.assertTrue(leases.is_authorized(peer, "client-prediction", at=now))
        self.assertTrue(leases.is_authorized(peer, "simulation-authority", at=now))

        # Epoch downgrade rejected.
        downgrade = verifier.issue(CultMeshAuthorityLease(
            lease_id="lease:default-deny",
            verse_id="v",
            peer_id="p",
            roles=("client-predictor",),
            valid_from=now - timedelta(seconds=5),
            expires_at=now + timedelta(seconds=60),
            issuer_runtime_id="odin",
            authority_epoch=1,
        ))
        with self.assertRaises(ValueError):
            leases.upsert(downgrade)

        # Revoke denies and blocks re-upsert.
        self.assertTrue(leases.revoke("lease:default-deny"))
        self.assertFalse(leases.is_authorized(peer, "client-predictor", at=now))
        with self.assertRaises(ValueError):
            leases.upsert(verifier.issue(unsigned))

        # Conflicting flags raise; un-epoched lease cannot bypass a recorded scope epoch.
        with self.assertRaises(ValueError):
            CultMeshAuthorityLeaseCatalog(require_verified_signatures=True, allow_unsigned_local_leases=True)
        unepoched = verifier.issue(CultMeshAuthorityLease(
            lease_id="lease:unepoched",
            verse_id="v",
            peer_id="p",
            roles=("client-predictor",),
            valid_from=now - timedelta(seconds=5),
            expires_at=now + timedelta(seconds=60),
            issuer_runtime_id="odin",
            authority_epoch=None,
        ))
        with self.assertRaises(ValueError):
            leases.upsert(unepoched)

    def test_simulation_fact_immutability_and_slot_delimiter_and_weight_cap(self) -> None:
        node = CultMesh.create_node(runtime_id="fact-imm-host")
        verifier = CultMeshHmacAuthorityLeaseVerifier({"odin": b"secret"})
        leases = CultMeshAuthorityLeaseCatalog(signature_verifier=verifier.verify)
        now = datetime.now(UTC)
        local_peer = CultMeshPeerCard(
            peer_id="fact-imm-host",
            verse_id="local",
            endpoints=("rudp://127.0.0.1:0",),
            roles=("shard-primary",),
            authority_lease_id="lease:fact-imm",
        )
        leases.upsert(verifier.issue(CultMeshAuthorityLease(
            lease_id="lease:fact-imm",
            verse_id="local",
            peer_id="fact-imm-host",
            roles=("shard-primary",),
            valid_from=now - timedelta(seconds=5),
            expires_at=now + timedelta(seconds=60),
            issuer_runtime_id="odin",
        )))
        session = CultMesh.create_game_session(
            node,
            CultMeshGameSessionOptions(authority_leases=leases, local_peer=local_peer),
        )
        cand_a = {
            "shardId": "arena",
            "shardEpoch": 1,
            "frame": 5,
            "subjectId": "bob",
            "claimKind": "hit",
            "claimHash": "hash-a",
            "witnessCount": 1,
            "supportWeight": 1.0,
            "totalWeight": 1.0,
            "confidence": 1.0,
            "hasQuorum": True,
        }
        cand_b = {**cand_a, "claimHash": "hash-b"}
        self.assertEqual(len(session.commit_quorum_candidates([cand_a])), 1)
        # Idempotent re-commit passes.
        commit_again = session.fact_committer.commit(cand_a)
        self.assertEqual(commit_again.fact.claim_hash, "hash-a")
        # Conflicting claim hash on same slot raises.
        with self.assertRaises(ValueError):
            session.fact_committer.commit(cand_b)
        with self.assertRaises(ValueError):
            session.commit_quorum_candidates([cand_b])

        with self.assertRaises(ValueError):
            CultMeshSimulationFact.compute_fact_id({**cand_a, "shardId": "arena\x1f1"})

        # Weight > 100 or non-finite cannot overwhelm honest witnesses.
        consensus = CultNetSimulationConsensus(CultNetSimulationConsensusOptions(minimum_witnesses=1))
        candidates = consensus.build_candidates([
            {
                "witnessRuntimeId": "w1",
                "shardId": "arena",
                "shardEpoch": 1,
                "frame": 5,
                "subjectId": "bob",
                "claimKind": "hit",
                "claimHash": "honest",
                "weight": 1.0,
            },
            {
                "witnessRuntimeId": "forger",
                "shardId": "arena",
                "shardEpoch": 1,
                "frame": 5,
                "subjectId": "bob",
                "claimKind": "hit",
                "claimHash": "forged",
                "weight": 1e300,
            },
        ])
        self.assertEqual(len(candidates), 1)
        self.assertEqual(candidates[0]["claimHash"], "honest")

        # Explicit max_observation_weight > 100.0 preserves weights up to the configured cap.
        high_cap = CultNetSimulationConsensus(
            CultNetSimulationConsensusOptions(minimum_witnesses=1, max_observation_weight=500.0)
        )
        high_candidates = high_cap.build_candidates([
            {
                "witnessRuntimeId": "w-high",
                "shardId": "arena",
                "shardEpoch": 1,
                "frame": 6,
                "subjectId": "bob",
                "claimKind": "hit",
                "claimHash": "heavy",
                "weight": 200.0,
            },
        ])
        self.assertEqual(high_candidates[0]["supportWeight"], 200.0)
        self.assertEqual(high_candidates[0]["totalWeight"], 200.0)

    def test_observation_endpoint_parsing_and_strict_host_binding_and_bounded_fanout(self) -> None:
        from cultmesh_py.session import _extract_host, _is_ephemeral_endpoint

        self.assertEqual(_extract_host("::1"), "::1")
        self.assertEqual(_extract_host("[::1]:5000"), "::1")
        self.assertEqual(_extract_host("cultnet://127.0.0.1:0"), "127.0.0.1")
        self.assertTrue(_is_ephemeral_endpoint("cultnet://127.0.0.1:0"))
        self.assertTrue(_is_ephemeral_endpoint("rudp://[::1]:0?peer-id=abc"))
        self.assertFalse(_is_ephemeral_endpoint("cultnet://127.0.0.1:3075"))

        verifier = CultMeshHmacAuthorityLeaseVerifier({"odin": b"secret"})
        leases = CultMeshAuthorityLeaseCatalog(signature_verifier=verifier.verify)
        peers = CultMeshPeerCatalog()
        now = datetime.now(UTC)
        for peer_id, endpoints in (("w-wildcard", ("cultnet://0.0.0.0:0",)), ("w-empty", ())):
            leases.upsert(verifier.issue(CultMeshAuthorityLease(
                lease_id=f"lease:{peer_id}",
                verse_id="local",
                peer_id=peer_id,
                roles=("simulation-observer",),
                valid_from=now - timedelta(seconds=5),
                expires_at=now + timedelta(seconds=60),
                shard_ids=("arena",),
                issuer_runtime_id="odin",
                authority_epoch=1,
            )))
            peers.upsert(CultMeshPeerCard(
                peer_id=peer_id,
                verse_id="local",
                endpoints=endpoints,
                roles=("simulation-observer",),
                shard_ids=("arena",),
                authority_lease_id=f"lease:{peer_id}",
            ))
        session = CultMesh.create_game_session(
            CultMesh.create_node(runtime_id="obs-strict-host"),
            CultMeshGameSessionOptions(peer_catalog=peers, authority_leases=leases),
        )
        for peer_id in ("w-wildcard", "w-empty"):
            obs = simulation_observation(
                message_id=f"msg-{peer_id}",
                witness_runtime_id=peer_id,
                shard_id="arena",
                shard_epoch=1,
                frame=1,
                subject_id="bob",
                claim_kind="hit",
                claim_hash="h",
            ).to_wire()
            with self.assertRaises(PermissionError):
                session._authorize_network_observation(obs, CultMeshServerPeer("127.0.0.1:45000", "tcp"))

        # Stalled TCP subscriber does not stall RUDP writes or another subscriber when max_pending_notifications overflows.
        note_doc = define_database_entry_type(
            "mesh.bounded_fanout",
            [("body", 0)],
            schema_id="mesh.bounded_fanout.v1",
        )
        node = CultMesh.create_node(runtime_id="bounded-fanout-host")
        node.register_document(note_doc)
        server = CultMeshLocalServer(
            node=node,
            port=0,
            write_authority=CultMeshGrantAllWrites(),
            max_pending_notifications=2,
        ).start()
        try:
            stalled_tcp = CultMesh.create_client("127.0.0.1", server.port, timeout_seconds=2.0)
            writer_rudp = CultMesh.create_client(
                endpoint=f"rudp://127.0.0.1:{server.port}",
                timeout_seconds=2.0,
                connection_id=server.rudp_connection_id,
                runtime_id="rudp-writer",
            )
            with (
                stalled_tcp.subscribe_database(
                    subscription_id="sub-stalled",
                    schema_ids=["mesh.bounded_fanout.v1"],
                    include_snapshot=False,
                ),
                writer_rudp.open_transport() as transport,
            ):
                for idx in range(5):
                    transport.send("schema", msgpack.packb(document_put_raw(
                        message_id=f"put-bounded-{idx}",
                        key=f"note:{idx}",
                        schema_id="mesh.bounded_fanout.v1",
                        stored_at="2026-10-01T00:00:00Z",
                        payload=note_doc.encode_payload({"body": f"v{idx}"}),
                    ).to_wire(), use_bin_type=True))
                deadline = time.monotonic() + 2.0
                while node.database.get(note_doc, "note:4") is None and time.monotonic() < deadline:
                    time.sleep(0.01)
                self.assertIsNotNone(node.database.get(note_doc, "note:4"))
                self.assertEqual(len(server._tcp_subscribers), 0)
        finally:
            server.stop()

    def test_pubsub_fanout_across_tcp_and_rudp_and_rudp_session_cap(self) -> None:
        note_doc = define_database_entry_type(
            "mesh.fanout_note",
            [("body", 0)],
            schema_id="mesh.fanout_note.v1",
        )
        node = CultMesh.create_node(runtime_id="fanout-host")
        node.register_document(note_doc)
        server = CultMeshLocalServer(
            node=node,
            port=0,
            write_authority=CultMeshGrantAllWrites(),
            max_rudp_sessions=1,
        ).start()
        try:
            tcp_a = CultMesh.create_client("127.0.0.1", server.port, timeout_seconds=2.0)
            tcp_b = CultMesh.create_client("127.0.0.1", server.port, timeout_seconds=2.0)
            rudp_sub = CultMesh.create_client(
                endpoint=f"rudp://127.0.0.1:{server.port}",
                timeout_seconds=2.0,
                connection_id=server.rudp_connection_id,
                runtime_id="rudp-sub",
            )
            with (
                tcp_b.subscribe_database(
                    subscription_id="sub-b",
                    schema_ids=["mesh.fanout_note.v1"],
                    include_snapshot=False,
                ) as sub_b,
                rudp_sub.subscribe_database(
                    subscription_id="sub-rudp",
                    schema_ids=["mesh.fanout_note.v1"],
                    include_snapshot=False,
                ) as sub_rudp,
            ):
                # Extra RUDP peer from a different socket must be dropped when max_rudp_sessions=1.
                extra_sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
                extra_sock.bind(("127.0.0.1", 0))
                extra_sock.settimeout(0.15)
                try:
                    extra_sess = CultNetRudpSession(CultNetRudpSessionOptions(connection_id=server.rudp_connection_id))
                    extra_sock.sendto(encode_rudp_packet(extra_sess.create_connect(0, b"extra")), ("127.0.0.1", server.port))
                    with self.assertRaises(TimeoutError):
                        extra_sock.recvfrom(4096)
                finally:
                    extra_sock.close()

                time.sleep(0.05)
                with tcp_a.subscribe_database(
                    subscription_id="sub-writer",
                    schema_ids=["mesh.other.v1"],
                    include_snapshot=False,
                ) as writer:
                    writer.send(document_put_raw(
                        message_id="put-fanout",
                        key="note:fanout",
                        schema_id="mesh.fanout_note.v1",
                        stored_at="2026-10-01T00:00:00Z",
                        payload=note_doc.encode_payload({"body": "hello-all"}),
                    ))

                tcp_b_note = sub_b.read_next()
                self.assertEqual(tcp_b_note["schemaVersion"], "cultnet.database_change_raw.v0")
                self.assertEqual(tcp_b_note["document"]["recordKey"], "note:fanout")

                rudp_note = sub_rudp.read_next()
                self.assertEqual(rudp_note["schemaVersion"], "cultnet.database_change_raw.v0")
                self.assertEqual(rudp_note["document"]["recordKey"], "note:fanout")
        finally:
            server.stop()

    def test_authority_loopback_and_p256_coordinate_length_validation(self) -> None:
        self.assertTrue(is_loopback_endpoint("https://127.0.0.1:443/a"))
        self.assertTrue(is_loopback_endpoint("https://127.5.6.7:443/a"))
        self.assertTrue(is_loopback_endpoint("https://[::1]:443/a"))
        self.assertTrue(is_loopback_endpoint("https://localhost:443/a"))
        self.assertFalse(is_loopback_endpoint("https://loopback:443/a"))
        self.assertFalse(is_loopback_endpoint("https://127.999.999.999:443/a"))

        short_b64 = base64.b64encode(b"short").decode("ascii")
        valid_b64 = base64.b64encode(b"\x01" * 32).decode("ascii")
        with self.assertRaises(ValueError):
            P256PublicKey("k1", short_b64, valid_b64)
        with self.assertRaises(ValueError):
            P256PublicKey("k1", valid_b64, short_b64)

    def test_commit_quorum_candidates_rejects_snake_case_shard_id_bypass(self) -> None:
        node = CultMesh.create_node(runtime_id="sim-shard-guard")
        verifier = CultMeshHmacAuthorityLeaseVerifier({"odin": b"secret-key"})
        leases = CultMeshAuthorityLeaseCatalog(signature_verifier=verifier.verify)
        now = datetime.now(UTC)
        leases.upsert(
            verifier.issue(
                CultMeshAuthorityLease(
                    lease_id="lease:sim-allowed",
                    verse_id="local",
                    peer_id="sim-shard-guard",
                    roles=("simulation-authority",),
                    shard_ids=("allowed-shard",),
                    valid_from=now - timedelta(seconds=5),
                    expires_at=now + timedelta(seconds=60),
                    issuer_runtime_id="odin",
                )
            )
        )
        peer = CultMeshPeerCard(
            peer_id="sim-shard-guard",
            verse_id="local",
            endpoints=("rudp://127.0.0.1:3075",),
            roles=("simulation-authority",),
            shard_ids=("allowed-shard",),
            authority_lease_id="lease:sim-allowed",
        )
        peers = CultMeshPeerCatalog()
        peers.upsert(peer)
        session = CultMesh.create_game_session(
            node,
            CultMeshGameSessionOptions(peer_catalog=peers, authority_leases=leases),
        )
        snake_case_forbidden = {
            "shard_id": "forbidden-shard",
            "shard_epoch": 1,
            "frame": 1,
            "subject_id": "bob",
            "claim_kind": "hit",
            "claim_hash": "hash-forbidden",
            "witness_count": 1,
            "support_weight": 1.0,
            "total_weight": 1.0,
            "confidence": 1.0,
            "hasQuorum": True,
        }
        with self.assertRaises(PermissionError):
            session.commit_quorum_candidates([snake_case_forbidden], peer=peer, at=now)

    def test_server_and_session_enforce_observation_weight_resolver(self) -> None:
        from cultnet_py import CultNetPeerError

        verifier = CultMeshHmacAuthorityLeaseVerifier({"odin": b"secret-key"})
        leases = CultMeshAuthorityLeaseCatalog(signature_verifier=verifier.verify)
        peers = CultMeshPeerCatalog()
        now = datetime.now(UTC)
        for witness_id in ("forged-peer", "honest-1", "honest-2", "trusted-arbiter"):
            leases.upsert(
                verifier.issue(
                    CultMeshAuthorityLease(
                        lease_id=f"lease:{witness_id}",
                        verse_id="local",
                        peer_id=witness_id,
                        roles=("simulation-observer",),
                        shard_ids=("arena",),
                        valid_from=now - timedelta(seconds=5),
                        expires_at=now + timedelta(minutes=5),
                        issuer_runtime_id="odin",
                        authority_epoch=1,
                    )
                )
            )
            peers.upsert(
                CultMeshPeerCard(
                    peer_id=witness_id,
                    verse_id="local",
                    endpoints=("rudp://127.0.0.1:0",),
                    roles=("simulation-observer",),
                    shard_ids=("arena",),
                    authority_lease_id=f"lease:{witness_id}",
                )
            )

        honest_hash = compute_simulation_claim_hash("hit", "honest")
        forged_hash = compute_simulation_claim_hash("hit", "forged")

        # 1. Default server-side resolver caps every network peer at 1.0.
        session = CultMesh.create_game_session(
            CultMesh.create_node(runtime_id="obs-weight-host"),
            CultMeshGameSessionOptions(
                peer_catalog=peers,
                authority_leases=leases,
                consensus_options=CultNetSimulationConsensusOptions(
                    minimum_witnesses=2,
                    minimum_weight=2.0,
                    quorum_ratio=0.5,
                ),
            ),
        )
        server = session.serve(display_name="Weight Enforced Server")
        try:
            from cultnet_py import parse_message

            client = CultMesh.create_client("127.0.0.1", server.port, timeout_seconds=2.0)

            for bad_weight in (50.0, True, False, None, float("nan"), float("inf"), 0.0, -1.0, 100.1):
                forged_msg = simulation_observation(
                    message_id="obs-forged",
                    witness_runtime_id="forged-peer",
                    shard_id="arena",
                    shard_epoch=1,
                    frame=10,
                    subject_id="bob",
                    claim_kind="hit",
                    claim_hash=forged_hash,
                ).to_wire()
                forged_msg["observation"]["weight"] = bad_weight
                with self.assertRaises(CultNetPeerError) as raised:
                    client.request(
                        forged_msg,
                        expected_schema_version="cultnet.simulation_consensus_candidate.v0",
                    )
                resp = raised.exception.response
                self.assertEqual(resp["code"], "message_invalid")
                self.assertEqual(resp["details"]["field"], "weight")
                parsed = parse_message(msgpack.packb(resp, use_bin_type=True))
                self.assertEqual(parsed.body["code"], "message_invalid")
                self.assertEqual(len(session.observation_hub.observations), 0)

                # Local session.submit_observation rejects invalid / over-resolved weights too.
                with self.assertRaises(ValueError):
                    session.submit_observation(forged_msg)
                self.assertEqual(len(session.observation_hub.observations), 0)

            # Arbitrary-precision integer overflow (10**400) raises ValueError cleanly (never OverflowError).
            huge_msg = simulation_observation(
                message_id="obs-huge",
                witness_runtime_id="forged-peer",
                shard_id="arena",
                shard_epoch=1,
                frame=11,
                subject_id="bob",
                claim_kind="hit",
                claim_hash=forged_hash,
            ).to_wire()
            huge_msg["observation"]["weight"] = 10**400
            with self.assertRaises(ValueError):
                session.submit_observation(huge_msg)
            huge_resp = server._candidate_responses(huge_msg)
            self.assertEqual(huge_resp[0]["code"], "message_invalid")
            self.assertEqual(huge_resp[0]["details"]["field"], "weight")
            self.assertEqual(parse_message(msgpack.packb(huge_resp[0], use_bin_type=True)).body["code"], "message_invalid")
            self.assertEqual(len(session.observation_hub.observations), 0)

            for witness_id in ("honest-1", "honest-2"):
                cand = client.request(
                    simulation_observation(
                        message_id=f"obs-{witness_id}",
                        witness_runtime_id=witness_id,
                        shard_id="arena",
                        shard_epoch=1,
                        frame=10,
                        subject_id="bob",
                        claim_kind="hit",
                        claim_hash=honest_hash,
                        weight=1.0,
                    ),
                    expected_schema_version="cultnet.simulation_consensus_candidate.v0",
                )
            self.assertEqual(cand["claimHash"], honest_hash)
            self.assertTrue(cand["hasQuorum"])
            self.assertEqual(cand["supportWeight"], 2.0)
            self.assertEqual(len(session.observation_hub.observations), 2)
        finally:
            server.stop()

        # 2. Custom server-side resolver grants trusted-arbiter weight 3.0, rejects 3.1,
        #    and resists TOCTOU mutation inside the resolver.
        resolver_calls = 0

        def _toctou_and_arbiter_resolver(msg_or_obs: object, _peer: object) -> float:
            nonlocal resolver_calls
            resolver_calls += 1
            if isinstance(msg_or_obs, dict):
                inner = msg_or_obs.get("observation", msg_or_obs)
                if isinstance(inner, dict):
                    # Attempt to mutate the message during resolution; server must ignore it.
                    inner["weight"] = 99.0
                    if inner.get("witnessRuntimeId") == "trusted-arbiter":
                        return 3.0
            elif getattr(msg_or_obs, "witness_runtime_id", None) == "trusted-arbiter":
                return 3.0
            return 1.0

        arbiter_session = CultMesh.create_game_session(
            CultMesh.create_node(runtime_id="obs-arbiter-host"),
            CultMeshGameSessionOptions(
                peer_catalog=peers,
                authority_leases=leases,
                observation_weight_resolver=_toctou_and_arbiter_resolver,
            ),
        )
        arbiter_server = arbiter_session.serve(display_name="Arbiter Weight Server")
        try:
            from cultnet_py import create_rudp_schema_transport, parse_message

            client = CultMesh.create_client("127.0.0.1", arbiter_server.port, timeout_seconds=2.0)
            ok_cand = client.request(
                simulation_observation(
                    message_id="obs-arbiter-ok",
                    witness_runtime_id="trusted-arbiter",
                    shard_id="arena",
                    shard_epoch=1,
                    frame=20,
                    subject_id="bob",
                    claim_kind="hit",
                    claim_hash=honest_hash,
                    weight=3.0,
                ),
                expected_schema_version="cultnet.simulation_consensus_candidate.v0",
            )
            self.assertEqual(ok_cand["supportWeight"], 3.0)
            self.assertEqual(arbiter_session.observation_hub.observations[-1]["weight"], 3.0)
            self.assertEqual(len(arbiter_session.observation_hub.observations), 1)

            # Missing non-weight field fails BEFORE invoking resolver and reports field="observation".
            calls_before_blank = resolver_calls
            blank_msg = simulation_observation(
                message_id="obs-blank-hash",
                witness_runtime_id="trusted-arbiter",
                shard_id="arena",
                shard_epoch=1,
                frame=20,
                subject_id="bob",
                claim_kind="hit",
                claim_hash="",
                weight=1.0,
            ).to_wire()
            with self.assertRaises(CultNetPeerError) as blank_err:
                client.request(
                    blank_msg,
                    expected_schema_version="cultnet.simulation_consensus_candidate.v0",
                )
            self.assertEqual(blank_err.exception.response["code"], "message_invalid")
            self.assertEqual(blank_err.exception.response["details"]["field"], "observation")
            self.assertEqual(resolver_calls, calls_before_blank)

            with self.assertRaises(CultNetPeerError) as over_err:
                client.request(
                    simulation_observation(
                        message_id="obs-arbiter-over",
                        witness_runtime_id="trusted-arbiter",
                        shard_id="arena",
                        shard_epoch=1,
                        frame=21,
                        subject_id="bob",
                        claim_kind="hit",
                        claim_hash=forged_hash,
                        weight=3.1,
                    ),
                    expected_schema_version="cultnet.simulation_consensus_candidate.v0",
                )
            self.assertEqual(over_err.exception.response["code"], "message_invalid")
            self.assertEqual(over_err.exception.response["details"]["field"], "weight")
            self.assertEqual(
                parse_message(msgpack.packb(over_err.exception.response, use_bin_type=True)).body["code"],
                "message_invalid",
            )
            self.assertEqual(len(arbiter_session.observation_hub.observations), 1)
        finally:
            arbiter_server.stop()

        # 3. Unexpected non-ValueError exception inside resolver returns conformant message_invalid
        #    over both TCP and RUDP without leaking internal error details.
        boom_session = CultMesh.create_game_session(
            CultMesh.create_node(runtime_id="obs-boom-host"),
            CultMeshGameSessionOptions(
                peer_catalog=peers,
                authority_leases=leases,
                observation_weight_resolver=lambda _m, _p: (_ for _ in ()).throw(RuntimeError("secret-resolver-crash")),
            ),
        )
        boom_server = boom_session.serve(display_name="Boom Resolver Server")
        try:
            from cultnet_py import create_rudp_schema_transport, parse_message

            tcp_client = CultMesh.create_client("127.0.0.1", boom_server.port, timeout_seconds=2.0)
            msg = simulation_observation(
                message_id="obs-boom-tcp",
                witness_runtime_id="honest-1",
                shard_id="arena",
                shard_epoch=1,
                frame=30,
                subject_id="bob",
                claim_kind="hit",
                claim_hash=honest_hash,
            ).to_wire()
            with self.assertRaises(CultNetPeerError) as tcp_err:
                tcp_client.request(msg, expected_schema_version="cultnet.simulation_consensus_candidate.v0")
            self.assertEqual(tcp_err.exception.response["code"], "message_invalid")
            self.assertNotIn("secret-resolver-crash", tcp_err.exception.response["error"])
            self.assertEqual(
                parse_message(msgpack.packb(tcp_err.exception.response, use_bin_type=True)).body["code"],
                "message_invalid",
            )

            with create_rudp_schema_transport(
                host="127.0.0.1",
                port=boom_server.port,
                connection_id=boom_server.rudp_connection_id,
                timeout_seconds=2.0,
                runtime_id="honest-1",
            ) as rudp_transport:
                rudp_transport.send("schema", msgpack.packb(msg, use_bin_type=True))
                rudp_reply = msgpack.unpackb(rudp_transport.receive(timeout_seconds=2.0).payload, raw=False)
                self.assertEqual(rudp_reply["code"], "message_invalid")
                self.assertNotIn("secret-resolver-crash", rudp_reply["error"])
                self.assertEqual(
                    parse_message(msgpack.packb(rudp_reply, use_bin_type=True)).body["code"],
                    "message_invalid",
                )
            self.assertEqual(len(boom_session.observation_hub.observations), 0)
        finally:
            boom_server.stop()


if __name__ == "__main__":
    unittest.main()
