import { decode } from "@msgpack/msgpack";

import { safeMsgpackDecodeOptions } from "./payload-depth";
import type { CultCacheEnvelope, CultCacheUnreadSlots } from "./types";

export const STORE_FORMAT_VERSION = "cultcache.store.v1";

/**
 * A store that can hold element ids. A reader older than element ids refuses this header: it would skip the id slots
 * of a nested element and rewrite the element without them. This runtime writes it back only for a store it read
 * under it; it does not decide when a document carries ids.
 */
export const STORE_FORMAT_ELEMENT_IDS = "cultcache.store.v3";

export type StoreFormat = typeof STORE_FORMAT_VERSION | typeof STORE_FORMAT_ELEMENT_IDS;

const STORE_FORMAT_PREFIX = "cultcache.store.";
const PERSISTED_RECORD_SLOTS = 4;
const STORE_SLOTS = 3;

/**
 * True for a decoded array that leads with a `cultcache.store.*` stamp, false for the legacy envelope array. It judges the
 * shape only: the verdict on the stamp is {@link refuseUnreadStoreBytes}, which a reader calls on the bytes before it decodes,
 * so the stamp of a decoded array it is given is one this runtime reads.
 */
export function isStoreSnapshot(decoded: unknown): decoded is [StoreFormat, ...unknown[]] {
  return Array.isArray(decoded) && typeof decoded[0] === "string" && decoded[0].startsWith(STORE_FORMAT_PREFIX);
}

/**
 * Refuses a store whose header names a format this runtime does not read, judging the header alone: the leading array's first
 * element, when it is a complete string. The reader calls it before it decodes the body, so a newer store is refused by name
 * whether or not its body is whole. Bytes with no such header (a legacy array, an empty, truncated or garbled file) are not
 * refused here.
 */
export function refuseUnreadStoreBytes(bytes: Uint8Array): void {
  const header = peekHeader(bytes);
  if (header !== undefined && header.startsWith(STORE_FORMAT_PREFIX)) {
    refuseUnreadFormat(header);
  }
}

// The first element of a leading non-empty MessagePack array when it is a complete string; anything else is undefined. The
// string is decoded by the decoder a read uses, so a stamp gets one verdict from the peek and from the whole decode.
function peekHeader(bytes: Uint8Array): string | undefined {
  const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
  const lead = bytes[0];
  let offset: number;
  if (lead === undefined) return undefined;
  if (lead >= 0x91 && lead <= 0x9f) offset = 1;
  else if (lead === 0xdc && bytes.length >= 3 && view.getUint16(1) > 0) offset = 3;
  else if (lead === 0xdd && bytes.length >= 5 && view.getUint32(1) > 0) offset = 5;
  else return undefined;
  const start = offset;
  const tag = bytes[offset];
  let length: number;
  if (tag === undefined) return undefined;
  if (tag >= 0xa0 && tag <= 0xbf) { length = tag & 0x1f; offset += 1; }
  else if (tag === 0xd9 && bytes.length >= offset + 2) { length = bytes[offset + 1]!; offset += 2; }
  else if (tag === 0xda && bytes.length >= offset + 3) { length = view.getUint16(offset + 1); offset += 3; }
  else if (tag === 0xdb && bytes.length >= offset + 5) { length = view.getUint32(offset + 1); offset += 5; }
  else return undefined;
  if (bytes.length < offset + length) return undefined;
  const headerSlice = bytes.subarray(start, offset + length);
  const header = decode(headerSlice, safeMsgpackDecodeOptions(headerSlice));
  return typeof header === "string" ? header : undefined;
}

/** The one verdict on a stamp: this runtime reads v1 and v3, and any other `cultcache.store.*` header is refused by name. */
function refuseUnreadFormat(header: string): void {
  if (header !== STORE_FORMAT_VERSION && header !== STORE_FORMAT_ELEMENT_IDS) {
    throw new Error(
      `CultCache store format ${describeHeader(header)} is not one this runtime reads; it reads "${STORE_FORMAT_VERSION}" and "${STORE_FORMAT_ELEMENT_IDS}" only.`,
    );
  }
}

/**
 * A write the catalog cannot describe: records of different types under one schema id, two arrived schemas that share an id and
 * disagree on the schema name, or a record no chosen entry publishes. Nothing is written. It names the id, the names involved and
 * a record key. A cache throws it too, with an empty record key, when a definition cannot register beside one it already holds,
 * and when a record's schema id names no single registered definition.
 */
export class SchemaConflictError extends Error {
  readonly schemaId: string;
  readonly schemaNames: string[];
  readonly recordKey: string;
  /** Set when the refusal is for unread slots; undefined for every other refusal. */
  readonly unreadSlots?: CultCacheUnreadSlots;

  constructor(schemaId: string, schemaNames: string[], recordKey: string, message?: string, unreadSlots?: CultCacheUnreadSlots) {
    super(message ?? `Schema id "${schemaId}" cannot describe record "${recordKey}": ${schemaNames.map((name) => `"${name}"`).join(", ")}.`);
    this.name = "SchemaConflictError";
    this.schemaId = schemaId;
    this.schemaNames = schemaNames;
    this.recordKey = recordKey;
    this.unreadSlots = unreadSlots;
  }
}

/**
 * A store file this runtime cannot read: not exactly one complete store (truncated, bytes after it, a missing or extra slot),
 * a header or record it does not know, or a body it cannot decode. Open, flush and every rewrite refuse a file with this
 * error, and a refused file is left as it was. `cause` is what the reader choked on.
 */
export class StoreUnreadableError extends Error {
  readonly filePath: string;

  constructor(filePath: string, cause: unknown) {
    super(`CultCache store ${filePath} is not readable: ${cause instanceof Error ? cause.message : String(cause)}`, { cause });
    this.name = "StoreUnreadableError";
    this.filePath = filePath;
  }
}

export class CultCacheWriteConflictError extends Error {
  readonly recordKeys: readonly string[];
  readonly changedKeys: readonly string[];
  readonly reloadFailed: boolean;

  constructor(recordKeys: readonly string[], changedKeys: readonly string[], reloadFailed = false, cause?: unknown) {
    super(
      `CultCache store changed since this cache last read it, and a record has a unique index; nothing was written. ` +
        `Records: ${recordKeys.map((key) => `'${key}'`).join(", ")}; changed: ${changedKeys.map((key) => `'${key}'`).join(", ")}. ` +
        (reloadFailed ? "Reloading changed records failed." : "The cache reloaded them; retry against what the store holds now."),
      cause !== undefined ? { cause } : undefined,
    );
    this.name = "CultCacheWriteConflictError";
    this.recordKeys = [...recordKeys];
    this.changedKeys = [...changedKeys];
    this.reloadFailed = reloadFailed;
  }
}

/**
 * A store header as a refusal may show it: echoed in the shape `cultcache.store.v<digits>`,
 * and otherwise described only by its length, since the bytes are the store's.
 */
function describeHeader(header: string): string {
  return /^cultcache\.store\.v[0-9]+$/u.test(header)
    ? `"${header}"`
    : `an unrecognised ${STORE_FORMAT_PREFIX}* header of ${new TextEncoder().encode(header).length} bytes`;
}

/**
 * A record key or schema id as a refusal may show it: a string is an identity and is named;
 * anything else is described by its type, since the value is the store's.
 */
function describeIdentity(value: unknown): string {
  if (typeof value === "string") {
    return `"${value}"`;
  }

  const kind = Array.isArray(value)
    ? "array"
    : value instanceof Uint8Array
      ? "bytes"
      : value === null
        ? "nil"
        : typeof value;
  return `<${kind}>`;
}

/** Refuses a persisted record with more slots than v1 defines, naming its key and schema id. */
export function requireV1RecordSlots(record: unknown[]): void {
  if (record.length > PERSISTED_RECORD_SLOTS) {
    throw new Error(
      `CultCache record ${describeIdentity(record[0])} (schema ${describeIdentity(record[1])}) has ${record.length} slots, more than ` +
        `the ${PERSISTED_RECORD_SLOTS} of a ${STORE_FORMAT_VERSION} record, so this is not a valid store.`,
    );
  }
}

/** Refuses a store array with more or fewer slots than the header, the schema catalog and the records; a header alone is not a store. */
export function requireStoreSlots(decoded: unknown[]): void {
  if (decoded.length !== STORE_SLOTS) {
    throw new Error(`CultCache store has ${decoded.length} top-level slots; this runtime reads ${STORE_SLOTS} (header, schema catalog, records).`);
  }
}

/** The schema id a record is stored under: the one it carries, else its type. */
export function schemaIdForEnvelope(entry: CultCacheEnvelope): string {
  return entry.schemaId ?? entry.type;
}

/**
 * As C# WrittenOwns' declared half: the written type owns the stored schema id when its catalog entry carries that id as its own
 * or lists it compatible, so a type renamed under a stable id restamps the record it already holds. (The C# half that lets an
 * undeclared older id of the same schema name through when it reads whole is not ported; a same-named type keeps passing.)
 * The one predicate of the key-identity rule: the store judges the file with it and the cache judges what it holds.
 */
export function writtenOwns(written: CultCacheEnvelope, storedId: string): boolean {
  const entry = written.catalogEntry;
  return entry !== undefined && (entry.schemaId === storedId || (entry.compatibleSchemaIds ?? []).includes(storedId));
}

/** A store holds a key once, whatever the type: a repeat is refused in a v1 snapshot and in a legacy envelope array alike. */
export function requireUniqueKeys(records: Array<{ key: string }>): void {
  const seen = new Set<string>();
  for (const { key } of records) {
    if (seen.has(key)) {
      throw new Error(`CultCache record "${key}" appears more than once.`);
    }
    seen.add(key);
  }
}
