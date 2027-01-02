from __future__ import annotations

import io
import socket
import struct
import time
import unittest

import msgpack

from cultnet_py.client import CultNetRawClient, CultNetSchemaTransport
from cultnet_py.framing import decode_frame, encode_frame, read_frame
from cultnet_py.rudp_server import CultNetRudpSocketServerOptions, CultNetRudpSocketTransportServer
from cultnet_py.security import CultNetSecret, CultNetServerSecurityOptions
from cultnet_py.transport import (
    CultNetRudpPacket,
    CultNetRudpPacketType,
    CultNetRudpSendOptions,
    CultNetRudpSession,
    CultNetRudpSessionOptions,
    CultNetTransportFrame,
    decode_rudp_packet,
    encode_rudp_packet,
)


class _DummyTransport(CultNetSchemaTransport):
    def __init__(self, payload: bytes) -> None:
        self._payload = payload

    def __enter__(self) -> "_DummyTransport":
        return self

    def __exit__(self, exc_type, exc, traceback) -> None:
        return None

    def send(self, channel_id: str, payload: bytes) -> None:
        return None

    def receive(self) -> CultNetTransportFrame:
        return CultNetTransportFrame(channel_id="schema", payload=self._payload)

    def close(self) -> None:
        return None


class HardeningTests(unittest.TestCase):
    def test_read_frame_rejects_oversize_before_reading_stream(self) -> None:
        header = struct.pack(">I", 1025)
        stream = io.BytesIO(header + b"x" * 16)
        with self.assertRaises(ValueError):
            read_frame(stream, max_payload_bytes=1024)
        self.assertEqual(stream.tell(), 4)

        with self.assertRaises(ValueError):
            decode_frame(encode_frame(b"a" * 65), max_payload_bytes=64)

    def test_raw_client_enforces_msgpack_unpack_limits(self) -> None:
        oversized_array = msgpack.packb({"schemaVersion": "cultnet.schema_catalog_response.v0", "x": [0] * 1_100_000})
        client = CultNetRawClient(
            host="127.0.0.1",
            port=1,
            create_transport=lambda: _DummyTransport(oversized_array),
        )
        with self.assertRaises(Exception):
            client.request(
                {"schemaVersion": "cultnet.schema_catalog_request.v0", "messageId": "1"},
                expected_schema_version="cultnet.schema_catalog_response.v0",
            )

    def test_rudp_session_bounds_and_32bit_wraparound(self) -> None:
        client = CultNetRudpSession(CultNetRudpSessionOptions(connection_id=55, initial_sequence=0xFFFFFFFE))
        server = CultNetRudpSession(
            CultNetRudpSessionOptions(
                connection_id=55,
                initial_sequence=0xFFFFFFFE,
                max_ordered_buffered_frames=4,
                max_ordered_buffered_bytes=64,
            )
        )
        connect = client.create_connect(0)
        accept = server.accept_connect(connect, 0)
        client.receive(accept, 0)

        far_ahead = CultNetRudpPacket(
            packet_type=CultNetRudpPacketType.DATA,
            connection_id=55,
            sequence=(accept.sequence + 5000) & 0xFFFFFFFF,
            ack=0,
            ack_mask=0,
            channel_id="schema",
            reliable=True,
            ordered=True,
            payload=b"\x09",
        )
        self.assertEqual(server.receive(far_ahead, 1).delivered, ())

        p1 = client.send("schema", b"\x01", CultNetRudpSendOptions(reliable=True, ordered=True, now_ms=2))
        p2 = client.send("schema", b"\x02", CultNetRudpSendOptions(reliable=True, ordered=True, now_ms=2))
        p3 = client.send("schema", b"\x03", CultNetRudpSendOptions(reliable=True, ordered=True, now_ms=2))
        p4 = client.send("schema", b"\x04", CultNetRudpSendOptions(reliable=True, ordered=True, now_ms=2))
        self.assertEqual(p1.sequence, 0xFFFFFFFF)
        self.assertEqual(p2.sequence, 0)
        self.assertEqual(p3.sequence, 1)
        self.assertEqual(p4.sequence, 2)

        self.assertEqual(server.receive(p2, 3).delivered, ())
        self.assertEqual(server.receive(p3, 3).delivered, ())
        self.assertEqual(server.receive(p4, 3).delivered, ())
        delivered = server.receive(p1, 4).delivered
        self.assertEqual([f.payload for f in delivered], [b"\x01", b"\x02", b"\x03", b"\x04"])

        # Create a gap and exceed max_ordered_buffered_frames=4.
        _ = client.send("schema", b"\x05", CultNetRudpSendOptions(reliable=True, ordered=True, now_ms=5))
        for i in range(4):
            held = client.send("schema", bytes([10 + i]), CultNetRudpSendOptions(reliable=True, ordered=True, now_ms=5))
            server.receive(held, 6)
        overflow = client.send("schema", b"\x99", CultNetRudpSendOptions(reliable=True, ordered=True, now_ms=5))
        with self.assertRaises(ValueError):
            server.receive(overflow, 6)

    def test_rudp_session_caps_accept_resends(self) -> None:
        client = CultNetRudpSession(CultNetRudpSessionOptions(connection_id=70, initial_sequence=10))
        server = CultNetRudpSession(CultNetRudpSessionOptions(connection_id=70, initial_sequence=20, resend_delay_ms=10))
        server.accept_connect(client.create_connect(0), 0)
        resends = 0
        for now_ms in range(10, 210, 10):
            resends += len(server.due_resends(now_ms))
        self.assertEqual(resends, 8)

    def test_rudp_server_enforces_max_peers_timeout_and_ack_gate(self) -> None:
        srv_sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        srv_sock.bind(("127.0.0.1", 0))
        srv_sock.settimeout(0.01)
        port = srv_sock.getsockname()[1]

        server = CultNetRudpSocketTransportServer(
            CultNetRudpSocketServerOptions(
                runtime_id="py-hardening-server",
                socket=srv_sock,
                connection_id=101,
                max_peers=1,
                peer_timeout_ms=50,
            )
        )
        c1 = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        c2 = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        c1.bind(("127.0.0.1", 0))
        c2.bind(("127.0.0.1", 0))
        c1.settimeout(0.05)
        c2.settimeout(0.05)
        try:
            s1 = CultNetRudpSession(CultNetRudpSessionOptions(connection_id=101, initial_sequence=1))
            s2 = CultNetRudpSession(CultNetRudpSessionOptions(connection_id=101, initial_sequence=2))
            c1.sendto(encode_rudp_packet(s1.create_connect(0)), ("127.0.0.1", port))
            server.try_receive_once()
            wire, _ = c1.recvfrom(65535)
            s1.receive(decode_rudp_packet(wire), 0)

            # Second peer exceeds max_peers=1 and is dropped.
            c2.sendto(encode_rudp_packet(s2.create_connect(0)), ("127.0.0.1", port))
            server.try_receive_once()
            self.assertEqual(len(server.peers), 1)

            # Unreliable data packet from c1 must NOT elicit an ACK.
            unreliable = s1.send("realtime", b"ping", CultNetRudpSendOptions(reliable=False))
            c1.sendto(encode_rudp_packet(unreliable), ("127.0.0.1", port))
            server.try_receive_once()
            with self.assertRaises((TimeoutError, BlockingIOError)):
                c1.recvfrom(65535)

            # After peer_timeout_ms, poll_resends drops idle c1.
            time.sleep(0.08)
            server.poll_resends()
            self.assertEqual(len(server.peers), 0)
        finally:
            c1.close()
            c2.close()
            server.close()

    def test_rudp_antipode_duplicate_connect_cap_fragment_bounds_withdraw_wrap_and_default_cap(self) -> None:
        # 1. Default max_pending_reliable_packets is 256.
        cap_sender = CultNetRudpSession(CultNetRudpSessionOptions(connection_id=201, initial_sequence=1))
        cap_receiver = CultNetRudpSession(CultNetRudpSessionOptions(connection_id=201, initial_sequence=10))
        cap_sender.receive(cap_receiver.accept_connect(cap_sender.create_connect(0), 0), 0)
        cap_sender.send_many("schema", bytes(256), CultNetRudpSendOptions(reliable=True, ordered=True, now_ms=1), max_fragment_bytes=1)
        self.assertEqual(cap_sender.outstanding_reliable_packet_count, 256)
        with self.assertRaisesRegex(ValueError, "reliable send queue is full"):
            cap_sender.send_many("schema", b"\x01", CultNetRudpSendOptions(reliable=True, ordered=True, now_ms=1))

        # 2. RFC 1982 antipode (highest = 1, incoming = 0x80000001).
        anti_client = CultNetRudpSession(CultNetRudpSessionOptions(connection_id=202, initial_sequence=1))
        anti_server = CultNetRudpSession(CultNetRudpSessionOptions(connection_id=202, initial_sequence=10))
        anti_client.receive(anti_server.accept_connect(anti_client.create_connect(0), 0), 0)
        for ordered in (False, True):
            res = anti_server.receive(
                CultNetRudpPacket(
                    packet_type=CultNetRudpPacketType.DATA,
                    connection_id=202,
                    sequence=0x80000001,
                    ack=0,
                    ack_mask=0,
                    channel_id="schema",
                    reliable=True,
                    ordered=ordered,
                    payload=b"\x42",
                ),
                1,
            )
            self.assertEqual(res.delivered, ())
        self.assertNotEqual(anti_server.create_ack().ack, 0x80000001)

        # 3. Duplicate CONNECT -> ACCEPT capped at 8 resends, 9th returns ACK.
        dup_client = CultNetRudpSession(CultNetRudpSessionOptions(connection_id=203, initial_sequence=10))
        dup_server = CultNetRudpSession(CultNetRudpSessionOptions(connection_id=203, initial_sequence=20))
        dup_connect = dup_client.create_connect(0)
        self.assertEqual(dup_server.accept_connect(dup_connect, 0).packet_type, CultNetRudpPacketType.ACCEPT)
        for i in range(8):
            self.assertEqual(dup_server.accept_connect(dup_connect, i + 1).packet_type, CultNetRudpPacketType.ACCEPT)
        self.assertEqual(dup_server.accept_connect(dup_connect, 10).packet_type, CultNetRudpPacketType.ACK)

        # 4. Fragment count/byte bounds and LRU eviction.
        with self.assertRaises(ValueError):
            anti_server.receive(
                CultNetRudpPacket(
                    packet_type=CultNetRudpPacketType.DATA,
                    connection_id=202,
                    sequence=2,
                    ack=0,
                    ack_mask=0,
                    channel_id="realtime",
                    fragment_id=1,
                    fragment_index=0,
                    fragment_count=4097,
                    payload=b"\x01",
                ),
                2,
            )
        byte_server = CultNetRudpSession(
            CultNetRudpSessionOptions(connection_id=204, initial_sequence=1, max_pending_fragment_bytes=10)
        )
        byte_server.accept_connect(CultNetRudpSession(CultNetRudpSessionOptions(connection_id=204, initial_sequence=1)).create_connect(0), 0)
        byte_server.receive(
            CultNetRudpPacket(CultNetRudpPacketType.DATA, 204, 2, 0, 0, "realtime", fragment_id=1, fragment_index=0, fragment_count=2, payload=b"a" * 6),
            1,
        )
        byte_server.receive(
            CultNetRudpPacket(CultNetRudpPacketType.DATA, 204, 3, 0, 0, "realtime", fragment_id=2, fragment_index=0, fragment_count=2, payload=b"b" * 4),
            1,
        )
        # Touch fragment_id=1 so fragment_id=2 is LRU and gets evicted by fragment_id=3.
        byte_server.receive(
            CultNetRudpPacket(CultNetRudpPacketType.DATA, 204, 4, 0, 0, "realtime", fragment_id=1, fragment_index=0, fragment_count=2, payload=b"a" * 6),
            2,
        )
        byte_server.receive(
            CultNetRudpPacket(CultNetRudpPacketType.DATA, 204, 5, 0, 0, "realtime", fragment_id=3, fragment_index=0, fragment_count=2, payload=b"c" * 4),
            3,
        )
        self.assertEqual(byte_server.pending_fragment_bytes, 10)
        self.assertEqual(byte_server.fragment_sets_evicted, 1)
        with self.assertRaises(ValueError):
            byte_server.receive(
                CultNetRudpPacket(CultNetRudpPacketType.DATA, 204, 6, 0, 0, "realtime", fragment_id=4, fragment_index=0, fragment_count=2, payload=b"d" * 11),
                4,
            )

        # 5. withdraw_send wraparound across 0xFFFFFFFF -> 0 -> 1.
        wrap_sender = CultNetRudpSession(CultNetRudpSessionOptions(connection_id=205, initial_sequence=0xFFFFFFFE))
        wrap_receiver = CultNetRudpSession(CultNetRudpSessionOptions(connection_id=205, initial_sequence=1))
        wrap_connect = wrap_sender.create_connect(0)
        wrap_sender.receive(wrap_receiver.accept_connect(wrap_connect, 0), 0)
        self.assertEqual(wrap_sender.outstanding_reliable_packet_count, 0)
        sent = wrap_sender.send_many("schema", b"xyz", CultNetRudpSendOptions(reliable=True, ordered=True), max_fragment_bytes=1)
        self.assertEqual([p.sequence for p in sent], [0xFFFFFFFF, 0, 1])
        wrap_sender.withdraw_send(0xFFFFFFFF)
        self.assertEqual(wrap_sender.outstanding_reliable_packet_count, 0)
        self.assertEqual(wrap_sender.next_sequence, 0xFFFFFFFF)
        reissued = wrap_sender.send("schema", b"\x07", CultNetRudpSendOptions(reliable=True, ordered=True))
        self.assertEqual(reissued.sequence, 0xFFFFFFFF)

    def test_derive_field_nonce_golden_vectors_and_token_validation_hardening(self) -> None:
        master = bytes.fromhex("000102030405060708090a0b")
        self.assertEqual(CultNetSecret.derive_field_nonce(master, "login.auth").hex(), "0d086261903400f4af7b0cb7")
        self.assertEqual(CultNetSecret.derive_field_nonce(master, "login.password").hex(), "a2a0fd5967143c308988dc07")
        self.assertEqual(CultNetSecret.derive_field_nonce(master, "register.email").hex(), "8c103e760e077ae818ad1120")
        with self.assertRaises(ValueError):
            CultNetSecret.derive_field_nonce(master[:11], "login.auth")
        with self.assertRaises(ValueError):
            CultNetSecret.derive_field_nonce(master, "")

        import hashlib
        import hmac as py_hmac

        sec = CultNetServerSecurityOptions.development()
        future = int(time.time()) + 600

        def sign_raw(raw: str) -> str:
            payload = raw.encode("utf-8")
            sig = py_hmac.new(sec.session_signing_key(), payload, hashlib.sha256).digest()
            return f"{CultNetSecret.to_base64url(payload)}.{CultNetSecret.to_base64url(sig)}"

        uid = "112233445566778899aabbccddeeff00"
        for bad_payload in (
            f"{uid}|1_000_000_000|1",
            f"{uid}|+{future}|1",
            f"{uid}|{future}|+1",
            f"{uid}|{future}| 1 ",
            f"{uid}|99999999999999999999|1",
        ):
            self.assertIsNone(CultNetSecret.try_validate_session_token(sign_raw(bad_payload), sec), bad_payload)

        with self.assertRaises(ValueError):
            CultNetSecret.from_base64url("ab+c")
        with self.assertRaises(ValueError):
            CultNetSecret.from_base64url("ab==")
        for bad_version in (-1, -0.5, 1.9, True, False):
            with self.assertRaises(ValueError):
                CultNetSecret.create_session_token(uid, future, sec, session_version=bad_version)  # type: ignore[arg-type]

    def test_rudp_ordered_hold_4mib_and_fragment_flag_mismatch(self) -> None:
        sender = CultNetRudpSession(CultNetRudpSessionOptions(connection_id=606, initial_sequence=1))
        receiver = CultNetRudpSession(CultNetRudpSessionOptions(connection_id=606, initial_sequence=10))
        sender.receive(receiver.accept_connect(sender.create_connect(0), 0), 0)

        gap = sender.send("schema", b"\x01", CultNetRudpSendOptions(reliable=True, ordered=True, now_ms=1))
        chunk = b"\x2a" * (512 * 1024)
        for _ in range(7):
            for pkt in sender.send_many(
                "schema",
                chunk,
                CultNetRudpSendOptions(reliable=True, ordered=True, now_ms=1),
                max_fragment_bytes=256 * 1024,
            ):
                self.assertEqual(receiver.receive(pkt, 2).delivered, ())
        self.assertEqual(len(receiver.receive(gap, 3).delivered), 8)

        receiver.receive(
            CultNetRudpPacket(
                packet_type=CultNetRudpPacketType.DATA,
                connection_id=606,
                sequence=100,
                ack=0,
                ack_mask=0,
                channel_id="schema",
                reliable=True,
                ordered=True,
                sequenced=False,
                fragment_id=77,
                fragment_index=0,
                fragment_count=2,
                payload=b"\x01",
            ),
            4,
        )
        with self.assertRaisesRegex(ValueError, "fragment metadata changed"):
            receiver.receive(
                CultNetRudpPacket(
                    packet_type=CultNetRudpPacketType.DATA,
                    connection_id=606,
                    sequence=0,
                    ack=0,
                    ack_mask=0,
                    channel_id="schema",
                    reliable=False,
                    ordered=True,
                    sequenced=False,
                    fragment_id=77,
                    fragment_index=1,
                    fragment_count=2,
                    payload=b"\x02",
                ),
                5,
            )

    def test_rudp_rejects_empty_multi_fragment_and_allows_single_empty_fragment(self) -> None:
        sender = CultNetRudpSession(CultNetRudpSessionOptions(connection_id=607, initial_sequence=1))
        receiver = CultNetRudpSession(CultNetRudpSessionOptions(connection_id=607, initial_sequence=10))
        sender.receive(receiver.accept_connect(sender.create_connect(0), 0), 0)

        with self.assertRaisesRegex(ValueError, "empty payload"):
            receiver.receive(
                CultNetRudpPacket(
                    packet_type=CultNetRudpPacketType.DATA,
                    connection_id=607,
                    sequence=2,
                    ack=0,
                    ack_mask=0,
                    channel_id="schema",
                    reliable=True,
                    ordered=False,
                    sequenced=False,
                    fragment_id=7,
                    fragment_index=0,
                    fragment_count=2,
                    payload=b"",
                ),
                1,
            )

        single = receiver.receive(
            CultNetRudpPacket(
                packet_type=CultNetRudpPacketType.DATA,
                connection_id=607,
                sequence=3,
                ack=0,
                ack_mask=0,
                channel_id="schema",
                reliable=True,
                ordered=False,
                sequenced=False,
                fragment_id=8,
                fragment_index=0,
                fragment_count=1,
                payload=b"",
            ),
            2,
        )
        self.assertEqual(len(single.delivered), 1)
        self.assertEqual(single.delivered[0].payload, b"")

    def test_simulation_consensus_normalizes_extreme_weights_without_nan(self) -> None:
        import math
        from cultnet_py.simulation import CultNetSimulationConsensus, CultNetSimulationConsensusOptions, CultNetSimulationObservation

        consensus = CultNetSimulationConsensus(
            CultNetSimulationConsensusOptions(
                minimum_witnesses=2,
                minimum_weight=1.0,
                quorum_ratio=0.5,
                max_observation_weight=1e308,
            )
        )
        candidates = consensus.build_candidate_objects([
            CultNetSimulationObservation("w1", "arena", 1, 10, "sub-1", "hit", "claim-a", weight=1e308),
            CultNetSimulationObservation("w2", "arena", 1, 10, "sub-1", "hit", "claim-a", weight=1e308),
            CultNetSimulationObservation("w3", "arena", 1, 10, "sub-1", "hit", "claim-b", weight=1e308),
        ])
        self.assertEqual(len(candidates), 1)
        cand = candidates[0]
        self.assertEqual(cand.claim_hash, "claim-a")
        self.assertTrue(cand.has_quorum)
        self.assertFalse(math.isnan(cand.confidence))
        self.assertAlmostEqual(cand.confidence, 2.0 / 3.0, places=6)
        self.assertFalse(math.isinf(cand.support_weight))
        self.assertFalse(math.isinf(cand.total_weight))


if __name__ == "__main__":
    unittest.main()
