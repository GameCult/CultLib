import { decode, encode, type DecoderOptions } from "@msgpack/msgpack";

import { DEFAULT_MAX_PAYLOAD_BYTES } from "./framing";

export const SAFE_MSGPACK_DECODE_OPTIONS: DecoderOptions = {
  maxStrLength: DEFAULT_MAX_PAYLOAD_BYTES,
  maxBinLength: DEFAULT_MAX_PAYLOAD_BYTES,
  maxArrayLength: 1_048_576,
  maxMapLength: 262_144,
  maxExtLength: 1024 * 1024,
};

// The one msgpack entry point above the wire for packages that do not own it: a frame, an envelope, a command, any
// value that is not a document payload. A document payload is read through cultcache-ts's decodeDocumentPayload.
export function encodeWireValue(value: unknown): Uint8Array {
  return encode(value);
}

export function decodeWireValue(bytes: ArrayLike<number> | ArrayBufferView | ArrayBuffer): unknown {
  return decode(bytes, SAFE_MSGPACK_DECODE_OPTIONS);
}
