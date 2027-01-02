from __future__ import annotations

import errno
import secrets
import socket
import threading
import time
from collections.abc import Callable
from collections import deque
from dataclasses import dataclass, field
from enum import Enum
from typing import Any, BinaryIO

from .framing import DEFAULT_MAX_PAYLOAD_BYTES, read_frame, write_frame

RUDP_MAGIC = b"CNR0"
RUDP_VERSION = 0
RUDP_FIXED_HEADER_BYTES = 36
MAX_RUDP_CHANNEL_ID_BYTES = 255


@dataclass(frozen=True)
class CultNetTransportStats:
    bytes_received: int = 0
    bytes_sent: int = 0
    frames_received: int = 0
    frames_sent: int = 0
    # Datagrams read and discarded because they belong to no session on this
    # transport: malformed frames, another session's connection id, a sender
    # that is not the peer, or a packet the session refuses.
    packets_dropped: int = 0
    # Datagrams a multi-peer server could not send to one peer and lost: each is
    # a transient failure, never a reason to end a session.
    send_failures: int = 0


@dataclass(frozen=True)
class CultNetReconnectPolicy:
    schema_version: str = "cultnet.reconnect_policy.v0"
    policy_id: str = "default"
    base_delay_ms: int = 1000
    max_delay_ms: int = 30000
    max_jitter_ms: int = 250
    max_attempts: int | None = None

    def to_wire(self) -> dict[str, Any]:
        wire: dict[str, Any] = {
            "schemaVersion": self.schema_version,
            "policyId": self.policy_id,
            "baseDelayMs": self.base_delay_ms,
            "maxDelayMs": self.max_delay_ms,
            "maxJitterMs": self.max_jitter_ms,
        }
        if self.max_attempts is not None:
            wire["maxAttempts"] = self.max_attempts
        return wire


def create_reconnect_policy(
    *,
    policy_id: str = "default",
    base_delay_ms: int = 1000,
    max_delay_ms: int = 30000,
    max_jitter_ms: int = 250,
    max_attempts: int | None = None,
) -> CultNetReconnectPolicy:
    return CultNetReconnectPolicy(
        policy_id=policy_id or "default",
        base_delay_ms=base_delay_ms,
        max_delay_ms=max_delay_ms,
        max_jitter_ms=max_jitter_ms,
        max_attempts=max_attempts,
    )


def compute_reconnect_delay_ms(policy: CultNetReconnectPolicy, attempt: int, jitter_ms: int = 0) -> int:
    normalized_attempt = max(1, int(attempt))
    capped_base_delay = min(policy.max_delay_ms, policy.base_delay_ms * (2 ** (normalized_attempt - 1)))
    bounded_jitter = max(0, min(policy.max_jitter_ms, int(jitter_ms)))
    return capped_base_delay + bounded_jitter


@dataclass(frozen=True)
class CultNetReconnectDecision:
    attempt: int
    should_retry: bool
    delay_ms: int = 0
    next_attempt_at_ms: int | None = None
    exhausted: bool = False


@dataclass
class CultNetReconnectController:
    policy: CultNetReconnectPolicy = field(default_factory=create_reconnect_policy)
    attempt: int = 0
    next_attempt_at_ms: int | None = None
    exhausted: bool = False

    def reset(self) -> None:
        self.attempt = 0
        self.next_attempt_at_ms = None
        self.exhausted = False

    def can_attempt(self, now_ms: int) -> bool:
        return not self.exhausted and (self.next_attempt_at_ms is None or now_ms >= self.next_attempt_at_ms)

    def record_failure(self, now_ms: int, jitter_ms: int = 0) -> CultNetReconnectDecision:
        next_attempt = self.attempt + 1
        if self.policy.max_attempts is not None and next_attempt > self.policy.max_attempts:
            self.exhausted = True
            self.next_attempt_at_ms = None
            return CultNetReconnectDecision(
                attempt=self.attempt,
                should_retry=False,
                exhausted=True,
            )

        self.attempt = next_attempt
        delay_ms = compute_reconnect_delay_ms(self.policy, self.attempt, jitter_ms)
        self.next_attempt_at_ms = int(now_ms) + delay_ms
        return CultNetReconnectDecision(
            attempt=self.attempt,
            should_retry=True,
            delay_ms=delay_ms,
            next_attempt_at_ms=self.next_attempt_at_ms,
        )


CultNetRudpReconnectScheduler = Callable[[int, Callable[[], None]], Callable[[], None]]


def _default_rudp_reconnect_scheduler(delay_ms: int, callback: Callable[[], None]) -> Callable[[], None]:
    timer = threading.Timer(max(0, delay_ms) / 1000.0, callback)
    timer.daemon = True
    timer.start()
    return timer.cancel


class CultNetRudpReconnectLoop:
    def __init__(
        self,
        create_transport: Callable[[], CultNetRudpSocketTransportConnection],
        *,
        reconnect_policy: CultNetReconnectPolicy | None = None,
        connect_payload: bytes = b"",
        now_ms: Callable[[], int] | None = None,
        jitter_ms: Callable[[], int] | None = None,
        scheduler: CultNetRudpReconnectScheduler | None = None,
    ) -> None:
        self.reconnect_controller = CultNetReconnectController(reconnect_policy or create_reconnect_policy())
        self._create_transport = create_transport
        self._connect_payload = bytes(connect_payload)
        self._now_ms = now_ms or _now_ms
        self._jitter_ms = jitter_ms or (lambda: 0)
        self._scheduler = scheduler or _default_rudp_reconnect_scheduler
        self._cancel_timer: Callable[[], None] | None = None
        self._stopped = True
        self.transport: CultNetRudpSocketTransportConnection | None = None

    def start(self) -> CultNetRudpSocketTransportConnection:
        self._stopped = False
        self.reconnect_controller.reset()
        return self._open_transport()

    def stop(self) -> None:
        self._stopped = True
        if self._cancel_timer is not None:
            self._cancel_timer()
            self._cancel_timer = None
        transport = self.transport
        self.transport = None
        if transport is not None:
            transport.close()
        self.reconnect_controller.reset()

    def mark_connected(self) -> None:
        self.reconnect_controller.reset()

    def handle_closed(self) -> CultNetReconnectDecision | None:
        self.transport = None
        return self._schedule_reconnect()

    def _open_transport(self) -> CultNetRudpSocketTransportConnection:
        transport = self._create_transport()
        self.transport = transport
        try:
            transport.connect(self._connect_payload)
        except Exception:
            self.transport = None
            transport.close()
            self._schedule_reconnect()
            raise
        return transport

    def _schedule_reconnect(self) -> CultNetReconnectDecision | None:
        if self._stopped or self._cancel_timer is not None:
            return None

        decision = self.reconnect_controller.record_failure(self._now_ms(), self._jitter_ms())
        if not decision.should_retry:
            return decision

        def reconnect() -> None:
            self._cancel_timer = None
            if not self._stopped and self.reconnect_controller.can_attempt(self._now_ms()):
                self._open_transport()

        self._cancel_timer = self._scheduler(decision.delay_ms, reconnect)
        return decision


@dataclass(frozen=True)
class CultNetTransportFrame:
    channel_id: str
    payload: bytes


def create_tcp_framed_transport_profile(
    runtime_id: str,
    *,
    transport_id: str = "tcp-framed",
    host: str | None = None,
    port: int | None = None,
    max_payload_bytes: int | None = None,
    max_fragment_bytes: int | None = None,
) -> dict[str, Any]:
    channel: dict[str, Any] = {
        "channelId": "schema",
        "delivery": "reliable",
        "ordering": "ordered",
    }
    if max_payload_bytes is not None:
        channel["maxPayloadBytes"] = max_payload_bytes
    if max_fragment_bytes is not None:
        channel["maxFragmentBytes"] = max_fragment_bytes

    transport: dict[str, Any] = {
        "transportId": transport_id,
        "protocol": "tcp_framed",
        "wireContracts": ["cultnet.schema.v0"],
        "channels": [channel],
    }
    if host is not None:
        transport["host"] = host
    if port is not None:
        transport["port"] = port

    return {
        "schemaVersion": "cultnet.transport_profile.v0",
        "runtimeId": runtime_id,
        "transports": [transport],
    }


class CultNetRudpPacketType(str, Enum):
    CONNECT = "connect"
    ACCEPT = "accept"
    DATA = "data"
    ACK = "ack"
    PING = "ping"
    PONG = "pong"
    DISCONNECT = "disconnect"


@dataclass(frozen=True)
class CultNetRudpPacket:
    packet_type: CultNetRudpPacketType
    connection_id: int
    sequence: int
    ack: int
    ack_mask: int
    channel_id: str
    reliable: bool = False
    ordered: bool = False
    sequenced: bool = False
    fragment_id: int = 0
    fragment_index: int = 0
    fragment_count: int = 0
    payload: bytes = b""


@dataclass(frozen=True)
class CultNetRudpDeliveredFrame:
    channel_id: str
    payload: bytes
    sequence: int


@dataclass(frozen=True)
class CultNetRudpReceiveResult:
    delivered: tuple[CultNetRudpDeliveredFrame, ...] = field(default_factory=tuple)
    ready_to_send: tuple[CultNetRudpPacket, ...] = field(default_factory=tuple)
    reply: CultNetRudpPacket | None = None
    pong: bool = False
    pong_payload: bytes = b""
    disconnected: bool = False
    disconnect_reason: bytes = b""


# How long a client keeps retransmitting a Connect nobody answered before it
# abandons that attempt for a fresh one. A Connect the server answers with an
# Ack, never an Accept, is one the server judged stale (see `accept_connect`);
# retransmitting the same sequence would never change its mind.
_RUDP_CONNECT_ATTEMPT_MS = 3_000


def _draw_sequence() -> int:
    """A sequence drawn from a secure source in [1, 2^31). The Connect's
    sequence is what tells a peer whether a Connect repeats one it already
    accepted or starts a new session, so two sessions must not share one by
    default."""
    return 1 + secrets.randbelow(2**31 - 1)


def _at_or_before(sequence: int, mark: int, window: int) -> bool:
    """Whether `sequence` is at or before `mark` in serial order, within the
    receive window. The compare is modular, so it holds across the wrap of the
    32-bit space; a sequence further back than the window is the duplicate
    test's below-window clause, and one ahead of the mark is never before it."""
    return ((mark - sequence) & 0xFFFFFFFF) < window


def _seq_before(a: int, b: int) -> bool:
    return a != b and ((b - a) & 0xFFFFFFFF) < 0x80000000


def _seq_after(a: int, b: int) -> bool:
    return _seq_before(b, a)


def _seq_at_or_before(a: int, b: int) -> bool:
    return a == b or ((b - a) & 0xFFFFFFFF) < 0x80000000


def _seq_diff(a: int, b: int) -> int:
    return (a - b) & 0xFFFFFFFF


def _seq_signed_diff(a: int, b: int) -> int:
    diff = (a - b) & 0xFFFFFFFF
    return diff - 0x100000000 if diff >= 0x80000000 else diff


def _packet_acknowledges(packet: "CultNetRudpPacket", sequence: int) -> bool:
    if packet.ack == sequence:
        return True
    return any(
        packet.ack_mask & (1 << bit) and ((packet.ack - bit - 1) & 0xFFFFFFFF) == sequence
        for bit in range(32)
    )


@dataclass(frozen=True)
class CultNetRudpSessionOptions:
    connection_id: int
    # The first sequence this session issues. Unset, the session draws its own
    # at random: every session is a new identity to its peer, and an options
    # object reused for several must not give them one sequence.
    initial_sequence: int | None = None
    resend_delay_ms: int = 250
    max_pending_reliable_packets: int | None = 256
    max_ordered_buffered_frames: int = 1_024
    max_ordered_buffered_bytes: int = 4 * 1024 * 1024
    max_fragments_per_set: int = 4_096
    max_pending_fragment_bytes: int = 4 * 1024 * 1024


@dataclass(frozen=True)
class CultNetRudpSendOptions:
    reliable: bool = False
    ordered: bool = False
    sequenced: bool = False
    now_ms: int = 0


class CultNetRudpSocketMode(str, Enum):
    CLIENT = "client"
    SERVER = "server"


@dataclass(frozen=True)
class CultNetRudpSocketTransportOptions:
    runtime_id: str
    socket: socket.socket
    mode: CultNetRudpSocketMode
    connection_id: int
    remote_addr: tuple[str, int] | None = None
    initial_sequence: int | None = None
    resend_delay_ms: int = 250
    transport_id: str = "rudp"
    max_payload_bytes: int | None = None
    max_fragment_bytes: int | None = None
    max_pending_reliable_packets: int | None = 256
    reconnect_policy: CultNetReconnectPolicy | dict[str, Any] | None = None


@dataclass
class _PendingReliablePacket:
    packet: CultNetRudpPacket
    last_sent_at_ms: int
    resend_count: int = 0


_RUDP_PACKET_TYPE_TO_CODE = {
    CultNetRudpPacketType.CONNECT: 1,
    CultNetRudpPacketType.ACCEPT: 2,
    CultNetRudpPacketType.DATA: 3,
    CultNetRudpPacketType.ACK: 4,
    CultNetRudpPacketType.PING: 5,
    CultNetRudpPacketType.PONG: 6,
    CultNetRudpPacketType.DISCONNECT: 7,
}
_RUDP_PACKET_TYPE_FROM_CODE = {value: key for key, value in _RUDP_PACKET_TYPE_TO_CODE.items()}


def create_rudp_transport_profile(
    runtime_id: str,
    *,
    transport_id: str = "rudp",
    host: str | None = None,
    port: int | None = None,
    max_payload_bytes: int | None = None,
    max_fragment_bytes: int | None = None,
    max_pending_reliable_packets: int | None = None,
    reconnect_policy: CultNetReconnectPolicy | dict[str, Any] | None = None,
) -> dict[str, Any]:
    def channel(channel_id: str, delivery: str, ordering: str) -> dict[str, Any]:
        value: dict[str, Any] = {
            "channelId": channel_id,
            "delivery": delivery,
            "ordering": ordering,
        }
        if max_payload_bytes is not None:
            value["maxPayloadBytes"] = max_payload_bytes
        if max_fragment_bytes is not None:
            value["maxFragmentBytes"] = max_fragment_bytes
        if max_pending_reliable_packets is not None:
            value["maxPendingReliablePackets"] = max_pending_reliable_packets
        return value

    transport: dict[str, Any] = {
        "transportId": transport_id,
        "protocol": "rudp",
        "wireContracts": ["cultnet.schema.v0"],
        "reconnectPolicy": (
            reconnect_policy.to_wire()
            if isinstance(reconnect_policy, CultNetReconnectPolicy)
            else reconnect_policy or create_reconnect_policy().to_wire()
        ),
        "channels": [
            channel("schema", "reliable", "ordered"),
            channel("latest", "unreliable", "sequenced"),
            channel("realtime", "unreliable", "unordered"),
        ],
    }
    if host is not None:
        transport["host"] = host
    if port is not None:
        transport["port"] = port

    return {
        "schemaVersion": "cultnet.transport_profile.v0",
        "runtimeId": runtime_id,
        "transports": [transport],
    }


UNSENDABLE_PACKET_REASON = "packet could not be sent"
REFUSED_PACKET_REASON = b"session refused a packet"

# The fixed name of each permanent send failure, keyed by errno, Winsock equivalents included.
_PERMANENT_SEND_ERROR_CODES = {
    code: name
    for code, name in (
        (errno.EMSGSIZE, "EMSGSIZE"),
        (errno.EINVAL, "EINVAL"),
        (errno.EAFNOSUPPORT, "EAFNOSUPPORT"),
        (getattr(errno, "WSAEMSGSIZE", None), "EMSGSIZE"),
        (getattr(errno, "WSAEINVAL", None), "EINVAL"),
        (getattr(errno, "WSAEAFNOSUPPORT", None), "EAFNOSUPPORT"),
    )
    if code is not None
}
_UNKNOWN_SEND_ERROR = "UNKNOWN"


def send_error_code(error: OSError) -> str:
    """The fixed name of a failed send's cause: EMSGSIZE, EINVAL or EAFNOSUPPORT for a
    failure that can never pass (`is_permanent_send_error`), UNKNOWN for anything else. An
    unsendable session's goodbye carries this name, never the error's own text, which is the
    platform's wording and can quote an address."""
    return _PERMANENT_SEND_ERROR_CODES.get(error.errno, _UNKNOWN_SEND_ERROR)


def is_permanent_send_error(error: OSError) -> bool:
    """Whether a failed `sendto` can never succeed for the datagram as built, so resending
    it is pointless: it is too large for a datagram (EMSGSIZE), its address is malformed for
    the socket (EINVAL), or belongs to another address family (EAFNOSUPPORT), with their
    Winsock equivalents. Everything else (no route, full buffers, firewall drops, a refusal
    reported for an earlier datagram, an interrupted call) is a property of the path or the
    moment and may pass, so it is a lost datagram, not a reason to end a session."""
    return send_error_code(error) != _UNKNOWN_SEND_ERROR


class CultNetRudpSession:
    RELIABLE_SEND_WINDOW_PACKETS = 32
    RECEIVED_SEQUENCE_WINDOW = 4_096
    MAX_TRACKED_CHANNELS = 64
    RECEIVE_AHEAD_WINDOW = 1_024
    DEFAULT_MAX_PENDING_RELIABLE_PACKETS = 256
    MAX_ORDERED_BUFFERED_FRAMES = 1_024
    MAX_ORDERED_BUFFERED_BYTES = 4 * 1024 * 1024
    MAX_FRAGMENTS_PER_SET = 4_096
    MAX_PENDING_FRAGMENT_BYTES = 4 * 1024 * 1024
    MAX_ACCEPT_RESENDS = 8
    # Flow window: a reliable packet is admitted only while its sequence is at most FLOW_WINDOW_SEQUENCES above the
    # lowest unacked one and the payload above that sequence stays within FLOW_WINDOW_BYTES.
    FLOW_WINDOW_SEQUENCES = 1_023
    FLOW_WINDOW_BYTES = 4 * 1024 * 1024

    def __init__(self, options: CultNetRudpSessionOptions) -> None:
        self.connection_id = _uint32(options.connection_id, "connection_id")
        self.resend_delay_ms = options.resend_delay_ms
        if options.max_pending_reliable_packets is not None and options.max_pending_reliable_packets <= 0:
            raise ValueError("RUDP max_pending_reliable_packets must be greater than zero")
        if options.max_ordered_buffered_frames <= 0:
            raise ValueError("RUDP max_ordered_buffered_frames must be greater than zero")
        if options.max_ordered_buffered_bytes <= 0:
            raise ValueError("RUDP max_ordered_buffered_bytes must be greater than zero")
        if options.max_fragments_per_set <= 0:
            raise ValueError("RUDP max_fragments_per_set must be greater than zero")
        if options.max_pending_fragment_bytes <= 0:
            raise ValueError("RUDP max_pending_fragment_bytes must be greater than zero")
        self.max_pending_reliable_packets = (
            self.DEFAULT_MAX_PENDING_RELIABLE_PACKETS
            if options.max_pending_reliable_packets is None
            else options.max_pending_reliable_packets
        )
        self._max_ordered_buffered_frames = options.max_ordered_buffered_frames
        self._max_ordered_buffered_bytes = options.max_ordered_buffered_bytes
        self._max_fragments_per_set = options.max_fragments_per_set
        self._max_pending_fragment_bytes = options.max_pending_fragment_bytes
        self._next_sequence = _uint32(
            _draw_sequence() if options.initial_sequence is None else options.initial_sequence,
            "initial_sequence",
        )
        if self._next_sequence == 0xFFFFFFFF:
            raise ValueError("RUDP initial_sequence must leave room for a reliable packet")
        self._next_sequenced_by_channel: dict[str, int] = {}
        self._next_fragment_id = 1
        self._connected = False
        # Advances every time a generation ends. Everything issued in a
        # generation (writes, flushes) belongs to it and dies with it.
        self._generation = 0
        # True from the end of a generation until the next Connect or Accept
        # begins one. A flush started in that interval has no live generation
        # to wait on.
        self._ended = False
        # The sequence of the Connect that started the current generation: sent
        # by this side, or accepted from the peer. A Connect repeats exactly when
        # the session is connected and the Connect carries this sequence.
        self._connect_sequence: int | None = None
        # A Connect this side sent is unanswered. Only then is an Accept honoured.
        self._awaiting_accept = False
        # When the unanswered Connect first went out; `due_resends` abandons it
        # for a fresh attempt once _RUDP_CONNECT_ATTEMPT_MS has passed.
        self._connect_started_at_ms = 0
        # The payload of the Connect this side sent, kept so a fresh attempt can
        # always be built whatever became of the pending packet.
        self._connect_payload = b""
        self._last_received_at_ms: int | None = None
        self._highest_received_sequence: int | None = None
        self._received_sequences: set[int] = set()
        self._latest_sequenced_by_channel: dict[str, int] = {}
        self._pending_reliable: dict[int, _PendingReliablePacket] = {}
        # Payload sizes of acknowledged reliable sequences above the lowest unacknowledged one. The receiver still
        # holds those bytes behind the gap, so the flow window keeps counting them until the lowest sequence passes them.
        self._acked_above_lowest: dict[int, int] = {}
        self._queued_reliable: deque[CultNetRudpPacket] = deque()
        # Every reliable sequence up to and including this one has been received
        # since the peer state was last reset. Only the handshake seeds it: the
        # peer's Connect on the accepting side, the peer's Accept on the
        # connecting side. Reliable data that arrives before that is refused.
        self._received_through: int | None = None
        # Ordered frames received but not yet deliverable, keyed by first
        # sequence. A frame is held for exactly one reason: a reliable sequence
        # below it has not arrived.
        self._ordered_held: dict[int, CultNetRudpDeliveredFrame] = {}
        self._fragment_buffers: dict[tuple[str, int], dict[str, Any]] = {}
        # Matches cultnet-rs max_pending_fragment_sets. A set that loses one
        # fragment is never completed; without a bound it is kept for the life
        # of the session and the map grows under any loss on a fragmenting channel.
        self._max_pending_fragment_sets = 64
        self._pending_fragment_bytes = 0
        self._fragment_sets_evicted = 0

    @property
    def connected(self) -> bool:
        return self._connected

    @property
    def fragment_sets_evicted(self) -> int:
        """Incomplete fragment sets dropped to admit newer ones; one lost payload each."""
        return self._fragment_sets_evicted

    @property
    def last_received_at_ms(self) -> int | None:
        return self._last_received_at_ms

    @property
    def pending_reliable_sequences(self) -> tuple[int, ...]:
        lowest = self._lowest_pending_sequence()
        if lowest is None:
            return ()
        return tuple(sorted(self._pending_reliable, key=lambda seq: _seq_diff(seq, lowest)))

    @property
    def queued_reliable_packet_count(self) -> int:
        return len(self._queued_reliable)

    @property
    def outstanding_reliable_packet_count(self) -> int:
        return len(self._pending_reliable) + len(self._queued_reliable)

    @property
    def generation(self) -> int:
        return self._generation

    @property
    def ended(self) -> bool:
        return self._ended

    def _end_session(self) -> None:
        """The one way a session generation ends. The session stops being
        connected and what it still owed the peer dies with it: a write not yet
        acknowledged is dropped, so no later session retransmits it or credits
        an ack to it. What was learned from the peer is not touched: the peer
        may not know the session ended, and forgetting what it sent would let its
        retransmits be delivered twice."""
        self._connected = False
        self._ended = True
        self._awaiting_accept = False
        self._generation += 1
        self._pending_reliable.clear()
        self._acked_above_lowest.clear()
        self._queued_reliable.clear()

    def reset_peer_state(self) -> None:
        """Ends the current generation and forgets everything learned from the peer; sequence numbers already issued stay issued."""
        self._end_session()
        self._last_received_at_ms = None
        self._highest_received_sequence = None
        self._received_sequences.clear()
        self._next_sequenced_by_channel.clear()
        self._latest_sequenced_by_channel.clear()
        self._received_through = None
        self._ordered_held.clear()
        self._fragment_buffers.clear()
        self._pending_fragment_bytes = 0
        self._fragment_sets_evicted = 0

    @property
    def pending_fragment_bytes(self) -> int:
        return self._pending_fragment_bytes

    @property
    def next_sequence(self) -> int:
        return self._next_sequence

    def withdraw_send(self, first_sequence: int) -> None:
        """Undoes a send that never reached the wire: every packet it created at or after
        `first_sequence`, pending or queued, leaves no trace and its sequences are reissued,
        so the peer never sees a gap. Only valid while nothing else has been sent since."""
        for sequence in [s for s in self._pending_reliable if _seq_diff(s, first_sequence) < 0x80000000]:
            del self._pending_reliable[sequence]
        kept = [p for p in self._queued_reliable if _seq_before(p.sequence, first_sequence)]
        self._queued_reliable.clear()
        self._queued_reliable.extend(kept)
        self._next_sequence = first_sequence

    def end_with(self, reason: bytes) -> CultNetRudpPacket:
        """Ends a session whose peer's frame was refused or failed after the session acknowledged
        it. The peer's sequences are forgotten before the goodbye is built, or its ack field would
        acknowledge the very frame that was refused."""
        self.reset_peer_state()
        return self.create_disconnect(reason)

    def create_connect(self, now_ms: int = 0, payload: bytes = b"") -> CultNetRudpPacket:
        # A session that has had a peer starts a new generation: nothing it
        # learned from that peer describes the one this Connect reaches, and
        # what it still owed that peer no longer takes room in the queue.
        if self._connect_sequence is not None:
            self.reset_peer_state()
        self._ensure_reliable_capacity(1)
        self._ended = False
        packet = self._create_packet(
            CultNetRudpPacketType.CONNECT,
            "control",
            payload,
            reliable=True,
            ordered=True,
        )
        self._connect_sequence = packet.sequence
        self._awaiting_accept = True
        self._connect_started_at_ms = now_ms
        self._connect_payload = packet.payload
        self._track_reliable(packet, now_ms)
        return packet

    def connect_repeats(self, packet: CultNetRudpPacket) -> bool:
        """Whether `packet` is a Connect this session's current generation
        already owns: a retransmit of the Connect that started it (the session
        is connected and the sequence is that Connect's), or a stale copy of an
        earlier attempt by the same client (a sequence before it, within the
        receive window). Servers that keep one session per peer ask this to tell
        a Connect that starts a new session from one that does not; anything
        else that reaches `accept_connect` starts a new generation."""
        return (
            packet.packet_type == CultNetRudpPacketType.CONNECT
            and self._connected
            and self._connect_sequence is not None
            and (
                self._connect_sequence == packet.sequence
                or self._connect_is_stale(packet.sequence, self._connect_sequence)
            )
        )

    def _connect_is_stale(self, sequence: int, current: int) -> bool:
        """A Connect that precedes the current generation's within the receive
        window is the client's earlier attempt, delayed in the network: a client
        that retried never sends a lower sequence again. Restarting on it would
        strand the client, which honours only the Accept for its newest Connect.
        The rule is TCP's answer to a delayed SYN (RFC 5961's challenge ACK):
        keep the connection and answer with an Ack. A restarted client whose
        random initial sequence lands in this window is answered the same way
        and abandons the attempt for a fresh draw (_RUDP_CONNECT_ATTEMPT_MS)."""
        return sequence != current and _at_or_before(sequence, current, self.RECEIVED_SEQUENCE_WINDOW)

    def accept_connect(
        self,
        packet: CultNetRudpPacket,
        now_ms: int = 0,
        payload: bytes = b"",
    ) -> CultNetRudpPacket:
        """Answers a Connect. A repeat of the accepted one queues nothing, so a
        Connect storm cannot grow the reliable queue: the reply is the Accept
        still awaiting acknowledgement, or an Ack once it was acknowledged. A
        stale copy of an earlier attempt gets the same reply and changes nothing
        else: it is not evidence the peer is alive. Any other Connect ends the
        current generation, forgets the peer and accepts a new one."""
        self._require_connection(packet)
        if packet.packet_type != CultNetRudpPacketType.CONNECT:
            raise ValueError(f"Expected RUDP connect packet, got {packet.packet_type.value}")

        if self.connect_repeats(packet):
            if self._connect_sequence == packet.sequence:
                self._apply_acknowledgements(packet)
                self._remember_received(packet.sequence)
                self._last_received_at_ms = now_ms
            for sequence, pending in list(self._pending_reliable.items()):
                if pending.packet.packet_type == CultNetRudpPacketType.ACCEPT:
                    if pending.resend_count >= self.MAX_ACCEPT_RESENDS:
                        del self._pending_reliable[sequence]
                        return self.create_ack()
                    pending.last_sent_at_ms = now_ms
                    pending.resend_count += 1
                    return pending.packet
            return self.create_ack()
        self.reset_peer_state()
        self._ensure_reliable_capacity(1)
        self._seed_received(packet.sequence)
        self._last_received_at_ms = now_ms
        self._connect_sequence = packet.sequence
        self._connected = True
        self._ended = False
        response = self._create_packet(
            CultNetRudpPacketType.ACCEPT,
            "control",
            payload,
            reliable=True,
            ordered=True,
        )
        self._track_reliable(response, now_ms)
        return response

    def send(
        self,
        channel_id: str,
        payload: bytes,
        options: CultNetRudpSendOptions | None = None,
    ) -> CultNetRudpPacket:
        resolved = options or CultNetRudpSendOptions()
        if resolved.reliable and (self._queued_reliable or not self._window_admits(self._next_sequence, len(payload))):
            raise ValueError("RUDP reliable send window is full; receive acknowledgements before sending")
        return self.send_many(channel_id, payload, resolved)[0]

    def send_many(
        self,
        channel_id: str,
        payload: bytes,
        options: CultNetRudpSendOptions | None = None,
        *,
        max_fragment_bytes: int | None = None,
    ) -> tuple[CultNetRudpPacket, ...]:
        if not self._connected:
            raise ValueError("Cannot send RUDP data before the session is connected")

        options = options or CultNetRudpSendOptions()
        if options.ordered and not options.reliable:
            raise ValueError("RUDP ordered delivery requires reliability")
        if max_fragment_bytes is not None and max_fragment_bytes <= 0:
            raise ValueError("RUDP max_fragment_bytes must be greater than zero")

        if max_fragment_bytes is None or len(payload) <= max_fragment_bytes:
            self._ensure_reliable_capacity(1 if options.reliable else 0)
            packet = self._create_packet(
                CultNetRudpPacketType.DATA,
                channel_id,
                payload,
                reliable=options.reliable,
                ordered=options.ordered,
                sequenced=options.sequenced,
            )
            return self._admit_reliable_packets((packet,), options.now_ms) if packet.reliable else (packet,)

        fragment_count = (len(payload) + max_fragment_bytes - 1) // max_fragment_bytes
        if fragment_count > 0xFFFF:
            raise ValueError("RUDP payload requires more than 65535 fragments")
        self._ensure_reliable_capacity(fragment_count if options.reliable else 0)

        fragment_id = self._allocate_fragment_id()
        packets: list[CultNetRudpPacket] = []
        for index in range(fragment_count):
            start = index * max_fragment_bytes
            packet = self._create_packet(
                CultNetRudpPacketType.DATA,
                channel_id,
                payload[start:start + max_fragment_bytes],
                reliable=options.reliable,
                ordered=options.ordered,
                sequenced=options.sequenced,
                fragment_id=fragment_id,
                fragment_index=index,
                fragment_count=fragment_count,
            )
            packets.append(packet)
        return self._admit_reliable_packets(tuple(packets), options.now_ms) if options.reliable else tuple(packets)

    def receive(self, packet: CultNetRudpPacket, now_ms: int = 0) -> CultNetRudpReceiveResult:
        self._require_connection(packet)
        # An Accept counts only while this side's Connect is unanswered and the
        # Accept names it. A late or duplicate one, or one from an earlier
        # generation, must not seed the watermark or revive an ended session.
        honours_accept = (
            packet.packet_type == CultNetRudpPacketType.ACCEPT
            and self._awaiting_accept
            and self._connect_sequence is not None
            and _packet_acknowledges(packet, self._connect_sequence)
        )
        if packet.packet_type == CultNetRudpPacketType.ACCEPT and not honours_accept:
            return CultNetRudpReceiveResult()
        # While this side's Connect awaits its Accept, only the Accept it
        # honours retires it: an Ack that names the Connect (a server's reply to
        # a repeat or a stale copy) says the server did not start a session.
        if honours_accept or not self._awaiting_accept:
            self._apply_acknowledgements(packet)
        ready_to_send = self._promote_queued_reliable(now_ms)
        self._last_received_at_ms = now_ms

        if honours_accept:
            self._awaiting_accept = False
            self._seed_received(packet.sequence)
            self._connected = True
            return CultNetRudpReceiveResult(ready_to_send=ready_to_send)

        if packet.packet_type == CultNetRudpPacketType.PING:
            return CultNetRudpReceiveResult(
                ready_to_send=ready_to_send,
                reply=self._create_packet(CultNetRudpPacketType.PONG, "control", packet.payload)
            )

        if packet.packet_type in (CultNetRudpPacketType.ACK, CultNetRudpPacketType.PONG):
            return CultNetRudpReceiveResult(
                ready_to_send=ready_to_send,
                pong=packet.packet_type == CultNetRudpPacketType.PONG,
                pong_payload=bytes(packet.payload) if packet.packet_type == CultNetRudpPacketType.PONG else b"",
            )

        if packet.packet_type == CultNetRudpPacketType.DISCONNECT:
            self._end_session()
            return CultNetRudpReceiveResult(
                ready_to_send=ready_to_send,
                disconnected=True,
                disconnect_reason=bytes(packet.payload),
            )

        if packet.packet_type != CultNetRudpPacketType.DATA:
            return CultNetRudpReceiveResult(ready_to_send=ready_to_send)

        # Reliable data before the handshake has seeded the watermark has no place
        # in the order: refuse it unremembered, so it is not acknowledged and the
        # sender retransmits it once the handshake is done.
        if packet.reliable and self._received_through is None:
            return CultNetRudpReceiveResult(ready_to_send=ready_to_send)

        # Reject sequences outside the forward receive-ahead window, including
        # the exact RFC 1982 2^31 antipode (_seq_diff == 0x80000000).
        ahead = (
            _seq_diff(packet.sequence, self._highest_received_sequence)
            if self._highest_received_sequence is not None
            else 0
        )
        far_ahead = (
            packet.reliable
            and self._highest_received_sequence is not None
            and ahead > self.RECEIVE_AHEAD_WINDOW
            and ahead <= 0x80000000
        )
        if far_ahead:
            return CultNetRudpReceiveResult(ready_to_send=ready_to_send)

        duplicate = packet.reliable and self._was_received(packet.sequence)
        if packet.reliable:
            self._remember_received(packet.sequence)
        if duplicate:
            return CultNetRudpReceiveResult(ready_to_send=ready_to_send)

        delivered: list[CultNetRudpDeliveredFrame] = []
        reassembled = self._reassemble(packet)
        if reassembled is not None:
            frame, ordered, next_sequence = reassembled
            if ordered:
                self._ordered_held[frame.sequence] = frame
            elif not packet.sequenced:
                delivered.append(frame)
            else:
                if (
                    frame.channel_id not in self._latest_sequenced_by_channel
                    and len(self._latest_sequenced_by_channel) >= self.MAX_TRACKED_CHANNELS
                ):
                    raise ValueError("RUDP session has too many sequenced channels")
                newest_sequence = (next_sequence - 1) & 0xFFFFFFFF
                latest_sequence = self._latest_sequenced_by_channel.get(frame.channel_id)
                if latest_sequence is None or _seq_after(newest_sequence, latest_sequence):
                    self._latest_sequenced_by_channel[frame.channel_id] = newest_sequence
                    delivered.append(frame)

        # Any reliable packet may have advanced the watermark, a fragment or an
        # unordered frame as much as an ordered one, so the drain runs after all
        # of them.
        delivered.extend(self._drain_ordered())
        return CultNetRudpReceiveResult(delivered=tuple(delivered), ready_to_send=ready_to_send)

    def create_ack(self) -> CultNetRudpPacket:
        ack, ack_mask = self._ack_state()
        return CultNetRudpPacket(
            packet_type=CultNetRudpPacketType.ACK,
            connection_id=self.connection_id,
            sequence=0,
            ack=ack,
            ack_mask=ack_mask,
            channel_id="control",
            payload=b"",
        )

    def create_ack_for(self, sequence: int) -> CultNetRudpPacket:
        return CultNetRudpPacket(
            packet_type=CultNetRudpPacketType.ACK,
            connection_id=self.connection_id,
            sequence=0,
            ack=_uint32(sequence, "ack sequence"),
            ack_mask=0,
            channel_id="control",
            payload=b"",
        )

    def create_ack_for_received(self, sequence: int) -> CultNetRudpPacket:
        # What `receive` refused is not acknowledged by name (the ack carries only
        # what was received), so its sender retransmits it.
        received_sequence = _uint32(sequence, "received sequence")
        if not self._was_received(received_sequence):
            return self.create_ack()
        ack, _ = self._ack_state()
        if _seq_at_or_before(received_sequence, ack) and _seq_diff(ack, received_sequence) <= 32:
            return self.create_ack()
        return self.create_ack_for(received_sequence)

    def create_ping(self, payload: bytes = b"") -> CultNetRudpPacket:
        return self._create_packet(CultNetRudpPacketType.PING, "control", payload)

    def end_unsendable_session(self, error: OSError) -> CultNetRudpPacket:
        """Ends a session that owes its peer a packet that can never be sent as built
        (see `is_permanent_send_error`). Resending it would fail forever, and dropping it
        would leave a reliable sequence the peer waits on for good, so the session cannot
        be kept. Returns the goodbye for the peer; its reason names the failure by its fixed
        name (`send_error_code`), never the error's text."""
        self.reset_peer_state()
        return self.create_disconnect(f"{UNSENDABLE_PACKET_REASON}: {send_error_code(error)}".encode("utf-8"))

    def create_disconnect(self, reason: bytes = b"") -> CultNetRudpPacket:
        self._end_session()
        return self._create_packet(CultNetRudpPacketType.DISCONNECT, "control", reason)

    def check_timeout(self, now_ms: int, timeout_ms: int) -> bool:
        if not self._connected or self._last_received_at_ms is None:
            return False
        if now_ms - self._last_received_at_ms <= timeout_ms:
            return False
        self._end_session()
        return True

    def due_resends(self, now_ms: int) -> tuple[CultNetRudpPacket, ...]:
        fresh = self._abandon_unanswered_connect(now_ms)
        if fresh is not None:
            return (fresh,)
        due: list[CultNetRudpPacket] = []
        for sequence, pending in list(self._pending_reliable.items()):
            if now_ms - pending.last_sent_at_ms >= self.resend_delay_ms:
                if pending.packet.packet_type == CultNetRudpPacketType.ACCEPT and pending.resend_count >= self.MAX_ACCEPT_RESENDS:
                    del self._pending_reliable[sequence]
                    continue
                pending.last_sent_at_ms = now_ms
                pending.resend_count += 1
                due.append(pending.packet)
        due.sort(key=lambda packet: _seq_diff(packet.sequence, self._lowest_pending_sequence() or packet.sequence))
        return tuple(due)

    def _abandon_unanswered_connect(self, now_ms: int) -> CultNetRudpPacket | None:
        """A Connect unanswered for _RUDP_CONNECT_ATTEMPT_MS is replaced, not
        retransmitted further, by a Connect with the same payload and the
        abandoned sequence plus the receive window less one. Nothing was ever
        sent in an unanswered generation, so no sequence issued so far is owed.
        The jump keeps a late copy of the abandoned Connect inside the new one's
        stale window, so a server that took the new Connect answers the copy
        with an Ack instead of restarting; and it leaves the stale window of
        whatever generation the server holds, unless that generation sits
        exactly at the jump, and then the next attempt leaves it. The first
        Connect of a session is the only one drawn at random."""
        if not self._awaiting_accept or now_ms - self._connect_started_at_ms < _RUDP_CONNECT_ATTEMPT_MS:
            return None
        if self._connect_sequence is None:
            return None
        self._next_sequence = (self._connect_sequence + self.RECEIVED_SEQUENCE_WINDOW - 1) & 0xFFFFFFFF
        return self.create_connect(now_ms, self._connect_payload)

    def _create_packet(
        self,
        packet_type: CultNetRudpPacketType,
        channel_id: str,
        payload: bytes,
        *,
        reliable: bool = False,
        ordered: bool = False,
        sequenced: bool = False,
        fragment_id: int = 0,
        fragment_index: int = 0,
        fragment_count: int = 0,
    ) -> CultNetRudpPacket:
        if reliable:
            sequence = self._next_sequence
            self._next_sequence = (self._next_sequence + 1) & 0xFFFFFFFF
        elif sequenced:
            sequence = self._next_sequenced_by_channel.get(channel_id, 1)
            self._next_sequenced_by_channel[channel_id] = (sequence + 1) & 0xFFFFFFFF
        else:
            sequence = 0
        ack, ack_mask = self._ack_state()
        return CultNetRudpPacket(
            packet_type=packet_type,
            connection_id=self.connection_id,
            sequence=sequence,
            ack=ack,
            ack_mask=ack_mask,
            channel_id=channel_id,
            reliable=reliable,
            ordered=ordered,
            sequenced=sequenced,
            fragment_id=fragment_id,
            fragment_index=fragment_index,
            fragment_count=fragment_count,
            payload=bytes(payload),
        )

    def _track_reliable(self, packet: CultNetRudpPacket, now_ms: int) -> None:
        self._pending_reliable[packet.sequence] = _PendingReliablePacket(
            packet=CultNetRudpPacket(
                packet_type=packet.packet_type,
                connection_id=packet.connection_id,
                sequence=packet.sequence,
                ack=packet.ack,
                ack_mask=packet.ack_mask,
                channel_id=packet.channel_id,
                reliable=packet.reliable,
                ordered=packet.ordered,
                sequenced=packet.sequenced,
                fragment_id=packet.fragment_id,
                fragment_index=packet.fragment_index,
                fragment_count=packet.fragment_count,
                payload=bytes(packet.payload),
            ),
            last_sent_at_ms=now_ms,
        )

    def _lowest_pending_sequence(self) -> int | None:
        lowest: int | None = None
        for sequence in self._pending_reliable:
            if lowest is None or _seq_before(sequence, lowest):
                lowest = sequence
        return lowest

    def _window_admits(self, sequence: int, payload_length: int) -> bool:
        """Whether a reliable packet may go on the wire now: the window has a slot, and its sequence and the
        payload above the lowest unacked sequence stay inside the flow window. With nothing pending, any packet
        is admissible."""
        if len(self._pending_reliable) >= self.RELIABLE_SEND_WINDOW_PACKETS:
            return False
        lowest = self._lowest_pending_sequence()
        if lowest is None:
            return True
        bytes_above = sum(
            len(pending.packet.payload) for pending_sequence, pending in self._pending_reliable.items() if _seq_after(pending_sequence, lowest)
        ) + sum(self._acked_above_lowest.values())
        return _seq_diff(sequence, lowest) <= self.FLOW_WINDOW_SEQUENCES and bytes_above + payload_length <= self.FLOW_WINDOW_BYTES

    def _admit_reliable_packets(
        self,
        packets: tuple[CultNetRudpPacket, ...],
        now_ms: int,
    ) -> tuple[CultNetRudpPacket, ...]:
        ready: list[CultNetRudpPacket] = []
        for packet in packets:
            if not self._queued_reliable and self._window_admits(packet.sequence, len(packet.payload)):
                self._track_reliable(packet, now_ms)
                ready.append(packet)
            else:
                self._queued_reliable.append(packet)
        return tuple(ready)

    def _promote_queued_reliable(self, now_ms: int) -> tuple[CultNetRudpPacket, ...]:
        ready: list[CultNetRudpPacket] = []
        while self._queued_reliable and self._window_admits(
            self._queued_reliable[0].sequence, len(self._queued_reliable[0].payload)
        ):
            packet = self._queued_reliable.popleft()
            self._track_reliable(packet, now_ms)
            ready.append(packet)
        return tuple(ready)

    def _ensure_reliable_capacity(self, packet_count: int) -> None:
        if packet_count == 0 or self.max_pending_reliable_packets is None:
            return
        if self.outstanding_reliable_packet_count + packet_count > self.max_pending_reliable_packets:
            raise ValueError("RUDP reliable send queue is full")

    def _apply_acknowledgements(self, packet: CultNetRudpPacket) -> None:
        self._acknowledge(packet.ack)
        for bit in range(32):
            if packet.ack_mask & (1 << bit):
                self._acknowledge((packet.ack - bit - 1) & 0xFFFFFFFF)
        # Acknowledged sizes stop counting once the lowest unacknowledged sequence passes them, and all of them stop
        # when nothing is unacknowledged.
        lowest = self._lowest_pending_sequence()
        self._acked_above_lowest = (
            {} if lowest is None else {sequence: length for sequence, length in self._acked_above_lowest.items() if _seq_after(sequence, lowest)}
        )

    def _acknowledge(self, sequence: int) -> None:
        pending = self._pending_reliable.pop(sequence, None)
        if pending is not None:
            self._acked_above_lowest[sequence] = len(pending.packet.payload)

    def _seed_received(self, sequence: int) -> None:
        """The handshake's one act on the watermark: the peer's Connect or Accept
        is the first sequence of the session, whatever else it has sent."""
        self._received_through = sequence
        self._remember_received(sequence)

    def _was_received(self, sequence: int) -> bool:
        """The one duplicate test: true for a sequence in the window that was
        received, for one below the window, and for one at or before the
        watermark. The watermark starts at the handshake's seed, so a frame the
        peer sent in an earlier generation (every sequence it issued is below the
        Connect that began this one) is a duplicate of something already
        delivered and is acknowledged, never delivered again."""
        return (
            sequence in self._received_sequences
            or (
                self._highest_received_sequence is not None
                and _seq_before(sequence, self._highest_received_sequence)
                and _seq_diff(self._highest_received_sequence, sequence) >= self.RECEIVED_SEQUENCE_WINDOW
            )
            or (
                self._received_through is not None
                and _at_or_before(sequence, self._received_through, self.RECEIVED_SEQUENCE_WINDOW)
            )
        )

    def _remember_received(self, sequence: int) -> None:
        self._received_sequences.add(sequence)
        if self._received_through is not None:
            through = self._received_through
            while ((through + 1) & 0xFFFFFFFF) in self._received_sequences:
                through = (through + 1) & 0xFFFFFFFF
            self._received_through = through
        if self._highest_received_sequence is None or _seq_after(sequence, self._highest_received_sequence):
            self._highest_received_sequence = sequence
        if len(self._received_sequences) > self.RECEIVED_SEQUENCE_WINDOW:
            highest = self._highest_received_sequence if self._highest_received_sequence is not None else sequence
            self._received_sequences = {
                received for received in self._received_sequences
                if _seq_diff(highest, received) < self.RECEIVED_SEQUENCE_WINDOW
            }

    def _ack_state(self) -> tuple[int, int]:
        ack = self._highest_received_sequence or 0
        ack_mask = 0
        for bit in range(32):
            if ((ack - bit - 1) & 0xFFFFFFFF) in self._received_sequences:
                ack_mask |= 1 << bit
        return ack, ack_mask

    def _reassemble(self, packet: CultNetRudpPacket) -> tuple[CultNetRudpDeliveredFrame, bool, int] | None:
        if packet.fragment_count == 0:
            return (
                CultNetRudpDeliveredFrame(packet.channel_id, bytes(packet.payload), packet.sequence),
                packet.ordered,
                (packet.sequence + 1) & 0xFFFFFFFF,
            )
        if packet.fragment_id == 0:
            raise ValueError("RUDP fragmented packet must have a non-zero fragment id")
        if packet.fragment_count > self._max_fragments_per_set:
            raise ValueError("RUDP fragment count exceeds maximum fragments per set")
        if packet.fragment_index >= packet.fragment_count:
            raise ValueError("RUDP fragment index must be lower than fragment count")

        incoming_payload = bytes(packet.payload)
        if packet.fragment_count > 1 and len(incoming_payload) == 0:
            raise ValueError("RUDP multi-fragment packet must not carry an empty payload")
        if len(incoming_payload) > self._max_pending_fragment_bytes:
            raise ValueError("RUDP fragment payload exceeds maximum pending fragment bytes")

        key = (packet.channel_id, packet.fragment_id)
        if key not in self._fragment_buffers:
            while len(self._fragment_buffers) >= self._max_pending_fragment_sets:
                if not self._evict_oldest_fragment_set(None):
                    break
            buffer = {
                "fragment_count": packet.fragment_count,
                "reliable": packet.reliable,
                "ordered": packet.ordered,
                "sequenced": packet.sequenced,
                "payloads": {},
                "sequences": {},
                "total_bytes": 0,
            }
            self._fragment_buffers[key] = buffer
        else:
            # Refresh LRU insertion order on touch.
            buffer = self._fragment_buffers.pop(key)
            self._fragment_buffers[key] = buffer

        if (
            buffer["fragment_count"] != packet.fragment_count
            or buffer["reliable"] != packet.reliable
            or buffer["ordered"] != packet.ordered
            or buffer["sequenced"] != packet.sequenced
        ):
            raise ValueError("RUDP fragment metadata changed within a fragment set")

        prev_chunk = buffer["payloads"].get(packet.fragment_index)
        delta_bytes = len(incoming_payload) - (len(prev_chunk) if prev_chunk is not None else 0)
        while delta_bytes > 0 and self._pending_fragment_bytes + delta_bytes > self._max_pending_fragment_bytes:
            if not self._evict_oldest_fragment_set(key):
                if not buffer["payloads"] and buffer["total_bytes"] == 0:
                    self._fragment_buffers.pop(key, None)
                raise ValueError("RUDP pending fragment byte buffer is full")

        buffer["payloads"][packet.fragment_index] = incoming_payload
        buffer["sequences"][packet.fragment_index] = packet.sequence
        buffer["total_bytes"] += delta_bytes
        self._pending_fragment_bytes += delta_bytes
        if len(buffer["payloads"]) < packet.fragment_count:
            return None

        payload = b"".join(buffer["payloads"][index] for index in range(packet.fragment_count))
        sequences = [buffer["sequences"][index] for index in range(packet.fragment_count)]
        self._pending_fragment_bytes -= buffer["total_bytes"]
        del self._fragment_buffers[key]
        min_seq = sequences[0]
        max_seq = sequences[0]
        for seq in sequences[1:]:
            if _seq_before(seq, min_seq):
                min_seq = seq
            if _seq_after(seq, max_seq):
                max_seq = seq
        return (
            CultNetRudpDeliveredFrame(packet.channel_id, payload, min_seq),
            bool(buffer["ordered"]),
            (max_seq + 1) & 0xFFFFFFFF,
        )

    def _evict_oldest_fragment_set(self, exclude_key: tuple[str, int] | None) -> bool:
        for candidate_key, candidate_buffer in list(self._fragment_buffers.items()):
            if exclude_key is not None and candidate_key == exclude_key:
                continue
            self._pending_fragment_bytes -= candidate_buffer["total_bytes"]
            del self._fragment_buffers[candidate_key]
            self._fragment_sets_evicted += 1
            return True
        return False

    def _drain_ordered(self) -> list[CultNetRudpDeliveredFrame]:
        """Delivers, in sequence order, every held ordered frame whose first
        sequence is at most one past the watermark. Ordered delivery has one
        owner: the watermark. A frame this call does not deliver waits for the
        sequence below it, and nothing else releases it."""
        if self._received_through is None:
            return []
        through = self._received_through
        boundary = (through + 1) & 0xFFFFFFFF
        releasable = [sequence for sequence in self._ordered_held if _seq_at_or_before(sequence, boundary)]
        releasable.sort(key=lambda seq: _seq_signed_diff(seq, through))
        delivered = [self._ordered_held.pop(sequence) for sequence in releasable]
        if len(self._ordered_held) > self._max_ordered_buffered_frames:
            raise ValueError("RUDP ordered hold buffer is full")
        if sum(len(frame.payload) for frame in self._ordered_held.values()) > self._max_ordered_buffered_bytes:
            raise ValueError("RUDP ordered hold buffer is full")
        if len({frame.channel_id for frame in self._ordered_held.values()}) > self.MAX_TRACKED_CHANNELS:
            raise ValueError("RUDP session has too many ordered channels")
        return delivered

    def _allocate_fragment_id(self) -> int:
        fragment_id = self._next_fragment_id
        self._next_fragment_id += 1
        if self._next_fragment_id > 0xFFFF:
            self._next_fragment_id = 1
        return fragment_id

    def _require_connection(self, packet: CultNetRudpPacket) -> None:
        if packet.connection_id != self.connection_id:
            raise ValueError(
                f"RUDP packet belongs to connection {packet.connection_id}, expected {self.connection_id}"
            )


class CultNetRudpSocketTransportConnection:
    def __init__(self, options: CultNetRudpSocketTransportOptions) -> None:
        self.socket = options.socket
        self.mode = CultNetRudpSocketMode(options.mode)
        self.remote_addr = options.remote_addr
        self.max_fragment_bytes = options.max_fragment_bytes
        self.session = CultNetRudpSession(
            CultNetRudpSessionOptions(
                connection_id=options.connection_id,
                initial_sequence=options.initial_sequence,
                resend_delay_ms=options.resend_delay_ms,
                max_pending_reliable_packets=options.max_pending_reliable_packets,
            )
        )
        host, port = self.socket.getsockname()[:2]
        self.profile = create_rudp_transport_profile(
            options.runtime_id,
            transport_id=options.transport_id,
            host=host,
            port=port,
            max_payload_bytes=options.max_payload_bytes,
            max_fragment_bytes=options.max_fragment_bytes,
            max_pending_reliable_packets=options.max_pending_reliable_packets,
            reconnect_policy=options.reconnect_policy,
        )
        self._bytes_received = 0
        self._bytes_sent = 0
        self._frames_received = 0
        self._frames_sent = 0
        self._packets_dropped = 0
        self._delivered_frames: deque[CultNetTransportFrame] = deque()
        self._closed = False
        self.disconnect_reason: bytes | None = None
        self.pong_payloads: deque[bytes] = deque()

    def __enter__(self) -> "CultNetRudpSocketTransportConnection":
        return self

    def __exit__(self, exc_type: Any, exc: Any, traceback: Any) -> None:
        self.close()

    @property
    def connected(self) -> bool:
        return self.session.connected

    @property
    def stats(self) -> CultNetTransportStats:
        return CultNetTransportStats(
            bytes_received=self._bytes_received,
            bytes_sent=self._bytes_sent,
            frames_received=self._frames_received,
            frames_sent=self._frames_sent,
            packets_dropped=self._packets_dropped,
        )

    @property
    def outstanding_reliable_packet_count(self) -> int:
        return self.session.outstanding_reliable_packet_count

    def connect(self, payload: bytes = b"") -> None:
        if self.mode != CultNetRudpSocketMode.CLIENT:
            raise ValueError("Only a client RUDP socket transport can initiate connect")
        self.disconnect_reason = None
        self._send_packet(self.session.create_connect(_now_ms(), payload))

    def send(self, channel_id: str, payload: bytes) -> None:
        """Fire-and-forget: an ack or a return is not admission; read the result frame."""
        packets = self.session.send_many(
            channel_id,
            payload,
            _channel_send_options(channel_id, _now_ms()),
            max_fragment_bytes=self.max_fragment_bytes,
        )
        for packet in packets:
            self._send_packet(packet)
        self._frames_sent += 1

    def receive_once(self) -> CultNetTransportFrame | None:
        if self._delivered_frames:
            return self._delivered_frames.popleft()

        try:
            wire, remote_addr = self.socket.recvfrom(65535)
        except TimeoutError:
            return None
        except BlockingIOError:
            return None
        self._bytes_received += len(wire)

        # What a datagram carries is the sender's business, not a fault of this
        # process: a malformed frame, another session's connection id, a sender
        # that is not the peer and a packet the session refuses are dropped and
        # counted. Only the socket ends a loop. The id is checked before the peer
        # endpoint is claimed, so a stray cannot become the peer.
        try:
            packet = decode_rudp_packet(wire)
        except ValueError:
            self._packets_dropped += 1
            return None
        if packet.connection_id != self.session.connection_id:
            self._packets_dropped += 1
            return None
        # A Connect from another endpoint is a new client, whatever sequence it
        # carries: the endpoint moves and the Connect starts a new generation.
        # Only a Connect from the peer's own endpoint can be its repeat.
        connect_from_new_endpoint = False
        if self.remote_addr is None:
            # Only a Connect claims the endpoint of a server-mode transport.
            if self.mode == CultNetRudpSocketMode.SERVER and packet.packet_type != CultNetRudpPacketType.CONNECT:
                self._packets_dropped += 1
                return None
            self.remote_addr = remote_addr
        elif remote_addr != self.remote_addr:
            if self.mode == CultNetRudpSocketMode.SERVER and packet.packet_type == CultNetRudpPacketType.CONNECT:
                self.remote_addr = remote_addr
                connect_from_new_endpoint = True
            else:
                self._packets_dropped += 1
                return None

        if self.mode == CultNetRudpSocketMode.SERVER and packet.packet_type == CultNetRudpPacketType.CONNECT:
            # The session answers a repeat of the Connect it accepted with the
            # Accept already owed, and anything else with a new generation.
            try:
                if connect_from_new_endpoint:
                    self.session.reset_peer_state()
                reply = self.session.accept_connect(packet, _now_ms())
                self.disconnect_reason = None
            except ValueError:
                self._packets_dropped += 1
                return None
            self._send_packet(reply)
            return None

        try:
            result = self.session.receive(packet, _now_ms())
        except ValueError:
            # receive() has already recorded the packet's reliable sequence, so the
            # session cannot be kept: a retransmit would be acknowledged and the
            # frame silently lost. End it and tell the peer.
            self._packets_dropped += 1
            self._end_refused_session()
            return None
        if result.reply is not None:
            self._send_packet(result.reply)
        for ready in result.ready_to_send:
            self._send_packet(ready)
        if result.pong:
            self.pong_payloads.append(result.pong_payload)
        if result.disconnected:
            self.disconnect_reason = result.disconnect_reason
            return None

        for frame in result.delivered:
            self._delivered_frames.append(
                CultNetTransportFrame(channel_id=frame.channel_id, payload=frame.payload)
            )
            self._frames_received += 1

        frame = self._delivered_frames.popleft() if self._delivered_frames else None
        if packet.packet_type == CultNetRudpPacketType.ACCEPT or (
            packet.packet_type == CultNetRudpPacketType.DATA and packet.reliable
        ):
            self._send_packet(self.session.create_ack_for_received(packet.sequence))
        return frame

    def receive(self, timeout_seconds: float | None = None) -> CultNetTransportFrame:
        deadline = None if timeout_seconds is None else time.monotonic() + timeout_seconds
        while True:
            frame = self.receive_once()
            if frame is not None:
                return frame
            self.poll_resends()
            if deadline is not None and time.monotonic() >= deadline:
                raise TimeoutError("Timed out waiting for RUDP schema frame")

    def flush_reliable(self, timeout_seconds: float = 30.0) -> None:
        deadline = time.monotonic() + max(0.0, timeout_seconds)
        original_timeout = self.socket.gettimeout()
        poll_timeout = min(original_timeout, 0.01) if original_timeout is not None else 0.01
        preserved = deque(self._delivered_frames)
        self._delivered_frames.clear()
        self.socket.settimeout(poll_timeout)
        # A flush belongs to the generation it started in: whatever ends that
        # generation, and whatever begins after it, the writes being waited on
        # are gone.
        generation = self.session.generation
        try:
            while True:
                # An ended session forgot its unacknowledged writes; reporting
                # them flushed would be a lie.
                if self.session.ended or self.session.generation != generation:
                    reason = self.disconnect_reason
                    raise ConnectionError(
                        "RUDP session ended before its reliable writes were acknowledged: "
                        + ("no reason given" if reason is None else reason.decode("utf-8", errors="replace"))
                    )
                if self.session.outstanding_reliable_packet_count == 0:
                    return
                if time.monotonic() >= deadline:
                    raise TimeoutError(
                        "RUDP reliable flush timed out with "
                        f"{self.session.outstanding_reliable_packet_count} packets outstanding"
                    )
                frame = self.receive_once()
                if frame is not None:
                    preserved.append(frame)
                self.poll_resends()
        finally:
            preserved.extend(self._delivered_frames)
            self._delivered_frames = preserved
            self.socket.settimeout(original_timeout)

    def disconnect(self, reason: bytes = b"") -> None:
        self._send_packet(self.session.create_disconnect(reason))

    def ping(self, payload: bytes = b"") -> None:
        self._send_packet(self.session.create_ping(payload))

    def check_timeout(self, timeout_ms: int, now_ms: int | None = None) -> bool:
        timed_out = self.session.check_timeout(_now_ms() if now_ms is None else now_ms, timeout_ms)
        if timed_out:
            self.disconnect_reason = b"session timed out"
        return timed_out

    def poll_resends(self) -> None:
        for packet in self.session.due_resends(_now_ms()):
            self._send_packet(packet)

    def close(self) -> None:
        if self._closed:
            return
        self._closed = True
        self.socket.close()

    def _end_refused_session(self) -> None:
        reason = REFUSED_PACKET_REASON
        goodbye = self.session.end_with(reason)
        self.disconnect_reason = reason
        try:
            self._send_packet(goodbye)
        except OSError:
            pass  # Best effort: the session ends whether or not the peer hears it.
        if self.mode == CultNetRudpSocketMode.SERVER:
            # Only a Connect can claim the endpoint again.
            self.remote_addr = None

    def _send_packet(self, packet: CultNetRudpPacket) -> None:
        if self.remote_addr is None:
            raise ValueError("RUDP socket transport does not have a remote endpoint")
        wire = encode_rudp_packet(packet)
        sent = self.socket.sendto(wire, self.remote_addr)
        self._bytes_sent += sent


def encode_rudp_packet(packet: CultNetRudpPacket) -> bytes:
    channel_id = packet.channel_id.encode("utf-8")
    if len(channel_id) > MAX_RUDP_CHANNEL_ID_BYTES:
        raise ValueError("CultNet RUDP channel id cannot exceed 255 UTF-8 bytes")
    payload = bytes(packet.payload)
    header_bytes = RUDP_FIXED_HEADER_BYTES + len(channel_id)
    return b"".join(
        [
            RUDP_MAGIC,
            RUDP_VERSION.to_bytes(1, "big"),
            _RUDP_PACKET_TYPE_TO_CODE[packet.packet_type].to_bytes(1, "big"),
            _encode_rudp_flags(packet).to_bytes(1, "big"),
            header_bytes.to_bytes(1, "big"),
            _uint32(packet.connection_id, "connection_id").to_bytes(4, "big"),
            _uint32(packet.sequence, "sequence").to_bytes(4, "big"),
            _uint32(packet.ack, "ack").to_bytes(4, "big"),
            _uint32(packet.ack_mask, "ack_mask").to_bytes(4, "big"),
            _uint16(packet.fragment_id, "fragment_id").to_bytes(2, "big"),
            _uint16(packet.fragment_index, "fragment_index").to_bytes(2, "big"),
            _uint16(packet.fragment_count, "fragment_count").to_bytes(2, "big"),
            _uint32(len(payload), "payload length").to_bytes(4, "big"),
            len(channel_id).to_bytes(1, "big"),
            b"\x00",
            channel_id,
            payload,
        ]
    )


def decode_rudp_packet(wire: bytes) -> CultNetRudpPacket:
    if len(wire) < RUDP_FIXED_HEADER_BYTES:
        raise ValueError("CultNet RUDP packet is shorter than the fixed header")
    if wire[:4] != RUDP_MAGIC:
        raise ValueError("CultNet RUDP packet has the wrong magic")
    if wire[4] != RUDP_VERSION:
        raise ValueError(f"Unsupported CultNet RUDP packet version {wire[4]}")
    try:
        packet_type = _RUDP_PACKET_TYPE_FROM_CODE[wire[5]]
    except KeyError as error:
        raise ValueError(f"Unsupported CultNet RUDP packet type {wire[5]}") from error

    header_bytes = wire[7]
    channel_id_length = wire[34]
    if header_bytes != RUDP_FIXED_HEADER_BYTES + channel_id_length:
        raise ValueError("CultNet RUDP packet header length does not match the channel id length")
    payload_length = int.from_bytes(wire[30:34], "big")
    if len(wire) != header_bytes + payload_length:
        raise ValueError("CultNet RUDP packet payload length does not match the packet size")

    flags = wire[6]
    return CultNetRudpPacket(
        packet_type=packet_type,
        connection_id=int.from_bytes(wire[8:12], "big"),
        sequence=int.from_bytes(wire[12:16], "big"),
        ack=int.from_bytes(wire[16:20], "big"),
        ack_mask=int.from_bytes(wire[20:24], "big"),
        fragment_id=int.from_bytes(wire[24:26], "big"),
        fragment_index=int.from_bytes(wire[26:28], "big"),
        fragment_count=int.from_bytes(wire[28:30], "big"),
        channel_id=wire[RUDP_FIXED_HEADER_BYTES:header_bytes].decode("utf-8"),
        reliable=bool(flags & 0b0000_0001),
        ordered=bool(flags & 0b0000_0010),
        sequenced=bool(flags & 0b0000_0100),
        payload=wire[header_bytes:],
    )


def _encode_rudp_flags(packet: CultNetRudpPacket) -> int:
    return (
        (0b0000_0001 if packet.reliable else 0)
        | (0b0000_0010 if packet.ordered else 0)
        | (0b0000_0100 if packet.sequenced else 0)
        | (0b0000_1000 if packet.fragment_count > 0 else 0)
    )


def _uint32(value: int, field_name: str) -> int:
    if value < 0 or value > 0xFFFFFFFF:
        raise ValueError(f"CultNet RUDP {field_name} must fit in uint32")
    return value


def _uint16(value: int, field_name: str) -> int:
    if value < 0 or value > 0xFFFF:
        raise ValueError(f"CultNet RUDP {field_name} must fit in uint16")
    return value


def _channel_send_options(channel_id: str, now_ms: int) -> CultNetRudpSendOptions:
    if channel_id == "schema":
        return CultNetRudpSendOptions(reliable=True, ordered=True, sequenced=False, now_ms=now_ms)
    if channel_id == "latest":
        return CultNetRudpSendOptions(reliable=False, ordered=False, sequenced=True, now_ms=now_ms)
    return CultNetRudpSendOptions(reliable=False, ordered=False, sequenced=False, now_ms=now_ms)


def _now_ms() -> int:
    return int(time.monotonic() * 1000)


class TcpFramedTransportConnection:
    def __init__(self, stream: BinaryIO, *, profile: dict[str, Any]) -> None:
        self.stream = stream
        self.profile = dict(profile)
        max_payload_bytes = DEFAULT_MAX_PAYLOAD_BYTES
        for transport in self.profile.get("transports", ()):
            for channel in transport.get("channels", ()):
                if channel.get("channelId") == "schema" and isinstance(channel.get("maxPayloadBytes"), int):
                    max_payload_bytes = channel["maxPayloadBytes"]
                    break
        self._max_payload_bytes = max_payload_bytes
        self._bytes_received = 0
        self._bytes_sent = 0
        self._frames_received = 0
        self._frames_sent = 0

    def __enter__(self) -> "TcpFramedTransportConnection":
        return self

    def __exit__(self, exc_type: Any, exc: Any, traceback: Any) -> None:
        self.close()

    @property
    def stats(self) -> CultNetTransportStats:
        return CultNetTransportStats(
            bytes_received=self._bytes_received,
            bytes_sent=self._bytes_sent,
            frames_received=self._frames_received,
            frames_sent=self._frames_sent,
        )

    def send(self, channel_id: str, payload: bytes) -> None:
        """Fire-and-forget: an ack or a return is not admission; read the result frame."""
        if channel_id != "schema":
            raise ValueError(f"tcp_framed transport only supports the schema channel, got {channel_id!r}")
        before = len(payload) + 4
        write_frame(self.stream, payload)
        flush = getattr(self.stream, "flush", None)
        if callable(flush):
            flush()
        self._bytes_sent += before
        self._frames_sent += 1

    def receive(self) -> CultNetTransportFrame:
        payload = read_frame(self.stream, max_payload_bytes=self._max_payload_bytes)
        self._bytes_received += len(payload) + 4
        self._frames_received += 1
        return CultNetTransportFrame(channel_id="schema", payload=payload)

    def close(self) -> None:
        close = getattr(self.stream, "close", None)
        if callable(close):
            close()
