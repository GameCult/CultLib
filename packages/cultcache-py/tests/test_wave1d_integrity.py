from __future__ import annotations

import errno
import os
import sys
import tempfile
import threading
import time
import unittest
from pathlib import Path
from unittest import mock

import msgpack

from cultcache_py import (
    CultCache,
    CultCacheEnvelope,
    SingleFileMessagePackBackingStore,
    database_entry_field,
    define_database_entry_type,
    define_document_type,
    leaves as t,
)
from cultcache_py.stores import StoreUnreadableError, store_write_lock


class Wave1dIntegrityTests(unittest.TestCase):
    def test_windows_lock_waits_on_sharing_and_access_errors_and_reraises_fatal_os_errors(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            store_path = Path(tmp) / "locked.cc"
            lock_path = Path(tmp) / "locked.cc.lock"

            # 1. Windows PermissionError with winerror 5, 32, 33 retries cleanly until released.
            for winerr in (5, 32, 33):
                calls = 0

                def flaky_open(*args, **kwargs):
                    nonlocal calls
                    calls += 1
                    if calls < 3:
                        err = PermissionError(errno.EACCES, "busy")
                        err.winerror = winerr
                        raise err
                    return 99

                with mock.patch("cultcache_py.stores.sys.platform", "win32"), \
                     mock.patch.dict("sys.modules", {"msvcrt": mock.MagicMock(get_osfhandle=lambda fd: 1)}), \
                     mock.patch("ctypes.WinDLL") as windll, \
                     mock.patch("os.open", side_effect=flaky_open), \
                     mock.patch("os.close"):
                    windll.return_value.LockFileEx.return_value = 1
                    with store_write_lock(store_path, timeout=2.0):
                        pass
                self.assertEqual(calls, 3, f"expected retry for winerror {winerr}")

            # 2. Fatal Windows error (e.g. winerror 6 ERROR_INVALID_HANDLE) raises immediately, never spinning 30s.
            fatal = OSError(errno.EBADF, "bad handle")
            fatal.winerror = 6
            started = time.monotonic()
            with mock.patch("cultcache_py.stores.sys.platform", "win32"), \
                 mock.patch("os.open", side_effect=fatal):
                with self.assertRaises(OSError):
                    with store_write_lock(store_path, timeout=30.0):
                        pass
            self.assertLess(time.monotonic() - started, 1.0)

            # 3. Fatal Unix error (ENOLCK / EIO / EBADF) raises immediately without spinning 30s.
            with mock.patch("cultcache_py.stores.sys.platform", "linux"), \
                 mock.patch.dict("sys.modules", {"fcntl": mock.MagicMock(LOCK_EX=2, LOCK_NB=4, flock=mock.MagicMock(side_effect=OSError(errno.ENOLCK, "no locks")))}), \
                 mock.patch("os.open", return_value=99), \
                 mock.patch("os.close"):
                started = time.monotonic()
                with self.assertRaises(OSError) as ctx:
                    with store_write_lock(store_path, timeout=30.0):
                        pass
                self.assertEqual(ctx.exception.errno, errno.ENOLCK)
                self.assertLess(time.monotonic() - started, 1.0)

            # 4. Real Windows exclusive FileShare.None contention test when running on Windows.
            if sys.platform == "win32":
                import ctypes
                from ctypes import wintypes

                kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
                kernel32.CreateFileW.argtypes = [
                    wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD,
                    ctypes.c_void_p, wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE,
                ]
                kernel32.CreateFileW.restype = wintypes.HANDLE
                kernel32.CloseHandle.argtypes = [wintypes.HANDLE]

                GENERIC_READ_WRITE = 0x80000000 | 0x40000000
                OPEN_ALWAYS = 4
                FILE_ATTRIBUTE_NORMAL = 0x80
                handle = kernel32.CreateFileW(str(lock_path), GENERIC_READ_WRITE, 0, None, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, None)
                self.assertNotEqual(handle, wintypes.HANDLE(-1).value)

                released = threading.Event()
                acquired = threading.Event()

                def release_later() -> None:
                    time.sleep(0.15)
                    kernel32.CloseHandle(handle)
                    released.set()

                releaser = threading.Thread(target=release_later)
                releaser.start()
                try:
                    with store_write_lock(store_path, timeout=2.0):
                        self.assertTrue(released.is_set())
                        acquired.set()
                finally:
                    releaser.join()
                self.assertTrue(acquired.is_set())

    def test_missing_required_slot_without_default_raises_decode_error(self) -> None:
        doc = define_database_entry_type(
            "tests.required_slot",
            [
                database_entry_field("a", 0, codec=t.string),
                database_entry_field("b", 1, codec=t.int32),  # no default -> required
            ],
        )
        short_payload = msgpack.packb(["only-a"], use_bin_type=True)
        with self.assertRaisesRegex(ValueError, "missing and declares no default"):
            doc.decode_payload(short_payload)

    def test_any_leaf_rejects_cyclic_and_too_deep_structures_while_allowing_dags(self) -> None:
        cyclic_list: list[object] = []
        cyclic_list.append(cyclic_list)
        with self.assertRaisesRegex(ValueError, "cyclic"):
            t.any.encode(cyclic_list)

        cyclic_dict: dict[str, object] = {}
        cyclic_dict["self"] = cyclic_dict
        with self.assertRaisesRegex(ValueError, "cyclic"):
            t.any.encode(cyclic_dict)

        deep: object = "leaf"
        for _ in range(260):
            deep = [deep]
        with self.assertRaisesRegex(ValueError, "deeper than 256"):
            t.any.encode(deep)

        shared = [1, 2]
        dag = {"left": shared, "right": shared}
        self.assertEqual(t.any.encode(dag), dag)

    def test_bool_catalog_slot_key_is_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "bool-slot.cc"
            bad_member = [True, "Name", "System.String", False, False, None, False, None]
            catalog_entry = ["tests.item", "tests.item", "tests.item.v1", "h", "", ["tests.item"], [bad_member]]
            path.write_bytes(msgpack.packb(["cultcache.store.v1", [catalog_entry], []], use_bin_type=True))

            store = SingleFileMessagePackBackingStore(path)
            with self.assertRaises(StoreUnreadableError) as ctx:
                store.pull_all()
            self.assertIn("invalid slot", str(ctx.exception.__cause__))

    def test_store_header_version_stamp_checked_before_unpacking_body(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "future.cc"
            # Header is cultcache.store.v99, body contains an invalid MessagePack ext/unhashable nil map key
            # that _unpack_tree would fail on if called first.
            header = msgpack.packb("cultcache.store.v99", use_bin_type=True)
            unpacked_poison_body = b"\x81\xc0\x01"  # {nil: 1} map with nil key
            corrupt_store = b"\x93" + header + unpacked_poison_body + b"\x90"
            path.write_bytes(corrupt_store)

            store = SingleFileMessagePackBackingStore(path)
            with self.assertRaises(StoreUnreadableError) as ctx:
                store.pull_all()
            self.assertIn("cultcache.store.v99", str(ctx.exception))
            self.assertIn("not one this runtime reads", str(ctx.exception))

    def test_put_envelopes_retires_legacy_global_and_empty_batch_preserves_it(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            settings = define_document_type("settings", global_document=True)
            path = Path(tmp) / "legacy-global.cc"
            seed = SingleFileMessagePackBackingStore(path)
            seed.push(CultCacheEnvelope.create(key="legacy-key", type="settings", payload=settings.encode_payload({"theme": "old"})))

            cache = CultCache.builder().register_document_type(settings).add_generic_store(
                SingleFileMessagePackBackingStore(path)
            ).build()
            cache.pull_all_backing_stores()

            # Empty batch must NOT delete the legacy key.
            self.assertEqual(cache.put_envelopes(settings, []), [])
            self.assertEqual([e.key for e in SingleFileMessagePackBackingStore(path).pull_all()], ["legacy-key"])

            # Non-empty batch write at GLOBAL_KEY retires the legacy global key.
            new_env = CultCacheEnvelope.create(
                key=CultCache.GLOBAL_KEY,
                type="settings",
                payload=settings.encode_payload({"theme": "new"}),
            )
            vals = cache.put_envelopes(settings, [new_env])
            self.assertEqual(vals, [{"theme": "new"}])
            self.assertEqual([e.key for e in SingleFileMessagePackBackingStore(path).pull_all()], [CultCache.GLOBAL_KEY])
            self.assertEqual(cache.get_global(settings), {"theme": "new"})


if __name__ == "__main__":
    unittest.main()
