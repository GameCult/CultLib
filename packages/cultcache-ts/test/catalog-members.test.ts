import assert from "node:assert/strict";
import { existsSync, readFileSync } from "node:fs";
import { dirname, join, resolve } from "node:path";
import { test } from "node:test";

import { readSingleFileStore } from "../src/single-file-messagepack-backing-store";

// tests/vectors/catalog-members (variants:ruling:rs-catalog-member-rows-every-member): one record in two stores. The C# reference's
// publishes a catalog row for each of the 29 members, every one of which members.json spells; the one cultcache-rs wrote before it
// wrote member rows publishes members []. A reader takes both and pulls the one record m:1.

function findVectors(from: string): string {
  for (let dir = from; ; dir = dirname(dir)) {
    if (existsSync(join(dir, "tests", "vectors", "catalog-members"))) return join(dir, "tests", "vectors", "catalog-members");
    if (resolve(dir, "..") === dir) throw new Error("tests/vectors/catalog-members not found above the test.");
  }
}
const vectors = findVectors(__dirname);

// [slot, member, typeName, isReference, isMany, targetSchemaName, isName, indexAlias]
const table = JSON.parse(readFileSync(join(vectors, "members.json"), "utf8")) as unknown[][];

test("the C# written store publishes every row of the shared table and one record m:1", () => {
  const { envelopes } = readSingleFileStore(join(vectors, "csharp-members-store.cc"));
  assert.deepEqual(envelopes.map((envelope) => envelope.key), ["m:1"]);
  const entry = envelopes[0].catalogEntry;
  assert.equal(entry?.schemaName, "tests.catalog_members");
  assert.equal(table.length, 29);
  const rows = (entry?.members ?? []).map((member) => [
    member.slot,
    member.memberName,
    member.typeName,
    member.isReference ?? false,
    member.isMany ?? false,
    member.targetSchemaName ?? null,
    member.isName ?? false,
    member.indexAlias ?? null,
  ]);
  assert.deepEqual(rows, table);
});

test("the Rust written store publishes members [] for tests.catalog_members and one record m:1", () => {
  const { envelopes } = readSingleFileStore(join(vectors, "rust-members-empty-store.cc"));
  assert.deepEqual(envelopes.map((envelope) => envelope.key), ["m:1"]);
  assert.equal(envelopes[0].catalogEntry?.schemaName, "tests.catalog_members");
  assert.deepEqual(envelopes[0].catalogEntry?.members ?? [], []);
});

test("the Rust written store with member rows publishes every row of the shared table and one record m:1", () => {
  const { envelopes } = readSingleFileStore(join(vectors, "rust-members-store.cc"));
  assert.deepEqual(envelopes.map((envelope) => envelope.key), ["m:1"]);
  const entry = envelopes[0].catalogEntry;
  assert.equal(entry?.schemaName, "tests.catalog_members");
  const rows = (entry?.members ?? []).map((member) => [
    member.slot,
    member.memberName,
    member.typeName,
    member.isReference ?? false,
    member.isMany ?? false,
    member.targetSchemaName ?? null,
    member.isName ?? false,
    member.indexAlias ?? null,
  ]);
  assert.deepEqual(rows, table);
});
