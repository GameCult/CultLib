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


if __name__ == "__main__":
    unittest.main()
