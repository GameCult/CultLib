const FRAME_HEADER_BYTES = 4;
export const DEFAULT_MAX_PAYLOAD_BYTES = 16 * 1024 * 1024;

export interface LengthPrefixedMessageFramerOptions {
  maxPayloadBytes?: number;
}

export function encodeFrame(payload: Uint8Array): Buffer {
  if (payload.byteLength > 0xffff_ffff) {
    throw new Error("CultNet frames cannot exceed 4GiB.");
  }
  const header = Buffer.allocUnsafe(FRAME_HEADER_BYTES);
  header.writeUInt32BE(payload.length, 0);
  return Buffer.concat([header, Buffer.from(payload)]);
}

export class LengthPrefixedMessageFramer {
  readonly #maxPayloadBytes: number;
  #chunks: Buffer[] = [];
  #chunkHead = 0;
  #headOffset = 0;
  #totalBytes = 0;

  constructor(options: LengthPrefixedMessageFramerOptions = {}) {
    const maxPayloadBytes = options.maxPayloadBytes ?? DEFAULT_MAX_PAYLOAD_BYTES;
    if (!Number.isSafeInteger(maxPayloadBytes) || maxPayloadBytes <= 0) {
      throw new Error("CultNet framer maxPayloadBytes must be a positive integer.");
    }
    this.#maxPayloadBytes = maxPayloadBytes;
  }

  push(chunk: Uint8Array): Uint8Array[] {
    if (chunk.byteLength > 0) {
      // Copy incoming slices so Node stream pool slabs are never pinned by partial frames.
      const owned = Buffer.from(chunk);
      this.#chunks.push(owned);
      this.#totalBytes += owned.length;
    }

    const frames: Uint8Array[] = [];
    while (this.#totalBytes >= FRAME_HEADER_BYTES) {
      const payloadLength = this.#peekUint32BE();
      if (payloadLength > this.#maxPayloadBytes) {
        this.#reset();
        throw new Error(
          `CultNet frame payload length ${payloadLength} exceeds maximum ${this.#maxPayloadBytes} bytes.`,
        );
      }

      const totalLength = FRAME_HEADER_BYTES + payloadLength;
      if (this.#totalBytes < totalLength) {
        break;
      }

      this.#discard(FRAME_HEADER_BYTES);
      frames.push(this.#readBytes(payloadLength));
    }

    return frames;
  }

  #peekUint32BE(): number {
    const first = this.#chunks[this.#chunkHead]!;
    if (first.length - this.#headOffset >= FRAME_HEADER_BYTES) {
      return first.readUInt32BE(this.#headOffset);
    }

    const header = Buffer.allocUnsafe(FRAME_HEADER_BYTES);
    let copied = 0;
    let chunkIndex = this.#chunkHead;
    let offset = this.#headOffset;
    while (copied < FRAME_HEADER_BYTES) {
      const current = this.#chunks[chunkIndex]!;
      const available = current.length - offset;
      const take = Math.min(FRAME_HEADER_BYTES - copied, available);
      current.copy(header, copied, offset, offset + take);
      copied += take;
      chunkIndex += 1;
      offset = 0;
    }
    return header.readUInt32BE(0);
  }

  #discard(byteCount: number): void {
    let remaining = byteCount;
    while (remaining > 0) {
      const head = this.#chunks[this.#chunkHead]!;
      const available = head.length - this.#headOffset;
      if (remaining < available) {
        this.#headOffset += remaining;
        this.#totalBytes -= remaining;
        return;
      }
      remaining -= available;
      this.#totalBytes -= available;
      this.#advanceHead();
    }
  }

  #readBytes(byteCount: number): Uint8Array {
    const out = new Uint8Array(byteCount);
    let written = 0;
    while (written < byteCount) {
      const head = this.#chunks[this.#chunkHead]!;
      const available = head.length - this.#headOffset;
      const take = Math.min(byteCount - written, available);
      out.set(head.subarray(this.#headOffset, this.#headOffset + take), written);
      written += take;
      this.#totalBytes -= take;
      if (take < available) {
        this.#headOffset += take;
      } else {
        this.#advanceHead();
      }
    }
    return out;
  }

  #advanceHead(): void {
    this.#chunkHead += 1;
    this.#headOffset = 0;
    if (this.#chunkHead >= this.#chunks.length) {
      this.#chunks.length = 0;
      this.#chunkHead = 0;
    } else if (this.#chunkHead >= 64 && this.#chunkHead * 2 >= this.#chunks.length) {
      this.#chunks = this.#chunks.slice(this.#chunkHead);
      this.#chunkHead = 0;
    }
  }

  #reset(): void {
    this.#chunks = [];
    this.#chunkHead = 0;
    this.#headOffset = 0;
    this.#totalBytes = 0;
  }
}
