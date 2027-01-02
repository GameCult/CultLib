import { createSocket } from "node:dgram";
import { mkdtemp } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import assert from "node:assert/strict";
import { decodeWireValue, encodeWireValue } from "@gamecult/cultnet-ts/wire";
import { z } from "zod";
import { SchemaConflictError, SingleFileMessagePackBackingStore, defineDocumentType, documentPayloadBytes, documentPayloadFromBytes } from "@gamecult/cultcache-ts";
import {
  CultNetDocumentRegistry,
  CultNetPeer,
  CultNetRudpSession,
  cultNetBuiltinSchemaRegistry,
  cultNetTextError,
  decodeRudpPacket,
  defineCultNetDocumentBinding,
  encodeRudpPacket,
  type CultNetDocumentPutRawMessage,
  type CultNetRudpPacket,
  type CultNetMessage,
  type CultNetSnapshotResponseRawMessage,
} from "@gamecult/cultnet-ts";
import {
  CultMesh,
  CultMeshGrantAllWrites,
  CultMeshHmacAuthorityLeaseVerifier,
  CultMeshRudpUnservableDocumentError,
  CultMeshRudpWriteUnconfirmedError,
} from "../src/index";

// A record's payload as the bytes a peer would put on the wire.
const payloadOf = (value: unknown) => documentPayloadFromBytes(encodeWireValue(value));

const noteDocument = defineDocumentType({
  type: "cultmesh.note",
  schemaId: "cultmesh.note.v0",
  schema: z.object({
    noteId: z.string(),
    body: z.string(),
  }),
  name: "noteId",
});

type Note = z.infer<typeof noteDocument.schema>;
type CultMeshDocumentSchemaDescriptorLike = { type?: string; schemaId?: string; schemaName?: string; schemaVersion?: string };

// Another type claiming noteDocument's schema. It is never registered beside noteDocument: one type owns a schema.
const otherTypeForNoteSchema = defineDocumentType({
  type: "cultmesh.note.ui",
  schemaId: "cultmesh.note.v0",
  schema: z.object({
    noteId: z.string(),
    body: z.string(),
  }),
  name: "noteId",
});

const noteReceiptDocument = defineDocumentType({
  type: "cultmesh.note_receipt",
  schemaId: "cultmesh.note_receipt.v0",
  schema: z.object({ commandId: z.string(), state: z.literal("applied"), body: z.string() }),
  name: "commandId",
});

const foreignNoteDocument = defineDocumentType({
  type: "runtime.generated.cultmesh.note",
  schemaId: "runtime.generated.cultmesh.note.ui.42",
  schema: z.object({
    noteId: z.string(),
    body: z.string(),
  }),
  name: "noteId",
});

const incompatibleNoteDocument = defineDocumentType({
  type: "runtime.generated.incompatible-note",
  schemaId: "runtime.generated.incompatible-note.v1",
  schema: z.object({
    nope: z.string(),
  }),
});

async function waitFor(predicate: () => boolean, description: string): Promise<void> {
  const startedAt = Date.now();
  while (!predicate()) {
    if (Date.now() - startedAt > 1_000) {
      throw new Error(`Timed out waiting for ${description}.`);
    }
    await new Promise((resolve) => setTimeout(resolve, 5));
  }
}

test("CultMesh TS opens a durable local node and registers document bindings", async () => {
  const filePath = join(await mkdtemp(join(tmpdir(), "cultmesh-ts-")), "node.ccmp");
  const first = await CultMesh.startNode(filePath, {
    documents: [noteDocument],
  });

  await first.put(noteDocument, "note:intro", {
    noteId: "note:intro",
    body: "hello from local CultMesh TS",
  });
  await first.flush();

  const reopened = await CultMesh.startNode(filePath, {
    documents: [noteDocument],
  });

  assert.equal(
    reopened.getRequired(noteDocument, "note:intro").body,
    "hello from local CultMesh TS",
  );
  assert.ok(reopened.documents.get("cultmesh.note"));
  assert.ok(reopened.documents.getBySchemaId("cultmesh.note.v0"));
});

test("CultMesh TS flush from a node that never pulled leaves the records the store holds", async () => {
  const filePath = join(await mkdtemp(join(tmpdir(), "cultmesh-ts-flush-")), "node.ccmp");
  const first = await CultMesh.startNode(filePath, { documents: [noteDocument] });
  await first.put(noteDocument, "note:held", { noteId: "note:held", body: "already in the store" });
  await first.flush();

  const unpulled = await CultMesh.startNode(filePath, { documents: [noteDocument], pullOnStart: false });
  await unpulled.flush();

  const reopened = await CultMesh.startNode(filePath, { documents: [noteDocument] });
  assert.equal(reopened.getRequired(noteDocument, "note:held").body, "already in the store");
});

test("CultMesh TS flush of a node that loaded a legacy-key global leaves the store reopenable", async () => {
  const settings = defineDocumentType({ type: "cultmesh.settings", schema: z.object({ theme: z.string() }), global: true });
  const filePath = join(await mkdtemp(join(tmpdir(), "cultmesh-ts-legacy-flush-")), "node.ccmp");
  const seed = await CultMesh.startNode(join(await mkdtemp(join(tmpdir(), "cultmesh-ts-seed-")), "seed.ccmp"), { documents: [settings] });
  await seed.cache.putGlobal(settings, { theme: "iron" });
  const legacy = { ...seed.cache.getRequiredEnvelope(settings, "__global__"), key: "legacy" };
  await new SingleFileMessagePackBackingStore(filePath).push(legacy);

  const node = await CultMesh.startNode(filePath, { documents: [settings] });
  await node.flush();

  const reopened = await CultMesh.startNode(filePath, { documents: [settings] });
  assert.deepEqual(reopened.cache.getRequiredGlobal(settings), { theme: "iron" });
});

test("CultMesh TS flush(false) syncs bumped storedAt stamps back into the cache", async () => {
  const filePath = join(await mkdtemp(join(tmpdir(), "cultmesh-ts-flush-sync-")), "node.ccmp");
  const node = await CultMesh.startNode(filePath, { documents: [noteDocument] });
  await node.put(noteDocument, "note:sync", { noteId: "note:sync", body: "same" });
  const before = node.cache.getRequiredEnvelope(noteDocument, "note:sync").storedAt;

  await node.flush(false);
  const inCacheAfterFlush = node.cache.getRequiredEnvelope(noteDocument, "note:sync").storedAt;
  const onDiskAfterFlush = (await new SingleFileMessagePackBackingStore(filePath).read("note:sync"))!.envelope.storedAt;

  assert.ok(Date.parse(inCacheAfterFlush) > Date.parse(before));
  assert.equal(inCacheAfterFlush, onDiskAfterFlush);
});

test("CultMesh TS document handles hide local cache plumbing behind typed reactive reads", async () => {
  const filePath = join(await mkdtemp(join(tmpdir(), "cultmesh-ts-doc-")), "node.ccmp");
  const node = await CultMesh.startNode(filePath, {
    documents: [noteDocument],
  });
  await node.put(noteDocument, "note:1", {
    noteId: "note:1",
    body: "initial",
  });

  const document = node.document(noteDocument, "note:1", { pollMs: 5 });
  const verse = CultMesh.verse("local", "browser-client", {
    routeHint: CultMesh.routeHint("shared-memory", "local cache"),
  });
  const bound = verse.bindDocument(document);
  const observed: string[] = [];
  const unsubscribe = bound.watch(note => observed.push(note.body));

  assert.equal(document.documentId, "cultmesh.note:note:1");
  assert.equal(document.canReplace, true);
  assert.equal(document.canSubmitPrediction, false);
  assert.equal((await bound.latest()).body, "initial");

  await bound.replace({
    noteId: "note:1",
    body: "updated",
  });
  await waitFor(() => observed.includes("updated"), "document handle update");
  unsubscribe();

  const catalog = CultMesh.documents(document);
  assert.equal(catalog.canReplace(noteDocument), true);
  await catalog.authoritativeWriter(noteDocument, {
    context: "browser-client",
  }).write({
    noteId: "note:1",
    body: "catalog-updated",
  });
  assert.equal(
    (await catalog.latest(noteDocument, "browser-client")).body,
    "catalog-updated",
  );
  // A typed lookup is answered by its own type's handle; a handle of another type for the same schema is not it.
  assert.equal(catalog.tryDocument(otherTypeForNoteSchema), undefined);
  assert.equal(catalog.canReplace(otherTypeForNoteSchema), false);
  assert.throws(() => catalog.document(otherTypeForNoteSchema), /no document for/);
  const incremented = await bound.authoritativeWriter().update(value => ({
    ...value,
    body: `${value.body}:updated-through-bound-set`,
  }));
  assert.equal(incremented.body, "catalog-updated:updated-through-bound-set");
  assert.equal((await document.latest()).body, "catalog-updated:updated-through-bound-set");
});

test("CultMesh TS catalogs infer a lookup's value type from its document definition", async () => {
  const documents = CultMesh.documents(CultMesh.document("note:typed", noteDocument, async () => ({ noteId: "note:typed", body: "typed" })));
  const collections = CultMesh.collections(CultMesh.collection("notes:typed", noteDocument, async () => [{ noteId: "note:typed", body: "typed" }]));
  const inferred: Note = await documents.latest(noteDocument);
  const inferredRows: readonly Note[] = await collections.latest(noteDocument);
  assert.equal(inferred.body, "typed");
  assert.equal(inferredRows[0]?.body, "typed");
  // @ts-expect-error a definition names its value type: body is a string
  const wrong: number = (await documents.latest(noteDocument)).body;
  // @ts-expect-error a collection lookup infers its rows the same way
  const wrongRows: readonly number[] = await collections.latest(noteDocument);
  // @ts-expect-error a bare schema descriptor yields unknown
  void (await documents.latest({ schemaId: "cultmesh.note.v0" })).body;
  const explicit: { body: string } = await documents.latest<{ body: string }>({ schemaId: "cultmesh.note.v0" });
  assert.equal(explicit.body, "typed");
  void wrong;
  void wrongRows;

  // Writes are checked against the definition's value type. Never called: the handle is read-only.
  const typeOnly = () => {
    // @ts-expect-error replace checks the value against the definition
    void documents.replace(noteDocument, { noteId: "note:typed", body: 1 });
    // @ts-expect-error so does a prediction, with a context
    void documents.submitPrediction(noteDocument, "local", { noteId: "note:typed" });
    documents.watch(noteDocument, value => {
      // @ts-expect-error a watched value is the definition's value
      const n: number = value.body;
      void n;
    });
    // @ts-expect-error a writer writes the definition's value
    void documents.authoritativeWriter(noteDocument).write({ noteId: 1, body: "x" });
  };
  void typeOnly;
});

test("CultMesh TS catalogs hold one type per schema and refuse a second, typed", () => {
  const sameNameVersion = { type: "cultmesh.note.named", schemaId: "sha256:note-named", schemaName: "cultmesh.note", schemaVersion: "cultmesh.note.v0" };
  const sameTypeOtherSchema = { type: "cultmesh.note", schemaId: "cultmesh.note.v9" };
  const note = { noteId: "note:held", body: "held" };
  const kinds = [
    {
      catalog: (...schemas: CultMeshDocumentSchemaDescriptorLike[]) =>
        CultMesh.documents(...schemas.map((schema, index) => CultMesh.document(`doc:${index}`, schema, async () => note))),
      handle: (schema: CultMeshDocumentSchemaDescriptorLike, id: string) => CultMesh.document(id, schema, async () => note),
      find: (catalog: any, schema: CultMeshDocumentSchemaDescriptorLike) => catalog.document(schema).documentId,
    },
    {
      catalog: (...schemas: CultMeshDocumentSchemaDescriptorLike[]) =>
        CultMesh.collections(...schemas.map((schema, index) => CultMesh.collection(`doc:${index}`, schema, async () => [note]))),
      handle: (schema: CultMeshDocumentSchemaDescriptorLike, id: string) => CultMesh.collection(id, schema, async () => [note]),
      find: (catalog: any, schema: CultMeshDocumentSchemaDescriptorLike) => catalog.collection(schema).collectionId,
    },
  ];
  for (const kind of kinds) {
    for (const claimant of [otherTypeForNoteSchema, sameNameVersion, sameTypeOtherSchema]) {
      for (const [first, second] of [[noteDocument, claimant], [claimant, noteDocument]] as const) {
        const catalog = kind.catalog(first);
        assert.throws(() => catalog.add(kind.handle(second, "doc:second") as any), (error: unknown) => {
          assert.ok(error instanceof SchemaConflictError, String(error));
          assert.equal(error.schemaId, second.schemaId);
          assert.deepEqual(error.schemaNames, ["cultmesh.note", "cultmesh.note"]);
          assert.ok(error.message.includes(`type "${second.type}"`) && error.message.includes(`type "${first.type}"`), error.message);
          assert.equal(error.recordKey, "");
          return true;
        });
        assert.throws(() => kind.catalog(first, second), SchemaConflictError);
        // The refused handle left nothing behind: the first type still answers.
        assert.equal(kind.find(catalog, first), "doc:0");
        assert.equal(kind.find(catalog, { schemaId: first.schemaId }), "doc:0");
      }
    }
    // Handles of one type for one schema may repeat, the same handle may be added again, and an untyped handle claims no type.
    const held = kind.handle(noteDocument, "doc:held");
    const catalog = kind.catalog(noteDocument);
    catalog.add(held as any).add(held as any);
    catalog.add(kind.handle({ schemaId: "cultmesh.note.v0" }, "doc:untyped") as any);
    assert.equal(kind.find(catalog, noteDocument), "doc:held");
  }
});

test("CultMesh TS catalog writes take (value, options) or (context, value)", async () => {
  const writes: string[] = [];
  let current = { noteId: "note:writes", body: "initial" };
  const record = (kind: string) => async (context: { runtimeId: string }, value: Note) => {
    writes.push(`${kind}:${context.runtimeId}:${value.body}`);
    current = value;
  };
  const catalog = CultMesh.documents(CultMesh.document("note:writes", noteDocument, async () => current, {
    replaceDocument: record("replace"),
    submitPrediction: record("predict"),
  }));
  const note = (body: string) => ({ noteId: "note:writes", body });

  await catalog.replace(noteDocument, note("r1"));
  await catalog.replace(noteDocument, note("r2"), {});
  await catalog.replace(noteDocument, note("r3"), { context: "pilot-a" });
  await catalog.replace(noteDocument, "pilot-b", note("r4"));
  await catalog.replace(noteDocument, CultMesh.queryContext("pilot-c"), note("r5"));
  await catalog.submitPrediction(noteDocument, note("p1"));
  await catalog.submitPrediction(noteDocument, note("p2"), { context: "pilot-a" });
  await catalog.submitPrediction(noteDocument, "pilot-b", note("p3"));

  assert.deepEqual(writes, [
    "replace:local:r1",
    "replace:local:r2",
    "replace:pilot-a:r3",
    "replace:pilot-b:r4",
    "replace:pilot-c:r5",
    "predict:local:p1",
    "predict:pilot-a:p2",
    "predict:pilot-b:p3",
  ]);
});

test("CultMesh TS document handles submit predictions through configured authority hooks", async () => {
  let current = {
    noteId: "note:prediction",
    body: "initial",
  };
  const predictions: string[] = [];
  const contexts: string[] = [];
  const document = CultMesh.document(
    "cultmesh.note:prediction",
    noteDocument,
    async () => current,
    {
      routeHint: CultMesh.routeHint("network", "CultNet prediction"),
      submitPrediction: async (context, value) => {
        contexts.push(`${context.runtimeId}:${context.routeHint.kind}`);
        predictions.push(value.body);
        current = value;
      },
    },
  );
  const verse = CultMesh.verse("starbridge", "pilot-a");
  const bound = document.bind(verse);
  const catalog = CultMesh.documents(document);

  assert.equal(document.canReplace, false);
  assert.equal(document.canSubmitPrediction, true);
  assert.equal(bound.canSubmitPrediction, true);
  assert.equal(catalog.canSubmitPrediction(noteDocument), true);
  assert.equal(catalog.canSubmitPrediction(otherTypeForNoteSchema), false);

  await catalog.predictionWriter(noteDocument, {
    context: "pilot-a",
  }).write({
    noteId: "note:prediction",
    body: "predicted",
  });

  assert.deepEqual(contexts, ["pilot-a:network"]);
  assert.deepEqual(predictions, ["predicted"]);
  assert.equal((await bound.latest()).body, "predicted");

  await bound.predictionWriter().write({
    noteId: "note:prediction",
    body: "bound-predicted",
  });

  assert.deepEqual(predictions, ["predicted", "bound-predicted"]);
  assert.equal((await document.latest("pilot-a")).body, "bound-predicted");
  const updated = await document.predictionWriter("pilot-a").update(value => ({
    ...value,
    body: "updated-as-prediction",
  }));
  assert.equal(updated.body, "updated-as-prediction");
  assert.deepEqual(predictions, ["predicted", "bound-predicted", "updated-as-prediction"]);

  assert.throws(
    () => document.replace({
      noteId: "note:prediction",
      body: "not-authoritative",
    }),
    /does not support replacement/,
  );
});

test("CultMesh TS documents with both capabilities require an immutable writer choice", async () => {
  let current = { noteId: "note:dual", body: "initial" };
  const writes: string[] = [];
  const document = CultMesh.document(
    "cultmesh.note:dual",
    noteDocument,
    async () => current,
    {
      replaceDocument: async (_context, value) => {
        writes.push(`authoritative:${value.body}`);
        current = value;
      },
      submitPrediction: async (_context, value) => {
        writes.push(`prediction:${value.body}`);
        current = value;
      },
    },
  );

  assert.equal((document as unknown as { set?: unknown }).set, undefined);
  await document.authoritativeWriter().write({ noteId: "note:dual", body: "canonical" });
  const predictionWriter = document.predictionWriter();
  await predictionWriter.write({ noteId: "note:dual", body: "predicted" });

  assert.equal(predictionWriter.kind, "prediction");
  assert.deepEqual(writes, ["authoritative:canonical", "prediction:predicted"]);
});

// A store document reads the record under its own schema id, or under an id its definition lists as compatible. A record
// under any other id is another type's, and is never read in its place because its payload happens to parse.
test("CultMesh TS store document handles read only records under an id their definition declares", async () => {
  const envelope = (schemaId: string, value: unknown) => ({
    key: "note:store",
    type: schemaId,
    schemaId,
    storedAt: "2026-06-27T00:00:00Z",
    payload: payloadOf(value),
  });
  const storeOf = (...records: ReturnType<typeof envelope>[]) => ({
    async pullAll() { return records; },
    async push() {},
    async delete() {},
  });
  const foreign = envelope("runtime.generated.cultmesh.note.ui.42", { noteId: "note:store", body: "foreign id, local shape" });

  await assert.rejects(
    CultMesh.documentFromStore(storeOf(foreign), noteDocument).latest(),
    /did not contain schema cultmesh\.note\.v0/,
  );

  const own = envelope("cultmesh.note.v0", { noteId: "note:store", body: "own id" });
  assert.equal((await CultMesh.documentFromStore(storeOf(foreign, own), noteDocument).latest()).body, "own id");

  const renamed = defineDocumentType({
    type: "cultmesh.note-renamed",
    schemaId: "cultmesh.note-renamed.v1",
    compatibleSchemaIds: ["cultmesh.note.v0"],
    schema: noteDocument.schema,
  });
  assert.equal((await CultMesh.documentFromStore(storeOf(foreign, own), renamed).latest()).body, "own id");
  await assert.rejects(CultMesh.documentFromStore(storeOf(foreign), renamed).latest(), /did not contain schema/);
  // A record under the definition's own id wins over one under an id it lists, wherever each sits in the store.
  const renamedOwn = envelope("cultmesh.note-renamed.v1", { noteId: "note:store", body: "renamed own id" });
  assert.equal((await CultMesh.documentFromStore(storeOf(own, renamedOwn), renamed).latest()).body, "renamed own id");
});

test("CultMesh TS reactive documents submit predictions from explicit updates", async () => {
  let current = {
    noteId: "note:reactive",
    body: "initial",
  };
  const predictions: string[] = [];
  const document = CultMesh.document(
    "cultmesh.note:reactive",
    noteDocument,
    async () => current,
    {
      routeHint: CultMesh.routeHint("network", "CultNet prediction"),
      submitPrediction: async (_context, value) => {
        predictions.push(value.body);
        current = value;
      },
    },
  );

  const reactive = document.predictionWriter().reactive({
    watch: false,
  });
  await reactive.ready;
  reactive.update(value => {
    value.body = "explicit-update-prediction";
  });
  reactive.update(value => {
    value.body = "explicit-update-prediction-final";
  });
  await waitFor(
    () => predictions.includes("explicit-update-prediction-final"),
    "reactive explicit update prediction",
  );

  assert.equal(current.body, "explicit-update-prediction-final");
  assert.deepEqual(predictions, ["explicit-update-prediction-final"]);
  reactive.dispose();
  assert.throws(() => reactive.update(value => {
    value.body = "after-dispose";
  }), /disposed/);
  assert.deepEqual(predictions, ["explicit-update-prediction-final"]);
});

test("CultMesh TS reactive updates publish nested edits while snapshot mutation stays local", async () => {
  let current = {
    shipId: "ship:nested",
    loadout: {
      weapon: {
        key: "weapon:laser",
        tuning: { damage: 10 },
      },
    },
  };
  const predictions: typeof current[] = [];
  const document = CultMesh.document(
    "cultmesh.ship:nested",
    { schemaId: "cultmesh.ship.nested.v0" },
    async () => current,
    {
      submitPrediction: async (_context, value) => {
        current = structuredClone(value);
        predictions.push(structuredClone(value));
      },
    },
  );
  const reactive = document.predictionWriter().reactive({ watch: false });
  await reactive.ready;

  reactive.update(draft => {
    draft.loadout.weapon.tuning.damage = 12;
  });
  await reactive.flush();

  assert.equal(current.loadout.weapon.tuning.damage, 12);
  assert.equal(predictions.length, 1);

  const borrowed = reactive.snapshot;
  borrowed.loadout.weapon.tuning.damage = 99;
  await new Promise(resolve => setTimeout(resolve, 20));

  assert.equal(reactive.snapshot.loadout.weapon.tuning.damage, 12);
  assert.equal(current.loadout.weapon.tuning.damage, 12);
  assert.equal(predictions.length, 1);
  reactive.dispose();
});

test("CultMesh TS node opens its registered document with one call", async () => {
  const filePath = join(await mkdtemp(join(tmpdir(), "cultmesh-ts-node-reactive-")), "node.ccmp");
  const node = await CultMesh.startNode(filePath, {
    documents: [noteDocument],
  });
  await node.put(noteDocument, "note:node-reactive", {
    noteId: "note:node-reactive",
    body: "initial",
  });

  const handle = node.document(noteDocument, "note:node-reactive", {
    pollMs: 5,
  });
  assert.equal(handle.documentId, "cultmesh.note:note:node-reactive");
  assert.equal((await handle.latest()).body, "initial");
  await handle.authoritativeWriter().write({
    noteId: "note:node-reactive",
    body: "edited-through-handle",
  });
  assert.equal(
    node.getRequired(noteDocument, "note:node-reactive").body,
    "edited-through-handle",
  );
  assert.deepEqual(
    (await node.collection(noteDocument).latest()).map(note => note.body),
    ["edited-through-handle"],
  );

  const reactive = handle.authoritativeWriter(
    CultMesh.queryContext("browser-client"),
  ).reactive({
    watch: false,
  });
  await reactive.ready;
  reactive.update(value => {
    value.body = "edited-through-node-helper";
  });
  await waitFor(
    () => node.getRequired(noteDocument, "note:node-reactive").body === "edited-through-node-helper",
    "node-level reactive write",
  );

  assert.equal(reactive.snapshot.noteId, "note:node-reactive");
  assert.equal(
    (await node.document(noteDocument, "note:node-reactive").observe({
      watch: false,
    }).ready).body,
    "edited-through-node-helper",
  );
  reactive.dispose();
});

test("CultMesh TS node refuses a type it did not register, even one claiming a registered schema", async () => {
  const filePath = join(await mkdtemp(join(tmpdir(), "cultmesh-ts-node-other-type-")), "node.ccmp");
  const node = await CultMesh.startNode(filePath, {
    documents: [noteDocument],
  });
  await node.put(noteDocument, "note:owned", { noteId: "note:owned", body: "owned" });
  const notRegistered = /"cultmesh\.note\.ui" is not registered/;

  assert.throws(() => node.get(otherTypeForNoteSchema, "note:owned"), notRegistered);
  await assert.rejects(
    node.put(otherTypeForNoteSchema, "note:owned", { noteId: "note:owned", body: "other" }),
    notRegistered,
  );
  await assert.rejects(node.delete(otherTypeForNoteSchema, "note:owned"), notRegistered);
  await assert.rejects(node.document(otherTypeForNoteSchema, "note:owned").latest(), notRegistered);
  await assert.rejects(node.collection(otherTypeForNoteSchema).latest(), notRegistered);
  assert.equal(node.getRequired(noteDocument, "note:owned").body, "owned");

  // The node cannot come to hold the other type beside its owner either.
  await assert.rejects(
    CultMesh.startNode(join(await mkdtemp(join(tmpdir(), "cultmesh-ts-node-two-types-")), "node.ccmp"), {
      documents: [noteDocument, otherTypeForNoteSchema],
    }),
    (error: unknown) => error instanceof SchemaConflictError && error.schemaId === "cultmesh.note.v0",
  );
});

test("CultMesh TS reactive documents store reconciliation deltas after misprediction", async () => {
  let current = {
    noteId: "note:reconcile",
    body: "initial",
    revision: 1,
  };
  let watcher: ((value: typeof current) => void) | undefined;
  const predictions: typeof current[] = [];
  const document = CultMesh.document(
    "cultmesh.note:reconcile",
    { schemaId: "cultmesh.note.reconcile.v0" },
    async () => current,
    {
      routeHint: CultMesh.routeHint("network", "CultNet prediction"),
      submitPrediction: async (_context, value) => {
        predictions.push(value);
        current = value;
      },
      watchDocument: (_context, callback) => {
        watcher = callback;
        return () => {
          watcher = undefined;
        };
      },
    },
  );

  const reactive = document.predictionWriter().reactive();
  await reactive.ready;
  reactive.update(value => {
    value.body = "predicted";
    value.revision = 7;
  });
  await waitFor(() => predictions.length === 1, "reactive reconciliation prediction");

  watcher?.({
    noteId: "note:reconcile",
    body: "authoritative",
    revision: 5,
  });

  assert.equal(reactive.snapshot.body, "authoritative");
  assert.equal(reactive.snapshot.revision, 5);
  assert.equal(reactive.reconciliation?.version, 1);
  assert.deepEqual(reactive.reconciliation?.canonical, {
    noteId: "note:reconcile",
    body: "authoritative",
    revision: 5,
  });
  assert.deepEqual(reactive.reconciliation?.predicted, {
    noteId: "note:reconcile",
    body: "predicted",
    revision: 7,
  });
  assert.deepEqual(reactive.reconciliation?.delta, {
    body: "predicted",
    revision: 2,
  });

  reactive.clearReconciliation();
  assert.equal(reactive.reconciliation, undefined);
  reactive.dispose();
});

test("CultMesh TS reactive documents coalesce same-frame explicit updates", async () => {
  let current = {
    noteId: "note:reactive-frame",
    body: "initial",
  };
  const predictions: string[] = [];
  const previousRequestAnimationFrame = globalThis.requestAnimationFrame;
  const frameCallbacks: FrameRequestCallback[] = [];
  globalThis.requestAnimationFrame = callback => {
    frameCallbacks.push(callback);
    return frameCallbacks.length;
  };
  const document = CultMesh.document(
    "cultmesh.note:reactive-frame",
    noteDocument,
    async () => current,
    {
      submitPrediction: async (_context, value) => {
        predictions.push(value.body);
        current = value;
      },
    },
  );

  const reactive = document.predictionWriter().reactive({
    watch: false,
  });
  try {
    await reactive.ready;
    reactive.update(value => { value.body = "frame-1"; });
    reactive.update(value => { value.body = "frame-2"; });
    reactive.update(value => { value.body = "frame-3"; });

    assert.equal(frameCallbacks.length, 1);
    frameCallbacks[0](performance.now());
    await waitFor(() => predictions.length === 1, "same-frame prediction");

    assert.deepEqual(predictions, ["frame-3"]);
    assert.equal(current.body, "frame-3");
  } finally {
    reactive.dispose();
    if (previousRequestAnimationFrame) {
      globalThis.requestAnimationFrame = previousRequestAnimationFrame;
    } else {
      delete (globalThis as unknown as {
        requestAnimationFrame?: (callback: FrameRequestCallback) => number;
      }).requestAnimationFrame;
    }
  }
});

test("CultMesh TS headless reactive documents coalesce on one microtask", async () => {
  const previousRequestAnimationFrame = globalThis.requestAnimationFrame;
  delete (globalThis as unknown as {
    requestAnimationFrame?: (callback: FrameRequestCallback) => number;
  }).requestAnimationFrame;
  let current = { noteId: "note:reactive-headless", body: "initial" };
  const predictions: string[] = [];
  const document = CultMesh.document(
    "cultmesh.note:reactive-headless",
    noteDocument,
    async () => current,
    {
      submitPrediction: async (_context, value) => {
        predictions.push(value.body);
        current = value;
      },
    },
  );
  const reactive = document.predictionWriter().reactive({ watch: false });
  try {
    await reactive.ready;
    reactive.update(value => { value.body = "microtask-1"; });
    reactive.update(value => { value.body = "microtask-2"; });
    reactive.update(value => { value.body = "microtask-3"; });
    assert.equal(predictions.length, 0, "the current turn remains coalesced");

    await waitFor(() => predictions.length === 1, "headless microtask prediction");
    assert.deepEqual(predictions, ["microtask-3"]);
  } finally {
    reactive.dispose();
    if (previousRequestAnimationFrame) {
      globalThis.requestAnimationFrame = previousRequestAnimationFrame;
    }
  }
});

test("CultMesh TS reactive scheduling scales with changed documents only", async () => {
  const previousRequestAnimationFrame = globalThis.requestAnimationFrame;
  const previousCancelAnimationFrame = globalThis.cancelAnimationFrame;
  const frameCallbacks = new Map<number, FrameRequestCallback>();
  let nextFrame = 1;
  globalThis.requestAnimationFrame = callback => {
    const frame = nextFrame++;
    frameCallbacks.set(frame, callback);
    return frame;
  };
  globalThis.cancelAnimationFrame = frame => {
    frameCallbacks.delete(frame);
  };

  try {
    for (const documentCount of [1, 100, 1000]) {
      const reactiveDocuments = [];
      for (let index = 0; index < documentCount; index++) {
        let current = {
          noteId: `note:scale:${index}`,
          body: "initial",
        };
        const document = CultMesh.document(
          `cultmesh.note:scale:${index}`,
          noteDocument,
          async () => current,
          {
            submitPrediction: async (_context, value) => {
              current = value;
            },
          },
        );
        reactiveDocuments.push(document.predictionWriter().reactive({ watch: false }));
      }

      await Promise.all(reactiveDocuments.map(document => document.ready));
      assert.equal(frameCallbacks.size, 0, `${documentCount} idle documents scheduled no work`);

      const changedDocumentCount = Math.max(1, Math.floor(documentCount / 100));
      for (let index = 0; index < changedDocumentCount; index++) {
        reactiveDocuments[index].update(value => {
          value.body = `changed-${index}`;
        });
      }

      assert.equal(
        frameCallbacks.size,
        changedDocumentCount,
        `${documentCount} documents scheduled only the ${changedDocumentCount} changed documents`,
      );
      assert.equal(
        reactiveDocuments.filter(document => document.dirty).length,
        changedDocumentCount,
      );

      for (const reactive of reactiveDocuments) reactive.dispose();
      assert.equal(frameCallbacks.size, 0, "dispose cancels every scheduled frame flush");
    }
  } finally {
    if (previousRequestAnimationFrame) {
      globalThis.requestAnimationFrame = previousRequestAnimationFrame;
    } else {
      delete (globalThis as unknown as {
        requestAnimationFrame?: (callback: FrameRequestCallback) => number;
      }).requestAnimationFrame;
    }
    if (previousCancelAnimationFrame) {
      globalThis.cancelAnimationFrame = previousCancelAnimationFrame;
    } else {
      delete (globalThis as unknown as {
        cancelAnimationFrame?: (handle: number) => void;
      }).cancelAnimationFrame;
    }
  }
});

test("CultMesh TS reactive documents queue edits made while a prediction is in flight", async () => {
  let current = {
    noteId: "note:reactive-in-flight",
    body: "initial",
  };
  let releaseFirstPrediction!: () => void;
  let resolveFirstPredictionStarted!: () => void;
  const firstPredictionStarted = new Promise<void>(resolve => {
    resolveFirstPredictionStarted = resolve;
  });
  const predictions: typeof current[] = [];
  const document = CultMesh.document(
    "cultmesh.note:reactive-in-flight",
    noteDocument,
    async () => current,
    {
      submitPrediction: async (_context, value) => {
        predictions.push(value);
        if (predictions.length === 1) {
          resolveFirstPredictionStarted();
          await new Promise<void>(release => {
            releaseFirstPrediction = release;
          });
        }
        current = value;
      },
    },
  );

  const reactive = document.predictionWriter().reactive({
    watch: false,
    debounceMs: 0,
  });
  await reactive.ready;
  reactive.update(value => { value.body = "first"; });
  await firstPredictionStarted;
  reactive.update(value => { value.body = "second"; });
  releaseFirstPrediction();
  await waitFor(() => predictions.length === 2, "in-flight queued prediction");

  assert.deepEqual(predictions.map(value => value.body), ["first", "second"]);
  assert.equal(current.body, "second");
  reactive.dispose();
});

test("CultMesh TS observed documents never publish borrowed snapshot mutation and keep watching", async () => {
  let current = {
    noteId: "note:reactive-readonly",
    body: "initial",
  };
  let watcher: ((value: typeof current) => void) | undefined;
  const writes: typeof current[] = [];
  const document = CultMesh.document(
    "cultmesh.note:reactive-readonly",
    noteDocument,
    async () => current,
    {
      watchDocument: (_context, callback) => {
        watcher = callback;
        return () => {
          watcher = undefined;
        };
      },
      submitPrediction: async (_context, value) => {
        writes.push(value);
      },
    },
  );

  const observed = document.observe<typeof current>();
  await observed.ready;
  observed.current.body = "borrowed-local-edit";
  await new Promise(resolve => setTimeout(resolve, 20));
  assert.deepEqual(writes, []);

  current = {
    noteId: "note:reactive-readonly",
    body: "canonical-after-error",
  };
  watcher?.(current);

  assert.equal(observed.current.body, "canonical-after-error");
  observed.dispose();
});

test("CultMesh TS document handles read schema publications from single-file stores", async () => {
  const filePath = join(await mkdtemp(join(tmpdir(), "cultmesh-ts-publication-")), "publication.ccmp");
  const node = await CultMesh.startNode(filePath, {
    documents: [noteDocument],
  });
  await node.put(noteDocument, "note:publication", {
    noteId: "note:publication",
    body: "published",
  });
  await node.flush();

  const document = CultMesh.documentFromPublication({
    kind: "single-file",
    path: filePath,
  }, noteDocument, "note:publication", {
    documentId: "daemon:cultmesh.note.latest",
    sourceId: "daemon:cultmesh.note.latest.v0",
    pollMs: 50,
  });
  const observed: string[] = [];
  const unsubscribe = document.watch(value => {
    observed.push(value.body);
  });

  try {
    assert.equal((await document.latest()).body, "published");
    assert.equal(document.schema.type, "cultmesh.note");

    const republisher = await CultMesh.startNode(filePath, {
      documents: [noteDocument],
    });
    await republisher.put(noteDocument, "note:publication", {
      noteId: "note:publication",
      body: "republished",
    });
    await waitFor(() => observed.includes("republished"), "single-file document watch update");
  } finally {
    unsubscribe();
  }

  assert.equal(document.documentId, "daemon:cultmesh.note.latest");
  assert.equal(document.routeHint.kind, "shared-memory");
  assert.deepEqual(document.sources.map(source => source.schemaId), [
    "cultmesh.note.v0",
  ]);
});

test("CultMesh TS projects live provider publications as typed document handles", async () => {
  let current: unknown = {
    noteId: "note:live-provider",
    body: "initial publication",
  };
  let watcher: ((value: unknown) => void) | undefined;
  const calls: string[] = [];

  const document = CultMesh.documentFromPublication(
    {
      kind: "live-publication",
      endpoint: "provider-session:aetheria",
      source: {
        latest: async (schemaId, recordKey) => {
          calls.push(`latest:${schemaId}:${recordKey}`);
          return current;
        },
        watch: (schemaId, recordKey, callback) => {
          calls.push(`watch:${schemaId}:${recordKey}`);
          watcher = callback;
          return () => {
            calls.push("unsubscribed");
            watcher = undefined;
          };
        },
      },
    },
    noteDocument,
    "note:live-provider",
    { documentId: "aetheria.note.live" },
  );

  assert.deepEqual(await document.latest(), current);
  assert.equal(document.routeHint.kind, "network");
  assert.equal(document.routeHint.description, "provider-session:aetheria");

  const observed: string[] = [];
  const unsubscribe = document.watch(value => observed.push(value.body));
  current = {
    noteId: "note:live-provider",
    body: "ordered live upsert",
  };
  watcher?.(current);
  unsubscribe();

  assert.deepEqual(observed, ["ordered live upsert"]);
  assert.deepEqual(calls, [
    "latest:cultmesh.note.v0:note:live-provider",
    "watch:cultmesh.note.v0:note:live-provider",
    "unsubscribed",
  ]);
  assert.equal(watcher, undefined);
});

test("CultMesh TS validates live provider publications through typed document schemas", async () => {
  const document = CultMesh.documentFromPublication(
    {
      kind: "live-publication",
      source: {
        latest: async () => ({ noteId: 42, body: "invalid" }),
        watch: () => () => undefined,
      },
    },
    noteDocument,
    "note:invalid-live-provider",
  );

  await assert.rejects(document.latest(), /noteId/);
});

test("CultMesh TS binds publication document catalogs from source resolvers", async () => {
  const root = await mkdtemp(join(tmpdir(), "cultmesh-ts-publication-catalog-"));
  const firstPath = join(root, "first.ccmp");
  const secondPath = join(root, "second.ccmp");
  const first = await CultMesh.startNode(firstPath, {
    documents: [noteDocument],
  });
  const second = await CultMesh.startNode(secondPath, {
    documents: [noteDocument],
  });
  await first.put(noteDocument, "note:first", {
    noteId: "note:first",
    body: "first source",
  });
  await second.put(noteDocument, "note:second", {
    noteId: "note:second",
    body: "second source",
  });
  await first.flush();
  await second.flush();

  const bindings = [
    CultMesh.publicationDocument(noteDocument, "note:first", {
      documentId: "daemon:first",
      sourceId: "daemon:first.latest",
    }),
    CultMesh.publicationDocument(noteDocument, "note:second", {
      documentId: "daemon:second",
      sourceId: "daemon:second.latest",
    }),
  ];
  const paths = new Map([
    ["note:first", firstPath],
    ["note:second", secondPath],
  ]);
  const catalog = CultMesh.documentsFromPublication(
    binding => ({
      kind: "single-file",
      path: paths.get(binding.recordKey) ?? firstPath,
    }),
    bindings,
    {
      routeHint: CultMesh.routeHint("shared-memory", "publication catalog"),
      pollMs: 50,
    },
  );

  assert.deepEqual(
    catalog.documents.map(document => document.documentId),
    ["daemon:first", "daemon:second"],
  );
  assert.equal(
    (await catalog.document(noteDocument).latest()).body,
    "second source",
  );
  assert.equal(catalog.document(noteDocument).routeHint.description, "publication catalog");
});

test("CultMesh TS syncs configured publications into a local node", async () => {
  const sourcePath = join(await mkdtemp(join(tmpdir(), "cultmesh-ts-publication-sync-source-")), "source.ccmp");
  const targetPath = join(await mkdtemp(join(tmpdir(), "cultmesh-ts-publication-sync-target-")), "target.ccmp");
  const source = await CultMesh.startNode(sourcePath, {
    documents: [noteDocument],
  });
  await source.put(noteDocument, "note:published", {
    noteId: "note:published",
    body: "publication source hydrates the local node",
  });
  await source.flush();
  const target = await CultMesh.startNode(targetPath, {
    documents: [noteDocument],
  });

  const synced = await target.syncDocumentFromPublication(
    {
      kind: "single-file",
      path: sourcePath,
    },
    noteDocument,
    "note:published",
  );
  const facadeSynced = await CultMesh.syncDocumentFromPublication(
    target,
    {
      kind: "single-file",
      path: sourcePath,
    },
    noteDocument,
    "note:published",
  );

  assert.deepEqual(synced, {
    noteId: "note:published",
    body: "publication source hydrates the local node",
  });
  assert.deepEqual(facadeSynced, synced);
  assert.equal(target.getRequired(noteDocument, "note:published").body, "publication source hydrates the local node");
  assert.equal((await target.document(noteDocument, "note:published").observe({ watch: false }).ready).body, "publication source hydrates the local node");
});

test("CultMesh TS syncs configured publication catalogs into a local node", async () => {
  const firstPath = join(await mkdtemp(join(tmpdir(), "cultmesh-ts-publication-sync-catalog-first-")), "first.ccmp");
  const secondPath = join(await mkdtemp(join(tmpdir(), "cultmesh-ts-publication-sync-catalog-second-")), "second.ccmp");
  const targetPath = join(await mkdtemp(join(tmpdir(), "cultmesh-ts-publication-sync-catalog-target-")), "target.ccmp");
  const first = await CultMesh.startNode(firstPath, {
    documents: [noteDocument],
  });
  const second = await CultMesh.startNode(secondPath, {
    documents: [noteDocument],
  });
  await first.put(noteDocument, "note:first-sync", {
    noteId: "note:first-sync",
    body: "first synced publication",
  });
  await second.put(noteDocument, "note:second-sync", {
    noteId: "note:second-sync",
    body: "second synced publication",
  });
  await first.flush();
  await second.flush();
  const target = await CultMesh.startNode(targetPath, {
    documents: [noteDocument],
  });
  const bindings = [
    CultMesh.publicationDocument(noteDocument, "note:first-sync", {
      documentId: "local:first",
    }),
    CultMesh.publicationDocument(noteDocument, "note:second-sync", {
      documentId: "local:second",
      source: {
        kind: "single-file",
        path: secondPath,
      },
    }),
  ];

  const catalog = await target.syncDocumentsFromPublication(
    {
      kind: "single-file",
      path: firstPath,
    },
    bindings,
    {
      routeHint: CultMesh.routeHint("shared-memory", "publication sync catalog"),
      pollMs: 5,
    },
  );
  const facadeCatalog = await CultMesh.syncDocumentsFromPublication(
    target,
    {
      kind: "single-file",
      path: firstPath,
    },
    bindings,
  );

  // Two documents of one type, each addressed by its own id whatever order the catalog lists them in.
  assert.deepEqual(
    catalog.documents.map(document => document.documentId).sort(),
    ["local:first", "local:second"],
  );
  const secondSynced = catalog.documentById<Note>("local:second");
  assert.equal((await catalog.documentById<Note>("local:first").latest()).body, "first synced publication");
  assert.equal((await secondSynced.latest()).body, "second synced publication");
  assert.equal(secondSynced.documentId, "local:second");
  assert.equal(secondSynced.routeHint.description, "publication sync catalog");
  assert.equal(target.getRequired(noteDocument, "note:second-sync").body, "second synced publication");
  assert.equal((await facadeCatalog.documentById<Note>("local:second").latest()).body, "second synced publication");
  assert.equal((await facadeCatalog.documentById<Note>("local:first").latest()).body, "first synced publication");
  assert.equal(catalog.tryDocumentById("note:second-sync"), undefined);
  assert.throws(() => catalog.documentById("local:third"), /no document with id 'local:third'/);
});

test("CultMesh TS document catalogs resolve semantic schema versions passed as schema ids", async () => {
  const current = {
    noteId: "note:semantic",
    body: "semantic version",
  };
  const document = CultMesh.document(
    "daemon:semantic-note",
    {
      schemaId: "sha256:runtime-generated-note",
      schemaName: "cultmesh.note",
      schemaVersion: "cultmesh.note.v1",
    },
    async () => current,
    {
      routeHint: CultMesh.routeHint("shared-memory", "semantic version catalog"),
    },
  );
  const catalog = CultMesh.documents(document);

  const bySchemaVersion = catalog.document({
    schemaId: "cultmesh.note.v1",
  });

  assert.equal(bySchemaVersion.documentId, "daemon:semantic-note");
  assert.equal(bySchemaVersion.routeHint.description, "semantic version catalog");
  assert.deepEqual(await bySchemaVersion.latest(), current);
});

test("CultMesh TS collection handles expose typed snapshots and reset watches", async () => {
  const filePath = join(await mkdtemp(join(tmpdir(), "cultmesh-ts-coll-")), "node.ccmp");
  const node = await CultMesh.startNode(filePath, {
    documents: [noteDocument],
  });
  await node.put(noteDocument, "note:a", {
    noteId: "note:a",
    body: "alpha",
  });

  const collection = node.collection(noteDocument, { pollMs: 5 });
  const bound = CultMesh.bindCollection(
    CultMesh.verse("local", "rts-client").withRoute("shared-memory", "local cache"),
    collection,
  );
  const changes: string[] = [];
  const unsubscribe = bound.watchChanges(change => changes.push(change.kind));

  assert.deepEqual((await bound.latest()).map(note => note.body), ["alpha"]);

  await node.put(noteDocument, "note:b", {
    noteId: "note:b",
    body: "bravo",
  });
  await waitFor(() => changes.length >= 2, "collection reset after update");
  unsubscribe();

  const catalog = CultMesh.collections(collection);
  assert.deepEqual(
    (await catalog.latest(noteDocument, "local")).map(note => note.body).sort(),
    ["alpha", "bravo"],
  );
  // A typed lookup is answered by its own type's handle; a handle of another type for the same schema is not it.
  assert.equal(catalog.tryCollection(otherTypeForNoteSchema), undefined);
  assert.throws(() => catalog.collection(otherTypeForNoteSchema), /no collection for/);
  assert.equal(
    catalog.collection({ schemaId: "cultmesh.note.v0" }).collectionId,
    collection.collectionId,
  );
  assert.equal(catalog.tryCollection({ schemaId: "cultmesh.missing.v1" }), undefined);
  assert.ok(changes.every(kind => kind === "reset"));
});

test("CultMesh TS collection catalogs resolve watches by schema version", async () => {
  const current = [{
    noteId: "note:catalog-watch",
    body: "initial",
  }];
  let watcher: ((change: { kind: "updated"; value: typeof current[number] }) => void) | undefined;
  const collection = CultMesh.collection(
    "daemon:catalog-watch",
    {
      schemaId: "sha256:runtime-generated-note",
      schemaName: "cultmesh.note",
      schemaVersion: "cultmesh.note.v1",
    },
    async () => current,
    {
      routeHint: CultMesh.routeHint("shared-memory", "collection catalog"),
      watchCollection: (_context, callback) => {
        watcher = callback as typeof watcher;
        return () => {
          watcher = undefined;
        };
      },
    },
  );
  const catalog = CultMesh.collections(collection);
  const observed: string[] = [];
  const bySchemaVersion = { schemaId: "cultmesh.note.v1" };
  const unsubscribe = catalog.watchChanges<z.infer<typeof noteDocument.schema>>(bySchemaVersion, change => {
    if (change.value) {
      observed.push(change.value.body);
    }
  });

  watcher?.({
    kind: "updated",
    value: {
      noteId: "note:catalog-watch",
      body: "through-catalog",
    },
  });
  unsubscribe();

  assert.deepEqual(observed, ["through-catalog"]);
  assert.equal(watcher, undefined);
  assert.equal(catalog.collection(bySchemaVersion).routeHint.description, "collection catalog");
});

test("CultMesh TS local authority leases do not trust peer cards by contact alone", () => {
  const peers = CultMesh.createPeerCatalog();
  const leases = CultMesh.createAuthorityLeaseCatalog({ allowUnsignedLocalLeases: true });
  const peerUpdates: string[] = [];
  const unsubscribePeer = peers.watch((peerCard) => {
    peerUpdates.push(peerCard.peerId);
  });
  const peer = {
    peerId: "voidbot-local",
    verseId: "local",
    endpoints: ["cultmesh://localhost"],
    roles: ["shard-primary"],
    authorityLeaseId: "lease:voidbot-local",
  };

  peers.upsert(peer);
  unsubscribePeer();
  peers.upsert({
    peerId: "unused-peer",
    verseId: "local",
    endpoints: ["cultmesh://unused"],
  });

  assert.deepEqual(peerUpdates, ["voidbot-local"]);
  assert.equal(peers.get("voidbot-local"), peer);
  assert.deepEqual(peers.find("local", "shard-primary"), [peer]);
  assert.equal(leases.isAuthorized(peer, "shard-primary"), false);
  assert.deepEqual(
    peers.findAuthorized("local", "shard-primary", leases),
    [],
  );

  const leaseUpdates: string[] = [];
  const unsubscribeLease = leases.watch((lease) => {
    leaseUpdates.push(lease.leaseId);
  });
  const lease = {
    leaseId: "lease:voidbot-local",
    verseId: "local",
    peerId: "voidbot-local",
    roles: ["shard-primary"],
    validFrom: new Date(Date.now() - 1000),
    expiresAt: new Date(Date.now() + 1000),
  };
  leases.upsert(lease);
  unsubscribeLease();
  leases.upsert({ ...lease, roles: ["shard-primary", "schema"] });

  assert.deepEqual(leaseUpdates, ["lease:voidbot-local"]);
  assert.equal(leases.get("lease:voidbot-local")?.peerId, "voidbot-local");
  assert.deepEqual(leases.leases.map((lease) => lease.leaseId), [
    "lease:voidbot-local",
  ]);
  assert.equal(leases.isAuthorized(peer, "shard-primary"), true);
  assert.deepEqual(
    peers.findAuthorized("local", "shard-primary", leases),
    [peer],
  );
  assert.equal(
    peers.firstAuthorized("local", "shard-primary", leases),
    peer,
  );
  assert.equal(peers.firstAuthorized("local", "schema", leases), undefined);
});

test("CultMesh TS authority lease catalog fails closed on unsigned, unverified, revoked, or epoch-regressed leases", () => {
  const verifier = new CultMeshHmacAuthorityLeaseVerifier({
    odin: "test-hmac-secret",
  });
  const now = Date.now();
  const peer = {
    peerId: "peer-1",
    verseId: "local",
    endpoints: ["cultmesh://localhost"],
    roles: ["shard-primary"],
    authorityLeaseId: "lease:peer-1",
  };
  const unsignedLease = {
    leaseId: "lease:peer-1",
    verseId: "local",
    peerId: "peer-1",
    roles: ["shard-primary"],
    issuerRuntimeId: "odin",
    authorityEpoch: 1,
    validFrom: new Date(now - 5_000),
    expiresAt: new Date(now + 60_000),
  };

  // Default catalog without allowUnsignedLocalLeases fails closed at upsert time.
  const defaultCatalog = CultMesh.createAuthorityLeaseCatalog();
  assert.throws(() => defaultCatalog.upsert(unsignedLease), /signatureVerifier/i);
  assert.equal(defaultCatalog.isAuthorized(peer, "shard-primary"), false);

  // Verifier-backed catalog rejects unsigned and forged signatures before mutating state.
  const verifiedCatalog = CultMesh.createAuthorityLeaseCatalog({
    signatureVerifier: (lease) => verifier.verify(lease),
  });
  assert.throws(() => verifiedCatalog.upsert(unsignedLease), /signature verification/i);
  assert.equal(verifiedCatalog.isAuthorized(peer, "shard-primary"), false);
  assert.throws(
    () => verifiedCatalog.upsert({ ...unsignedLease, signature: "hmac-sha256:forged" }),
    /signature verification/i,
  );
  assert.equal(verifiedCatalog.isAuthorized(peer, "shard-primary"), false);

  // Forged lease with authorityEpoch=MAX_SAFE_INTEGER and revoked=true must not poison epoch or revoke valid leases.
  assert.throws(
    () => verifiedCatalog.upsert({
      ...unsignedLease,
      authorityEpoch: Number.MAX_SAFE_INTEGER,
      revoked: true,
      signature: "hmac-sha256:forged-poison",
    }),
    /signature verification/i,
  );

  // Properly signed epoch 1 lease still authorizes cleanly (maxEpochByScope and revocation were not poisoned).
  const signedEpoch1 = verifier.issue(unsignedLease);
  verifiedCatalog.upsert(signedEpoch1);
  assert.equal(verifiedCatalog.isAuthorized(peer, "shard-primary"), true);

  // Authority epoch cannot regress once epoch 2 is admitted.
  const signedEpoch2 = verifier.issue({ ...unsignedLease, authorityEpoch: 2 });
  verifiedCatalog.upsert(signedEpoch2);
  assert.equal(verifiedCatalog.isAuthorized(peer, "shard-primary"), true);
  assert.throws(() => verifiedCatalog.upsert(signedEpoch1), /authorityEpoch/i);

  // Revoking the lease immediately fails closed.
  assert.equal(verifiedCatalog.revoke("lease:peer-1"), true);
  assert.equal(verifiedCatalog.isAuthorized(peer, "shard-primary"), false);

  // Cross-runtime canonical HMAC parity with Kotlin CultMeshHmacAuthorityLeaseVerifier.
  const crossVerifier = new CultMeshHmacAuthorityLeaseVerifier({ "kotlin-authority": "secret-hmac-key" });
  const crossSig = crossVerifier.sign({
    leaseId: "lease:peer-1",
    verseId: "public",
    peerId: "peer-1",
    roles: ["shard-primary"],
    shardIds: ["players"],
    issuerRuntimeId: "kotlin-authority",
    validFrom: new Date("2026-06-15T00:00:00.000Z"),
    expiresAt: new Date("2026-06-15T01:00:00.000Z"),
    authorityEpoch: 1,
  });
  assert.equal(crossSig, "hmac-sha256:m37rWQTAxnomceqv07SFWb-LuPZ6zGLgVxYot_OmOeU");
});

test("CultMesh TS local Verse catalog exposes sorted views and watch ergonomics", () => {
  const verses = CultMesh.createVerseCatalog<{ verseId: string; label: string }>();
  const updates: string[] = [];
  const unsubscribe = verses.watch((verse) => {
    updates.push(verse.verseId);
  });

  const publicVerse = { verseId: "public", label: "Public Verse" };
  const privateVerse = { verseId: "private", label: "Private Verse" };
  verses.upsert(publicVerse.verseId, publicVerse);
  verses.upsert(privateVerse.verseId, privateVerse);
  unsubscribe();
  verses.upsert("scratch", { verseId: "scratch", label: "Scratch" });

  assert.deepEqual(updates, ["public", "private"]);
  assert.equal(verses.get("public"), publicVerse);
  assert.deepEqual(
    verses.verses.map((verse) => verse.verseId),
    ["private", "public", "scratch"],
  );
});

test("CultMesh TS exposes shared geometry query primitives", () => {
  const viewport = CultMesh.rect(CultMesh.vec2(10, -5), CultMesh.vec2(-2, 7));
  assert.deepEqual(viewport, {
    min: { x: -2, y: -5 },
    max: { x: 10, y: 7 },
  });

  assert.deepEqual(CultMesh.viewportRequest(viewport, [3, 1]), {
    minX: -2,
    minY: -5,
    maxX: 10,
    maxY: 7,
    controlledEntityIndices: [3, 1],
  });

  assert.deepEqual(CultMesh.rectFromBounds(4, 3, 2, 1), {
    min: { x: 2, y: 1 },
    max: { x: 4, y: 3 },
  });
});

test("CultMesh TS exposes typed operation primitives", async () => {
  const operation = CultMesh.operation<
    { actor: string; direction: { x: number; y: number } },
    { receipt: ReturnType<typeof CultMesh.operationReceipt>; actor: string }
  >("game.test.move", async (request, context) => {
    assert.equal(context.runtimeId, "rts-client");
    assert.deepEqual(context.claims, [
      { role: "simulation-authority", shardId: "zone:0", leaseId: "lease:zone:0" },
    ]);
    assert.deepEqual(context.routeHint, {
      kind: "network",
      description: "remote Verse node",
    });
    assert.equal(context.idempotencyKey, "move-1");
    return {
      receipt: CultMesh.operationReceipt("game.test.move", true, {
        route: context.routeHint,
      }),
      actor: request.actor,
    };
  });

  const response = await operation.invoke(
    { actor: "pawn:1", direction: CultMesh.vec2(1, 0) },
    CultMesh.operationContext("rts-client", {
      claims: [
        CultMesh.authorityClaim("simulation-authority", {
          shardId: "zone:0",
          leaseId: "lease:zone:0",
        }),
      ],
      routeHint: CultMesh.routeHint("network", "remote Verse node"),
      idempotencyKey: "move-1",
    }),
  );

  assert.equal(operation.operationId, "game.test.move");
  assert.equal(response.actor, "pawn:1");
  assert.deepEqual(CultMesh.describeOperationHandle(operation), {
    operationId: "game.test.move",
  });
  assert.deepEqual(response.receipt, {
    operationId: "game.test.move",
    accepted: true,
    route: {
      kind: "network",
      description: "remote Verse node",
    },
    diagnostic: undefined,
  });
});

test("CultMesh TS flattens and parses cross-runtime route records", () => {
  const record = CultMesh.routeRecord(
    CultMesh.routeHint("shared-memory", "co-located slab"),
  );
  const restored = CultMesh.routeFromRecord(record);
  const fromCsharp = CultMesh.routeFromRecord(
    {
      kind: "InProcess",
      description: "",
    },
    CultMesh.routeHint("network", "fallback route"),
  );
  const fallback = CultMesh.routeFromRecord(
    {
      kind: "not-real",
      description: "",
    },
    CultMesh.routeHint("ipc", "fallback route"),
  );

  assert.deepEqual(record, {
    kind: "shared-memory",
    description: "co-located slab",
  });
  assert.deepEqual(restored, {
    kind: "shared-memory",
    description: "co-located slab",
  });
  assert.deepEqual(fromCsharp, {
    kind: "in-process",
    description: "fallback route",
  });
  assert.deepEqual(fallback, {
    kind: "ipc",
    description: "fallback route",
  });
});

test("CultMesh TS exposes typed query primitives", async () => {
  const watchedCounts: number[] = [];
  const visibleObjects = CultMesh.query<
    { viewport: ReturnType<typeof CultMesh.viewportRequest> },
    { queryId: string; count: number }
  >("game.test.visible_objects", async (parameters, context) => {
    assert.equal(context.runtimeId, "browser-client");
    assert.deepEqual(context.routeHint, {
      kind: "shared-memory",
      description: "co-located daemon slab",
    });
    assert.equal(parameters.viewport.minX, -10);
    return {
      queryId: "game.test.visible_objects",
      count: 2,
    };
  }, {
    watchQuery: (parameters, context, callback) => {
      assert.equal(context.runtimeId, "browser-client");
      assert.equal(parameters.viewport.maxX, 10);
      callback({ queryId: "game.test.visible_objects", count: 3 });
      return () => watchedCounts.push(-1);
    },
  });

  const result = await visibleObjects.execute(
    { viewport: CultMesh.viewportRequest(CultMesh.rectFromBounds(-10, -5, 10, 5)) },
    CultMesh.queryContext("browser-client", {
      routeHint: CultMesh.routeHint("shared-memory", "co-located daemon slab"),
    }),
  );

  assert.deepEqual(result, {
    queryId: "game.test.visible_objects",
    count: 2,
  });

  const diagnostic = CultMesh.describeQuerySurface(visibleObjects);
  assert.equal(diagnostic.queryId, "game.test.visible_objects");
  assert.equal(diagnostic.routeHint.kind, "automatic");
  assert.deepEqual(diagnostic.sources, []);
  assert.notEqual(diagnostic.sources, visibleObjects.sources);

  const unsubscribe = visibleObjects.watch(
    { viewport: CultMesh.viewportRequest(CultMesh.rectFromBounds(-10, -5, 10, 5)) },
    "browser-client",
    (value) => watchedCounts.push(value.count),
  );
  unsubscribe();

  assert.deepEqual(watchedCounts, [3, -1]);
});

test("CultMesh TS polling watcher turns snapshots into a query watch", async () => {
  let value = 0;
  const observed: number[] = [];
  const query = CultMesh.query<void, number>(
    "game.test.counter",
    async () => value,
    {
      watchQuery: CultMesh.pollingQueryWatcher(async () => value, {
        intervalMs: 5,
        equals: (left, right) => left === right,
      }),
    },
  );

  const unsubscribe = query.watch(undefined, "browser-client", next => observed.push(next));
  await delay(15);
  value = 1;
  await delay(20);
  value = 1;
  await delay(12);
  value = 2;
  await delay(20);
  unsubscribe();
  value = 3;
  await delay(12);

  assert.deepEqual(observed, [0, 1, 2]);
});

test("CultMesh TS polling watcher can suppress the initial baseline", async () => {
  let value = "baseline";
  const observed: string[] = [];
  const watch = CultMesh.pollingQueryWatcher<void, string>(async () => value, {
    intervalMs: 5,
    emitInitial: false,
  });

  const unsubscribe = watch(undefined, CultMesh.queryContext("browser-client"), next => observed.push(next));
  await delay(15);
  value = "changed";
  await delay(15);
  unsubscribe();

  assert.deepEqual(observed, ["changed"]);
});

test("CultMesh TS exposes live feed primitives for reactive client views", async () => {
  let frameId = 10;
  const observed: number[] = [];
  const feed = CultMesh.liveFeed<
    { viewport: ReturnType<typeof CultMesh.viewportRequest> },
    { frameId: number; route: string }
  >(
    "aetheria.rts.viewport.feed",
    async (_parameters, context) => ({
      frameId,
      route: context.routeHint.kind,
    }),
    {
      sources: [
        CultMesh.projectionSource("daemon:aetheria.frame.latest.v1"),
        CultMesh.projectionSource("daemon:aetheria.health.latest.v1"),
      ],
      routeHint: CultMesh.routeHint("shared-memory", "co-located RTS cache"),
      watchFeed: CultMesh.pollingQueryWatcher(async (_parameters, context) => ({
        frameId,
        route: context.routeHint.kind,
      }), {
        intervalMs: 5,
        equals: (left, right) => left.frameId === right.frameId && left.route === right.route,
      }),
    },
  );

  assert.equal(feed.feedId, "aetheria.rts.viewport.feed");
  assert.equal(feed.routeHint.kind, "shared-memory");
  assert.deepEqual(feed.sources.map(source => source.sourceId), [
    "daemon:aetheria.frame.latest.v1",
    "daemon:aetheria.health.latest.v1",
  ]);

  const diagnostic = CultMesh.describeLiveFeed(feed);
  assert.equal(diagnostic.feedId, "aetheria.rts.viewport.feed");
  assert.equal(diagnostic.routeHint.description, "co-located RTS cache");
  assert.deepEqual(diagnostic.sources.map(source => source.sourceId), [
    "daemon:aetheria.frame.latest.v1",
    "daemon:aetheria.health.latest.v1",
  ]);
  assert.notEqual(diagnostic.sources, feed.sources);

  const snapshot = await feed.snapshot(
    { viewport: CultMesh.viewportRequest(CultMesh.rectFromBounds(-1, -1, 1, 1)) },
    "browser-client",
  );

  assert.deepEqual(snapshot, {
    frameId: 10,
    route: "shared-memory",
  });

  const unsubscribe = feed.watch(
    { viewport: CultMesh.viewportRequest(CultMesh.rectFromBounds(-1, -1, 1, 1)) },
    "browser-client",
    value => observed.push(value.frameId),
  );
  await delay(15);
  frameId = 11;
  await delay(15);
  unsubscribe();

  assert.deepEqual(observed, [10, 11]);
});

test("CultMesh TS exposes projection recipes as shared query affordances", async () => {
  const watchedRoutes: string[] = [];
  const recipe = CultMesh.projectionRecipe<
    { viewport: ReturnType<typeof CultMesh.viewportRequest> },
    { projectionId: string; sourceCount: number; route: string }
  >(
    "aetheria.zone.objects.visible",
    [
      CultMesh.projectionSource("daemon:aetheria.frame.latest.v1", {
        schemaId: "gamecult.aetheria.daemon_frame.v1",
        description: "latest daemon frame",
      }),
      CultMesh.projectionSource("daemon:aetheria.authority.policy.v1", {
        schemaId: "gamecult.aetheria.authority_policy.v1",
      }),
    ],
    async (_parameters, context) => ({
      projectionId: "aetheria.zone.objects.visible",
      sourceCount: 2,
      route: context.routeHint.kind,
    }),
    {
      routeHint: CultMesh.routeHint("shared-memory", "co-located frame slab"),
      watchProjection: (_parameters, context, callback) => {
        callback({
          projectionId: "aetheria.zone.objects.visible",
          sourceCount: 2,
          route: context.routeHint.kind,
        });
        return () => watchedRoutes.push("unsubscribed");
      },
    },
  );

  assert.equal(recipe.projectionId, "aetheria.zone.objects.visible");
  assert.equal(recipe.routeHint.kind, "shared-memory");
  assert.deepEqual(recipe.sources.map((source) => source.sourceId), [
    "daemon:aetheria.frame.latest.v1",
    "daemon:aetheria.authority.policy.v1",
  ]);

  const recipeDiagnostic = CultMesh.describeProjectionRecipe(recipe);
  assert.equal(recipeDiagnostic.projectionId, "aetheria.zone.objects.visible");
  assert.equal(recipeDiagnostic.routeHint.description, "co-located frame slab");
  assert.deepEqual(recipeDiagnostic.sources.map((source) => source.schemaId), [
    "gamecult.aetheria.daemon_frame.v1",
    "gamecult.aetheria.authority_policy.v1",
  ]);
  assert.notEqual(recipeDiagnostic.sources, recipe.sources);

  const projected = await recipe.project(
    { viewport: CultMesh.viewportRequest(CultMesh.rectFromBounds(-10, -5, 10, 5)) },
    CultMesh.queryContextFor("browser-starfire")
      .route("wasm", "browser-local projection")
      .build(),
  );

  assert.deepEqual(projected, {
    projectionId: "aetheria.zone.objects.visible",
    sourceCount: 2,
    route: "wasm",
  });

  const query = recipe.asQuerySurface();
  assert.equal(query.routeHint.kind, "shared-memory");
  assert.deepEqual(query.sources.map((source) => source.schemaId), [
    "gamecult.aetheria.daemon_frame.v1",
    "gamecult.aetheria.authority_policy.v1",
  ]);

  const queried = await query.execute(
    { viewport: CultMesh.viewportRequest(CultMesh.rectFromBounds(-1, -1, 1, 1)) },
    "unity-raven",
  );

  assert.equal(query.queryId, recipe.projectionId);
  assert.equal(queried.route, "shared-memory");

  const queryDiagnostic = CultMesh.describeQuerySurface(query);
  assert.equal(queryDiagnostic.queryId, "aetheria.zone.objects.visible");
  assert.equal(queryDiagnostic.routeHint.kind, "shared-memory");
  assert.deepEqual(queryDiagnostic.sources.map((source) => source.sourceId), [
    "daemon:aetheria.frame.latest.v1",
    "daemon:aetheria.authority.policy.v1",
  ]);
  assert.notEqual(queryDiagnostic.sources, query.sources);

  const unsubscribe = query.watch(
    { viewport: CultMesh.viewportRequest(CultMesh.rectFromBounds(-1, -1, 1, 1)) },
    "unity-raven",
    (value) => watchedRoutes.push(value.route),
  );
  unsubscribe();

  assert.deepEqual(watchedRoutes, ["shared-memory", "unsubscribed"]);
});

test("CultMesh TS describes typed surface catalogs for tools and generated bindings", () => {
  const source = CultMesh.projectionSource("daemon:aetheria.frame.latest.v1", {
    schemaId: "gamecult.aetheria.daemon_frame.v1",
  });
  const routeHint = CultMesh.routeHint("shared-memory", "co-located frame slab");
  const query = CultMesh.query<void, string>(
    "aetheria.zone.objects.visible",
    async () => "objects",
    {
      sources: [source],
      routeHint,
    },
  );
  const feed = CultMesh.liveFeed<void, string>(
    "aetheria.rts.viewport.feed",
    async () => "frame",
    {
      sources: [source],
      routeHint,
    },
  );
  const operation = CultMesh.operation<void, string>(
    "aetheria.pilot.set_move_vector",
    async () => "accepted",
  );
  const pointer = CultMesh.statePointer(
    "aetheria.selection.current",
    async () => "entity:ship:1",
    undefined,
    {
      sources: [source],
      routeHint,
    },
  );
  const document = CultMesh.document(
    "daemon:aetheria.frame.latest.v1",
    { schemaId: "gamecult.aetheria.daemon_frame.v1" },
    async () => ({ frameId: 1 }),
    {
      sources: [source],
      routeHint,
    },
  );
  const collection = CultMesh.collection(
    "daemon:aetheria.contacts.v1",
    { schemaId: "gamecult.aetheria.contact.v1" },
    async () => [],
    {
      sources: [source],
      routeHint,
    },
  );
  const nativeView = CultMesh.nativeSliceView(
    "aetheria.zone.render",
    "gamecult.aetheria.render_body.v1",
    128,
    [CultMesh.nativeSliceColumn("position", "CultVec2", 8)],
    { route: routeHint },
  );

  const querySurface = CultMesh.describeSurface(query);
  const feedSurface = CultMesh.describeSurface(feed);
  const operationSurface = CultMesh.describeSurface(operation);
  const pointerSurface = CultMesh.describeSurface(pointer);
  const documentSurface = CultMesh.describeSurface(document);
  const collectionSurface = CultMesh.describeSurface(collection);
  const nativeViewSurface = CultMesh.describeSurface(nativeView);
  const catalog = CultMesh.describeSurfaceCatalog("gamecult.aetheria.rts.surfaces.v1", [
    querySurface,
    feedSurface,
    operationSurface,
    documentSurface,
    collectionSurface,
    pointerSurface,
    nativeViewSurface,
  ]);

  assert.equal(querySurface.kind, "query");
  assert.equal(feedSurface.kind, "live-feed");
  assert.equal(documentSurface.kind, "document");
  assert.equal(collectionSurface.kind, "collection");
  assert.equal(pointerSurface.kind, "state-pointer");
  assert.equal(pointerSurface.routeHint.kind, "shared-memory");
  assert.deepEqual(pointerSurface.sources.map(next => next.schemaId), [
    "gamecult.aetheria.daemon_frame.v1",
  ]);
  assert.equal(nativeViewSurface.kind, "native-slice-view");
  assert.equal(catalog.catalogId, "gamecult.aetheria.rts.surfaces.v1");
  assert.deepEqual(catalog.surfaces.map(surface => surface.surfaceId), [
    "aetheria.zone.objects.visible",
    "aetheria.rts.viewport.feed",
    "aetheria.pilot.set_move_vector",
    "daemon:aetheria.frame.latest.v1",
    "daemon:aetheria.contacts.v1",
    "aetheria.selection.current",
    "aetheria.zone.render",
  ]);
  assert.equal(catalog.surfaces[0].routeHint.kind, "shared-memory");
  assert.deepEqual(catalog.surfaces[0].sources.map(next => next.schemaId), [
    "gamecult.aetheria.daemon_frame.v1",
  ]);
  assert.notEqual(catalog.surfaces[0], querySurface);
  assert.notEqual(catalog.surfaces[0].sources, querySurface.sources);
  assert.equal(catalog.surfaces[6].routeHint.kind, "shared-memory");

  assert.equal(
    CultMesh.findSurface(catalog, "aetheria.selection.current")?.kind,
    "state-pointer",
  );
  assert.equal(
    CultMesh.findSurface(catalog, "daemon:aetheria.frame.latest.v1")?.kind,
    "document",
  );
  assert.equal(CultMesh.findSurface(catalog, "missing"), undefined);

  const operations = CultMesh.surfacesByKind(catalog, "operation");
  assert.deepEqual(operations.map(surface => surface.surfaceId), [
    "aetheria.pilot.set_move_vector",
  ]);
  assert.notEqual(operations, catalog.surfaces);
  assert.notEqual(operations[0], operationSurface);

  const index = CultMesh.surfaceCatalogIndex(catalog);
  assert.equal(index.catalogId, "gamecult.aetheria.rts.surfaces.v1");
  assert.deepEqual(index.queries.map(surface => surface.surfaceId), [
    "aetheria.zone.objects.visible",
  ]);
  assert.deepEqual(index.liveFeeds.map(surface => surface.surfaceId), [
    "aetheria.rts.viewport.feed",
  ]);
  assert.deepEqual(index.operations.map(surface => surface.surfaceId), [
    "aetheria.pilot.set_move_vector",
  ]);
  assert.deepEqual(index.documents.map(surface => surface.surfaceId), [
    "daemon:aetheria.frame.latest.v1",
  ]);
  assert.deepEqual(index.collections.map(surface => surface.surfaceId), [
    "daemon:aetheria.contacts.v1",
  ]);
  assert.deepEqual(index.statePointers.map(surface => surface.surfaceId), [
    "aetheria.selection.current",
  ]);
  assert.deepEqual(index.nativeSliceViews.map(surface => surface.surfaceId), [
    "aetheria.zone.render",
  ]);
  assert.deepEqual(index.projectionRecipes, []);
  assert.notEqual(index.operations, operations);
  assert.notEqual(index.operations[0], operations[0]);
});

test("CultMesh TS exposes fluent context builders for typed handles", async () => {
  const operationContext = CultMesh.operationContextFor("unity-client")
    .claim("pilot-authority", { shardId: "zone:raven" })
    .route("shared-memory", "co-located Verse")
    .idempotency("move:raven:1")
    .build();

  assert.deepEqual(operationContext, {
    runtimeId: "unity-client",
    claims: [{ role: "pilot-authority", shardId: "zone:raven", leaseId: undefined }],
    routeHint: { kind: "shared-memory", description: "co-located Verse" },
    idempotencyKey: "move:raven:1",
  });

  const queryContext = CultMesh.queryContextFor("browser-client")
    .route("wasm", "browser-local projection")
    .build();

  assert.deepEqual(queryContext, {
    runtimeId: "browser-client",
    routeHint: { kind: "wasm", description: "browser-local projection" },
  });
});

test("CultMesh TS Verse context lets generated domain sugar use shared typed contexts", async () => {
  const verse = await CultMesh.connectVerse("starbridge", "browser-starfire", {
    routeHint: CultMesh.routeHint("network", "remote Verse peer"),
    claims: [
      CultMesh.authorityClaim("commander-control", {
        shardId: "zone:frontier",
        leaseId: "lease:starfire",
      }),
    ],
  });
  const queryVerse = verse.withRoute("shared-memory", "local projection slab");
  const commandVerse = verse.withRoute("network", "remote command route");

  const aetheria = queryVerse.use((queryContext) => {
    const moveOperation = commandVerse.bindOperation(CultMesh.operation<
      { entityId: number; direction: { x: number; y: number } },
      ReturnType<typeof CultMesh.operationReceipt>
    >("aetheria.entity.pilot.move", async (request, operationContext) => {
      assert.equal(operationContext.runtimeId, "browser-starfire");
      assert.equal(operationContext.claims[0]?.role, "commander-control");
      assert.equal(operationContext.idempotencyKey, "move:starfire:1");
      return CultMesh.operationReceipt("aetheria.entity.pilot.move", request.entityId === 7, {
        route: operationContext.routeHint,
      });
    }));
    const objectsVisible = CultMesh.bindQuery(queryContext, CultMesh.query<
      { viewport: ReturnType<typeof CultMesh.viewportRequest> },
      { runtimeId: string; zoneId: string; route: string; minX: number }
    >("aetheria.zone.objects.visible", async (parameters, context) => ({
      runtimeId: context.runtimeId,
      zoneId: "zone:frontier",
      route: context.routeHint.kind,
      minX: parameters.viewport.minX,
    })));

    return {
    entity: (entityId: number) => ({
      pilot: {
        move: (direction: { x: number; y: number }, idempotencyKey: string) =>
          moveOperation.invoke({ entityId, direction }, { idempotencyKey }),
      },
    }),
    zone: (zoneId: string) => ({
      objects: {
        visibleWithin: async (viewport: ReturnType<typeof CultMesh.viewportRequest>) => ({
          ...await objectsVisible.execute({ viewport }),
          zoneId,
        }),
      },
    }),
  };
  });

  const receipt = await aetheria
    .entity(7)
    .pilot
    .move(CultMesh.vec2(1, 0), "move:starfire:1");
  const viewport = await aetheria
    .zone("zone:frontier")
    .objects
    .visibleWithin(CultMesh.viewportRequest(CultMesh.rectFromBounds(-16, -8, 16, 8)));

  assert.equal(verse.verseId, "starbridge");
  assert.equal(verse.runtimeId, "browser-starfire");
  assert.deepEqual(verse.operationContext({ idempotencyKey: "move:starfire:2" }), {
    runtimeId: "browser-starfire",
    claims: [{ role: "commander-control", shardId: "zone:frontier", leaseId: "lease:starfire" }],
    routeHint: { kind: "network", description: "remote Verse peer" },
    idempotencyKey: "move:starfire:2",
  });
  assert.deepEqual(queryVerse.queryContext(), {
    runtimeId: "browser-starfire",
    routeHint: { kind: "shared-memory", description: "local projection slab" },
  });
  assert.equal(commandVerse.bindOperation(CultMesh.operation("noop", async (_request, context) =>
    CultMesh.operationReceipt("noop", true, { route: context.routeHint }))).operationId, "noop");
  assert.deepEqual(receipt, {
    operationId: "aetheria.entity.pilot.move",
    accepted: true,
    route: {
      kind: "network",
      description: "remote command route",
    },
    diagnostic: undefined,
  });
  assert.deepEqual(viewport, {
    runtimeId: "browser-starfire",
    zoneId: "zone:frontier",
    route: "shared-memory",
    minX: -16,
  });
});

test("CultMesh TS exposes typed state pointers for UI and tools", async () => {
  const updates: string[] = [];
  let value = "initial";
  const pointer = CultMesh.statePointer(
    "aetheria.selection.current",
    async () => value,
    (callback: (value: string) => void) => {
      callback(value);
      return () => updates.push("unsubscribed");
    },
    {
      sources: [
        CultMesh.projectionSource("daemon:aetheria.selection.current.v1", {
          schemaId: "gamecult.aetheria.selection.v1",
        }),
      ],
      routeHint: CultMesh.routeHint("shared-memory", "co-located selection cache"),
    },
  );

  assert.equal(pointer.pointerId, "aetheria.selection.current");
  assert.equal(await pointer.resolve(), "initial");
  assert.deepEqual(CultMesh.describeStatePointer(pointer), {
    pointerId: "aetheria.selection.current",
    routeHint: {
      kind: "shared-memory",
      description: "co-located selection cache",
    },
    sources: [
      {
        sourceId: "daemon:aetheria.selection.current.v1",
        schemaId: "gamecult.aetheria.selection.v1",
        description: undefined,
      },
    ],
  });

  value = "selected:ship:1";
  const unsubscribe = pointer.watch((next) => updates.push(next));
  unsubscribe();

  assert.deepEqual(updates, ["selected:ship:1", "unsubscribed"]);

  const contextualUpdates: string[] = [];
  const contextualPointer = CultMesh.statePointer(
    "aetheria.daemon.frame.latest",
    async (context) => `${context.runtimeId}:${context.routeHint.kind}`,
    (context, callback) => {
      callback(`${context.runtimeId}:frame:12:${context.routeHint.kind}`);
      return () => contextualUpdates.push("contextual-unsubscribed");
    },
    {
      sources: [
        CultMesh.projectionSource("daemon:aetheria.frame.latest.v1", {
          schemaId: "gamecult.aetheria.daemon_frame.v1",
        }),
      ],
      routeHint: CultMesh.routeHint("shared-memory", "co-located daemon frame"),
    },
  );
  const verse = CultMesh.verse("aetheria.local", "bifrost-tool")
    .withRoute("ipc", "tool bridge");
  const bound = CultMesh.bindStatePointer(verse, contextualPointer);

  assert.equal(await bound.resolve(), "bifrost-tool:ipc");
  const contextualUnsubscribe = bound.watch((next) => contextualUpdates.push(next));
  contextualUnsubscribe();

  assert.equal(bound.pointerId, "aetheria.daemon.frame.latest");
  assert.deepEqual(bound.sources.map(source => source.schemaId), [
    "gamecult.aetheria.daemon_frame.v1",
  ]);
  assert.deepEqual(contextualUpdates, [
    "bifrost-tool:frame:12:ipc",
    "contextual-unsubscribed",
  ]);
});

test("CultMesh TS mutable state pointers read watch and replace through a Verse", async () => {
  let stored = "frame:0";
  let watcher: ((value: string) => void) | undefined;
  const contexts: string[] = [];
  const pointer = CultMesh.mutableStatePointer(
    "aetheria.daemon.frame.latest",
    async (context) => {
      contexts.push(`read:${context.runtimeId}:${context.routeHint.kind}`);
      return stored;
    },
    (context, callback) => {
      contexts.push(`watch:${context.runtimeId}:${context.routeHint.kind}`);
      watcher = (value) => callback(`${context.runtimeId}:${value}:${context.routeHint.kind}`);
      return () => {
        watcher = undefined;
      };
    },
    async (context, value) => {
      contexts.push(`replace:${context.runtimeId}:${context.routeHint.kind}`);
      stored = value;
      watcher?.(value);
    },
    {
      routeHint: CultMesh.routeHint("shared-memory", "co-located daemon frame"),
      sources: [
        CultMesh.projectionSource("daemon:aetheria.frame.latest.v1", {
          schemaId: "gamecult.aetheria.daemon_frame.v1",
        }),
      ],
    },
  );

  const verse = CultMesh.verse("aetheria.local", "unity-raven", {
    routeHint: CultMesh.routeHint("ipc", "tool bridge"),
  });
  const bound = verse.bindMutableStatePointer(pointer);

  let observed = "";
  const unsubscribe = bound.watch((value) => {
    observed = value;
  });
  assert.equal(await bound.read(), "frame:0");
  await bound.replace("frame:1");
  unsubscribe();

  assert.equal(stored, "frame:1");
  assert.equal(observed, "unity-raven:frame:1:ipc");
  assert.deepEqual(contexts, [
    "watch:unity-raven:ipc",
    "read:unity-raven:ipc",
    "replace:unity-raven:ipc",
  ]);
  assert.deepEqual(CultMesh.describeStatePointer(pointer), {
    pointerId: "aetheria.daemon.frame.latest",
    routeHint: {
      kind: "shared-memory",
      description: "co-located daemon frame",
    },
    sources: [
      {
        sourceId: "daemon:aetheria.frame.latest.v1",
        schemaId: "gamecult.aetheria.daemon_frame.v1",
        description: undefined,
      },
    ],
  });
  assert.deepEqual(CultMesh.stateBinding("frame", pointer), {
    targetProp: "frame",
    pointerId: "aetheria.daemon.frame.latest",
    sourceId: "daemon:aetheria.frame.latest.v1",
    schemaId: "gamecult.aetheria.daemon_frame.v1",
    routeHint: {
      kind: "shared-memory",
      description: "co-located daemon frame",
    },
  });
});

test("CultMesh TS describes UI state bindings from typed state pointers", async () => {
  const pointer = CultMesh.statePointer(
    "aetheria.selection.current",
    async () => "entity:station:0",
    undefined,
    {
      sources: [
        CultMesh.projectionSource("daemon:aetheria.selection.current.v1", {
          schemaId: "gamecult.aetheria.selection.v1",
        }),
      ],
      routeHint: CultMesh.routeHint("shared-memory", "co-located selection cache"),
    },
  );

  const binding = CultMesh.stateBinding("value", pointer);
  const explicitBinding = CultMesh.stateBinding(
    "label",
    "aetheria.selection.label",
    {
      sourceId: "daemon:aetheria.selection.label.v1",
      schemaId: "gamecult.aetheria.selection_label.v1",
      routeHint: CultMesh.routeHint("ipc", "tool bridge"),
    },
  );

  assert.deepEqual(binding, {
    targetProp: "value",
    pointerId: "aetheria.selection.current",
    sourceId: "daemon:aetheria.selection.current.v1",
    schemaId: "gamecult.aetheria.selection.v1",
    routeHint: {
      kind: "shared-memory",
      description: "co-located selection cache",
    },
  });
  assert.deepEqual(explicitBinding, {
    targetProp: "label",
    pointerId: "aetheria.selection.label",
    sourceId: "daemon:aetheria.selection.label.v1",
    schemaId: "gamecult.aetheria.selection_label.v1",
    routeHint: {
      kind: "ipc",
      description: "tool bridge",
    },
  });
});

test("CultMesh TS flattens and rehydrates UI state binding records", () => {
  const binding = CultMesh.stateBinding(
    "status",
    "aetheria.current.status",
    {
      sourceId: "daemon:aetheria.frame.latest.v1",
      schemaId: "gamecult.aetheria.daemon_frame.v1",
      routeHint: CultMesh.routeHint("shared-memory", "co-located frame slab"),
    },
  );

  assert.deepEqual(CultMesh.stateBindingRecord(binding), {
    targetProp: "status",
    pointerId: "aetheria.current.status",
    sourceId: "daemon:aetheria.frame.latest.v1",
    schemaId: "gamecult.aetheria.daemon_frame.v1",
    routeKind: "shared-memory",
    routeDescription: "co-located frame slab",
    bindingName: "",
    documentId: "",
    fieldPath: "",
    valueKind: "",
    accessMode: "",
    authority: "",
    writeCommand: "",
  });

  assert.deepEqual(CultMesh.stateBindingFromRecord({
    targetProp: "value",
    pointerId: "aetheria.selection.current",
    sourceId: "daemon:aetheria.selection.current.v1",
    schemaId: "gamecult.aetheria.selection.v1",
    routeKind: "InProcess",
    routeDescription: "embedded tool host",
  }), {
    targetProp: "value",
    pointerId: "aetheria.selection.current",
    sourceId: "daemon:aetheria.selection.current.v1",
    schemaId: "gamecult.aetheria.selection.v1",
    routeHint: {
      kind: "in-process",
      description: "embedded tool host",
    },
  });
});

test("CultMesh TS preserves editable binding identity and authority through transport records", () => {
  const binding = CultMesh.stateBinding("value", "ghostlight.session-zero.composer", {
    sourceId: "session-zero:draft-7",
    schemaId: "session_zero.v1",
    routeHint: CultMesh.routeHint("network", "Ghostlight provider"),
    bindingName: "composer.message",
    documentId: "session-zero:draft-7",
    fieldPath: "channels.private.messages.pending",
    valueKind: "string",
    accessMode: "local-draft",
    authority: "SessionZeroKernel",
    writeCommand: "edit.value",
  });
  const record = CultMesh.stateBindingRecord(binding);
  assert.equal(record.bindingName, "composer.message");
  assert.equal(record.fieldPath, "channels.private.messages.pending");
  assert.equal(record.accessMode, "local-draft");
  assert.deepEqual(CultMesh.stateBindingFromRecord(record), binding);
});

test("CultMesh TS describes UI command bindings from typed operations", async () => {
  const operation = CultMesh.operation<
    { actor: string },
    ReturnType<typeof CultMesh.operationReceipt>
  >("aetheria.entity.pilot.move", async (_request, context) =>
    CultMesh.operationReceipt("aetheria.entity.pilot.move", true, {
      route: context.routeHint,
    }));

  const binding = CultMesh.operationBinding(operation, {
    label: "Move",
    schemaId: "gamecult.aetheria.pilot_move.v1",
    routeHint: CultMesh.routeHint("network", "remote Verse peer"),
  });
  const explicitBinding = CultMesh.operationBinding("aetheria.surface.refresh", {
    label: "Refresh",
  });

  assert.deepEqual(binding, {
    operationId: "aetheria.entity.pilot.move",
    label: "Move",
    schemaId: "gamecult.aetheria.pilot_move.v1",
    routeHint: {
      kind: "network",
      description: "remote Verse peer",
    },
  });
  assert.deepEqual(explicitBinding, {
    operationId: "aetheria.surface.refresh",
    label: "Refresh",
    schemaId: "",
    routeHint: {
      kind: "automatic",
    },
  });
});

test("CultMesh TS flattens and rehydrates UI operation binding records", () => {
  const binding = CultMesh.operationBinding("aetheria.entity.pilot.move", {
    label: "Move",
    schemaId: "gamecult.aetheria.pilot_move.v1",
    routeHint: CultMesh.routeHint("network", "remote Verse peer"),
  });

  assert.deepEqual(CultMesh.operationBindingRecord(binding), {
    operationId: "aetheria.entity.pilot.move",
    label: "Move",
    schemaId: "gamecult.aetheria.pilot_move.v1",
    routeKind: "network",
    routeDescription: "remote Verse peer",
  });

  assert.deepEqual(CultMesh.operationBindingFromRecord({
    operationId: "aetheria.surface.refresh",
    label: "Refresh",
    schemaId: "gamecult.aetheria.refresh.v1",
    routeKind: "SharedMemory",
    routeDescription: "co-located command boundary",
  }), {
    operationId: "aetheria.surface.refresh",
    label: "Refresh",
    schemaId: "gamecult.aetheria.refresh.v1",
    routeHint: {
      kind: "shared-memory",
      description: "co-located command boundary",
    },
  });
});

test("CultMesh TS carries UI command invocations as typed operation descriptors", () => {
  const binding = CultMesh.operationBinding("aetheria.entity.pilot.move", {
    label: "Move",
    schemaId: "gamecult.aetheria.pilot_move.v1",
    routeHint: CultMesh.routeHint("ipc", "local Verse node"),
  });

  const invocation = CultMesh.operationInvocation(binding, {
    idempotencyKey: "move:42",
  });
  const explicitInvocation = CultMesh.operationInvocation(
    "aetheria.surface.refresh",
    {
      routeHint: CultMesh.routeHint("network", "remote Verse peer"),
    },
  );

  assert.deepEqual(invocation, {
    operationId: "aetheria.entity.pilot.move",
    schemaId: "gamecult.aetheria.pilot_move.v1",
    routeHint: {
      kind: "ipc",
      description: "local Verse node",
    },
    idempotencyKey: "move:42",
  });
  assert.deepEqual(explicitInvocation, {
    operationId: "aetheria.surface.refresh",
    schemaId: "",
    routeHint: {
      kind: "network",
      description: "remote Verse peer",
    },
    idempotencyKey: undefined,
  });
});

test("CultMesh TS reads common operation payload scalar fields", () => {
  const payload = CultMesh.operationPayload({
    value: "42.5",
    tierIndex: 3,
    enabled: "on",
    name: "Starfire",
  });
  const updated = payload.with("enabled", false);

  assert.equal(payload.getString("name"), "Starfire");
  assert.equal(payload.getString("missing", "fallback"), "fallback");
  assert.equal(payload.getInt("tierIndex", -1), 3);
  assert.equal(payload.getInt("missing", -1), -1);
  assert.equal(payload.getDouble("value", -1), 42.5);
  assert.equal(payload.getBoolean("enabled"), true);
  assert.equal(payload.getBoolean("missing", true), true);
  assert.equal(updated.getBoolean("enabled", true), false);
  assert.equal(updated.getString("name"), "Starfire");
  assert.deepEqual(payload.fields, {
    value: "42.5",
    tierIndex: "3",
    enabled: "on",
    name: "Starfire",
  });
  assert.deepEqual(payload.toRecord(), payload.fields);
});

test("CultMesh TS flattens and rehydrates operation invocation records", () => {
  const invocation = CultMesh.operationInvocation("aetheria.entity.pilot.move", {
    schemaId: "gamecult.aetheria.pilot_move.v1",
    routeHint: CultMesh.routeHint("ipc", "local Verse node"),
    idempotencyKey: "move:42",
  });

  const record = CultMesh.operationInvocationRecord(invocation);
  const restored = CultMesh.operationInvocationFromRecord(record, {
    fallbackOperationId: "fallback.operation",
    fallbackSchemaId: "fallback.schema",
    fallbackRouteHint: CultMesh.routeHint("network", "fallback route"),
  });
  const csharpRecord = CultMesh.operationInvocationFromRecord(
    {
      operationId: "",
      schemaId: "",
      routeKind: "InProcess",
      routeDescription: "",
      idempotencyKey: "",
    },
    {
      fallbackOperationId: "fallback.operation",
      fallbackSchemaId: "fallback.schema",
      fallbackRouteHint: CultMesh.routeHint("network", "fallback route"),
      fallbackIdempotencyKey: "fallback-key",
    },
  );

  assert.deepEqual(record, {
    operationId: "aetheria.entity.pilot.move",
    schemaId: "gamecult.aetheria.pilot_move.v1",
    routeKind: "ipc",
    routeDescription: "local Verse node",
    idempotencyKey: "move:42",
  });
  assert.deepEqual(restored, invocation);
  assert.deepEqual(csharpRecord, {
    operationId: "fallback.operation",
    schemaId: "fallback.schema",
    routeHint: {
      kind: "in-process",
      description: "fallback route",
    },
    idempotencyKey: "fallback-key",
  });
});

test("CultMesh TS composes named state ref resolvers for surfaces", () => {
  const daemon = CultMesh.stateRefResolver(
    "aetheria.daemon.refs",
    (stateRef: string, context) =>
      stateRef === "aetheria.daemon/frame/id"
        ? `${context.runtimeId}:${context.routeHint.kind}:42`
        : "",
    {
      sources: [
        CultMesh.projectionSource("daemon:aetheria.frame.latest.v1", {
          schemaId: "gamecult.aetheria.daemon_frame.v1",
        }),
      ],
      routeHint: CultMesh.routeHint("in-process", "embedded renderer"),
    },
  );
  const itemStats = CultMesh.stateRefResolver(
    "aetheria.item_stats.refs",
    (stateRef: string) =>
      stateRef === "aetheria.item_stats/laser/damage" ? "12.5" : "",
  );
  const resolver = daemon.or(itemStats);

  assert.equal(
    resolver.resolve(
      "aetheria.daemon/frame/id",
      CultMesh.queryContext("unity-raven", {
        routeHint: CultMesh.routeHint("network", "remote peer"),
      }),
    ),
    "unity-raven:network:42",
  );
  assert.equal(resolver.resolve("aetheria.item_stats/laser/damage"), "12.5");
  assert.deepEqual(resolver.tryResolve("missing"), {
    resolved: false,
    value: "",
  });
  assert.equal(resolver.asFunction()("aetheria.item_stats/laser/damage"), "12.5");

  assert.deepEqual(CultMesh.describeStateRefResolver(resolver), {
    resolverId: "aetheria.daemon.refs|aetheria.item_stats.refs",
    routeHint: {
      kind: "in-process",
      description: "embedded renderer",
    },
    sources: [
      {
        sourceId: "daemon:aetheria.frame.latest.v1",
        schemaId: "gamecult.aetheria.daemon_frame.v1",
        description: undefined,
      },
    ],
  });
});

test("CultMesh TS exposes native slice descriptors", () => {
  const view = CultMesh.nativeSliceView(
    "aetheria.zone.render",
    "gamecult.aetheria.zone_render.v1",
    12,
    [
      CultMesh.nativeSliceColumn("position", "CultVec3", 12),
      CultMesh.nativeSliceColumn("rotationRadians", "float32", 4),
      CultMesh.nativeSliceColumn("renderGroupId", "uint32", 4),
    ],
    {
      route: CultMesh.routeHint("shared-memory", "CultCache slab"),
      nativeHandle: "aetheria-zone-render-001",
    },
  );

  assert.equal(CultMesh.denseRowStrideBytes(view), 20);
  assert.deepEqual(CultMesh.findNativeSliceColumn(view, "position"), {
    name: "position",
    valueType: "CultVec3",
    elementSizeBytes: 12,
  });
  assert.equal(CultMesh.findNativeSliceColumn(view, "missing"), undefined);

  const diagnostic = CultMesh.describeNativeSliceView(view);
  assert.equal(diagnostic.viewId, "aetheria.zone.render");
  assert.equal(diagnostic.schemaId, "gamecult.aetheria.zone_render.v1");
  assert.equal(diagnostic.rowCount, 12);
  assert.equal(diagnostic.route.kind, "shared-memory");
  assert.equal(diagnostic.nativeHandle, "aetheria-zone-render-001");
  assert.equal(diagnostic.denseRowStrideBytes, 20);
  assert.deepEqual(diagnostic.columns.map(column => column.name), [
    "position",
    "rotationRadians",
    "renderGroupId",
  ]);
  assert.notEqual(diagnostic.columns, view.columns);
});

test("CultMesh TS branded facade exposes schema and shard catalogs", () => {
  const schemaCatalog = CultMesh.createSchemaCatalog();
  const schemaUpdates: string[] = [];
  const unsubscribeSchema = schemaCatalog.watch((descriptor) => {
    schemaUpdates.push(descriptor.schemaId);
  });
  schemaCatalog.upsert({
    schemaId: "cultmesh.ts.note.v1",
    kind: "document_payload",
    documentType: "cultmesh.ts-note",
    wireContracts: ["cultnet.schema.v0"],
    contentHash: "note-hash",
  });
  unsubscribeSchema();
  schemaCatalog.upsert({
    schemaId: "cultmesh.ts.other.v1",
    kind: "document_payload",
    documentType: "cultmesh.ts-other",
    wireContracts: ["cultnet.schema.v0"],
    contentHash: "other-hash",
  });

  assert.deepEqual(schemaUpdates, ["cultmesh.ts.note.v1"]);
  assert.equal(
    schemaCatalog.get("cultmesh.ts.note.v1")?.documentType,
    "cultmesh.ts-note",
  );

  const builtIns = CultMesh.createBuiltInSchemaCatalog();
  assert.equal(
    builtIns.get(
      "https://github.com/GameCult/CultLib/contracts/cultnet/cultnet.shard-catalog-request.schema.json",
    )?.schemaVersion,
    "cultnet.shard_catalog_request.v0",
  );
  assert.equal(
    builtIns.get(
      "https://github.com/GameCult/CultLib/contracts/cultnet/cultnet.shard-catalog-response.schema.json",
    )?.kind,
    "wire_message",
  );
  assert.equal(
    builtIns.get(
      "https://github.com/GameCult/CultLib/contracts/cultnet/cultnet.transport-profile.schema.json",
    )?.schemaVersion,
    "cultnet.transport_profile.v0",
  );

  const shardCatalog = CultMesh.createShardCatalog();
  const shardUpdates: string[] = [];
  const unsubscribeShard = shardCatalog.watch((descriptor) => {
    shardUpdates.push(descriptor.shardId);
  });
  shardCatalog.upsert({
    shardId: "notes-a",
    ownerRuntimeId: "ts-runtime",
    epoch: 7,
    schemaIds: ["cultmesh.ts.note.v1"],
    keyPrefix: "note:",
  });
  unsubscribeShard();
  shardCatalog.upsert({
    shardId: "notes-b",
    ownerRuntimeId: "ts-runtime",
    epoch: 8,
  });

  assert.deepEqual(shardUpdates, ["notes-a"]);
  assert.equal(shardCatalog.get("notes-a")?.ownerRuntimeId, "ts-runtime");
  assert.deepEqual(
    shardCatalog
      .list({ schemaIds: ["cultmesh.ts.note.v1"], recordKeys: ["note:1"] })
      .map((shard) => shard.shardId),
    ["notes-a"],
  );
});

async function rudpClientBoundHost(endpoint: string, bindHost?: string): Promise<string | undefined> {
  const client = await CultMesh.createRudpClient("cultmesh-ts-bind-client", 0x10203060, endpoint, { bindHost });
  try {
    return client.profile.transports[0]?.host;
  } finally {
    client.close();
  }
}

// A client bound to loopback cannot send to another host on Windows, so a
// client for a remote endpoint binds the unspecified address of its family.
test("CultMesh TS RUDP client for a remote endpoint binds the unspecified address", async () => {
  assert.equal(await rudpClientBoundHost("rudp://10.77.0.1:17872"), "0.0.0.0");
  assert.equal(await rudpClientBoundHost("rudp://[2001:db8::1]:17872"), "::");
});

test("CultMesh TS RUDP client for a loopback endpoint binds loopback", async () => {
  assert.equal(await rudpClientBoundHost("rudp://127.0.0.1:17872"), "127.0.0.1");
  assert.equal(await rudpClientBoundHost("rudp://[::1]:17872"), "::1");
});

test("CultMesh TS RUDP client binds an explicit bindHost whatever the endpoint", async () => {
  assert.equal(await rudpClientBoundHost("rudp://10.77.0.1:17872", "127.0.0.1"), "127.0.0.1");
  assert.equal(await rudpClientBoundHost("rudp://127.0.0.1:17872", "0.0.0.0"), "0.0.0.0");
});

test("CultMesh TS RUDP server binds loopback unless told otherwise", async () => {
  const loopback = await CultMesh.createRudpServer("cultmesh-ts-bind-server", 0x10203061);
  const any = await CultMesh.createRudpServer("cultmesh-ts-bind-server", 0x10203062, { bindHost: "0.0.0.0" });
  try {
    assert.equal(loopback.profile.transports[0]?.host, "127.0.0.1");
    assert.equal(any.profile.transports[0]?.host, "0.0.0.0");
  } finally {
    loopback.close();
    any.close();
  }
});

test("CultMesh TS branded facade creates RUDP clients from peer endpoints", async () => {
  const connectionId = 0x10203044;
  const server = await CultMesh.createRudpServer(
    "cultmesh-ts-rudp-server",
    connectionId,
    {
      resendDelayMs: 25,
      resendPollMs: 5,
      maxFragmentBytes: 1024,
      maxPendingReliablePackets: 16,
    },
  );
  const serverPort = server.profile.transports[0]?.port;
  assert.equal(typeof serverPort, "number");
  const endpoint = CultMesh.parseRudpEndpoint(`rudp://127.0.0.1:${serverPort}`);
  assert.equal(endpoint.host, "127.0.0.1");
  assert.equal(endpoint.port, serverPort);

  const peer = {
    peerId: "cultmesh-ts-rudp-server",
    verseId: "local",
    endpoints: [endpoint.uri],
    roles: ["schema"],
    authorityLeaseId: "lease:cultmesh-ts-rudp-server",
  };
  const peers = CultMesh.createPeerCatalog();
  const leases = CultMesh.createAuthorityLeaseCatalog({ allowUnsignedLocalLeases: true });
  peers.upsert(peer);
  await assert.rejects(
    CultMesh.createRudpClientForAuthorizedPeer(
      "cultmesh-ts-rudp-client",
      connectionId,
      peers,
      leases,
      "local",
      "schema",
      {
        resendDelayMs: 25,
        resendPollMs: 5,
        maxFragmentBytes: 1024,
        maxPendingReliablePackets: 16,
      },
    ),
    /No authorized RUDP peer/,
  );
  leases.upsert({
    leaseId: "lease:cultmesh-ts-rudp-server",
    verseId: "local",
    peerId: "cultmesh-ts-rudp-server",
    roles: ["schema"],
    validFrom: new Date(Date.now() - 1000),
    expiresAt: new Date(Date.now() + 1000),
  });
  const client = await CultMesh.createRudpClientForAuthorizedPeer(
    "cultmesh-ts-rudp-client",
    connectionId,
    peers,
    leases,
    "local",
    "schema",
    {
      resendDelayMs: 25,
      resendPollMs: 5,
      maxFragmentBytes: 1024,
      maxPendingReliablePackets: 16,
    },
  );

  try {
    const serverFrame = new Promise<{ channelId: string; payload: Uint8Array }>(
      (resolve, reject) => {
        server.once("frame", resolve);
        server.once("error", reject);
      },
    );
    client.connect(Buffer.from("join", "utf8"));
    await waitFor(
      () => client.connected && server.connected,
      "CultMesh RUDP handshake",
    );
    client.send("schema", Buffer.from("client-state", "utf8"));
    const receivedByServer = await serverFrame;
    assert.equal(receivedByServer.channelId, "schema");
    assert.equal(Buffer.from(receivedByServer.payload).toString("utf8"), "client-state");
    assert.equal(server.profile.transports[0]?.protocol, "rudp");
    assert.equal(client.profile.transports[0]?.protocol, "rudp");
  } finally {
    client.close();
    server.close();
  }
});

test("CultMesh TS creates connected RUDP schema peers for catalog requests", async () => {
  const connectionId = 0x10203045;
  const serverTransport = await CultMesh.createRudpServer(
    "cultmesh-ts-rudp-schema-server",
    connectionId,
    {
      resendDelayMs: 25,
      resendPollMs: 5,
      maxFragmentBytes: 1024,
      maxPendingReliablePackets: 16,
    },
  );
  const serverPort = serverTransport.profile.transports[0]?.port;
  assert.equal(typeof serverPort, "number");
  const serverPeer = new CultNetPeer(serverTransport, {
    wireContract: "cultnet.schema.v0",
  });
  serverPeer.on("message", (message) => {
    if (message.schemaVersion === "cultnet.schema_catalog_request.v0") {
      serverPeer.sendSchemaCatalogResponse(
        cultNetBuiltinSchemaRegistry.createCatalogResponse(message),
      );
    }
  });

  const peer = {
    peerId: "cultmesh-ts-rudp-schema-server",
    verseId: "local",
    endpoints: [`rudp://127.0.0.1:${serverPort}`],
    roles: ["schema"],
    authorityLeaseId: "lease:cultmesh-ts-rudp-schema-server",
  };
  const peers = CultMesh.createPeerCatalog();
  const leases = CultMesh.createAuthorityLeaseCatalog({ allowUnsignedLocalLeases: true });
  peers.upsert(peer);
  leases.upsert({
    leaseId: "lease:cultmesh-ts-rudp-schema-server",
    verseId: "local",
    peerId: "cultmesh-ts-rudp-schema-server",
    roles: ["schema"],
    validFrom: new Date(Date.now() - 1000),
    expiresAt: new Date(Date.now() + 1000),
  });

  let clientPeer: CultNetPeer | undefined;
  try {
    clientPeer = await CultMesh.createRudpPeerForAuthorizedPeer(
      "cultmesh-ts-rudp-schema-client",
      connectionId,
      peers,
      leases,
      "local",
      "schema",
      {
        resendDelayMs: 25,
        resendPollMs: 5,
        maxFragmentBytes: 1024,
        maxPendingReliablePackets: 16,
        connectTimeoutMs: 1_000,
      },
    );
    const synced = CultMesh.createSchemaCatalog();
    const applied = await clientPeer.syncSchemaCatalog(synced, {
      messageId: "cultmesh-ts-rudp-schema-catalog",
      kinds: ["document_payload"],
      includeSchemaJson: true,
      timeoutMs: 1_000,
    });

    assert.ok(applied.some((descriptor) => descriptor.documentType === "ghostlight.agent-state"));
    assert.equal(clientPeer.transportProfile?.transports[0]?.protocol, "rudp");
    assert.equal(serverPeer.transportProfile?.transports[0]?.protocol, "rudp");
  } finally {
    clientPeer?.close();
    serverPeer.close();
  }
});

test("CultMesh TS RUDP document server accepts raw document puts from multiple peers", async () => {
  const connectionId = 0x10203046;
  const received: string[] = [];
  const server = CultMesh.createRudpDocumentServer(
    "cultmesh-ts-document-server",
    connectionId,
    {
      writeAuthority: new CultMeshGrantAllWrites(),
      documents: new CultNetDocumentRegistry(),
      bindHost: "127.0.0.1",
      bindPort: 0,
      resendDelayMs: 25,
      resendPollMs: 5,
      maxFragmentBytes: 1024,
      maxPendingReliablePackets: 16,
      onDocumentPutRaw: (document) => {
        // The registry holds no definition, so the payload arrives untouched and is read here by name.
        if (document.decoded) throw new Error("the registry holds no definition, so the put must arrive undecoded");
        received.push(`${document.sourceRuntimeId}:${document.recordKey}:${decodeWireValue(documentPayloadBytes(document.payload))}`);
      },
    },
  );

  let firstPeer: CultNetPeer | undefined;
  let secondPeer: CultNetPeer | undefined;
  try {
    await server.start();
    firstPeer = await CultMesh.createRudpPeer(
      "cultmesh-ts-document-client-a",
      connectionId,
      `rudp://127.0.0.1:${server.bind.port}`,
      {
        resendDelayMs: 25,
        resendPollMs: 5,
        maxFragmentBytes: 1024,
        maxPendingReliablePackets: 16,
        connectTimeoutMs: 1_000,
      },
    );
    secondPeer = await CultMesh.createRudpPeer(
      "cultmesh-ts-document-client-b",
      connectionId,
      `rudp://127.0.0.1:${server.bind.port}`,
      {
        resendDelayMs: 25,
        resendPollMs: 5,
        maxFragmentBytes: 1024,
        maxPendingReliablePackets: 16,
        connectTimeoutMs: 1_000,
      },
    );

    firstPeer.send({
      schemaVersion: "cultnet.document_put_raw.v0",
      messageId: "raw-put-a",
      document: {
        schemaId: "cultmesh.note.v0",
        recordKey: "note:a",
        storedAt: new Date().toISOString(),
        payloadEncoding: "messagepack",
        payload: payloadOf("first"),
        sourceRuntimeId: "client-a",
      },
    });
    secondPeer.send({
      schemaVersion: "cultnet.document_put_raw.v0",
      messageId: "raw-put-b",
      document: {
        schemaId: "cultmesh.note.v0",
        recordKey: "note:b",
        storedAt: new Date().toISOString(),
        payloadEncoding: "messagepack",
        payload: payloadOf("second"),
        sourceRuntimeId: "client-b",
      },
    });

    await waitFor(() => received.length === 2, "two RUDP document puts");
    assert.deepEqual(received.sort(), [
      "client-a:note:a:first",
      "client-b:note:b:second",
    ]);
  } finally {
    firstPeer?.close();
    secondPeer?.close();
    server.close();
  }
});

test("CultMesh TS publishes one registered document to a RUDP catalog", async () => {
  const connectionId = 0x10203047;
  let received: { schemaId: string; recordKey: string; payload: unknown; sourceRuntimeId: string | null } | undefined;
  const server = CultMesh.createRudpDocumentServer(
    "cultmesh-ts-odin-catalog",
    connectionId,
    {
      writeAuthority: new CultMeshGrantAllWrites(),
      documents: new CultNetDocumentRegistry(),
      bindHost: "127.0.0.1",
      bindPort: 0,
      resendDelayMs: 25,
      resendPollMs: 5,
      maxFragmentBytes: 1024,
      maxPendingReliablePackets: 16,
      onDocumentPutRaw: (document) => {
        if (document.decoded) throw new Error("the registry holds no definition, so the put must arrive undecoded");
        received = {
          schemaId: document.schemaId,
          recordKey: document.recordKey,
          payload: decodeWireValue(documentPayloadBytes(document.payload)),
          sourceRuntimeId: document.sourceRuntimeId,
        };
      },
    },
  );

  try {
    await server.start();
    // This server answers a put with nothing, so the writer cannot know the put landed: unconfirmed, though it did.
    await assert.rejects(
      CultMesh.publishRudpDocumentOnce(
        "cultmesh-ts-muninn",
        connectionId,
        `rudp://127.0.0.1:${server.bind.port}`,
        defineCultNetDocumentBinding({ definition: noteDocument }),
        "note:odin",
        {
          noteId: "note:odin",
          body: "pay respects once",
        },
        {
          resendDelayMs: 25,
          resendPollMs: 5,
          maxFragmentBytes: 1024,
          maxPendingReliablePackets: 16,
          connectTimeoutMs: 1_000,
          // The flush is bounded by the result window, so the window must outlast the transport ack on a loaded
          // runner: a short one turns a slow ack into local_send_failed, which is not the path this test checks.
          resultWindowMs: 750,
          sourceRole: "test-provider",
        },
      ),
      (error: unknown) => error instanceof CultMeshRudpWriteUnconfirmedError && error.reason === "window_elapsed",
    );

    await waitFor(() => received !== undefined, "published RUDP document");
    assert.deepEqual(received, {
      schemaId: "cultmesh.note.v0",
      recordKey: "note:odin",
      payload: {
        noteId: "note:odin",
        body: "pay respects once",
      },
      sourceRuntimeId: "cultmesh-ts-muninn",
    });
  } finally {
    server.close();
  }
});

test("CultMesh TS resolves a CultMesh URI through its authority bootstrap", () => {
  assert.deepEqual(
    CultMesh.resolveRudpEndpoint("cultmesh://odin/rendezvous/provider-catalog", {
      CULTMESH_URI_ODIN_RUDP: "127.0.0.1:17871",
    }),
    { host: "127.0.0.1", port: 17871, uri: "rudp://127.0.0.1:17871" },
  );
  assert.throws(
    () => CultMesh.resolveRudpEndpoint("cultmesh://missing/rendezvous/provider-catalog", {}),
    /did not resolve/,
  );
});

test("CultMesh TS returns a correlated provider receipt after a RUDP document mutation", async () => {
  const connectionId = 0x10203050;
  const commandBinding = defineCultNetDocumentBinding({ definition: noteDocument });
  const receiptBinding = defineCultNetDocumentBinding({ definition: noteReceiptDocument });
  const server = CultMesh.createRudpDocumentServer("cultmesh-ts-receipt-server", connectionId, {
    writeAuthority: new CultMeshGrantAllWrites(),
    documents: new CultNetDocumentRegistry([commandBinding, receiptBinding]), bindHost: "127.0.0.1", bindPort: 0,
    resendDelayMs: 25, resendPollMs: 5,
    onDocumentPutRaw: async (document) => ({
      binding: receiptBinding, recordKey: document.recordKey,
      value: { commandId: document.recordKey, state: "applied", body: (document.payload as { body: string }).body },
    }),
  });
  try {
    await server.start();
    const receipt = await CultMesh.publishRudpDocumentAndWaitForReceipt(
      "cultmesh-ts-receipt-client", connectionId, `rudp://127.0.0.1:${server.bind.port}`,
      commandBinding, "command:note", { noteId: "command:note", body: "provider applied this" }, receiptBinding,
      { messageId: "command:note", receiptTimeoutMs: 1_000, resendPollMs: 5 },
    );
    assert.deepEqual(receipt, { commandId: "command:note", state: "applied", body: "provider applied this" });
  } finally { server.close(); }
});

test("CultMesh TS reads remote RUDP snapshots through document handles", async () => {
  const connectionId = 0x10203048;
  const node = await CultMesh.startNode(
    join(await mkdtemp(join(tmpdir(), "cultmesh-ts-rudp-snapshot-")), "node.ccmp"),
    {
      documents: [noteDocument],
    },
  );
  await node.put(noteDocument, "note:remote", {
    noteId: "note:remote",
    body: "remote handles feel local",
  });

  const server = CultMesh.createRudpDocumentServer(
    "cultmesh-ts-rudp-snapshot-server",
    connectionId,
    {
      writeAuthority: new CultMeshGrantAllWrites(),
      documents: new CultNetDocumentRegistry([
        defineCultNetDocumentBinding({ definition: noteDocument }),
      ]),
      getCache: () => node.cache,
      bindHost: "127.0.0.1",
      bindPort: 0,
      resendDelayMs: 25,
      resendPollMs: 5,
      maxFragmentBytes: 1024,
      maxPendingReliablePackets: 16,
    },
  );

  let peer: CultNetPeer | undefined;
  try {
    await server.start();
    peer = await CultMesh.createRudpPeer(
      "cultmesh-ts-rudp-snapshot-client",
      connectionId,
      `rudp://127.0.0.1:${server.bind.port}`,
      {
        resendDelayMs: 25,
        resendPollMs: 5,
        maxFragmentBytes: 1024,
        maxPendingReliablePackets: 16,
        connectTimeoutMs: 1_000,
      },
    );

    const document = CultMesh.documentFromPublication(
      {
        kind: "peer-snapshot",
        peer,
        endpoint: `rudp://127.0.0.1:${server.bind.port}`,
      },
      noteDocument,
      "note:remote",
      {
        documentId: "note:remote",
        timeoutMs: 1_000,
      },
    );

    const latest = await document.latest();
    assert.equal(latest.body, "remote handles feel local");
    assert.deepEqual(latest, {
      noteId: "note:remote",
      body: "remote handles feel local",
    });
    assert.equal(document.schema.type, "cultmesh.note");
  } finally {
    peer?.close();
    server.close();
  }
});

// What ships (F8): a node's reads and puts return the object its cache holds, not a copy, and the README says that object
// belongs to the cache. The caller's own value is never the one held.
test("CultMesh TS node reads and puts return the cache's own object", async () => {
  const node = await CultMesh.startNode(
    join(await mkdtemp(join(tmpdir(), "cultmesh-ts-held-object-")), "node.ccmp"),
    { documents: [noteDocument] },
  );
  const written = { noteId: "note:held", body: "held" };
  const put = await node.put(noteDocument, "note:held", written);
  assert.notEqual(put, written);
  assert.deepEqual(put, written);
  assert.equal(node.get(noteDocument, "note:held"), put);
  assert.equal(node.getRequired(noteDocument, "note:held"), put);
  assert.equal(node.get(noteDocument, "note:held"), node.get(noteDocument, "note:held"));
  written.body = "changed by the caller";
  assert.equal(node.getRequired(noteDocument, "note:held").body, "held");
});

test("CultMesh TS syncs remote RUDP snapshots into a local node", async () => {
  const connectionId = 0x1020304a;
  const source = await CultMesh.startNode(
    join(await mkdtemp(join(tmpdir(), "cultmesh-ts-rudp-sync-source-")), "node.ccmp"),
    {
      documents: [noteDocument],
    },
  );
  await source.put(noteDocument, "note:sync-remote", {
    noteId: "note:sync-remote",
    body: "synced once, read as local",
  });
  const target = await CultMesh.startNode(
    join(await mkdtemp(join(tmpdir(), "cultmesh-ts-rudp-sync-target-")), "node.ccmp"),
    {
      documents: [noteDocument],
    },
  );

  const server = CultMesh.createRudpDocumentServer(
    "cultmesh-ts-rudp-sync-server",
    connectionId,
    {
      writeAuthority: new CultMeshGrantAllWrites(),
      documents: new CultNetDocumentRegistry([
        defineCultNetDocumentBinding({ definition: noteDocument }),
      ]),
      getCache: () => source.cache,
      bindHost: "127.0.0.1",
      bindPort: 0,
      resendDelayMs: 25,
      resendPollMs: 5,
      maxFragmentBytes: 1024,
      maxPendingReliablePackets: 16,
    },
  );

  let peer: CultNetPeer | undefined;
  try {
    await server.start();
    peer = await CultMesh.createRudpPeer(
      "cultmesh-ts-rudp-sync-client",
      connectionId,
      `rudp://127.0.0.1:${server.bind.port}`,
      {
        resendDelayMs: 25,
        resendPollMs: 5,
        maxFragmentBytes: 1024,
        maxPendingReliablePackets: 16,
        connectTimeoutMs: 1_000,
      },
    );

    const synced = await target.syncDocumentFromPeerSnapshot(
      peer,
      noteDocument,
      "note:sync-remote",
      {
        timeoutMs: 1_000,
      },
    );
    const facadeSynced = await CultMesh.syncDocumentFromPeerSnapshot(
      target,
      peer,
      noteDocument,
      "note:sync-remote",
      {
        timeoutMs: 1_000,
      },
    );

    assert.deepEqual(synced, {
      noteId: "note:sync-remote",
      body: "synced once, read as local",
    });
    assert.deepEqual(facadeSynced, synced);
    assert.equal(target.getRequired(noteDocument, "note:sync-remote").body, "synced once, read as local");
    assert.equal((await target.document(noteDocument, "note:sync-remote").latest()).body, "synced once, read as local");
  } finally {
    peer?.close();
    server.close();
  }
});

// A peer snapshot is read, and synced, only under the requested type's schema id. A record the peer holds at the key under
// another id is another type's: it is not-found for this type, and syncing never writes it anywhere.
test("CultMesh TS peer snapshots never take another type's record at the key", async () => {
  const connectionId = 0x10203049;
  const source = await CultMesh.startNode(
    join(await mkdtemp(join(tmpdir(), "cultmesh-ts-rudp-foreign-snapshot-")), "node.ccmp"),
    { documents: [incompatibleNoteDocument, foreignNoteDocument] },
  );
  await source.put(incompatibleNoteDocument, "note:b", { nope: "remote b" });
  // Parses as a note: shape routing would store it as one.
  await source.put(foreignNoteDocument, "note:c", { noteId: "note:c", body: "remote c, note-shaped" });
  const target = await CultMesh.startNode(
    join(await mkdtemp(join(tmpdir(), "cultmesh-ts-rudp-foreign-target-")), "node.ccmp"),
    { documents: [noteDocument, incompatibleNoteDocument] },
  );
  await target.put(incompatibleNoteDocument, "note:b", { nope: "local b" });

  const server = CultMesh.createRudpDocumentServer(
    "cultmesh-ts-rudp-foreign-snapshot-server",
    connectionId,
    {
      writeAuthority: new CultMeshGrantAllWrites(),
      documents: new CultNetDocumentRegistry([
        defineCultNetDocumentBinding({ definition: incompatibleNoteDocument }),
        defineCultNetDocumentBinding({ definition: foreignNoteDocument }),
      ]),
      getCache: () => source.cache,
      bindHost: "127.0.0.1",
      bindPort: 0,
      resendDelayMs: 25,
      resendPollMs: 5,
      maxFragmentBytes: 1024,
      maxPendingReliablePackets: 16,
    },
  );

  let peer: CultNetPeer | undefined;
  try {
    await server.start();
    peer = await CultMesh.createRudpPeer(
      "cultmesh-ts-rudp-foreign-snapshot-client",
      connectionId,
      `rudp://127.0.0.1:${server.bind.port}`,
      {
        resendDelayMs: 25,
        resendPollMs: 5,
        maxFragmentBytes: 1024,
        maxPendingReliablePackets: 16,
        connectTimeoutMs: 1_000,
      },
    );

    for (const key of ["note:b", "note:c"]) {
      const notFound = new RegExp(`did not return cultmesh\\.note\\.v0 at ${key}`);
      await assert.rejects(
        CultMesh.documentFromPeerSnapshot(peer, noteDocument, key, { timeoutMs: 1_000 }).latest(),
        notFound,
      );
      await assert.rejects(target.syncDocumentFromPeerSnapshot(peer, noteDocument, key, { timeoutMs: 1_000 }), notFound);
      assert.equal(target.get(noteDocument, key), undefined, key);
    }
    // The failed sync of a note at "note:b" left the local record of the other type there untouched.
    assert.deepEqual(target.getRequired(incompatibleNoteDocument, "note:b"), { nope: "local b" });
    // Its own type's record under its own id still syncs.
    assert.deepEqual(
      await target.syncDocumentFromPeerSnapshot(peer, incompatibleNoteDocument, "note:b", { timeoutMs: 1_000 }),
      { nope: "remote b" },
    );
  } finally {
    peer?.close();
    server.close();
  }
});

test("CultMesh TS negotiates streaming frame body transports explicitly", () => {
  const streams = CultMesh.createStreamCatalog();
  const streamUpdates: string[] = [];
  const frameUpdates: bigint[] = [];
  const unsubscribeStream = streams.watch((stream) => {
    streamUpdates.push(stream.streamId);
  });
  const unsubscribeFrame = streams.watchFrames((frame) => {
    frameUpdates.push(frame.sequence);
  });
  const stream = {
    streamId: "mimir:kiyo-pro",
    verseId: "studio",
    ownerPeerId: "starfire",
    kind: "video",
    label: "Kiyo Pro",
    clock: {
      clockDomainId: "starfire-qpc",
      confidence: 0.25,
      evidenceKind: "provisional-clock-domain-edge-fit",
    },
    video: {
      width: 1920,
      height: 1080,
      pixelFormat: "YUY2",
      framesPerSecond: 30,
    },
    preferredTransports: [
      "shared-d3d12-texture",
      "shared-memory",
      "cultcache-page",
    ],
    maxInFlightFrames: 3,
  } as const;
  streams.declare(stream);

  const negotiation = streams.negotiate("mimir:kiyo-pro", {
    peerId: "fensalir",
    verseId: "studio",
    supportedTransports: ["shared-d3d12-texture", "cultcache-page"],
    acceptedKinds: ["video"],
    canImportGpuHandles: true,
    maxInFlightFrames: 2,
  });

  assert.deepEqual(negotiation, {
    streamId: "mimir:kiyo-pro",
    producerPeerId: "starfire",
    consumerPeerId: "fensalir",
    transport: "shared-d3d12-texture",
    access: "read",
    maxInFlightFrames: 2,
    copyBudget: "zero-copy-target",
  });
  assert.deepEqual(streamUpdates, ["mimir:kiyo-pro"]);

  const frame = {
    streamId: "mimir:kiyo-pro",
    sequence: 42n,
    timestampNs: 1_000_000_000n,
    durationNs: 33_333_334n,
    transport: "shared-d3d12-texture",
    nativeHandle: "0xfeed",
    fenceHandle: "0xbeef",
    fenceValue: 7n,
    unavoidableCopyCount: 0,
  } as const;
  streams.publishFrame(frame);

  assert.deepEqual(frameUpdates, [42n]);
  assert.equal(streams.latestFrame("mimir:kiyo-pro")?.sequence, 42n);
  unsubscribeStream();
  unsubscribeFrame();
  streams.declare({ ...stream, streamId: "mimir:kiyo-pro-alt" });
  streams.publishFrame({ ...frame, sequence: 43n });
  assert.deepEqual(streamUpdates, ["mimir:kiyo-pro"]);
  assert.deepEqual(frameUpdates, [42n]);
});

// A put the RUDP document server admits must be one it can serve. The server
// fragments its replies as its puts are reassembled, and refuses a put whose
// snapshot reply, carrying the document alone under the shortest message id,
// could never be sent within its limits.
type ServedBoundRig = {
  server: ReturnType<typeof CultMesh.createRudpDocumentServer>;
  peer: CultNetPeer;
  admitted: string[];
  errors: Error[];
  messages: CultNetMessage[];
  /** Why each frame the peer could not parse was refused. */
  unparsed: Error[];
};

const servedBoundRegistry = () =>
  new CultNetDocumentRegistry([defineCultNetDocumentBinding({ definition: noteDocument })]);

/**
 * A put's own storedAt, kept by the served record and replaced in the receipt by the server's
 * 24-character clock. `SERVED_STORED_AT` is as long as a stamp can be (a stamp is judged before a put is
 * sized, so padding one is refused), so an echoed receipt is smaller than the served reply;
 * `RECEIPT_STORED_AT` is short, so an echoed receipt is the larger reply, which shows that
 * admission sizes only the served reply.
 */
const SERVED_STORED_AT = "2026-09-30T00:00:00.123456789+00:00"; // the longest a stamp can be, 35 characters
const RECEIPT_STORED_AT = "2026-09-30T00:00:00.000Z";
const SERVED_BOUND_SERVER = "cultmesh-ts-served-bound-server";

function notePut(
  messageId: string,
  recordKey: string,
  bodyLength: number,
  sourceRuntimeId?: string,
  storedAt = SERVED_STORED_AT,
): CultNetDocumentPutRawMessage {
  return {
    schemaVersion: "cultnet.document_put_raw.v0",
    messageId,
    document: {
      schemaId: "cultmesh.note.v0",
      recordKey,
      storedAt,
      payloadEncoding: "messagepack",
      payload: payloadOf({ noteId: recordKey, body: "x".repeat(bodyLength) }),
      ...(sourceRuntimeId ? { sourceRuntimeId } : {}),
    },
  };
}

/**
 * The encoded size of the reply that would serve this put's document alone,
 * under the shortest message id: the record as a snapshot serves it, which
 * keeps no source fields.
 */
function servedAloneBytes(put: CultNetDocumentPutRawMessage): number {
  const { schemaId, recordKey, storedAt, payloadEncoding, payload } = put.document;
  return encodeWireValue({
    schemaVersion: "cultnet.snapshot_response_raw.v0",
    messageId: "0",
    documents: [{ schemaId, recordKey, storedAt, payloadEncoding, payload }],
  }).byteLength;
}

/**
 * The encoded size of the receipt that would acknowledge this put by echoing its value: the
 * put's message id, the server's clock and its default provenance. Spelled out here rather than
 * asked of the server, so a server that sized another receipt is caught.
 */
function echoReceiptBytes(put: CultNetDocumentPutRawMessage): number {
  return encodeWireValue({
    schemaVersion: "cultnet.document_put_raw.v0",
    messageId: put.messageId,
    document: {
      schemaId: "cultmesh.note.v0",
      recordKey: put.document.recordKey,
      storedAt: new Date().toISOString(),
      payloadEncoding: "messagepack",
      payload: payloadOf(decodeWireValue(documentPayloadBytes(put.document.payload))),
      sourceRuntimeId: SERVED_BOUND_SERVER,
      sourceAgentId: undefined,
      sourceRole: "provider",
      tags: ["receipt"],
    },
  }).byteLength;
}

/** The body length whose served-alone reply is exactly `bytes`. */
function bodyLengthForReplyBytes(recordKey: string, bytes: number): number {
  const probe = 8_000;
  const length = probe + bytes - servedAloneBytes(notePut("p", recordKey, probe));
  const put = notePut("p", recordKey, length);
  assert.equal(servedAloneBytes(put), bytes, "fixture: reply size is linear in the body");
  return length;
}

async function withServedBoundRig(
  connectionId: number,
  serverLimits: { maxFragmentBytes?: number; maxPendingReliablePackets?: number; maxPayloadBytes?: number },
  body: (rig: ServedBoundRig) => Promise<void>,
  handler: { receipt?: "echo" | "oversized" } = {},
): Promise<void> {
  const node = await CultMesh.startNode(
    join(await mkdtemp(join(tmpdir(), "cultmesh-ts-served-bound-")), "node.ccmp"),
    { documents: [noteDocument] },
  );
  const registry = servedBoundRegistry();
  const admitted: string[] = [];
  const errors: Error[] = [];
  const messages: CultNetMessage[] = [];
  const unparsed: Error[] = [];
  const server = CultMesh.createRudpDocumentServer(SERVED_BOUND_SERVER, connectionId, {
    writeAuthority: new CultMeshGrantAllWrites(),
    documents: registry,
    getCache: () => node.cache,
    bindHost: "127.0.0.1",
    bindPort: 0,
    resendDelayMs: 25,
    resendPollMs: 5,
    ...serverLimits,
    // Stored as the registry stores a raw put, so the served record is the one it sizes.
    onDocumentPutRaw: async (document) => {
      admitted.push(document.recordKey);
      await registry.applyRawDocumentPutMessage(node.cache, {
        schemaVersion: "cultnet.document_put_raw.v0",
        messageId: `store:${document.recordKey}`,
        document: {
          schemaId: document.schemaId,
          recordKey: document.recordKey,
          storedAt: document.storedAt,
          payloadEncoding: "messagepack",
          payload: payloadOf(document.payload),
        },
      });
      if (!handler.receipt) return undefined;
      // An echo acknowledges the stored value; an oversized receipt carries a tag larger than
      // maxPayloadBytes. Admission sizes neither: receipts are the handler's choice.
      return {
        binding: defineCultNetDocumentBinding({ definition: noteDocument }),
        recordKey: document.recordKey,
        value: document.payload as { noteId: string; body: string },
        ...(handler.receipt === "oversized" ? { tags: ["x".repeat(8_000)] } : {}),
      };
    },
    onError: (error) => errors.push(error),
  });
  let peer: CultNetPeer | undefined;
  try {
    await server.start();
    peer = await CultMesh.createRudpPeer(
      "cultmesh-ts-served-bound-client",
      connectionId,
      `rudp://127.0.0.1:${server.bind.port}`,
      { resendDelayMs: 25, resendPollMs: 5, maxFragmentBytes: 1024, maxPendingReliablePackets: 512, connectTimeoutMs: 1_000 },
    );
    peer.on("message", (message: CultNetMessage) => messages.push(message));
    peer.on("invalidMessage", (error: Error) => unparsed.push(error));
    await body({ server, peer, admitted, errors, messages, unparsed });
  } finally {
    peer?.close();
    server.close();
  }
}

/** Requests `recordKey` under the shortest message id and waits for the reply. */
async function snapshotUnderShortestId(rig: ServedBoundRig, recordKey: string): Promise<CultNetMessage> {
  const before = rig.messages.length;
  rig.peer.sendSnapshotRequest({ schemaVersion: "cultnet.snapshot_request.v0", messageId: "0", recordKeys: [recordKey] });
  const startedAt = Date.now();
  while (Date.now() - startedAt < 3_000) {
    const reply = rig.messages.slice(before).find((message) =>
      message.schemaVersion === "cultnet.snapshot_response_raw.v0" && message.messageId === "0");
    if (reply) return reply;
    await delay(5);
  }
  throw new Error(`Timed out waiting for the snapshot of ${recordKey}; server errors: ${rig.errors.map(e => e.message).join("; ")}`);
}

function servedBodies(reply: CultNetMessage): Array<[string, number]> {
  assert.equal(reply.schemaVersion, "cultnet.snapshot_response_raw.v0");
  return (reply as CultNetSnapshotResponseRawMessage).documents.map((document) => [
    document.recordKey,
    (decodeWireValue(documentPayloadBytes(document.payload)) as { body: string }).body.length,
  ]);
}

async function waitForAdmission(rig: ServedBoundRig, recordKey: string): Promise<void> {
  const startedAt = Date.now();
  while (!rig.admitted.includes(recordKey) && Date.now() - startedAt < 3_000) await delay(5);
  assert.ok(rig.admitted.includes(recordKey), `${recordKey} was not admitted; server errors: ${rig.errors.map(e => e.message).join("; ")}`);
}

async function waitForError(rig: ServedBoundRig, description: string): Promise<Error> {
  const startedAt = Date.now();
  while (rig.errors.length === 0 && Date.now() - startedAt < 3_000) await delay(5);
  assert.ok(rig.errors.length > 0, `no server error for ${description}`);
  return rig.errors[0]!;
}

test("CultMesh TS RUDP document server serves an 80 KB note put in 1 KiB fragments", async () => {
  await withServedBoundRig(0x10203060, { maxFragmentBytes: 1024, maxPendingReliablePackets: 512 }, async (rig) => {
    rig.peer.send(notePut("put-large", "note:large", 80_000));
    await waitForAdmission(rig, "note:large");
    assert.deepEqual(servedBodies(await snapshotUnderShortestId(rig, "note:large")), [["note:large", 80_000]]);
    assert.deepEqual(rig.errors, []);
  });
});

test("CultMesh TS RUDP document server refuses a put whose reply would overflow its reliable queue", async () => {
  // Eight 1 KiB fragments fit the queue, nine do not.
  const atBound = bodyLengthForReplyBytes("note:at", 8 * 1024);
  const overBound = bodyLengthForReplyBytes("note:ov", 8 * 1024 + 1);
  await withServedBoundRig(0x10203061, { maxFragmentBytes: 1024, maxPendingReliablePackets: 8 }, async (rig) => {
    // The puts carry a source the registry does not store, so only the served record is the right size.
    rig.peer.send(notePut("put-over", "note:ov", overBound, "cultmesh-ts-served-bound-client"));
    const refusal = await waitForError(rig, "the over-bound put");
    assert.ok(refusal instanceof CultMeshRudpUnservableDocumentError, refusal.message);
    assert.equal(refusal.messageId, "put-over");
    assert.equal(refusal.recordKey, "note:ov");
    assert.equal(refusal.responseBytes, 8 * 1024 + 1);
    assert.equal(refusal.fragmentCount, 9);
    assert.equal(refusal.maxFragmentCount, 8);
    assert.equal(refusal.maxPayloadBytes, undefined);
    assert.match(refusal.message, /8193 bytes in 9 fragments/);
    assert.deepEqual(rig.admitted, []);

    rig.peer.send(notePut("put-at", "note:at", atBound, "cultmesh-ts-served-bound-client"));
    await waitForAdmission(rig, "note:at");
    assert.deepEqual(servedBodies(await snapshotUnderShortestId(rig, "note:at")), [["note:at", atBound]]);
    assert.equal(rig.errors.length, 1);
  });
});

test("CultMesh TS RUDP document server answers a snapshot its reliable queue cannot take", async () => {
  // Two documents each served in exactly the eight fragments the queue holds are admitted; a
  // snapshot of both needs sixteen and cannot be queued. The peer is answered with a
  // cultnet.error.v0, not left to time out, and onError hears why.
  const atBound = bodyLengthForReplyBytes("note:q1", 8 * 1024);
  await withServedBoundRig(0x10203068, { maxFragmentBytes: 1024, maxPendingReliablePackets: 8 }, async (rig) => {
    rig.peer.send(notePut("put-q1", "note:q1", atBound));
    rig.peer.send(notePut("put-q2", "note:q2", atBound));
    await waitForAdmission(rig, "note:q1");
    await waitForAdmission(rig, "note:q2");
    assert.deepEqual(rig.errors, []);
    rig.peer.sendSnapshotRequest({ schemaVersion: "cultnet.snapshot_request.v0", messageId: "both", recordKeys: ["note:q1", "note:q2"] });
    await waitForPeerErrors(rig, 1);
    assert.equal(rig.errors.length, 1);
    assert.ok(!rig.messages.some((message) => message.schemaVersion === "cultnet.snapshot_response_raw.v0"));
  });
});

/**
 * A document server over a node that already holds `stored`, and a peer driven packet by packet
 * that acknowledges nothing, so a test fills the server's reliable queue at will.
 */
async function withRawPeerRig(
  connectionId: number,
  serverLimits: { maxFragmentBytes?: number; maxPendingReliablePackets?: number },
  stored: CultNetDocumentPutRawMessage[],
  getCache: ((cache: unknown) => unknown) | undefined,
  body: (rig: {
    errors: Error[];
    inbox: CultNetRudpPacket[];
    request: (messageId: string, recordKeys: string[]) => number[];
  }) => Promise<void>,
): Promise<void> {
  const node = await CultMesh.startNode(
    join(await mkdtemp(join(tmpdir(), "cultmesh-ts-raw-peer-")), "node.ccmp"),
    { documents: [noteDocument] },
  );
  const registry = servedBoundRegistry();
  for (const put of stored) await registry.applyRawDocumentPutMessage(node.cache, put);
  const errors: Error[] = [];
  const server = CultMesh.createRudpDocumentServer(SERVED_BOUND_SERVER, connectionId, {
    writeAuthority: new CultMeshGrantAllWrites(),
    documents: registry,
    getCache: () => (getCache ? getCache(node.cache) : node.cache) as typeof node.cache,
    bindHost: "127.0.0.1",
    bindPort: 0,
    resendDelayMs: 100_000,
    resendPollMs: 5,
    ...serverLimits,
    onError: (error) => errors.push(error),
  });
  await server.start();
  const socket = createSocket("udp4");
  try {
    await new Promise<void>((resolve) => socket.bind(0, "127.0.0.1", () => resolve()));
    const inbox: CultNetRudpPacket[] = [];
    socket.on("message", (wire) => inbox.push(decodeRudpPacket(wire)));
    const session = new CultNetRudpSession({ connectionId, initialSequence: 100, resendDelayMs: 100_000, maxPendingReliablePackets: 64 });
    const send = (packet: CultNetRudpPacket) => socket.send(encodeRudpPacket(packet), server.bind.port, "127.0.0.1");
    send(session.createConnect(0));
    const startedAt = Date.now();
    while (!inbox.some((packet) => packet.packetType === "accept") && Date.now() - startedAt < 2_000) await delay(5);
    const accept = inbox.find((packet) => packet.packetType === "accept");
    assert.ok(accept, "the server accepts the connect");
    session.receive(accept, 1);
    inbox.length = 0;
    const request = (messageId: string, recordKeys: string[]): number[] => {
      const packets = session.sendMany(
        "schema",
        encodeWireValue({ schemaVersion: "cultnet.snapshot_request.v0", messageId, recordKeys }),
        { reliable: true, ordered: true, nowMs: 2, maxFragmentBytes: 1200 },
      );
      packets.forEach(send);
      return packets.map((packet) => packet.sequence);
    };
    await body({ errors, inbox, request });
  } finally {
    socket.close();
    server.close();
  }
}

/** The refusal among `packets`: its unreliable fragments, reassembled, and the fragments. */
function refusalIn(packets: CultNetRudpPacket[]): { message: Record<string, unknown>; parts: CultNetRudpPacket[] } | undefined {
  const parts = packets
    .filter((packet) => packet.packetType === "data" && packet.channelId === "schema" && !packet.reliable)
    .sort((a, b) => (a.fragmentIndex ?? 0) - (b.fragmentIndex ?? 0));
  if (parts.length === 0) return undefined;
  const message = decodeWireValue(Buffer.concat(parts.map((part) => Buffer.from(part.payload ?? new Uint8Array())))) as Record<string, unknown>;
  return { message, parts };
}

function acknowledges(packet: CultNetRudpPacket, sequence: number): boolean {
  if (packet.ack === sequence) return true;
  for (let bit = 0; bit < 32; bit += 1) {
    if ((packet.ackMask & (1 << bit)) !== 0 && packet.ack - bit - 1 === sequence) return true;
  }
  return false;
}

test("CultMesh TS RUDP document server answers a peer whose reliable queue is full to the brim", async () => {
  // An 8-fragment reply the peer never acknowledges fills a queue of 8 exactly. The next reply
  // cannot be queued; the peer is still answered, with fixed text that takes no room in that
  // queue and acknowledges nothing the peer sent.
  const body = bodyLengthForReplyBytes("q1", 800);
  await withRawPeerRig(0x10203069, { maxFragmentBytes: 100, maxPendingReliablePackets: 8 }, [notePut("s", "q1", body)], undefined, async (rig) => {
    rig.request("0", ["q1"]);
    await delay(300);
    const first = new Set(rig.inbox.filter((packet) => packet.packetType === "data" && packet.reliable).map((packet) => packet.sequence));
    assert.equal(first.size, 8, "fixture: the first reply fills the queue exactly");
    rig.inbox.length = 0;
    const refused = rig.request("b", ["none"]);
    const startedAt = Date.now();
    while (!refusalIn(rig.inbox) && Date.now() - startedAt < 3_000) await delay(5);
    const refusal = refusalIn(rig.inbox);
    assert.ok(refusal, "the refusal reaches the peer");
    assert.deepEqual(refusal.message, cultNetTextError("the snapshot response could not be queued"));
    for (const part of refusal.parts) {
      assert.ok(refused.every((sequence) => !acknowledges(part, sequence)), `ack ${part.ack} mask ${part.ackMask}`);
    }
    assert.equal(rig.errors.length, 1);
  });
});

test("CultMesh TS RUDP document server refuses a snapshot with fixed text, never an error's message", async () => {
  // The cache the snapshot needs fails with a message a peer must not see: the peer is told
  // only that the snapshot source failed; onError keeps the detail.
  await withRawPeerRig(0x1020306a, {}, [], () => { throw new Error("no such tenant CANARY-7f3a"); }, async (rig) => {
    rig.request("0", ["q1"]);
    const startedAt = Date.now();
    while (!refusalIn(rig.inbox) && Date.now() - startedAt < 3_000) await delay(5);
    const refusal = refusalIn(rig.inbox);
    assert.ok(refusal, "the refusal reaches the peer");
    assert.deepEqual(refusal.message, cultNetTextError("the snapshot source failed"));
    assert.match(rig.errors[0]?.message ?? "", /CANARY-7f3a/);
  });
});

test("CultMesh TS RUDP document server honours maxPayloadBytes for replies and judges puts by what it would serve", async () => {
  const limit = 4_000;
  const atBound = bodyLengthForReplyBytes("note:at", limit);
  const overBound = bodyLengthForReplyBytes("note:ov", limit + 1);
  await withServedBoundRig(0x10203062, { maxFragmentBytes: 1024, maxPayloadBytes: limit }, async (rig) => {
    rig.peer.send(notePut("put-over", "note:ov", overBound));
    const refusal = await waitForError(rig, "the over-bound put");
    assert.ok(refusal instanceof CultMeshRudpUnservableDocumentError, refusal.message);
    assert.equal(refusal.responseBytes, limit + 1);
    assert.equal(refusal.maxPayloadBytes, limit);
    assert.equal(refusal.fragmentCount, 4);
    assert.deepEqual(rig.admitted, []);
    // The peer is sent the refusal, and it names sizes, never the record.
    await waitForPeerErrors(rig, 1);
    assert.ok(!refusal.message.includes("note:ov"), refusal.message);

    // A put whose own frame is over the limit only by the provenance it carries is served at the
    // bound, so it is admitted and served.
    const carried = notePut("put-at", "note:at", atBound, `runtime-${"r".repeat(200)}`);
    assert.ok(encodeWireValue(carried).byteLength > limit, "fixture: the put's frame is over the limit");
    rig.peer.send(carried);
    await waitForAdmission(rig, "note:at");
    assert.deepEqual(servedBodies(await snapshotUnderShortestId(rig, "note:at")), [["note:at", atBound]]);
    assert.equal(rig.errors.length, 1);

    // A record key longer than the limit: the refusal is still small enough to reach the peer.
    const longKey = `note:${"k".repeat(2 * limit)}`;
    rig.peer.send(notePut("put-long-key", longKey, 10));
    await waitForPeerErrors(rig, 2);
    assert.ok(rig.errors[1] instanceof CultMeshRudpUnservableDocumentError, rig.errors[1]!.message);
    assert.equal(rig.errors.length, 2, "the refusal itself was sent");
    assert.deepEqual(rig.admitted, ["note:at"]);

    // Two servable documents make a reply over the limit: it is not sent, and onError hears why.
    rig.peer.send(notePut("put-a2", "note:a2", atBound));
    await waitForAdmission(rig, "note:a2");
    rig.peer.sendSnapshotRequest({ schemaVersion: "cultnet.snapshot_request.v0", messageId: "0", recordKeys: ["note:at", "note:a2"] });
    const replyStartedAt = Date.now();
    while (rig.errors.length < 3 && Date.now() - replyStartedAt < 3_000) await delay(5);
    assert.equal(rig.errors.length, 3);
    assert.match(rig.errors[2]!.message, /reply cultnet\.snapshot_response_raw\.v0 is \d+ bytes; maxPayloadBytes is 4000/);
  });
});

test("CultMesh TS RUDP document server admits a put served at the bound, whatever receipt its handler returns", async () => {
  // These puts keep a short storedAt, so the receipt echoing one is larger than its served reply,
  // and over the limit. Admission sizes only the served reply: exactly at the limit is admitted
  // with or without a receipt, one byte over is refused. An echoed receipt that cannot be sent
  // goes the way of any unsendable receipt: the put is stored and the peer is told.
  const limit = 4_000;
  const put = (messageId: string, recordKey: string, body: number) =>
    notePut(messageId, recordKey, body, undefined, RECEIPT_STORED_AT);
  const bodyServedAt = (messageId: string, recordKey: string, bytes: number): number => {
    const probe = 2_000;
    const length = probe + bytes - servedAloneBytes(put(messageId, recordKey, probe));
    assert.equal(servedAloneBytes(put(messageId, recordKey, length)), bytes, "fixture: reply size is linear in the body");
    assert.ok(echoReceiptBytes(put(messageId, recordKey, length)) > limit, "fixture: the echoed receipt is over the limit");
    return length;
  };
  const atBound = bodyServedAt("put-at", "note:at", limit);
  const overBound = bodyServedAt("put-ov", "note:ov", limit + 1);
  for (const [connectionId, receipt] of [[0x10203066, undefined], [0x10203067, "echo"]] as const) {
    await withServedBoundRig(connectionId, { maxFragmentBytes: 1024, maxPayloadBytes: limit }, async (rig) => {
      rig.peer.send(put("put-at", "note:at", atBound));
      await waitForAdmission(rig, "note:at");
      if (receipt === "echo") {
        const failure = await waitForError(rig, "the echoed receipt");
        assert.match(failure.message, /reply cultnet\.document_put_raw\.v0 is \d+ bytes; maxPayloadBytes is 4000/);
        await waitForPeerErrors(rig, 1);
        assert.ok(!rig.messages.some(isDocumentPut));
      }
      assert.deepEqual(servedBodies(await snapshotUnderShortestId(rig, "note:at")), [["note:at", atBound]]);
      const errorsBefore = rig.errors.length;
      assert.equal(errorsBefore, receipt === "echo" ? 1 : 0, rig.errors.map((error) => error.message).join("; "));

      rig.peer.send(put("put-ov", "note:ov", overBound));
      const startedAt = Date.now();
      while (rig.errors.length === errorsBefore && Date.now() - startedAt < 3_000) await delay(5);
      const refusal = rig.errors[errorsBefore];
      assert.ok(refusal instanceof CultMeshRudpUnservableDocumentError, refusal?.message);
      assert.equal(refusal.responseBytes, limit + 1);
      assert.deepEqual(rig.admitted, ["note:at"]);
    }, receipt ? { receipt } : {});
  }
});

test("CultMesh TS RUDP document server tells the peer when a stored put's receipt cannot be sent", async () => {
  // A handler whose receipt is larger than maxPayloadBytes: admission does not size receipts, so
  // the put is stored, the receipt cannot be sent, and the peer hears that it is not coming.
  const limit = 4_000;
  const small = bodyLengthForReplyBytes("note:small", 1_000);
  await withServedBoundRig(0x10203064, { maxFragmentBytes: 1024, maxPayloadBytes: limit }, async (rig) => {
    rig.peer.send(notePut("put-small", "note:small", small));
    await waitForAdmission(rig, "note:small");
    await waitForPeerErrors(rig, 1);
    assert.equal(rig.errors.length, 1);
    assert.match(rig.errors[0]!.message, /reply cultnet\.document_put_raw\.v0 is \d+ bytes; maxPayloadBytes is 4000/);
    assert.ok(!rig.messages.some(isDocumentPut));
    assert.deepEqual(servedBodies(await snapshotUnderShortestId(rig, "note:small")), [["note:small", small]]);
  }, { receipt: "oversized" });
});

function isDocumentPut(message: CultNetMessage): boolean {
  return message.schemaVersion === "cultnet.document_put_raw.v0";
}

/**
 * Waits until the peer has been sent `count` cultnet.error.v0 replies. A TypeScript peer cannot
 * yet parse the two-key error this server sends (docs/cultnet-error-contract-cut.md:
 * "TypeScript cannot parse the errors TypeScript sends"),
 * so each arrives as an unparsed cultnet.error.v0 frame; its text is asserted through onError.
 */
async function waitForPeerErrors(rig: ServedBoundRig, count: number): Promise<void> {
  const errors = () => rig.unparsed.filter((error) => /cultnet\.error\.v0/.test(error.message)).length
    + rig.messages.filter((message) => message.schemaVersion === "cultnet.error.v0").length;
  const startedAt = Date.now();
  while (errors() < count && Date.now() - startedAt < 3_000) await delay(5);
  assert.equal(errors(), count, `peer errors: ${rig.unparsed.map((error) => error.message).join("; ")}`);
}

function delay(milliseconds: number): Promise<void> {
  return new Promise(resolve => setTimeout(resolve, milliseconds));
}
