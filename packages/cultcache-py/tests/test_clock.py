from __future__ import annotations

import shutil
import tempfile
import unittest
from dataclasses import asdict, dataclass
from datetime import datetime, timedelta, timezone
from pathlib import Path

from cultcache_py import CultCache, SingleFileMessagePackBackingStore, define_document_type
from cultcache_py.stores import stored_at_over


@dataclass
class Settings:
    theme: str
    retries: int


settings_doc = define_document_type("settings", encode=asdict, decode=lambda raw: Settings(**raw))
PINNED = datetime(2026, 3, 4, 5, 6, 7, tzinfo=timezone.utc)


class CacheClockTests(unittest.TestCase):
    def setUp(self) -> None:
        self.dir = Path(tempfile.mkdtemp())
        self.addCleanup(shutil.rmtree, self.dir, ignore_errors=True)

    def pinned_cache(self, name: str, clock=lambda: PINNED, *, store: bool = True) -> CultCache:
        builder = CultCache.builder().register_document_type(settings_doc).with_clock(clock)
        if store:
            builder.add_generic_store(SingleFileMessagePackBackingStore(self.dir / name))
        cache = builder.build()
        cache.pull_all_backing_stores()
        return cache

    def test_a_cache_with_no_clock_stamps_near_now(self) -> None:
        cache = CultCache.builder().register_document_type(settings_doc).build()
        cache.put(settings_doc, "app", Settings("green", 1))
        stamped = datetime.fromisoformat(cache.get_envelope(settings_doc, "app").stored_at)
        self.assertLess(abs((datetime.now(timezone.utc) - stamped).total_seconds()), 5)

    def test_two_replays_with_a_pinned_clock_write_identical_bytes(self) -> None:
        for name in ("a.cc", "b.cc"):
            cache = self.pinned_cache(name)
            cache.put(settings_doc, "app", Settings("green", 1))
            cache.put(settings_doc, "app", Settings("blue", 2))
            cache.put(settings_doc, "other", Settings("green", 1))
        self.assertEqual((self.dir / "a.cc").read_bytes(), (self.dir / "b.cc").read_bytes())

    def test_a_pinned_clock_still_stamps_a_replacing_write_later(self) -> None:
        cache = self.pinned_cache("later.cc")
        cache.put(settings_doc, "app", Settings("green", 1))
        self.assertEqual(cache.get_envelope(settings_doc, "app").stored_at, "2026-03-04T05:06:07+00:00")
        cache.put(settings_doc, "app", Settings("blue", 2))
        self.assertEqual(cache.get_envelope(settings_doc, "app").stored_at, "2026-03-04T05:06:07.000001+00:00")

    def test_the_clock_property_is_settable_and_every_write_reads_it(self) -> None:
        cache = self.pinned_cache("set.cc")
        cache.clock = lambda: datetime(2030, 1, 1, tzinfo=timezone.utc)
        cache.put(settings_doc, "app", Settings("green", 1))
        self.assertEqual(cache.get_envelope(settings_doc, "app").stored_at, "2030-01-01T00:00:00+00:00")

    def test_a_non_utc_clock_stamps_in_utc(self) -> None:
        cache = self.pinned_cache("zone.cc", lambda: datetime(2026, 3, 4, 5, 6, 7, tzinfo=timezone(timedelta(hours=5))))
        cache.put(settings_doc, "app", Settings("green", 1))
        self.assertEqual(cache.get_envelope(settings_doc, "app").stored_at, "2026-03-04T00:06:07+00:00")
        self.assertEqual(cache.now_stamp(), "2026-03-04T00:06:07+00:00")

    def test_a_store_less_replacing_write_keeps_the_stamp_it_was_given(self) -> None:
        cache = self.pinned_cache("none", store=False)
        cache.put(settings_doc, "app", Settings("green", 1))
        cache.put(settings_doc, "app", Settings("blue", 2))
        self.assertEqual(cache.get_envelope(settings_doc, "app").stored_at, "2026-03-04T05:06:07+00:00")

    def test_a_restamp_reads_no_clock(self) -> None:
        # stored_at_over takes no clock: the staged stamp when later, else the replaced stamp plus a microsecond.
        self.assertEqual(stored_at_over("2000-01-01T00:00:00Z", "2001-01-01T00:00:00Z"), "2001-01-01T00:00:00.000001+00:00")
        self.assertEqual(stored_at_over("2100-01-01T00:00:00Z", "2099-01-01T00:00:00Z"), "2100-01-01T00:00:00Z")


if __name__ == "__main__":
    unittest.main()
