import assert from "node:assert/strict";
import { test } from "node:test";

import { codecs } from "../src";
import { readWire } from "../src/wire";

test("readWire rejects invalid UTF-8 sequences instead of substituting U+FFFD", () => {
  // fixstr(2) containing invalid UTF-8 bytes 0xff 0xfe
  const invalidUtf8 = new Uint8Array([0xa2, 0xff, 0xfe]);
  assert.throws(() => readWire(invalidUtf8), (error: unknown) => error instanceof TypeError);

  // Also test via codecs.string inside a slot record
  const rec = codecs.slots<{ name: string }>({
    0: ["name", codecs.string],
  });
  const payload = new Uint8Array([0x91, 0xa2, 0xff, 0xfe]);
  assert.throws(() => rec.decode(readWire(payload)), (error: unknown) => error instanceof TypeError);
});

test("codecs.slots decode defines __proto__ as an own data property without prototype pollution", () => {
  const inner = codecs.slots<{ polluted: boolean }>({
    0: ["polluted", codecs.boolean],
  });
  const rec = codecs.slots<{ __proto__: { polluted: boolean }; normal: string }>({
    0: ["__proto__", inner],
    1: ["normal", codecs.string],
  });

  const raw = [[true], "ok"];
  const decoded = rec.decode(raw) as Record<string, unknown>;

  assert.equal(Object.getPrototypeOf(decoded), Object.prototype);
  assert.equal(Object.prototype.hasOwnProperty.call(decoded, "__proto__"), true);
  assert.deepEqual(Object.getOwnPropertyDescriptor(decoded, "__proto__")?.value, { polluted: true });
  assert.equal(({} as { polluted?: boolean }).polluted, undefined);
  assert.equal((decoded as { polluted?: boolean }).polluted, undefined);
  assert.equal(decoded.normal, "ok");
});

test("codecs.slots rejects null on present(...) non-optional reference slots on encode and decode", () => {
  const inner = codecs.slots<{ tag: string }>({
    0: ["tag", codecs.present(codecs.string)],
  });
  const choice = codecs.union<{ kind: "A" }>("Choice", {
    0: ["A", codecs.unit],
  });
  const rec = codecs.slots<{
    path: string;
    items: string[];
    nested: { tag: string };
    choice: { kind: "A" };
    lazyPath: string;
    legacyOpt: string | null;
  }>({
    0: ["path", codecs.present(codecs.string)],
    1: ["items", codecs.present(codecs.list(codecs.string))],
    2: ["nested", codecs.present(inner)],
    3: ["choice", codecs.present(choice)],
    4: ["lazyPath", codecs.lazy(() => codecs.present(codecs.string))],
    5: ["legacyOpt", codecs.string],
  });

  const valid = {
    path: "a/b",
    items: ["x"],
    nested: { tag: "t" },
    choice: { kind: "A" as const },
    lazyPath: "z",
    legacyOpt: null,
  };
  assert.deepEqual(rec.decode(rec.encode(valid)), valid);

  assert.throws(() => rec.encode({ ...valid, path: null as unknown as string }), /path \(slot 0\): expected a present value, found nil/);
  assert.throws(() => rec.encode({ ...valid, items: null as unknown as string[] }), /items \(slot 1\): expected a present value, found nil/);
  assert.throws(() => rec.encode({ ...valid, nested: null as unknown as { tag: string } }), /nested \(slot 2\): expected a present value, found nil/);
  assert.throws(() => rec.encode({ ...valid, choice: null as unknown as { kind: "A" } }), /choice \(slot 3\): expected a present value, found nil/);
  assert.throws(() => rec.encode({ ...valid, lazyPath: null as unknown as string }), /lazyPath \(slot 4\): expected a present value, found nil/);

  assert.throws(() => rec.decode([null, ["x"], ["t"], [0, []], "z", null]), /path \(slot 0\): expected a present value, found nil/);
  assert.throws(() => rec.decode(["a/b", null, ["t"], [0, []], "z", null]), /items \(slot 1\): expected a present value, found nil/);
  assert.throws(() => rec.decode(["a/b", ["x"], null, [0, []], "z", null]), /nested \(slot 2\): expected a present value, found nil/);
  assert.throws(() => rec.decode(["a/b", ["x"], ["t"], null, "z", null]), /choice \(slot 3\): expected a present value, found nil/);
  assert.throws(() => rec.decode(["a/b", ["x"], ["t"], [0, []], null, null]), /lazyPath \(slot 4\): expected a present value, found nil/);
});
