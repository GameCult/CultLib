import type { DecoderOptions } from "@msgpack/msgpack";

// The one payload nesting rule in TypeScript, the twin of the C# reference's CultPayloadDepth.Check: every MessagePack
// array and map counts, whether a reader reads it or skips past it, and the outermost array is depth 1. Depth
// MAX_PAYLOAD_DEPTH is accepted and one container deeper is refused, on read and on write.
export const MAX_PAYLOAD_DEPTH = 256;

export const SAFE_MSGPACK_DECODE_OPTIONS = {
  maxArrayLength: 1_000_000,
  maxMapLength: 1_000_000,
  maxStrLength: 16_777_216,
  maxBinLength: 67_108_864,
  maxExtLength: 16_777_216,
} as const;

/**
 * Decoder bounds scaled to the input byte length so a tiny crafted payload (e.g. a 6-byte `0xdd` array32 header) can
 * never pre-allocate millions of slots before hitting EOF.
 */
export function safeMsgpackDecodeOptions(bytes: Uint8Array): DecoderOptions {
  return {
    maxArrayLength: Math.min(bytes.length, SAFE_MSGPACK_DECODE_OPTIONS.maxArrayLength),
    maxMapLength: Math.min(bytes.length, SAFE_MSGPACK_DECODE_OPTIONS.maxMapLength),
    maxStrLength: bytes.length,
    maxBinLength: bytes.length,
    maxExtLength: bytes.length,
  };
}

export class CultCachePayloadDepthError extends Error {
  constructor(readonly depth: number, readonly limit: number, subject: string) {
    super(`${subject} nests ${depth} MessagePack containers deep; the limit is ${limit}.`);
    this.name = "CultCachePayloadDepthError";
  }
}

// Walks the headers of one MessagePack value iteratively (a count stack bounded by the limit, scalars skipped by length,
// nothing read) and throws at the first container past the limit. The message names the subject, the depth and the limit,
// never payload bytes. Returns the offset where the first value ends, or undefined when the payload ends early (the
// reader's to refuse); what follows that offset is never walked, and whether it may exist is the caller's rule.
export function checkPayloadDepth(bytes: Uint8Array, subject = "document payload"): number | undefined {
  const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
  const remaining = new Float64Array(MAX_PAYLOAD_DEPTH);
  let depth = 0;
  let position = 0;
  // The big-endian length that follows the code byte, when the payload is long enough to hold it.
  const width = (size: 1 | 2 | 4): number | undefined => {
    if (position + 1 + size > bytes.length) return undefined;
    return size === 1 ? view.getUint8(position + 1) : size === 2 ? view.getUint16(position + 1) : view.getUint32(position + 1);
  };
  while (position < bytes.length) {
    const code = bytes[position];
    let header = 0;
    let children = 0;
    let skip = 0;
    let container = false;
    if (code <= 0x7f || code >= 0xe0 || code === 0xc0 || code === 0xc1 || code === 0xc2 || code === 0xc3) skip = 1;
    else if (code <= 0x8f) { container = true; header = 1; children = 2 * (code & 0x0f); }
    else if (code <= 0x9f) { container = true; header = 1; children = code & 0x0f; }
    else if (code <= 0xbf) skip = 1 + (code & 0x1f);
    else if (code === 0xc4 || code === 0xd9) { const n = width(1); if (n === undefined) return undefined; skip = 2 + n; }
    else if (code === 0xc5 || code === 0xda) { const n = width(2); if (n === undefined) return undefined; skip = 3 + n; }
    else if (code === 0xc6 || code === 0xdb) { const n = width(4); if (n === undefined) return undefined; skip = 5 + n; }
    else if (code === 0xc7) { const n = width(1); if (n === undefined) return undefined; skip = 3 + n; }
    else if (code === 0xc8) { const n = width(2); if (n === undefined) return undefined; skip = 4 + n; }
    else if (code === 0xc9) { const n = width(4); if (n === undefined) return undefined; skip = 6 + n; }
    else if (code === 0xca || code === 0xce || code === 0xd2) skip = 5;
    else if (code === 0xcb || code === 0xcf || code === 0xd3) skip = 9;
    else if (code === 0xcc || code === 0xd0) skip = 2;
    else if (code === 0xcd || code === 0xd1 || code === 0xd4) skip = 3;
    else if (code === 0xd5) skip = 4;
    else if (code === 0xd6) skip = 6;
    else if (code === 0xd7) skip = 10;
    else if (code === 0xd8) skip = 18;
    else if (code === 0xdc) { const n = width(2); if (n === undefined) return undefined; container = true; header = 3; children = n; }
    else if (code === 0xdd) { const n = width(4); if (n === undefined) return undefined; container = true; header = 5; children = n; }
    else if (code === 0xde) { const n = width(2); if (n === undefined) return undefined; container = true; header = 3; children = 2 * n; }
    else { const n = width(4); if (n === undefined) return undefined; container = true; header = 5; children = 2 * n; }

    if (container) {
      if (depth === MAX_PAYLOAD_DEPTH) throw new CultCachePayloadDepthError(MAX_PAYLOAD_DEPTH + 1, MAX_PAYLOAD_DEPTH, subject);
      position += header;
      if (children > 0) {
        remaining[depth++] = children;
        continue;
      }
    } else {
      position += skip;
    }

    // A scalar whose declared length runs past the payload is an early end, not a value.
    if (position > bytes.length) return undefined;
    // One element is complete; close every container it was the last element of.
    while (depth > 0 && --remaining[depth - 1] === 0) depth--;
    if (depth === 0) return position;
  }
  return undefined;
}

// The one rule that a payload is exactly one MessagePack value: the depth walk, then a refusal of bytes after the first
// value, by count, naming the subject, from the walk's end. The tail is never walked or echoed; a payload that ends early
// stays the decoder's to refuse. decodeDocumentPayload and the inspector speak this clause and no other.
export function checkPayloadIsOneValue(bytes: Uint8Array, subject: string): number | undefined {
  const end = checkPayloadDepth(bytes, subject);
  if (end !== undefined && end < bytes.length) throw new Error(`${subject} has ${bytes.length - end} bytes after its first MessagePack value.`);
  return end;
}
