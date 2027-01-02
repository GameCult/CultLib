import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { join } from "node:path";
import test from "node:test";

import { decode as msgpackDecode, encode as msgpackEncode } from "@msgpack/msgpack";
import {
  CultCachePayloadDepthError,
  codecs,
  decodeDocumentPayload,
  defineDocumentType,
  documentPayloadBytes,
  documentPayloadFromBytes,
  encodeDocumentPayload,
} from "@gamecult/cultcache-ts";

import {
  CommandResult,
  PARITY_DOCUMENT_DOCUMENT_TYPE,
  PARITY_DOCUMENT_SCHEMA_NAME,
  PARITY_DOCUMENT_SCHEMA_VERSION,
  VALIDATED_DOC_DOCUMENT_TYPE,
  VALIDATED_DOC_SCHEMA_NAME,
  VALIDATED_DOC_SCHEMA_VERSION,
  ValidatedResult,
  argValueCodec,
  assertBoundedPct,
  assertCapMax,
  assertChannelByte,
  assertCharKey,
  assertFiniteWeight,
  assertFontTag,
  assertNonNegCount,
  assertPrintableTag,
  assertSegment,
  assertSeq,
  axisTagCodec,
  bytesBatchCodec,
  bytesCodec,
  commandResultCodec,
  commandResultDocument,
  cursorIconCodec,
  defaultProbeCodec,
  floatValCodec,
  outcomeBatchCodec,
  outcomeCodec,
  paintStopCodec,
  parityDocumentCodec,
  parityDocumentDocument,
  parityNodeCodec,
  present,
  rgbaCodec,
  rgbaValCodec,
  validatedDocCodec,
  validatedDocDocument,
  validatedPayloadCodec,
  validatedResultCodec,
  validatedResultDocument,
  type OutcomeBatch,
  type PaintStop,
  type ParityDocument,
  type RgbaVal,
  type ValidatedDoc,
} from "../src/generated";

const parityRoot = join(__dirname, "..", "..", "..");
const readVector = (name: string) => new Uint8Array(readFileSync(join(parityRoot, "vectors", name)));
const hex = (bytes: Uint8Array) => Buffer.from(bytes).toString("hex");

function canonicalParityDoc(): ParityDocument {
  return {
    id: "surface_main",
    seq: 7,
    pct: 85,
    cap: 1000,
    count: 42,
    weight: 1.5,
    font: "JetBrainsMono",
    keyChar: "\u{1D11E}",
    channel: 200,
    raw: new Uint8Array([0x01, 0x02, 0xfe, 0xff]),
    optRaw: new Uint8Array([0xaa, 0xbb]),
    select: { bind: { path: "root.title" } },
    arg: { kind: "Bind", path: "arg.path" },
    floatVal: { kind: "Const", value: 2.25 },
    labelVal: { kind: "Unset" },
    root: {
      kind: "Branch",
      child: { kind: "Leaf", text: "inner" },
      children: [
        { kind: "Leaf", text: "c0" },
        { kind: "Branch", child: null, children: [] },
      ],
    },
    tags: ["alpha", "beta"],
    outcomes: [
      { kind: "Pending", message: "wait" },
      { kind: "Completed", sourceVersion: 9, clearDrafts: true },
      { kind: "Cancelled" },
    ],
    optTags: ["t0", "t1"],
    shortcuts: ["ctrl+s"],
    retries: 77,
    tagLabel: "custom",
    optNote: "note",
  };
}

function canonicalResult(): CommandResult {
  return CommandResult.completed(
    { invocationId: "inv-42", seq: 3 },
    3,
    9_007_199_254_740_995n,
    true,
  );
}

function canonicalValidatedDoc(): ValidatedDoc {
  return {
    title: "valid-doc",
    payload: new Uint8Array([0x10, 0x20, 0x30]),
    extra: null,
  };
}

function canonicalBatch(): OutcomeBatch {
  return {
    outcomes: [
      { kind: "Pending", message: "p" },
      { kind: "Cancelled" },
    ],
  };
}

test("canonical fixtures are byte-identical to committed vectors and roundtrip", () => {
  const doc = canonicalParityDoc();
  const docBytes = documentPayloadBytes(encodeDocumentPayload(parityDocumentDocument, doc));
  assert.equal(hex(docBytes), hex(readVector("canonical-parity.msgpack")));
  const decodedDoc = decodeDocumentPayload(parityDocumentDocument, documentPayloadFromBytes(readVector("canonical-parity.msgpack")));
  assert.deepEqual(decodedDoc, doc);

  const res = canonicalResult();
  assert.equal(Object.isFrozen(res), true);
  assert.equal(CommandResult.isCommandResult(res), true);
  const resBytes = documentPayloadBytes(encodeDocumentPayload(commandResultDocument, res));
  assert.equal(hex(resBytes), hex(readVector("canonical-result.msgpack")));
  const decodedRes = decodeDocumentPayload(commandResultDocument, documentPayloadFromBytes(readVector("canonical-result.msgpack")));
  assert.equal(CommandResult.isCommandResult(decodedRes), true);
  assert.equal(decodedRes.invocationId, "inv-42");
  assert.equal(decodedRes.seq, 3);
  assert.deepEqual(decodedRes.outcome, { kind: "Completed", sourceVersion: 9_007_199_254_740_995n, clearDrafts: true });

  const vdoc = canonicalValidatedDoc();
  const vdocBytes = documentPayloadBytes(encodeDocumentPayload(validatedDocDocument, vdoc));
  assert.equal(hex(vdocBytes), hex(readVector("canonical-validated.msgpack")));
  const decodedVdoc = decodeDocumentPayload(validatedDocDocument, documentPayloadFromBytes(readVector("canonical-validated.msgpack")));
  assert.deepEqual(decodedVdoc, vdoc);

  const batch = canonicalBatch();
  const batchBytes = msgpackEncode(outcomeBatchCodec.encode(batch));
  assert.equal(hex(batchBytes), hex(readVector("canonical-batch.msgpack")));
  assert.deepEqual(outcomeBatchCodec.decode(msgpackDecode(readVector("canonical-batch.msgpack"))), batch);

  const vres = ValidatedResult.ok({ invocationId: "vr-1", seq: 5 }, 5, "ready");
  assert.equal(ValidatedResult.isValidatedResult(vres), true);
  assert.equal(vres.invocationId, "vr-1");
  const vresBytes = documentPayloadBytes(encodeDocumentPayload(validatedResultDocument, vres));
  assert.equal(hex(vresBytes), hex(readVector("canonical-validated-result.msgpack")));
  const decodedVres = decodeDocumentPayload(validatedResultDocument, documentPayloadFromBytes(readVector("canonical-validated-result.msgpack")));
  assert.equal(ValidatedResult.isValidatedResult(decodedVres), true);
  assert.equal(decodedVres.invocationId, "vr-1");
});

test("catalog members match generated parity/catalog-members.tsv 1:1", () => {
  const tsv = readFileSync(join(parityRoot, "parity", "catalog-members.tsv"), "utf8");
  const expectedByType = new Map<string, { slot: number; memberName: string; typeName: string }[]>();
  for (const line of tsv.split("\n").slice(1)) {
    if (!line.trim()) continue;
    const cols = line.split("\t");
    const list = expectedByType.get(cols[0]) ?? [];
    list.push({ slot: Number(cols[3]), memberName: cols[4], typeName: cols[5] });
    expectedByType.set(cols[0], list);
  }

  for (const [doc] of [
    [parityDocumentDocument],
    [commandResultDocument],
    [validatedDocDocument],
    [validatedResultDocument],
  ] as const) {
    const actual = doc.members!.map((m) => ({ slot: m.slot, memberName: m.memberName, typeName: m.typeName }));
    assert.deepEqual(actual, expectedByType.get(doc.type));
  }
});

test("CommandResult #brand refuses direct constructor, codec.encode, and schema.parse bypasses", () => {
  const real = CommandResult.pending({ invocationId: "inv", seq: 1 }, 1, "ok");
  assert.equal(CommandResult.isCommandResult(real), true);
  assert.equal(Object.isFrozen(real.outcome), true);

  const forged = { invocationId: "inv", seq: 1, outcome: { kind: "Cancelled" as const } };
  assert.equal(CommandResult.isCommandResult(forged), false);
  assert.throws(() => commandResultCodec.encode(forged as unknown as CommandResult), /built by its factories/);
  assert.throws(() => commandResultDocument.schema.parse(forged), /built by its factories/);
  assert.throws(() => encodeDocumentPayload(commandResultDocument, forged), /built by its factories/);
  assert.throws(() => new (CommandResult as unknown as new (g: unknown, f: unknown) => CommandResult)(Symbol("fake"), forged), /built by its factories/);

  // H2: ValidatedResult (FactoryOnly + validate = true) enforces validation in factory, decode, and #brand guard
  assert.throws(() => ValidatedResult.ok({ invocationId: "forbidden", seq: 1 }, 1, "m"), /forbidden/);
  assert.throws(() => validatedResultCodec.decode(["forbidden", 1, [-1, []]]), /forbidden/);
  assert.throws(() => validatedResultCodec.encode(forged as unknown as ValidatedResult), /built by its factories/);
  assert.throws(() => validatedResultDocument.schema.parse(forged), /built by its factories/);
});

test("all 9 domain rules and nonNullList/immutableArray/validate guards enforce contracts", () => {
  assert.throws(() => assertSeq(0));
  assert.throws(() => assertSeq(1.5));
  assert.throws(() => assertSeq(Number.NaN));
  assert.equal(assertSeq(1), 1);

  assert.throws(() => assertBoundedPct(-1));
  assert.throws(() => assertBoundedPct(101));
  assert.equal(assertBoundedPct(100), 100);

  assert.throws(() => assertCapMax(1001));
  assert.equal(assertCapMax(1000), 1000);

  assert.throws(() => assertNonNegCount(-1));
  assert.throws(() => assertNonNegCount(1.5));
  assert.throws(() => assertNonNegCount(Number.NaN));
  assert.equal(assertNonNegCount(9_007_199_254_740_995n), 9_007_199_254_740_995n);

  assert.throws(() => assertFiniteWeight(Number.NaN));
  assert.throws(() => assertFiniteWeight(Number.POSITIVE_INFINITY));
  assert.equal(assertFiniteWeight(-1.25), -1.25);

  assert.throws(() => assertSegment(""));
  assert.throws(() => assertSegment("a.b"));
  assert.equal(assertSegment("ok"), "ok");

  assert.throws(() => assertFontTag(""));
  assert.throws(() => assertFontTag("0123456789abcdefX"));
  assert.throws(() => assertFontTag("é"));
  assert.equal(assertFontTag("Mono16"), "Mono16");

  assert.throws(() => assertCharKey(""));
  assert.throws(() => assertCharKey("ab"));
  assert.throws(() => assertCharKey("\ud800"));
  assert.equal(assertCharKey("\u{1D11E}"), "\u{1D11E}");

  assert.throws(() => assertChannelByte(-1));
  assert.throws(() => assertChannelByte(256));
  assert.equal(assertChannelByte(255), 255);

  // validate = true on write & decode
  assert.throws(() => validatedPayloadCodec.encode({ label: "forbidden", raw: new Uint8Array([1]), note: null }), /forbidden/);
  assert.throws(() => validatedPayloadCodec.decode(["forbidden", new Uint8Array([1]), null]), /forbidden/);
  assert.throws(() => validatedPayloadCodec.decode(["ok", new Uint8Array([]), null]), /empty/);
  assert.throws(() => validatedDocCodec.encode({ title: "forbidden", payload: new Uint8Array([1]), extra: null }), /forbidden/);
  assert.throws(() => encodeDocumentPayload(validatedDocDocument, { title: "forbidden", payload: new Uint8Array([1]), extra: null }), /forbidden/);

  // nonNullList rejects null in BOTH list(string) AND list(union) on encode AND decode
  const badTagsDoc = { ...canonicalParityDoc(), tags: ["ok", null as unknown as string] };
  assert.throws(() => parityDocumentCodec.encode(badTagsDoc), /present/);
  assert.throws(() => outcomeBatchCodec.decode([[[0, ["p"]], null]]), /present/);
  const fullArr = msgpackDecode(readVector("canonical-parity.msgpack")) as unknown[];
  const badTagsWire = [...fullArr];
  badTagsWire[16] = ["ok", null];
  assert.throws(() => parityDocumentCodec.decode(badTagsWire), /present/);
  const badOutcomesWire = [...fullArr];
  badOutcomesWire[17] = [null];
  assert.throws(() => parityDocumentCodec.decode(badOutcomesWire), /present/);
  const badOptTagsWire = [...fullArr];
  badOptTagsWire[18] = ["ok", null];
  assert.throws(() => parityDocumentCodec.decode(badOptTagsWire), /present/);

  // H1: Truncated 20-element ParityDocument array (omitting slots 20..22) decodes wire defaults cleanly,
  // while explicit nil in defaulted non-optional `tagLabel` (slot 21) is STILL refused!
  const truncatedWire = msgpackEncode(fullArr.slice(0, 20));
  const decodedTrunc = decodeDocumentPayload(parityDocumentDocument, documentPayloadFromBytes(truncatedWire));
  assert.equal(decodedTrunc.retries, 42);
  assert.equal(decodedTrunc.tagLabel, "anon");
  assert.equal(decodedTrunc.optNote, null);

  const nilTagWire = [...fullArr];
  nilTagWire[21] = null;
  assert.throws(
    () => decodeDocumentPayload(parityDocumentDocument, documentPayloadFromBytes(msgpackEncode(nilTagWire))),
    /present|expected a string/,
  );

  // M1: BytesBatch (List<Bytes>) roundtrips bin and rejects [1, 2] and nil items
  const bbatchWire = msgpackEncode(bytesBatchCodec.encode({ chunks: [new Uint8Array([1, 2]), new Uint8Array([])] }));
  const decodedBatch = bytesBatchCodec.decode(msgpackDecode(bbatchWire));
  assert.equal(decodedBatch.chunks.length, 2);
  assert.deepEqual(decodedBatch.chunks[0], new Uint8Array([1, 2]));
  assert.deepEqual(decodedBatch.chunks[1], new Uint8Array([]));
  assert.throws(() => bytesBatchCodec.decode([[[1, 2]]]), /expected bytes, found array/);
  assert.throws(() => bytesBatchCodec.decode([[null]]), /present/);

  // Trailing nullable default probe
  assert.deepEqual(defaultProbeCodec.decode(["t"]), { tag: "t", hint: null });
});

test("negative wire probes: unknown arm, nil bytes, [1, 2] arrays, depth 257", () => {
  // Unknown arm key
  assert.throws(() => outcomeCodec.decode([99, ["x"]]), /unknown arm key 99/);
  assert.throws(() => argValueCodec.decode([99, ["x"]]), /unknown arm key 99/);
  assert.throws(() => floatValCodec.decode([99, [1.0]]), /unknown arm key 99/);
  assert.throws(() => parityNodeCodec.decode([99, ["x"]]), /unknown arm key 99/);

  // Nil non-optional bytes
  assert.throws(() => validatedPayloadCodec.decode(["ok", null, null]), /present/);
  const nilValidatedDoc = new Uint8Array([0x93, 0xa2, 0x6f, 0x6b, 0xc0, 0xc0]);
  assert.throws(() => decodeDocumentPayload(validatedDocDocument, documentPayloadFromBytes(nilValidatedDoc)), /present/);

  // MessagePack array [1, 2] in BOTH bytes and bytes?
  const arrReq = new Uint8Array([0x93, 0xa2, 0x6f, 0x6b, 0x92, 0x01, 0x02, 0xc0]);
  assert.throws(() => decodeDocumentPayload(validatedDocDocument, documentPayloadFromBytes(arrReq)), /expected bytes, found array/);
  const arrOpt = new Uint8Array([0x93, 0xa2, 0x6f, 0x6b, 0xc4, 0x01, 0x05, 0x92, 0x01, 0x02]);
  assert.throws(() => decodeDocumentPayload(validatedDocDocument, documentPayloadFromBytes(arrOpt)), /expected bytes, found array/);

  // cultgen bytesCodec strictly rejects MessagePack str (while legacy codecs.bytes keeps UTF-8 str compatibility)
  assert.throws(() => bytesCodec.decode("hello"), /expected bytes, found string/);
  assert.throws(() => bytesCodec.encode("hello" as unknown as Uint8Array), /expected bytes, found string/);
  assert.throws(() => validatedPayloadCodec.decode(["ok", "abc", null]), /expected bytes, found string/);
  const strBytesDoc = documentPayloadFromBytes(msgpackEncode(["ok", "abc", null]));
  assert.throws(() => decodeDocumentPayload(validatedDocDocument, strBytesDoc), /expected bytes, found string/);
  assert.deepEqual(codecs.bytes.decode("abc"), new TextEncoder().encode("abc"));

  // Depth 257 payload refused
  const depth257 = new Uint8Array(258);
  depth257.fill(0x91, 0, 257);
  depth257[257] = 0xc0;
  assert.throws(
    () => decodeDocumentPayload(parityDocumentDocument, documentPayloadFromBytes(depth257)),
    CultCachePayloadDepthError,
  );
});

test("G1 no-TDZ union->record/union roundtrips, G3 schema constants, and G9 PrintableAsciiLen", () => {
  // G1: PaintStop (references Rgba, AxisTag, and later-declared FloatVal) and RgbaVal (Val<Rgba>)
  // imported and initialized without TDZ ReferenceError, and roundtrip cleanly.
  const rgba = { r: 10, g: 20, b: 30, a: 255 };
  assert.deepEqual(rgbaCodec.decode(rgbaCodec.encode(rgba)), rgba);

  const rgbaVal: RgbaVal = { kind: "Const", value: rgba };
  assert.deepEqual(rgbaValCodec.decode(rgbaValCodec.encode(rgbaVal)), rgbaVal);

  const stop: PaintStop = {
    kind: "Color",
    rgba,
    axis: { tag: "wght" },
    weight: { kind: "Const", value: 400 },
  };
  assert.deepEqual(paintStopCodec.decode(paintStopCodec.encode(stop)), stop);
  const stopDoc = defineDocumentType({
    type: "test.paint_stop_wrapper",
    schemaName: "test.paint_stop_wrapper",
    schemaVersion: "test.paint_stop_wrapper.v1",
    schema: { parse: (x: unknown) => x as { readonly stop: PaintStop } },
    codec: codecs.slots<{ readonly stop: PaintStop }>({ 0: ["stop", present(paintStopCodec)] }, "Test.PaintStopWrapper"),
  });
  const stopPayload = encodeDocumentPayload(stopDoc, { stop });
  assert.deepEqual(decodeDocumentPayload(stopDoc, stopPayload), { stop });
  assert.deepEqual(cursorIconCodec.decode(cursorIconCodec.encode({ kind: "Pointer" })), { kind: "Pointer" });

  // G3: schemaName / schemaVersion / documentType alignment with Rust & C#
  assert.equal(PARITY_DOCUMENT_DOCUMENT_TYPE, "parity.document");
  assert.equal(PARITY_DOCUMENT_SCHEMA_NAME, "parity.document");
  assert.equal(PARITY_DOCUMENT_SCHEMA_VERSION, "parity.document.v1");
  assert.equal(parityDocumentDocument.type, "parity.document");
  assert.equal(parityDocumentDocument.schemaName, "parity.document");
  assert.equal(parityDocumentDocument.schemaVersion, "parity.document.v1");
  assert.equal(VALIDATED_DOC_DOCUMENT_TYPE, "parity.validated_doc");
  assert.equal(VALIDATED_DOC_SCHEMA_NAME, "parity.validated_doc");
  assert.equal(VALIDATED_DOC_SCHEMA_VERSION, "parity.validated_doc.v1");
  assert.equal(CommandResult.DOCUMENT_TYPE, "parity.command_result");
  assert.equal(CommandResult.SCHEMA_NAME, "parity.command_result");
  assert.equal(CommandResult.SCHEMA_VERSION, "parity.command_result.v1");
  assert.equal(commandResultDocument.type, "parity.command_result");
  assert.equal(commandResultDocument.schemaName, "parity.command_result");
  assert.equal(ValidatedResult.DOCUMENT_TYPE, "parity.validated_result");
  assert.equal(ValidatedResult.SCHEMA_NAME, "parity.validated_result");
  assert.equal(ValidatedResult.SCHEMA_VERSION, "parity.validated_result.v1");
  assert.equal(validatedResultDocument.type, "parity.validated_result");
  assert.equal(validatedResultDocument.schemaName, "parity.validated_result");

  // G9: PrintableAsciiLen enforces 0x20..=0x7e and length bounds
  assert.equal(assertPrintableTag("wght"), "wght");
  assert.equal(assertPrintableTag(" ~"), " ~");
  assert.throws(() => assertPrintableTag(""));
  assert.throws(() => assertPrintableTag("0123456789abcdefX"));
  assert.throws(() => assertPrintableTag("\x1fbad"));
  assert.throws(() => assertPrintableTag("\x7fbad"));
  assert.throws(() => assertPrintableTag("é"));
  assert.deepEqual(axisTagCodec.decode(axisTagCodec.encode({ tag: "wght" })), { tag: "wght" });
  assert.throws(() => axisTagCodec.decode(["\x1fbad"]));
  assert.throws(() => axisTagCodec.decode(["\x7fbad"]));
});
