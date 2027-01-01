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
