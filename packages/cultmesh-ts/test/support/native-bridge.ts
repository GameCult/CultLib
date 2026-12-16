// Shared by every QUIC test file that skips instead of failing when no native
// runtime is present: resolves CULTMESH_QUIC_NATIVE_DIR when set or the
// package's committed native/<platform>-<arch> fallback, checking for the
// single cultnet_quic native library.

import { existsSync } from "node:fs";
import { join } from "node:path";

export function nativeBridgeAvailable(): boolean {
  const dir =
    process.env.CULTMESH_QUIC_NATIVE_DIR && process.env.CULTMESH_QUIC_NATIVE_DIR.length > 0
      ? process.env.CULTMESH_QUIC_NATIVE_DIR
      : join(__dirname, "..", "..", "..", "native", `${process.platform}-${process.arch}`);
  const fileName = process.platform === "win32" ? "cultnet_quic.dll" : "libcultnet_quic.so";
  return existsSync(join(dir, fileName));
}
