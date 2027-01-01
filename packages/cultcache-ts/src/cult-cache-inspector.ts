import { decode } from "@msgpack/msgpack";

import { checkPayloadDepth, checkPayloadIsOneValue, safeMsgpackDecodeOptions } from "./payload-depth";
import { type StoreFormat, isStoreSnapshot, refuseUnreadStoreBytes, requireStoreSlots, requireUniqueKeys, requireV1RecordSlots } from "./store-format";

export interface CultCacheInspection {
  filePath: string;
  fileSizeBytes: number;
  format: StoreFormat | "legacy.envelope-array";
  catalog: InspectedCatalogEntry[];
  records: InspectedRecord[];
}

export interface InspectedCatalogEntry {
  schemaId: string;
  schemaName: string;
  schemaVersion: string;
  contentHash: string;
  canonicalSchemaJson: string;
  compatibleSchemaIds: string[];
  members: InspectedCatalogMember[];
}

export interface InspectedCatalogMember {
  slot: number;
  memberName: string;
  typeName: string;
  isReference: boolean;
  isMany: boolean;
  targetSchemaName: string | null;
  isName: boolean;
  indexAlias: string | null;
}

export interface InspectedRecord {
  key: string;
  schemaId: string;
  schemaName: string;
  storedAt: string;
  payloadBytes: number;
  payloadPreview: unknown;
  payloadDecodeError?: string;
}

export function inspectCultCacheBytes(
  filePath: string,
  bytes: Uint8Array,
  fileSizeBytes = bytes.length,
): CultCacheInspection {
  refuseUnreadStoreBytes(bytes);
  checkPayloadIsOneValue(bytes, "CultCache store");
  const decoded = decode(bytes, safeMsgpackDecodeOptions(bytes));

  if (isStoreSnapshot(decoded)) {
    return inspectV1Snapshot(filePath, fileSizeBytes, decoded);
  }

  if (Array.isArray(decoded)) {
    return inspectLegacyEnvelopeArray(filePath, fileSizeBytes, decoded);
  }

  throw new Error("CultCache file is not a recognized v1 snapshot or legacy envelope array.");
}

function inspectV1Snapshot(filePath: string, fileSizeBytes: number, decoded: [StoreFormat, ...unknown[]]): CultCacheInspection {
  requireStoreSlots(decoded);
  const catalogRaw = decoded[1];
  const recordsRaw = decoded[2];
  if (!Array.isArray(catalogRaw) || !Array.isArray(recordsRaw)) {
    throw new Error("CultCache v1 snapshot must contain a schema catalog and record array.");
  }

  const catalog = catalogRaw.map(decodeCatalogEntry);
  // An id names the entry that owns it; only an id no entry owns names the entry that lists it as compatible.
  const catalogBySchemaId = new Map<string, InspectedCatalogEntry>();
  for (const entry of catalog) {
    if (!catalogBySchemaId.has(entry.schemaId)) {
      catalogBySchemaId.set(entry.schemaId, entry);
    }
  }
  for (const entry of catalog) {
    for (const compatibleSchemaId of entry.compatibleSchemaIds) {
      if (!catalogBySchemaId.has(compatibleSchemaId)) {
        catalogBySchemaId.set(compatibleSchemaId, entry);
      }
    }
  }
  const records = recordsRaw.map((record) => decodeV1Record(record, catalogBySchemaId));
  requireUniqueKeys(records);
  return {
    filePath,
    fileSizeBytes,
    format: decoded[0],
    catalog,
    records,
  };
}

function inspectLegacyEnvelopeArray(filePath: string, fileSizeBytes: number, decoded: unknown[]): CultCacheInspection {
  const records = decoded.map((entry) => decodeLegacyEnvelope(entry));
  requireUniqueKeys(records);
  const schemaNames = new Set(records.map((record) => record.schemaName));
  const catalog = [...schemaNames].sort(compareOrdinal).map((schemaName) => ({
    schemaId: schemaName,
    schemaName,
    schemaVersion: `${schemaName}.v1`,
    contentHash: schemaName,
    canonicalSchemaJson: JSON.stringify({
      schemaName,
      schemaVersion: `${schemaName}.v1`,
      members: [],
    }),
    compatibleSchemaIds: [schemaName],
    members: [],
  }));

  return {
    filePath,
    fileSizeBytes,
    format: "legacy.envelope-array",
    catalog,
    records,
  };
}

function decodeCatalogEntry(value: unknown): InspectedCatalogEntry {
  if (!Array.isArray(value)) {
    throw new Error("CultCache schema catalog entries must be MessagePack arrays.");
  }

  const [
    schemaId = "",
    schemaName = "",
    schemaVersion = "",
    contentHash = "",
    canonicalSchemaJson = "",
    compatibleSchemaIds = [],
    members = [],
  ] = value;

  if (!isNonEmptyString(schemaId) || !isNonEmptyString(schemaName)) {
    throw new Error("CultCache schema catalog entries must declare schemaId and schemaName.");
  }

  return {
    schemaId,
    schemaName,
    schemaVersion: isNonEmptyString(schemaVersion) ? schemaVersion : `${schemaName}.v1`,
    contentHash: isNonEmptyString(contentHash) ? contentHash : schemaId,
    canonicalSchemaJson: typeof canonicalSchemaJson === "string" ? canonicalSchemaJson : "",
    compatibleSchemaIds: Array.isArray(compatibleSchemaIds)
      ? compatibleSchemaIds.filter(isNonEmptyString)
      : [],
    members: Array.isArray(members) ? members.map(decodeCatalogMember) : [],
  };
}

function decodeCatalogMember(value: unknown): InspectedCatalogMember {
  if (!Array.isArray(value)) {
    throw new Error("CultCache schema catalog members must be MessagePack arrays.");
  }

  const [
    slot = -1,
    memberName = "",
    typeName = "",
    isReference = false,
    isMany = false,
    targetSchemaName = null,
    isName = false,
    indexAlias = null,
  ] = value;

  if (!Number.isInteger(slot) || slot < 0 || !isNonEmptyString(memberName) || !isNonEmptyString(typeName)) {
    throw new Error("CultCache schema catalog member has invalid slot, name, or type.");
  }

  return {
    slot,
    memberName,
    typeName,
    isReference: isReference === true,
    isMany: isMany === true,
    targetSchemaName: typeof targetSchemaName === "string" ? targetSchemaName : null,
    isName: isName === true,
    indexAlias: typeof indexAlias === "string" ? indexAlias : null,
  };
}

function decodeV1Record(value: unknown, catalogBySchemaId: Map<string, InspectedCatalogEntry>): InspectedRecord {
  if (!Array.isArray(value)) {
    throw new Error("CultCache persisted records must be MessagePack arrays.");
  }

  if (value.length < 4) {
    throw new Error("CultCache persisted records must have 4 slots (key, schemaId, storedAt, payload).");
  }
  requireV1RecordSlots(value);
  const [key, schemaId, storedAt, payload] = value;
  if (!isNonEmptyString(key) || !isNonEmptyString(schemaId) || !isNonEmptyString(storedAt)) {
    throw new Error("CultCache persisted records must declare key, schemaId, and storedAt.");
  }

  const payloadBytes = normalizeV1PayloadBytes(payload);
  const catalogEntry = catalogBySchemaId.get(schemaId);
  if (!catalogEntry) {
    throw new Error(`CultCache persisted record "${key}" references missing schema id "${schemaId}".`);
  }

  return {
    key,
    schemaId,
    schemaName: catalogEntry.schemaName,
    storedAt,
    payloadBytes: payloadBytes.length,
    ...previewPayload(payloadBytes),
  };
}

function decodeLegacyEnvelope(value: unknown): InspectedRecord {
  if (!isRecord(value)) {
    throw new Error("CultCache legacy envelopes must be MessagePack maps.");
  }

  const key = value.key;
  const schemaName = value.type;
  const storedAt = value.storedAt;
  if (!isNonEmptyString(key) || !isNonEmptyString(schemaName) || !isNonEmptyString(storedAt)) {
    throw new Error("CultCache legacy envelopes must declare key, type, and storedAt.");
  }

  const schemaId = isNonEmptyString(value.schemaId) ? value.schemaId : schemaName;
  const payloadBytes = normalizeLegacyPayloadBytes(value.payload);
  return {
    key,
    schemaId,
    schemaName,
    storedAt,
    payloadBytes: payloadBytes.length,
    ...previewPayload(payloadBytes),
  };
}

// The inspector's one payload read: the depth walk first, so a payload past the limit is refused before any decoder sees it,
// and bytes after the first value are refused with the shared clause (the tail is never decoded or shown).
function decodeBoundedPayload(payload: Uint8Array): unknown {
  checkPayloadIsOneValue(payload, "document payload");
  return decode(payload, safeMsgpackDecodeOptions(payload));
}

// Where the first value ends (the whole payload when it ends early or cannot be walked): a preview never shows a tail.
function valueEnd(payload: Uint8Array): number {
  try {
    return checkPayloadDepth(payload) ?? payload.length;
  } catch {
    return payload.length;
  }
}

function previewPayload(payload: Uint8Array): Pick<InspectedRecord, "payloadPreview" | "payloadDecodeError"> {
  try {
    return { payloadPreview: toJsonSafe(decodeBoundedPayload(payload)) };
  } catch (error) {
    return {
      payloadPreview: {
        bytes: payload.length,
        hexPrefix: [...payload.slice(0, Math.min(32, valueEnd(payload)))]
          .map((value) => value.toString(16).padStart(2, "0"))
          .join(" "),
      },
      payloadDecodeError: error instanceof Error ? error.message : String(error),
    };
  }
}

function normalizeV1PayloadBytes(value: unknown): Uint8Array {
  if (value instanceof Uint8Array) {
    return value;
  }

  throw new Error("CultCache record payload must be binary MessagePack bytes.");
}

function normalizeLegacyPayloadBytes(value: unknown): Uint8Array {
  if (value instanceof Uint8Array) {
    return value;
  }

  if (
    isRecord(value) &&
    value.type === "Buffer" &&
    Array.isArray(value.data) &&
    value.data.every(isByte)
  ) {
    return Uint8Array.from(value.data);
  }

  if (Array.isArray(value) && value.every(isByte)) {
    return Uint8Array.from(value);
  }

  throw new Error("CultCache record payload must be binary MessagePack bytes.");
}

function toJsonSafe(value: unknown): unknown {
  if (typeof value === "bigint") {
    return value.toString();
  }

  if (value instanceof Uint8Array) {
    return {
      bytes: value.length,
      hexPrefix: [...value.slice(0, 32)]
        .map((byte) => byte.toString(16).padStart(2, "0"))
        .join(" "),
    };
  }

  if (Array.isArray(value)) {
    return value.map(toJsonSafe);
  }

  if (isRecord(value)) {
    return Object.fromEntries(
      Object.entries(value as Record<string, unknown>).map(([key, entryValue]) => [key, toJsonSafe(entryValue)]),
    );
  }

  return value;
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null;
}

function isNonEmptyString(value: unknown): value is string {
  return typeof value === "string" && value.length > 0;
}

function isByte(value: unknown): value is number {
  return typeof value === "number" && Number.isInteger(value) && value >= 0 && value <= 255;
}

function compareOrdinal(left: string, right: string): number {
  return left < right ? -1 : left > right ? 1 : 0;
}
