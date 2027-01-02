import { randomInt } from "node:crypto";
import { EventEmitter } from "node:events";
import { type RemoteInfo, type Socket } from "node:dgram";
import { lookup } from "node:dns/promises";

import type { CultNetTransportProfile } from "./contracts";

/**
 * The address an RUDP client binds when its caller names none: loopback for a
 * loopback endpoint, otherwise the unspecified address of the endpoint's family.
 * A socket bound to loopback cannot send off the host on Windows.
 */
export async function rudpClientBindHost(endpointHost: string): Promise<string> {
  const { address, family } = await lookup(endpointHost.replace(/^\[(.*)\]$/, "$1"));
  if (family === 6) {
    return address === "::1" ? "::1" : "::";
  }
  return address.startsWith("127.") ? "127.0.0.1" : "0.0.0.0";
}
import {
  CultNetReconnectController,
  createCultNetReconnectPolicy,
  type CultNetReconnectDecision,
  type CultNetReconnectPolicy,
  type CultNetTransportConnection,
  type CultNetTransportFrame,
  type CultNetTransportStats,
} from "./transport";

const RUDP_MAGIC = [0x43, 0x4e, 0x52, 0x30] as const; // CNR0
const RUDP_VERSION = 0;
export const RUDP_FIXED_HEADER_BYTES = 36;
/// The largest UDP payload a datagram can carry: 65,535 less the UDP header and,
/// over IPv4, the minimal IP header. IPv6's header is outside its payload length.
export const MAX_UDP4_DATAGRAM_BYTES = 65_507;
export const MAX_UDP6_DATAGRAM_BYTES = 65_527;
const MAX_CHANNEL_ID_BYTES = 255;
export const CULTNET_RUDP_RELIABLE_SEND_WINDOW_PACKETS = 32;
const RUDP_RECEIVED_SEQUENCE_WINDOW = 4_096;
const RUDP_DEFAULT_MAX_PENDING_RELIABLE_PACKETS = 256;
const RUDP_MAX_FRAGMENTS_PER_SET = 4_096;
const RUDP_MAX_PENDING_FRAGMENT_BYTES = 4 * 1024 * 1024;
const RUDP_MAX_TRACKED_CHANNELS = 64;
const RUDP_RECEIVE_AHEAD_WINDOW = 1_024;
const RUDP_MAX_ORDERED_BUFFERED_FRAMES = 1_024;
const RUDP_MAX_ORDERED_BUFFERED_BYTES = 4 * 1024 * 1024;
const RUDP_MAX_ACCEPT_RESENDS = 8;
// Flow window: a reliable packet is admitted only while its sequence is at most RUDP_FLOW_WINDOW_SEQUENCES above the
// lowest unacked one and the payload above that sequence stays within RUDP_FLOW_WINDOW_BYTES.
const RUDP_FLOW_WINDOW_SEQUENCES = 1_023;
const RUDP_FLOW_WINDOW_BYTES = 4 * 1024 * 1024;

/// How long a client keeps retransmitting a Connect nobody answered before it
/// abandons that attempt for a fresh one. A Connect the server answers with an
/// Ack, never an Accept, is one the server judged stale (see `acceptConnect`);
/// retransmitting the same sequence would never change its mind.
const RUDP_CONNECT_ATTEMPT_MS = 3_000;

/// A sequence drawn from a secure source in [1, 2^31). The Connect's sequence
/// is what tells a peer whether a Connect repeats one it already accepted or
/// starts a new session, so two sessions must not share one by default.
function drawSequence(): number {
  return randomInt(1, 2 ** 31);
}

function seqBefore(a: number, b: number): boolean {
  return a !== b && (((b - a) >>> 0) < 0x8000_0000);
}

function seqAfter(a: number, b: number): boolean {
  return seqBefore(b, a);
}

function seqAtOrBefore(a: number, b: number): boolean {
  return a === b || (((b - a) >>> 0) < 0x8000_0000);
}

function seqDiff(a: number, b: number): number {
  return (a - b) >>> 0;
}

/// Whether `sequence` is at or before `mark` in serial order, within the
/// receive window. The compare is modular, so it holds across the wrap of the
/// 32-bit space; a sequence further back than the window is the duplicate
/// test's below-window clause, and one ahead of the mark is never before it.
function atOrBefore(sequence: number, mark: number): boolean {
  return ((mark - sequence) >>> 0) < RUDP_RECEIVED_SEQUENCE_WINDOW;
}

function packetAcknowledges(packet: CultNetRudpPacket, sequence: number): boolean {
  if (packet.ack === sequence) return true;
  for (let bit = 0; bit < 32; bit += 1) {
    if ((packet.ackMask & (1 << bit)) !== 0 && ((packet.ack - bit - 1) >>> 0) === sequence) return true;
  }
  return false;
}

export type CultNetRudpPacketType =
  | "connect"
  | "accept"
  | "data"
  | "ack"
  | "ping"
  | "pong"
  | "disconnect";

export interface CultNetRudpPacket {
  packetType: CultNetRudpPacketType;
  connectionId: number;
  sequence: number;
  ack: number;
  ackMask: number;
  channelId: string;
  reliable?: boolean;
  ordered?: boolean;
  sequenced?: boolean;
  fragmentId?: number;
  fragmentIndex?: number;
  fragmentCount?: number;
  payload?: Uint8Array;
}

export interface CultNetRudpDeliveredFrame {
  channelId: string;
  payload: Uint8Array;
  sequence: number;
}

export interface CultNetRudpSessionOptions {
  connectionId: number;
  initialSequence?: number;
  resendDelayMs?: number;
  maxPendingReliablePackets?: number;
  maxOrderedBufferedFrames?: number;
  maxOrderedBufferedBytes?: number;
  maxFragmentsPerSet?: number;
  maxPendingFragmentBytes?: number;
}

export interface CultNetRudpReceiveResult {
  delivered: CultNetRudpDeliveredFrame[];
  readyToSend?: CultNetRudpPacket[];
  reply?: CultNetRudpPacket;
  pong?: boolean;
  pongPayload?: Uint8Array;
  disconnected?: boolean;
  disconnectReason?: Uint8Array;
}

type PendingReliablePacket = {
  packet: CultNetRudpPacket;
  lastSentAtMs: number;
  resendCount: number;
};

type FragmentBuffer = {
  channelId: string;
  reliable: boolean;
  ordered: boolean;
  sequenced: boolean;
  fragmentCount: number;
  payloads: Map<number, Uint8Array>;
  sequences: Map<number, number>;
  totalBytes: number;
};

export interface RudpTransportProfileOptions {
  transportId?: string;
  host?: string;
  port?: number;
  maxPayloadBytes?: number;
  maxFragmentBytes?: number;
  maxPendingReliablePackets?: number;
  reconnectPolicy?: CultNetReconnectPolicy;
}

export interface CultNetRudpSocketTransportOptions {
  runtimeId: string;
  socket: Socket;
  mode: "client" | "server";
  remoteHost?: string;
  remotePort?: number;
  connectionId: number;
  initialSequence?: number;
  resendDelayMs?: number;
  resendPollMs?: number;
  transportId?: string;
  maxPayloadBytes?: number;
  maxFragmentBytes?: number;
  maxPendingReliablePackets?: number;
  reconnectPolicy?: CultNetReconnectPolicy;
}

export interface CultNetRudpReconnectTransport extends EventEmitter {
  connect(payload?: Uint8Array): void;
  close(): void;
}

export interface CultNetRudpReconnectLoopOptions {
  reconnectPolicy?: CultNetReconnectPolicy;
  createTransport: () => CultNetRudpReconnectTransport;
  connectPayload?: Uint8Array;
  nowMs?: () => number;
  jitterMs?: () => number;
  setTimer?: (callback: () => void, delayMs: number) => unknown;
  clearTimer?: (handle: unknown) => void;
}

const packetTypeToCode: Record<CultNetRudpPacketType, number> = {
  connect: 1,
  accept: 2,
  data: 3,
  ack: 4,
  ping: 5,
  pong: 6,
  disconnect: 7,
};

const packetTypeFromCode = new Map<number, CultNetRudpPacketType>(
  Object.entries(packetTypeToCode).map(([name, code]) => [code, name as CultNetRudpPacketType]),
);

export class CultNetRudpSession {
  readonly connectionId: number;
  readonly resendDelayMs: number;
  #nextSequence: number;
  readonly #nextSequencedByChannel = new Map<string, number>();
  #nextFragmentId = 1;
  #connected = false;
  /// Advances every time a generation ends. Everything issued in a generation
  /// (writes, flushes) belongs to it and dies with it.
  #generation = 0;
  /// True from the end of a generation until the next Connect or Accept begins
  /// one. A flush started in that interval has no live generation to wait on.
  #ended = false;
  /// The sequence of the Connect that started the current generation: sent by
  /// this side, or accepted from the peer. A Connect repeats exactly when the
  /// session is connected and the Connect carries this sequence.
  #connectSequence: number | undefined;
  /// A Connect this side sent is unanswered. Only then is an Accept honoured.
  #awaitingAccept = false;
  /// The payload of the Connect this side sent, kept so a fresh attempt can
  /// always be built whatever became of the pending packet.
  #connectPayload = new Uint8Array();
  /// When the unanswered Connect first went out; `dueResends` abandons it for a
  /// fresh attempt once `RUDP_CONNECT_ATTEMPT_MS` has passed.
  #connectStartedAtMs = 0;
  readonly #maxPendingReliablePackets: number | undefined;
  readonly #maxOrderedBufferedFrames: number;
  readonly #maxOrderedBufferedBytes: number;
  readonly #maxFragmentsPerSet: number;
  readonly #maxPendingFragmentBytes: number;
  #pendingFragmentBytes = 0;
  #lastReceivedAtMs: number | undefined;
  #highestReceivedSequence: number | undefined;
  readonly #receivedSequences = new Set<number>();
  readonly #latestSequencedByChannel = new Map<string, number>();
  readonly #pendingReliable = new Map<number, PendingReliablePacket>();
  /// Payload sizes of acknowledged reliable sequences above the lowest unacknowledged one. The receiver still holds
  /// those bytes behind the gap, so the flow window keeps counting them until the lowest sequence passes them.
  readonly #ackedAboveLowest = new Map<number, number>();
  readonly #queuedReliable: CultNetRudpPacket[] = [];
  /// Every reliable sequence up to and including this one has been received
  /// since the peer state was last reset. Only the handshake seeds it: the
  /// peer's Connect on the accepting side, the peer's Accept on the connecting
  /// side. Reliable data that arrives before that is refused.
  #receivedThrough: number | undefined;
  /// Ordered frames received but not yet deliverable, keyed by first sequence.
  /// A frame is held for exactly one reason: a reliable sequence below it has
  /// not arrived.
  readonly #orderedHeld = new Map<number, CultNetRudpDeliveredFrame>();
  readonly #fragmentBuffers = new Map<string, FragmentBuffer>();
  /// Matches cultnet-rs's `max_pending_fragment_sets`. A fragment set is only
  /// removed on successful reassembly, so a set that loses one fragment is
  /// stranded for the life of the session. Without a bound the map grows
  /// forever under any loss on a fragmenting channel.
  #maxPendingFragmentSets = 64;
  #fragmentSetsEvicted = 0;

  constructor(options: CultNetRudpSessionOptions) {
    this.connectionId = toUint32(options.connectionId, "connectionId");
    this.#nextSequence = toUint32(options.initialSequence ?? drawSequence(), "initialSequence");
    if (this.#nextSequence === 0xffff_ffff) {
      throw new Error("RUDP initialSequence must leave room for a reliable packet.");
    }
    this.resendDelayMs = options.resendDelayMs ?? 250;
    if (options.maxPendingReliablePackets !== undefined && options.maxPendingReliablePackets <= 0) {
      throw new Error("RUDP maxPendingReliablePackets must be greater than zero.");
    }
    this.#maxPendingReliablePackets = options.maxPendingReliablePackets ?? RUDP_DEFAULT_MAX_PENDING_RELIABLE_PACKETS;
    this.#maxOrderedBufferedFrames = options.maxOrderedBufferedFrames ?? RUDP_MAX_ORDERED_BUFFERED_FRAMES;
    this.#maxOrderedBufferedBytes = options.maxOrderedBufferedBytes ?? RUDP_MAX_ORDERED_BUFFERED_BYTES;
    this.#maxFragmentsPerSet = options.maxFragmentsPerSet ?? RUDP_MAX_FRAGMENTS_PER_SET;
    this.#maxPendingFragmentBytes = options.maxPendingFragmentBytes ?? RUDP_MAX_PENDING_FRAGMENT_BYTES;
    if (this.#maxOrderedBufferedFrames <= 0) {
      throw new Error("RUDP maxOrderedBufferedFrames must be greater than zero.");
    }
    if (this.#maxOrderedBufferedBytes <= 0) {
      throw new Error("RUDP maxOrderedBufferedBytes must be greater than zero.");
    }
    if (this.#maxFragmentsPerSet <= 0) {
      throw new Error("RUDP maxFragmentsPerSet must be greater than zero.");
    }
    if (this.#maxPendingFragmentBytes <= 0) {
      throw new Error("RUDP maxPendingFragmentBytes must be greater than zero.");
    }
  }

  get connected(): boolean {
    return this.#connected;
  }

  get pendingReliableSequences(): number[] {
    return [...this.#pendingReliable.keys()].sort((left, right) => left - right);
  }

  get queuedReliablePacketCount(): number {
    return this.#queuedReliable.length;
  }

  get outstandingReliablePacketCount(): number {
    return this.#pendingReliable.size + this.#queuedReliable.length;
  }

  /// Incomplete fragment sets dropped to stay within the pending bound.
  /// Non-zero means the peer is losing fragments: the receiver is still
  /// serving, and something upstream is not.
  get fragmentSetsEvicted(): number {
    return this.#fragmentSetsEvicted;
  }

  get pendingFragmentSetCount(): number {
    return this.#fragmentBuffers.size;
  }

  get lastReceivedAtMs(): number | undefined {
    return this.#lastReceivedAtMs;
  }

  get generation(): number {
    return this.#generation;
  }

  get ended(): boolean {
    return this.#ended;
  }

  /// The one way a session generation ends. The session stops being connected
  /// and what it still owed the peer dies with it: a write not yet acknowledged
  /// is dropped, so no later session retransmits it or credits an ack to it.
  /// What was learned from the peer is not touched: the peer may not know the
  /// session ended, and forgetting what it sent would let its retransmits be
  /// delivered twice.
  #endSession(): void {
    this.#connected = false;
    this.#ended = true;
    this.#awaitingAccept = false;
    this.#generation += 1;
    this.#pendingReliable.clear();
    this.#ackedAboveLowest.clear();
    this.#queuedReliable.splice(0);
  }

  /// Ends the current generation and forgets everything learned from the peer;
  /// sequence numbers already issued stay issued.
  resetPeerState(): void {
    this.#endSession();
    this.#lastReceivedAtMs = undefined;
    this.#highestReceivedSequence = undefined;
    this.#receivedSequences.clear();
    this.#nextSequencedByChannel.clear();
    this.#latestSequencedByChannel.clear();
    this.#receivedThrough = undefined;
    this.#orderedHeld.clear();
    this.#fragmentBuffers.clear();
    this.#pendingFragmentBytes = 0;
    this.#fragmentSetsEvicted = 0;
  }

  get pendingFragmentBytes(): number {
    return this.#pendingFragmentBytes;
  }

  createConnect(nowMs = 0, payload = new Uint8Array()): CultNetRudpPacket {
    // A session that has had a peer starts a new generation: nothing it learned
    // from that peer describes the one this Connect reaches, and what it still
    // owed that peer no longer takes room in the queue.
    if (this.#connectSequence !== undefined) {
      this.resetPeerState();
    }
    this.#ensureReliableCapacity(1);
    this.#ended = false;
    const packet = this.#createPacket({
      packetType: "connect",
      channelId: "control",
      reliable: true,
      ordered: true,
      payload,
    });
    this.#connectSequence = packet.sequence;
    this.#awaitingAccept = true;
    this.#connectStartedAtMs = nowMs;
    this.#connectPayload = new Uint8Array(payload);
    this.#trackReliable(packet, nowMs);
    return packet;
  }

  /// Whether `packet` is a Connect this session's current generation already
  /// owns: a retransmit of the Connect that started it (the session is
  /// connected and the sequence is that Connect's), or a stale copy of an
  /// earlier attempt by the same client (a sequence before it, within the
  /// receive window). Servers that keep one session per peer ask this to tell a
  /// Connect that starts a new session from one that does not; anything else
  /// that reaches `acceptConnect` starts a new generation.
  connectRepeats(packet: CultNetRudpPacket): boolean {
    return packet.packetType === "connect"
      && this.#connected
      && this.#connectSequence !== undefined
      && (this.#connectSequence === packet.sequence
        || this.#connectIsStale(packet.sequence, this.#connectSequence));
  }

  /// A Connect that precedes the current generation's within the receive window
  /// is the client's earlier attempt, delayed in the network: a client that
  /// retried never sends a lower sequence again. Restarting on it would strand
  /// the client, which honours only the Accept for its newest Connect. The rule
  /// is TCP's answer to a delayed SYN (RFC 5961's challenge ACK): keep the
  /// connection and answer with an Ack. A restarted client whose random initial
  /// sequence lands in this window is answered the same way and abandons the
  /// attempt for a fresh draw (`RUDP_CONNECT_ATTEMPT_MS`).
  #connectIsStale(sequence: number, current: number): boolean {
    return sequence !== current && atOrBefore(sequence, current);
  }

  /// Answers a Connect. A repeat of the accepted one queues nothing, so a
  /// Connect storm cannot grow the reliable queue: the reply is the Accept
  /// still awaiting acknowledgement, or an Ack once it was acknowledged. A
  /// stale copy of an earlier attempt gets the same reply and changes nothing
  /// else: it is not evidence the peer is alive. Any other Connect ends the
  /// current generation, forgets the peer and accepts a new one.
  acceptConnect(packet: CultNetRudpPacket, nowMs = 0, payload = new Uint8Array()): CultNetRudpPacket {
    this.#requireConnection(packet);
    if (packet.packetType !== "connect") {
      throw new Error(`Expected RUDP connect packet, got ${packet.packetType}.`);
    }

    if (this.connectRepeats(packet)) {
      if (this.#connectSequence === packet.sequence) {
        this.#applyAcknowledgements(packet);
        this.#rememberReceived(packet.sequence);
        this.#lastReceivedAtMs = nowMs;
      }
      return this.#pendingAcceptForResend(nowMs) ?? this.createAck();
    }
    this.resetPeerState();
    this.#ensureReliableCapacity(1);
    this.#seedReceived(packet.sequence);
    this.#lastReceivedAtMs = nowMs;
    this.#connectSequence = packet.sequence;
    this.#connected = true;
    this.#ended = false;
    const response = this.#createPacket({
      packetType: "accept",
      channelId: "control",
      reliable: true,
      ordered: true,
      payload,
    });
    this.#trackReliable(response, nowMs);
    return response;
  }

  /// The Accept still awaiting acknowledgement, resent (capped at RUDP_MAX_ACCEPT_RESENDS total resends).
  #pendingAcceptForResend(nowMs: number): CultNetRudpPacket | undefined {
    const pendingAccept = [...this.#pendingReliable.values()]
      .find(pending => pending.packet.packetType === "accept");
    if (!pendingAccept) {
      return undefined;
    }
    if (pendingAccept.resendCount >= RUDP_MAX_ACCEPT_RESENDS) {
      this.#pendingReliable.delete(pendingAccept.packet.sequence);
      return undefined;
    }
    pendingAccept.lastSentAtMs = nowMs;
    pendingAccept.resendCount += 1;
    return {
      ...pendingAccept.packet,
      payload: new Uint8Array(pendingAccept.packet.payload ?? new Uint8Array()),
    };
  }

  send(
    channelId: string,
    payload: Uint8Array,
    options: { reliable?: boolean; ordered?: boolean; sequenced?: boolean; nowMs?: number } = {},
  ): CultNetRudpPacket {
    if (options.reliable && (this.#queuedReliable.length > 0 || !this.#windowAdmits(this.#nextSequence, payload.length))) {
      throw new Error("RUDP reliable send window is full; receive acknowledgements before sending.");
    }
    return this.sendMany(channelId, payload, options)[0]!;
  }

  sendMany(
    channelId: string,
    payload: Uint8Array,
    options: {
      reliable?: boolean;
      ordered?: boolean;
      sequenced?: boolean;
      nowMs?: number;
      maxFragmentBytes?: number;
    } = {},
  ): CultNetRudpPacket[] {
    if (!this.#connected) {
      throw new Error("Cannot send RUDP data before the session is connected.");
    }
    if (options.ordered && !options.reliable) {
      throw new Error("RUDP ordered delivery requires reliability.");
    }

    const maxFragmentBytes = options.maxFragmentBytes;
    if (maxFragmentBytes !== undefined && maxFragmentBytes <= 0) {
      throw new Error("RUDP maxFragmentBytes must be greater than zero.");
    }

    if (maxFragmentBytes === undefined || payload.byteLength <= maxFragmentBytes) {
      this.#ensureReliableCapacity(options.reliable ? 1 : 0);
      const packet = this.#createPacket({
        packetType: "data",
        channelId,
        payload,
        reliable: options.reliable,
        ordered: options.ordered,
        sequenced: options.sequenced,
      });
      return packet.reliable
        ? this.#admitReliablePackets([packet], options.nowMs ?? 0)
        : [packet];
    }

    const fragmentCount = Math.ceil(payload.byteLength / maxFragmentBytes);
    if (fragmentCount > 0xffff) {
      throw new Error("RUDP payload requires more than 65535 fragments.");
    }
    this.#ensureReliableCapacity(options.reliable ? fragmentCount : 0);

    const fragmentId = this.#allocateFragmentId();
    const packets: CultNetRudpPacket[] = [];
    for (let index = 0; index < fragmentCount; index += 1) {
      const start = index * maxFragmentBytes;
      const packet = this.#createPacket({
        packetType: "data",
        channelId,
        payload: payload.slice(start, Math.min(start + maxFragmentBytes, payload.byteLength)),
        reliable: options.reliable,
        ordered: options.ordered,
        sequenced: options.sequenced,
        fragmentId,
        fragmentIndex: index,
        fragmentCount,
      });
      packets.push(packet);
    }
    return options.reliable
      ? this.#admitReliablePackets(packets, options.nowMs ?? 0)
      : packets;
  }

  receive(packet: CultNetRudpPacket, nowMs = 0): CultNetRudpReceiveResult {
    this.#requireConnection(packet);
    // An Accept counts only while this side's Connect is unanswered and the
    // Accept names it. A late or duplicate one, or one from an earlier
    // generation, must not seed the watermark or revive an ended session.
    const honoursAccept = packet.packetType === "accept"
      && this.#awaitingAccept
      && this.#connectSequence !== undefined
      && packetAcknowledges(packet, this.#connectSequence);
    if (packet.packetType === "accept" && !honoursAccept) {
      return { delivered: [], readyToSend: [] };
    }
    // While this side's Connect awaits its Accept, only the Accept it honours
    // retires it: an Ack that names the Connect (a server's reply to a repeat or
    // a stale copy) says the server did not start a session.
    if (honoursAccept || !this.#awaitingAccept) {
      this.#applyAcknowledgements(packet);
    }
    const readyToSend = this.#promoteQueuedReliable(nowMs);
    this.#lastReceivedAtMs = nowMs;

    if (honoursAccept) {
      this.#awaitingAccept = false;
      this.#seedReceived(packet.sequence);
      this.#connected = true;
      return { delivered: [], readyToSend };
    }

    if (packet.packetType === "ping") {
      return {
        delivered: [],
        readyToSend,
        reply: this.#createPacket({
          packetType: "pong",
          channelId: "control",
          payload: packet.payload ?? new Uint8Array(),
        }),
      };
    }

    if (packet.packetType === "ack" || packet.packetType === "pong") {
      return {
        delivered: [],
        readyToSend,
        pong: packet.packetType === "pong",
        pongPayload: packet.packetType === "pong" ? packet.payload ?? new Uint8Array() : undefined,
      };
    }

    if (packet.packetType === "disconnect") {
      this.#endSession();
      return {
        delivered: [],
        readyToSend,
        disconnected: true,
        disconnectReason: packet.payload ?? new Uint8Array(),
      };
    }

    if (packet.packetType !== "data") {
      return { delivered: [], readyToSend };
    }

    // Reliable data before the handshake has seeded the watermark has no place
    // in the order: refuse it unremembered, so it is not acknowledged and the
    // sender retransmits it once the handshake is done.
    if ((packet.reliable ?? false) && this.#receivedThrough === undefined) {
      return { delivered: [], readyToSend };
    }

    // Reject sequences outside the forward receive-ahead window, including the
    // exact RFC 1982 2^31 antipode (seqDiff === 0x8000_0000).
    const ahead = this.#highestReceivedSequence !== undefined
      ? seqDiff(packet.sequence, this.#highestReceivedSequence)
      : 0;
    const farAhead = (packet.reliable ?? false)
      && this.#highestReceivedSequence !== undefined
      && ahead > RUDP_RECEIVE_AHEAD_WINDOW
      && ahead <= 0x8000_0000;
    if (farAhead) {
      return { delivered: [], readyToSend };
    }

    const isDuplicate = (packet.reliable ?? false) && this.#wasReceived(packet.sequence);
    if (packet.reliable ?? false) this.#rememberReceived(packet.sequence);
    if (isDuplicate) {
      return { delivered: [], readyToSend };
    }

    const delivered: CultNetRudpDeliveredFrame[] = [];
    const reassembled = this.#reassemble(packet);
    if (reassembled) {
      if (reassembled.ordered) {
        this.#orderedHeld.set(reassembled.frame.sequence, reassembled.frame);
      } else if (!(packet.sequenced ?? false)) {
        delivered.push(reassembled.frame);
      } else {
        if (
          !this.#latestSequencedByChannel.has(reassembled.frame.channelId)
          && this.#latestSequencedByChannel.size >= RUDP_MAX_TRACKED_CHANNELS
        ) {
          throw new Error("RUDP session has too many sequenced channels.");
        }
        const newestSequence = (reassembled.nextSequence - 1) >>> 0;
        const latestSequence = this.#latestSequencedByChannel.get(reassembled.frame.channelId);
        if (latestSequence === undefined || seqAfter(newestSequence, latestSequence)) {
          this.#latestSequencedByChannel.set(reassembled.frame.channelId, newestSequence);
          delivered.push(reassembled.frame);
        }
      }
    }

    // Any reliable packet may have advanced the watermark, a fragment or an
    // unordered frame as much as an ordered one, so the drain runs after all of
    // them.
    delivered.push(...this.#drainOrdered());
    return { delivered, readyToSend };
  }

  createAck(): CultNetRudpPacket {
    const { ack, ackMask } = this.#ackState();
    return {
      packetType: "ack",
      connectionId: this.connectionId,
      sequence: 0,
      ack,
      ackMask,
      channelId: "control",
      reliable: false,
      ordered: false,
      sequenced: false,
      fragmentId: 0,
      fragmentIndex: 0,
      fragmentCount: 0,
      payload: new Uint8Array(),
    };
  }

  createAckFor(sequence: number): CultNetRudpPacket {
    return {
      packetType: "ack",
      connectionId: this.connectionId,
      sequence: 0,
      ack: toUint32(sequence, "ack sequence"),
      ackMask: 0,
      channelId: "control",
      reliable: false,
      ordered: false,
      sequenced: false,
      fragmentId: 0,
      fragmentIndex: 0,
      fragmentCount: 0,
      payload: new Uint8Array(),
    };
  }

  createAckForReceived(sequence: number): CultNetRudpPacket {
    // What `receive` refused is not acknowledged by name (the ack carries only
    // what was received), so its sender retransmits it.
    const receivedSequence = toUint32(sequence, "received sequence");
    if (!this.#wasReceived(receivedSequence)) {
      return this.createAck();
    }
    const { ack } = this.#ackState();
    return seqAtOrBefore(receivedSequence, ack) && seqDiff(ack, receivedSequence) <= 32
      ? this.createAck()
      : this.createAckFor(receivedSequence);
  }

  createPing(payload = new Uint8Array()): CultNetRudpPacket {
    return this.#createPacket({
      packetType: "ping",
      channelId: "control",
      payload,
    });
  }

  createDisconnect(reason = new Uint8Array()): CultNetRudpPacket {
    this.#endSession();
    return this.#createPacket({
      packetType: "disconnect",
      channelId: "control",
      payload: reason,
    });
  }

  /// Ends a session that owes its peer a packet that can never be sent as
  /// built (see `isPermanentSendError`). Resending it would fail forever, and
  /// dropping it would leave a reliable sequence the peer waits on for good, so
  /// the session cannot be kept. Returns the goodbye for the peer; its reason
  /// names the error's code, never its message, which can quote the address.
  endUnsendableSession(error: Error): CultNetRudpPacket {
    this.resetPeerState();
    return this.createDisconnect(
      Buffer.from(`${RUDP_UNSENDABLE_PACKET_REASON}: ${sendErrorCode(error)}`, "utf8"),
    );
  }

  checkTimeout(nowMs: number, timeoutMs: number): boolean {
    if (!this.#connected || this.#lastReceivedAtMs === undefined) {
      return false;
    }
    if (nowMs - this.#lastReceivedAtMs <= timeoutMs) {
      return false;
    }
    this.#endSession();
    return true;
  }

  dueResends(nowMs: number): CultNetRudpPacket[] {
    const fresh = this.#abandonUnansweredConnect(nowMs);
    if (fresh) {
      return [fresh];
    }
    const due: CultNetRudpPacket[] = [];
    for (const [sequence, pending] of this.#pendingReliable) {
      if (nowMs - pending.lastSentAtMs >= this.resendDelayMs) {
        if (pending.packet.packetType === "accept" && pending.resendCount >= RUDP_MAX_ACCEPT_RESENDS) {
          this.#pendingReliable.delete(sequence);
          continue;
        }
        pending.lastSentAtMs = nowMs;
        pending.resendCount += 1;
        due.push({ ...pending.packet });
      }
    }
    return due.sort((left, right) => (left.sequence === right.sequence ? 0 : seqBefore(left.sequence, right.sequence) ? -1 : 1));
  }

  /// A Connect unanswered for `RUDP_CONNECT_ATTEMPT_MS` is replaced, not
  /// retransmitted further, by a Connect with the same payload and the
  /// abandoned sequence plus the receive window less one. Nothing was ever sent
  /// in an unanswered generation, so no sequence issued so far is owed. The jump
  /// keeps a late copy of the abandoned Connect inside the new one's stale
  /// window, so a server that took the new Connect answers the copy with an Ack
  /// instead of restarting; and it leaves the stale window of whatever
  /// generation the server holds, unless that generation sits exactly at the
  /// jump, and then the next attempt leaves it. The first Connect of a session
  /// is the only one drawn at random.
  #abandonUnansweredConnect(nowMs: number): CultNetRudpPacket | undefined {
    if (!this.#awaitingAccept || nowMs - this.#connectStartedAtMs < RUDP_CONNECT_ATTEMPT_MS) {
      return undefined;
    }
    if (this.#connectSequence === undefined) {
      return undefined;
    }
    this.#nextSequence = (this.#connectSequence + RUDP_RECEIVED_SEQUENCE_WINDOW - 1) >>> 0;
    return this.createConnect(nowMs, this.#connectPayload);
  }

  #createPacket(packet: {
    packetType: CultNetRudpPacketType;
    channelId: string;
    payload?: Uint8Array;
    reliable?: boolean;
    ordered?: boolean;
    sequenced?: boolean;
    fragmentId?: number;
    fragmentIndex?: number;
    fragmentCount?: number;
  }): CultNetRudpPacket {
    let sequence = 0;
    if (packet.reliable ?? false) {
      sequence = this.#nextSequence;
      this.#nextSequence = (this.#nextSequence + 1) >>> 0;
    } else if (packet.sequenced ?? false) {
      sequence = this.#nextSequencedByChannel.get(packet.channelId) ?? 1;
      this.#nextSequencedByChannel.set(
        packet.channelId,
        (sequence + 1) >>> 0,
      );
    }
    const { ack, ackMask } = this.#ackState();
    return {
      packetType: packet.packetType,
      connectionId: this.connectionId,
      sequence,
      ack,
      ackMask,
      channelId: packet.channelId,
      reliable: packet.reliable ?? false,
      ordered: packet.ordered ?? false,
      sequenced: packet.sequenced ?? false,
      fragmentId: packet.fragmentId ?? 0,
      fragmentIndex: packet.fragmentIndex ?? 0,
      fragmentCount: packet.fragmentCount ?? 0,
      payload: packet.payload ?? new Uint8Array(),
    };
  }

  #trackReliable(packet: CultNetRudpPacket, nowMs: number): void {
    this.#pendingReliable.set(packet.sequence, {
      packet: { ...packet, payload: packet.payload ? new Uint8Array(packet.payload) : new Uint8Array() },
      lastSentAtMs: nowMs,
      resendCount: 0,
    });
  }

  #lowestPendingSequence(): number | undefined {
    let lowest: number | undefined;
    for (const sequence of this.#pendingReliable.keys()) {
      if (lowest === undefined || seqBefore(sequence, lowest)) {
        lowest = sequence;
      }
    }
    return lowest;
  }

  /**
   * Whether a reliable packet may go on the wire now: the window has a slot, and its sequence and the payload above
   * the lowest unacked sequence stay inside the flow window. With nothing pending, any packet is admissible.
   */
  #windowAdmits(sequence: number, payloadLength: number): boolean {
    if (this.#pendingReliable.size >= CULTNET_RUDP_RELIABLE_SEND_WINDOW_PACKETS) return false;
    const lowest = this.#lowestPendingSequence();
    if (lowest === undefined) return true;
    let bytesAbove = 0;
    for (const [pendingSequence, pending] of this.#pendingReliable) {
      if (seqAfter(pendingSequence, lowest)) bytesAbove += pending.packet.payload?.length ?? 0;
    }
    for (const length of this.#ackedAboveLowest.values()) bytesAbove += length;
    return seqDiff(sequence, lowest) <= RUDP_FLOW_WINDOW_SEQUENCES && bytesAbove + payloadLength <= RUDP_FLOW_WINDOW_BYTES;
  }

  #admitReliablePackets(packets: CultNetRudpPacket[], nowMs: number): CultNetRudpPacket[] {
    const ready: CultNetRudpPacket[] = [];
    for (const packet of packets) {
      if (this.#queuedReliable.length === 0 && this.#windowAdmits(packet.sequence, packet.payload?.length ?? 0)) {
        this.#trackReliable(packet, nowMs);
        ready.push(packet);
      } else {
        this.#queuedReliable.push(packet);
      }
    }
    return ready;
  }

  #promoteQueuedReliable(nowMs: number): CultNetRudpPacket[] {
    const ready: CultNetRudpPacket[] = [];
    while (this.#queuedReliable.length > 0) {
      const packet = this.#queuedReliable[0];
      if (!this.#windowAdmits(packet.sequence, packet.payload?.length ?? 0)) break;
      this.#queuedReliable.shift();
      this.#trackReliable(packet, nowMs);
      ready.push(packet);
    }
    return ready;
  }

  #ensureReliableCapacity(packetCount: number): void {
    if (packetCount === 0 || this.#maxPendingReliablePackets === undefined) {
      return;
    }
    if (this.outstandingReliablePacketCount + packetCount > this.#maxPendingReliablePackets) {
      throw new Error("RUDP reliable send queue is full.");
    }
  }

  #applyAcknowledgements(packet: CultNetRudpPacket): void {
    this.#acknowledge(packet.ack);
    for (let bit = 0; bit < 32; bit += 1) {
      if ((packet.ackMask & (1 << bit)) !== 0) {
        this.#acknowledge((packet.ack - bit - 1) >>> 0);
      }
    }
    this.#forgetAckedBelowLowest();
  }

  #acknowledge(sequence: number): void {
    const pending = this.#pendingReliable.get(sequence);
    if (pending === undefined) return;
    this.#pendingReliable.delete(sequence);
    this.#ackedAboveLowest.set(sequence, pending.packet.payload?.length ?? 0);
  }

  /// Acknowledged sizes stop counting once the lowest unacknowledged sequence passes them, and all of them stop
  /// when nothing is unacknowledged.
  #forgetAckedBelowLowest(): void {
    const lowest = this.#lowestPendingSequence();
    if (lowest === undefined) {
      this.#ackedAboveLowest.clear();
      return;
    }
    for (const sequence of this.#ackedAboveLowest.keys()) {
      if (seqAtOrBefore(sequence, lowest)) this.#ackedAboveLowest.delete(sequence);
    }
  }

  /// The handshake's one act on the watermark: the peer's Connect or Accept is
  /// the first sequence of the session, whatever else it has sent.
  #seedReceived(sequence: number): void {
    this.#receivedThrough = sequence;
    this.#rememberReceived(sequence);
  }

  /// The one duplicate test: true for a sequence in the window that was
  /// received, for one below the window, and for one at or before the
  /// watermark. The watermark starts at the handshake's seed, so a frame the
  /// peer sent in an earlier generation (every sequence it issued is below the
  /// Connect that began this one) is a duplicate of something already delivered
  /// and is acknowledged, never delivered again.
  #wasReceived(sequence: number): boolean {
    return this.#receivedSequences.has(sequence)
      || (this.#highestReceivedSequence !== undefined
        && seqBefore(sequence, this.#highestReceivedSequence)
        && seqDiff(this.#highestReceivedSequence, sequence) >= RUDP_RECEIVED_SEQUENCE_WINDOW)
      || (this.#receivedThrough !== undefined && atOrBefore(sequence, this.#receivedThrough));
  }

  #rememberReceived(sequence: number): void {
    this.#receivedSequences.add(sequence);
    if (this.#receivedThrough !== undefined) {
      let through = this.#receivedThrough;
      while (this.#receivedSequences.has((through + 1) >>> 0)) through = (through + 1) >>> 0;
      this.#receivedThrough = through;
    }
    if (this.#highestReceivedSequence === undefined || seqAfter(sequence, this.#highestReceivedSequence)) {
      this.#highestReceivedSequence = sequence;
    }
    if (this.#receivedSequences.size > RUDP_RECEIVED_SEQUENCE_WINDOW) {
      const highest = this.#highestReceivedSequence ?? sequence;
      for (const received of this.#receivedSequences) {
        if (seqDiff(highest, received) >= RUDP_RECEIVED_SEQUENCE_WINDOW) this.#receivedSequences.delete(received);
      }
    }
  }

  #ackState(): { ack: number; ackMask: number } {
    const ack = this.#highestReceivedSequence ?? 0;
    let ackMask = 0;
    for (let bit = 0; bit < 32; bit += 1) {
      if (this.#receivedSequences.has((ack - bit - 1) >>> 0)) {
        ackMask |= 1 << bit;
      }
    }
    return { ack, ackMask: ackMask >>> 0 };
  }

  #reassemble(packet: CultNetRudpPacket): { frame: CultNetRudpDeliveredFrame; ordered: boolean; nextSequence: number } | undefined {
    const payload = packet.payload ?? new Uint8Array();
    const fragmentCount = packet.fragmentCount ?? 0;
    if (fragmentCount === 0) {
      return {
        frame: {
          channelId: packet.channelId,
          payload,
          sequence: packet.sequence,
        },
        ordered: packet.ordered ?? false,
        nextSequence: (packet.sequence + 1) >>> 0,
      };
    }

    const fragmentIndex = packet.fragmentIndex ?? 0;
    const fragmentId = packet.fragmentId ?? 0;
    if (fragmentId === 0) {
      throw new Error("RUDP fragmented packet must have a non-zero fragment id.");
    }
    if (fragmentCount > this.#maxFragmentsPerSet) {
      throw new Error("RUDP fragment count exceeds maximum fragments per set.");
    }
    if (fragmentIndex >= fragmentCount) {
      throw new Error("RUDP fragment index must be lower than fragment count.");
    }
    if (fragmentCount > 1 && payload.byteLength === 0) {
      throw new Error("RUDP multi-fragment packet must not carry an empty payload.");
    }
    if (payload.byteLength > this.#maxPendingFragmentBytes) {
      throw new Error("RUDP fragment payload exceeds maximum pending fragment bytes.");
    }

    const key = `${packet.channelId}\0${fragmentId}`;
    let buffer = this.#fragmentBuffers.get(key);
    if (!buffer) {
      buffer = {
        channelId: packet.channelId,
        reliable: packet.reliable ?? false,
        ordered: packet.ordered ?? false,
        sequenced: packet.sequenced ?? false,
        fragmentCount,
        payloads: new Map(),
        sequences: new Map(),
        totalBytes: 0,
      };
      // Evict the least-recently-touched stranded set rather than refusing the
      // payload. Map iteration is insertion-ordered, and touching deletes and
      // re-inserts the key so eviction follows LRU.
      while (this.#fragmentBuffers.size >= this.#maxPendingFragmentSets) {
        if (!this.#evictOldestFragmentSet(undefined)) {
          break;
        }
      }
      this.#fragmentBuffers.set(key, buffer);
    } else {
      this.#fragmentBuffers.delete(key);
      this.#fragmentBuffers.set(key, buffer);
    }
    if (
      buffer.fragmentCount !== fragmentCount ||
      buffer.reliable !== (packet.reliable ?? false) ||
      buffer.ordered !== (packet.ordered ?? false) ||
      buffer.sequenced !== (packet.sequenced ?? false)
    ) {
      throw new Error("RUDP fragment metadata changed within a fragment set.");
    }

    const prevBytes = buffer.payloads.get(fragmentIndex)?.byteLength ?? 0;
    const deltaBytes = payload.byteLength - prevBytes;
    while (deltaBytes > 0 && this.#pendingFragmentBytes + deltaBytes > this.#maxPendingFragmentBytes) {
      if (!this.#evictOldestFragmentSet(key)) {
        if (buffer.payloads.size === 0 && buffer.totalBytes === 0) {
          this.#fragmentBuffers.delete(key);
        }
        throw new Error("RUDP pending fragment byte buffer is full.");
      }
    }

    buffer.payloads.set(fragmentIndex, payload);
    buffer.sequences.set(fragmentIndex, packet.sequence);
    buffer.totalBytes += deltaBytes;
    this.#pendingFragmentBytes += deltaBytes;
    if (buffer.payloads.size < fragmentCount) {
      return undefined;
    }

    const chunks: Uint8Array[] = [];
    const sequences: number[] = [];
    let totalBytes = 0;
    for (let index = 0; index < fragmentCount; index += 1) {
      const chunk = buffer.payloads.get(index);
      const sequence = buffer.sequences.get(index);
      if (!chunk || sequence === undefined) {
        return undefined;
      }
      chunks.push(chunk);
      sequences.push(sequence);
      totalBytes += chunk.byteLength;
    }

    const merged = new Uint8Array(totalBytes);
    let offset = 0;
    for (const chunk of chunks) {
      merged.set(chunk, offset);
      offset += chunk.byteLength;
    }
    this.#pendingFragmentBytes -= buffer.totalBytes;
    this.#fragmentBuffers.delete(key);
    let minSeq = sequences[0]!;
    let maxSeq = sequences[0]!;
    for (const seq of sequences) {
      if (seqBefore(seq, minSeq)) minSeq = seq;
      if (seqAfter(seq, maxSeq)) maxSeq = seq;
    }
    return {
      frame: {
        channelId: buffer.channelId,
        payload: merged,
        sequence: minSeq,
      },
      ordered: buffer.ordered,
      nextSequence: (maxSeq + 1) >>> 0,
    };
  }

  #evictOldestFragmentSet(excludeKey: string | undefined): boolean {
    for (const [candidateKey, candidateBuffer] of this.#fragmentBuffers) {
      if (excludeKey !== undefined && candidateKey === excludeKey) {
        continue;
      }
      this.#pendingFragmentBytes -= candidateBuffer.totalBytes;
      this.#fragmentBuffers.delete(candidateKey);
      this.#fragmentSetsEvicted += 1;
      return true;
    }
    return false;
  }

  /// Delivers, in sequence order, every held ordered frame whose first sequence
  /// is at most one past the watermark. Ordered delivery has one owner: the
  /// watermark. A frame this call does not deliver waits for the sequence below
  /// it, and nothing else releases it.
  #drainOrdered(): CultNetRudpDeliveredFrame[] {
    if (this.#receivedThrough === undefined) return [];
    const boundary = (this.#receivedThrough + 1) >>> 0;
    const releasable = [...this.#orderedHeld.keys()]
      .filter((sequence) => seqAtOrBefore(sequence, boundary))
      .sort((left, right) => (left === right ? 0 : seqBefore(left, right) ? -1 : 1));
    const delivered = releasable.map((sequence) => {
      const frame = this.#orderedHeld.get(sequence)!;
      this.#orderedHeld.delete(sequence);
      return frame;
    });
    if (this.#orderedHeld.size > this.#maxOrderedBufferedFrames) {
      throw new Error("RUDP ordered hold buffer is full.");
    }
    let heldBytes = 0;
    const heldChannels = new Set<string>();
    for (const frame of this.#orderedHeld.values()) {
      heldBytes += frame.payload.byteLength;
      heldChannels.add(frame.channelId);
    }
    if (heldBytes > this.#maxOrderedBufferedBytes) {
      throw new Error("RUDP ordered hold buffer is full.");
    }
    if (heldChannels.size > RUDP_MAX_TRACKED_CHANNELS) {
      throw new Error("RUDP session has too many ordered channels.");
    }
    return delivered;
  }

  #allocateFragmentId(): number {
    const fragmentId = this.#nextFragmentId;
    this.#nextFragmentId += 1;
    if (this.#nextFragmentId > 0xffff) {
      this.#nextFragmentId = 1;
    }
    return fragmentId;
  }

  #requireConnection(packet: CultNetRudpPacket): void {
    if (packet.connectionId !== this.connectionId) {
      throw new Error(`RUDP packet connection id ${packet.connectionId} does not match ${this.connectionId}.`);
    }
  }
}

export class CultNetRudpSocketTransportConnection extends EventEmitter implements CultNetTransportConnection {
  readonly profile: CultNetTransportProfile;
  readonly #socket: Socket;
  readonly #session: CultNetRudpSession;
  readonly #mode: "client" | "server";
  readonly #resendTimer: NodeJS.Timeout;
  readonly #maxFragmentBytes: number | undefined;
  readonly #maxDatagramBytes: number;
  #remoteHost: string | undefined;
  #remotePort: number | undefined;
  #closed = false;
  // Why the last generation ended. A report only: the session owns whether it
  // ended.
  #endedReason: Uint8Array | undefined;
  readonly #stats: CultNetTransportStats = {
    bytesReceived: 0,
    bytesSent: 0,
    framesReceived: 0,
    framesSent: 0,
    packetsDropped: 0,
    sendFailures: 0,
  };

  constructor(options: CultNetRudpSocketTransportOptions) {
    super();
    this.#socket = options.socket;
    this.#mode = options.mode;
    this.#remoteHost = options.remoteHost;
    this.#remotePort = options.remotePort;
    this.#maxFragmentBytes = options.maxFragmentBytes;
    this.#session = new CultNetRudpSession({
      connectionId: options.connectionId,
      initialSequence: options.initialSequence,
      resendDelayMs: options.resendDelayMs,
      maxPendingReliablePackets: options.maxPendingReliablePackets,
    });
    const address = this.#socket.address();
    const localPort = typeof address === "string" ? undefined : address.port;
    const localHost = typeof address === "string" ? undefined : address.address;
    this.#maxDatagramBytes =
      typeof address !== "string" && String(address.family).endsWith("6") ? MAX_UDP6_DATAGRAM_BYTES : MAX_UDP4_DATAGRAM_BYTES;
    this.profile = createRudpTransportProfile(options.runtimeId, {
      transportId: options.transportId,
      host: localHost,
      port: localPort,
      maxPayloadBytes: options.maxPayloadBytes,
      maxFragmentBytes: options.maxFragmentBytes,
      maxPendingReliablePackets: options.maxPendingReliablePackets,
      reconnectPolicy: options.reconnectPolicy,
    });

    this.#socket.on("message", (wire, remote) => this.#receiveDatagram(wire, remote));
    this.#socket.on("close", () => {
      this.#closed = true;
      clearInterval(this.#resendTimer);
      this.emit("close");
    });
    this.#socket.on("error", (error) => this.emit("error", error instanceof Error ? error : new Error(String(error))));
    this.#resendTimer = setInterval(() => this.#sendDueResends(), options.resendPollMs ?? 25);
    this.#resendTimer.unref?.();
  }

  get connected(): boolean {
    return this.#session.connected;
  }

  get stats(): CultNetTransportStats {
    return { ...this.#stats };
  }

  get outstandingReliablePacketCount(): number {
    return this.#session.outstandingReliablePacketCount;
  }

  connect(payload = new Uint8Array()): void {
    if (this.#mode !== "client") {
      throw new Error("Only a client RUDP socket transport can initiate connect.");
    }
    this.#sendPacket(this.#session.createConnect(Date.now(), payload));
  }

  send(channelId: string, payload: Uint8Array): void {
    // A datagram larger than UDP can carry can never be sent, and Node reports that
    // only later, to the send's callback. Checked here it is the caller's error, as
    // in the other runtimes: the send throws, and nothing of it is queued or takes a
    // sequence. Every datagram of a send is at most one fragment of its payload.
    const largestPayload =
      this.#maxFragmentBytes === undefined ? payload.byteLength : Math.min(payload.byteLength, this.#maxFragmentBytes);
    if (RUDP_FIXED_HEADER_BYTES + Buffer.byteLength(channelId, "utf8") + largestPayload > this.#maxDatagramBytes) {
      throw Object.assign(new Error("RUDP datagram is larger than UDP can carry."), { code: "EMSGSIZE" });
    }
    const packets = this.#session.sendMany(channelId, payload, {
      ...channelOptions(channelId),
      nowMs: Date.now(),
      maxFragmentBytes: this.#maxFragmentBytes,
    });
    for (const packet of packets) {
      this.#sendPacket(packet);
    }
    this.#stats.framesSent += 1;
  }

  async flush(timeoutMs = 30_000): Promise<void> {
    const deadline = Date.now() + Math.max(0, timeoutMs);
    // A flush belongs to the generation it started in: whatever ends that
    // generation, and whatever begins after it (a reconnect from a disconnect
    // listener included), the writes being waited on are gone.
    const generation = this.#session.generation;
    for (;;) {
      // An ended session forgot its unacknowledged writes; reporting them
      // flushed would be a lie.
      if (this.#session.ended || this.#session.generation !== generation) {
        throw new Error(
          `RUDP session ended before its reliable writes were acknowledged: ${Buffer.from(this.#endedReason ?? new Uint8Array()).toString("utf8")}`,
        );
      }
      if (this.#session.outstandingReliablePacketCount === 0) {
        return;
      }
      if (this.#closed) {
        throw new Error("RUDP transport closed before reliable packets were acknowledged.");
      }
      if (Date.now() >= deadline) {
        throw new Error(
          `RUDP reliable flush timed out with ${this.#session.outstandingReliablePacketCount} packets outstanding.`,
        );
      }
      await new Promise(resolve => setTimeout(resolve, 5));
    }
  }

  ping(payload = new Uint8Array()): void {
    this.#sendPacket(this.#session.createPing(payload));
  }

  checkTimeout(timeoutMs: number, nowMs = Date.now()): boolean {
    const timedOut = this.#session.checkTimeout(nowMs, timeoutMs);
    if (timedOut) {
      this.#endedReason = Buffer.from("session timed out", "utf8");
      this.emit("timeout");
      this.emit("close");
    }
    return timedOut;
  }

  close(): void {
    clearInterval(this.#resendTimer);
    if (!this.#closed) {
      if (this.#session.connected && this.#remoteHost && this.#remotePort !== undefined) {
        try {
          this.#sendPacket(this.#session.createDisconnect());
        } catch {
          // Best-effort shutdown: close must still release the UDP socket.
        }
      }
      this.#closed = true;
      this.#socket.close();
    }
  }

  #endRefusedSession(): void {
    const reason = Buffer.from("session refused a packet", "utf8");
    // The goodbye is built after the reset, or its ack field would acknowledge
    // the very frame the session refused.
    this.#session.resetPeerState();
    this.#endWithGoodbye(this.#session.createDisconnect(reason));
  }

  /** The session owes its peer a packet that can never be sent as built. */
  #endUnsendableSession(error: Error): void {
    this.#endWithGoodbye(this.#session.endUnsendableSession(error));
  }

  #endWithGoodbye(goodbye: CultNetRudpPacket): void {
    const reason = goodbye.payload;
    this.#endedReason = reason;
    if (this.#remoteHost && this.#remotePort !== undefined) {
      // Best-effort: the session ends whether or not the peer hears it.
      const wire = encodeRudpPacket(goodbye);
      this.#stats.bytesSent += wire.length;
      sendRudpDatagram(this.#socket, wire, this.#remotePort, this.#remoteHost, () => {});
    }
    if (this.#mode === "server") {
      // Only a Connect can claim the endpoint again.
      this.#remoteHost = undefined;
      this.#remotePort = undefined;
    }
    this.emit("disconnect", { reason });
    this.emit("close");
  }

  #receiveDatagram(wire: Buffer, remote: RemoteInfo): void {
    this.#stats.bytesReceived += wire.length;
    // What a datagram carries is the sender's business, not a fault of this
    // process: a malformed frame, another session's connection id and a packet
    // the session refuses are dropped and counted, never emitted as "error"
    // (an "error" with no listener throws and ends the process). The id is
    // checked before the peer endpoint or session state is touched, so a stray
    // Connect can neither move the endpoint nor reset the session.
    let packet: CultNetRudpPacket;
    try {
      packet = decodeRudpPacket(wire);
    } catch {
      this.#stats.packetsDropped += 1;
      return;
    }
    if (packet.connectionId !== this.#session.connectionId) {
      this.#stats.packetsDropped += 1;
      return;
    }

    // A Connect from another endpoint is a new client, whatever sequence it
    // carries: the endpoint moves and the Connect starts a new generation. Only
    // a Connect from the peer's own endpoint can be its repeat.
    let connectFromNewEndpoint = false;
    if (!this.#remoteHost || this.#remotePort === undefined) {
      if (this.#mode === "server" && packet.packetType !== "connect") {
        this.#stats.packetsDropped += 1;
        return;
      }
      this.#remoteHost = remote.address;
      this.#remotePort = remote.port;
    } else if (remote.address !== this.#remoteHost || remote.port !== this.#remotePort) {
      if (this.#mode === "server" && packet.packetType === "connect") {
        this.#remoteHost = remote.address;
        this.#remotePort = remote.port;
        connectFromNewEndpoint = true;
      } else {
        this.#stats.packetsDropped += 1;
        return;
      }
    }

    if (this.#mode === "server" && packet.packetType === "connect") {
      // The session decides whether this Connect repeats the one it accepted; a
      // repeat is answered with the Accept owed, anything else replaces the
      // peer and the old session's writes die with it. A timed-out session
      // already ended its generation; any other predecessor ends here.
      if ((connectFromNewEndpoint || !this.#session.connectRepeats(packet)) && !this.#session.ended) {
        this.#endedReason = Buffer.from("replaced by a new Connect", "utf8");
      }
      if (connectFromNewEndpoint) {
        this.#session.resetPeerState();
      }
      let accept: CultNetRudpPacket;
      try {
        accept = this.#session.acceptConnect(packet, Date.now());
      } catch {
        this.#stats.packetsDropped += 1;
        return;
      }
      this.#sendInPoll(accept);
      return;
    }

    let result: ReturnType<CultNetRudpSession["receive"]>;
    try {
      result = this.#session.receive(packet, Date.now());
    } catch {
      // receive() has already recorded the packet's reliable sequence, so the
      // session cannot be kept: a retransmit would be acknowledged and the
      // frame silently lost. End it and tell the peer.
      this.#stats.packetsDropped += 1;
      this.#endRefusedSession();
      return;
    }
    try {
      if (result.reply) {
        this.#sendInPoll(result.reply);
      }
      for (const ready of result.readyToSend ?? []) {
        this.#sendInPoll(ready);
      }
      if (result.pong) {
        this.emit("pong", { payload: result.pongPayload ?? new Uint8Array() });
      }
      for (const frame of result.delivered) {
        this.#stats.framesReceived += 1;
        this.emit("frame", {
          channelId: frame.channelId,
          payload: frame.payload,
        } satisfies CultNetTransportFrame);
      }
      if (result.disconnected) {
        this.#endedReason = result.disconnectReason ?? new Uint8Array();
        this.emit("disconnect", { reason: result.disconnectReason ?? new Uint8Array() });
        this.emit("close");
        return;
      }
      if (packet.packetType === "accept" || (packet.packetType === "data" && (packet.reliable ?? false))) {
        this.#sendInPoll(this.#session.createAckForReceived(packet.sequence));
      }
    } catch (error) {
      this.emit("error", error instanceof Error ? error : new Error(String(error)));
    }
  }

  #sendDueResends(): void {
    const generation = this.#session.generation;
    for (const packet of this.#session.dueResends(Date.now())) {
      this.#sendInPoll(packet);
      // A resend that can never be sent ended the session and what it owed.
      if (this.#session.generation !== generation) return;
    }
  }

  /** A caller-directed send: a failure the send throws is the caller's error. */
  #sendPacket(packet: CultNetRudpPacket): void {
    const thrown = this.#transmit(packet);
    if (thrown) throw thrown;
  }

  /**
   * A send with no caller to hand a failure to (a receive or a resend): the failure
   * is handled as every later one is, and never escapes the timer or the socket's
   * "message" handler.
   */
  #sendInPoll(packet: CultNetRudpPacket): void {
    const thrown = this.#transmit(packet);
    if (thrown) this.#sendFailed(thrown);
  }

  /** Sends one packet and returns the failure the send threw, if any. */
  #transmit(packet: CultNetRudpPacket): Error | undefined {
    if (!this.#remoteHost || this.#remotePort === undefined) {
      throw new Error("RUDP socket transport does not have a remote endpoint.");
    }
    const wire = encodeRudpPacket(packet);
    this.#stats.bytesSent += wire.length;
    let thrown: Error | undefined;
    let sending = true;
    const generation = this.#session.generation;
    sendRudpDatagram(this.#socket, wire, this.#remotePort, this.#remoteHost, (error) => {
      if (sending) {
        thrown = error;
      } else if (this.#session.generation === generation) {
        // A later failure belongs to the session generation that sent it.
        this.#sendFailed(error);
      }
    });
    sending = false;
    return thrown;
  }

  /**
   * A datagram that can never be sent ends the session; any other failure is a lost
   * datagram, counted and never emitted. Node reports a failed send only to its callback,
   * not on the socket's "error" event, and an "error" with no listener ends the process.
   */
  #sendFailed(error: Error): void {
    if (isPermanentSendError(error)) {
      this.#endUnsendableSession(error);
      return;
    }
    this.#stats.sendFailures += 1;
  }
}

export class CultNetRudpReconnectLoop extends EventEmitter {
  readonly reconnectController: CultNetReconnectController;
  readonly #createTransport: () => CultNetRudpReconnectTransport;
  readonly #connectPayload: Uint8Array;
  readonly #nowMs: () => number;
  readonly #jitterMs: () => number;
  readonly #setTimer: (callback: () => void, delayMs: number) => unknown;
  readonly #clearTimer: (handle: unknown) => void;
  #transport: CultNetRudpReconnectTransport | undefined;
  #timer: unknown;
  #stopped = true;

  constructor(options: CultNetRudpReconnectLoopOptions) {
    super();
    this.reconnectController = new CultNetReconnectController(options.reconnectPolicy ?? createCultNetReconnectPolicy());
    this.#createTransport = options.createTransport;
    this.#connectPayload = options.connectPayload ?? new Uint8Array();
    this.#nowMs = options.nowMs ?? Date.now;
    this.#jitterMs = options.jitterMs ?? (() => 0);
    this.#setTimer = options.setTimer ?? ((callback, delayMs) => setTimeout(callback, delayMs));
    this.#clearTimer = options.clearTimer ?? ((handle) => clearTimeout(handle as NodeJS.Timeout));
  }

  get transport(): CultNetRudpReconnectTransport | undefined {
    return this.#transport;
  }

  start(): CultNetRudpReconnectTransport {
    this.#stopped = false;
    this.reconnectController.reset();
    return this.#openTransport();
  }

  stop(): void {
    this.#stopped = true;
    if (this.#timer !== undefined) {
      this.#clearTimer(this.#timer);
      this.#timer = undefined;
    }
    const transport = this.#transport;
    this.#transport = undefined;
    transport?.close();
    this.reconnectController.reset();
  }

  markConnected(): void {
    this.reconnectController.reset();
  }

  #openTransport(): CultNetRudpReconnectTransport {
    const transport = this.#createTransport();
    this.#transport = transport;
    transport.once("close", () => {
      if (this.#transport === transport) {
        this.#transport = undefined;
      }
      this.#scheduleReconnect();
    });
    transport.on("error", (error) => this.emit("error", error));
    this.emit("transport", transport);
    try {
      transport.connect(this.#connectPayload);
    } catch (error) {
      this.emit("error", error instanceof Error ? error : new Error(String(error)));
      this.#scheduleReconnect();
    }
    return transport;
  }

  #scheduleReconnect(): void {
    if (this.#stopped || this.#timer !== undefined) {
      return;
    }
    const decision = this.reconnectController.recordFailure(this.#nowMs(), this.#jitterMs());
    this.emit("reconnectScheduled", decision satisfies CultNetReconnectDecision);
    if (!decision.shouldRetry) {
      this.emit("reconnectExhausted", decision);
      return;
    }
    this.#timer = this.#setTimer(() => {
      this.#timer = undefined;
      if (this.#stopped || !this.reconnectController.canAttempt(this.#nowMs())) {
        return;
      }
      this.emit("reconnecting", decision);
      this.#openTransport();
    }, decision.delayMs);
  }
}

/** Prefix of the goodbye reason for a session that owed a packet which can never be sent. */
const RUDP_UNSENDABLE_PACKET_REASON = "packet could not be sent";

/**
 * Failures that can never pass for the datagram as built: too large for a datagram
 * (`EMSGSIZE`), an address malformed for the socket (`EINVAL`, and Node's own
 * `ERR_SOCKET_BAD_PORT`, which it throws for port 0 before the system would say
 * `EINVAL`), or an address of another family (`EAFNOSUPPORT`). libuv names these the
 * same on every platform.
 */
const PERMANENT_SEND_ERROR_CODES: ReadonlySet<string> = new Set([
  "EMSGSIZE",
  "EINVAL",
  "EAFNOSUPPORT",
  "ERR_SOCKET_BAD_PORT",
]);

function sendErrorCode(error: Error): string {
  const code = (error as NodeJS.ErrnoException).code;
  return typeof code === "string" && code.length > 0 ? code : "UNKNOWN";
}

/**
 * Whether a failed UDP send can never succeed for the datagram as built, so resending it is
 * pointless and the session that owes it cannot be kept. Everything else (no route, full
 * buffers, a closed socket, an interrupted call) is a property of the path or the moment: a
 * lost datagram, not a reason to end a session.
 */
export function isPermanentSendError(error: Error): boolean {
  return PERMANENT_SEND_ERROR_CODES.has(sendErrorCode(error));
}

/**
 * Sends one datagram. Node reports a failed send two ways: it throws for an argument it
 * refuses (port 0 among them) and passes a system failure to the callback later. Both
 * reach `onFailure` and nothing else, so a datagram that cannot be sent to one peer never
 * escapes a timer or a receive handler, and never reaches the socket's "error" event. A
 * failure the send throws reaches `onFailure` before this returns.
 */
export function sendRudpDatagram(
  socket: Socket,
  wire: Uint8Array,
  port: number,
  address: string,
  onFailure: (error: Error) => void,
): void {
  try {
    socket.send(wire, port, address, (error) => {
      if (error) onFailure(error);
    });
  } catch (error) {
    onFailure(error instanceof Error ? error : new Error(String(error)));
  }
}

export function createRudpTransportProfile(
  runtimeId: string,
  options: RudpTransportProfileOptions = {},
): CultNetTransportProfile {
  const channel = (
    channelId: string,
    delivery: "reliable" | "unreliable",
    ordering: "ordered" | "unordered" | "sequenced",
  ): CultNetTransportProfile["transports"][number]["channels"][number] => {
    const value: CultNetTransportProfile["transports"][number]["channels"][number] = {
      channelId,
      delivery,
      ordering,
    };
    if (options.maxPayloadBytes !== undefined) {
      value.maxPayloadBytes = options.maxPayloadBytes;
    }
    if (options.maxFragmentBytes !== undefined) {
      value.maxFragmentBytes = options.maxFragmentBytes;
    }
    if (options.maxPendingReliablePackets !== undefined) {
      value.maxPendingReliablePackets = options.maxPendingReliablePackets;
    }
    return value;
  };

  const transport: CultNetTransportProfile["transports"][number] = {
    transportId: options.transportId ?? "rudp",
    protocol: "rudp",
    wireContracts: ["cultnet.schema.v0"],
    reconnectPolicy: options.reconnectPolicy ?? createCultNetReconnectPolicy(),
    channels: [
      channel("schema", "reliable", "ordered"),
      channel("latest", "unreliable", "sequenced"),
      channel("realtime", "unreliable", "unordered"),
    ],
  };
  if (options.host !== undefined) {
    transport.host = options.host;
  }
  if (options.port !== undefined) {
    transport.port = options.port;
  }

  return {
    schemaVersion: "cultnet.transport_profile.v0",
    runtimeId,
    transports: [transport],
  };
}

export function channelOptions(channelId: string): { reliable: boolean; ordered: boolean; sequenced: boolean } {
  if (channelId === "schema") {
    return { reliable: true, ordered: true, sequenced: false };
  }
  if (channelId === "latest") {
    return { reliable: false, ordered: false, sequenced: true };
  }
  return { reliable: false, ordered: false, sequenced: false };
}

export function encodeRudpPacket(packet: CultNetRudpPacket): Uint8Array {
  const channelId = new TextEncoder().encode(packet.channelId);
  if (channelId.length > MAX_CHANNEL_ID_BYTES) {
    throw new Error("CultNet RUDP channel id cannot exceed 255 UTF-8 bytes.");
  }

  const payload = packet.payload ?? new Uint8Array();
  const headerBytes = RUDP_FIXED_HEADER_BYTES + channelId.length;
  const wire = new Uint8Array(headerBytes + payload.length);
  const view = new DataView(wire.buffer, wire.byteOffset, wire.byteLength);
  wire.set(RUDP_MAGIC, 0);
  view.setUint8(4, RUDP_VERSION);
  view.setUint8(5, packetTypeToCode[packet.packetType]);
  view.setUint8(6, encodeFlags(packet));
  view.setUint8(7, headerBytes);
  view.setUint32(8, toUint32(packet.connectionId, "connectionId"), false);
  view.setUint32(12, toUint32(packet.sequence, "sequence"), false);
  view.setUint32(16, toUint32(packet.ack, "ack"), false);
  view.setUint32(20, toUint32(packet.ackMask, "ackMask"), false);
  view.setUint16(24, toUint16(packet.fragmentId ?? 0, "fragmentId"), false);
  view.setUint16(26, toUint16(packet.fragmentIndex ?? 0, "fragmentIndex"), false);
  view.setUint16(28, toUint16(packet.fragmentCount ?? 0, "fragmentCount"), false);
  view.setUint32(30, toUint32(payload.length, "payload length"), false);
  view.setUint8(34, channelId.length);
  view.setUint8(35, 0);
  wire.set(channelId, RUDP_FIXED_HEADER_BYTES);
  wire.set(payload, headerBytes);
  return wire;
}

export function decodeRudpPacket(wire: Uint8Array): CultNetRudpPacket {
  if (wire.length < RUDP_FIXED_HEADER_BYTES) {
    throw new Error("CultNet RUDP packet is shorter than the fixed header.");
  }

  const view = new DataView(wire.buffer, wire.byteOffset, wire.byteLength);
  for (let index = 0; index < RUDP_MAGIC.length; index += 1) {
    if (view.getUint8(index) !== RUDP_MAGIC[index]) {
      throw new Error("CultNet RUDP packet has the wrong magic.");
    }
  }

  const version = view.getUint8(4);
  if (version !== RUDP_VERSION) {
    throw new Error(`Unsupported CultNet RUDP packet version ${version}.`);
  }

  const packetType = packetTypeFromCode.get(view.getUint8(5));
  if (!packetType) {
    throw new Error(`Unsupported CultNet RUDP packet type ${view.getUint8(5)}.`);
  }

  const headerBytes = view.getUint8(7);
  const channelIdLength = view.getUint8(34);
  if (headerBytes !== RUDP_FIXED_HEADER_BYTES + channelIdLength) {
    throw new Error("CultNet RUDP packet header length does not match the channel id length.");
  }

  const payloadLength = view.getUint32(30, false);
  if (wire.length !== headerBytes + payloadLength) {
    throw new Error("CultNet RUDP packet payload length does not match the packet size.");
  }

  const flags = view.getUint8(6);
  return {
    packetType,
    connectionId: view.getUint32(8, false),
    sequence: view.getUint32(12, false),
    ack: view.getUint32(16, false),
    ackMask: view.getUint32(20, false),
    fragmentId: view.getUint16(24, false),
    fragmentIndex: view.getUint16(26, false),
    fragmentCount: view.getUint16(28, false),
    channelId: new TextDecoder().decode(wire.subarray(RUDP_FIXED_HEADER_BYTES, headerBytes)),
    reliable: (flags & 0b0000_0001) !== 0,
    ordered: (flags & 0b0000_0010) !== 0,
    sequenced: (flags & 0b0000_0100) !== 0,
    payload: wire.subarray(headerBytes),
  };
}

function encodeFlags(packet: CultNetRudpPacket): number {
  return (
    (packet.reliable ? 0b0000_0001 : 0) |
    (packet.ordered ? 0b0000_0010 : 0) |
    (packet.sequenced ? 0b0000_0100 : 0) |
    ((packet.fragmentCount ?? 0) > 0 ? 0b0000_1000 : 0)
  );
}

function toUint32(value: number, fieldName: string): number {
  if (!Number.isInteger(value) || value < 0 || value > 0xffffffff) {
    throw new Error(`CultNet RUDP ${fieldName} must fit in uint32.`);
  }

  return value;
}

function toUint16(value: number, fieldName: string): number {
  if (!Number.isInteger(value) || value < 0 || value > 0xffff) {
    throw new Error(`CultNet RUDP ${fieldName} must fit in uint16.`);
  }

  return value;
}
