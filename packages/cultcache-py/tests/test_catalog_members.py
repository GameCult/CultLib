from __future__ import annotations

import json
import shutil
import tempfile
import unittest
from pathlib import Path

from cultcache_py import SingleFileMessagePackBackingStore

# tests/vectors/catalog-members (variants:ruling:rs-catalog-member-rows-every-member): one record in two stores. The C# reference's
# publishes a catalog row for each of the 29 members, every one of which members.json spells; the one cultcache-rs wrote before it
# wrote member rows publishes members []. A reader takes both and pulls the one record m:1.
VECTORS = Path(__file__).resolve().parents[3] / "tests" / "vectors" / "catalog-members"

# [slot, member, typeName, isReference, isMany, targetSchemaName, isName, indexAlias]
TABLE = json.loads((VECTORS / "members.json").read_text(encoding="utf-8"))


def pull(name: str):
    directory = Path(tempfile.mkdtemp())
    copy = directory / "store.cc"
    shutil.copyfile(VECTORS / name, copy)
    try:
        return SingleFileMessagePackBackingStore(copy).pull_all()
    finally:
        shutil.rmtree(directory, ignore_errors=True)


class CatalogMembersVectorTests(unittest.TestCase):
    def test_the_csharp_written_store_publishes_every_row_of_the_shared_table(self) -> None:
        envelopes = pull("csharp-members-store.cc")
        self.assertEqual([envelope.key for envelope in envelopes], ["m:1"])
        entry = envelopes[0].catalog_entry
        self.assertEqual(entry.schema_name, "tests.catalog_members")
        self.assertEqual(len(TABLE), 29)
        rows = [
            [m.slot, m.member_name, m.type_name, m.is_reference, m.is_many, m.target_schema_name, m.is_name, m.index_alias]
            for m in entry.members
        ]
        self.assertEqual(rows, TABLE)

    def test_the_rust_written_store_publishes_no_members_and_one_record(self) -> None:
        envelopes = pull("rust-members-empty-store.cc")
        self.assertEqual([envelope.key for envelope in envelopes], ["m:1"])
        self.assertEqual(envelopes[0].catalog_entry.schema_name, "tests.catalog_members")
        self.assertEqual(tuple(envelopes[0].catalog_entry.members), ())

    def test_the_rust_written_store_with_member_rows_publishes_every_row_of_the_shared_table(self) -> None:
        envelopes = pull("rust-members-store.cc")
        self.assertEqual([envelope.key for envelope in envelopes], ["m:1"])
        entry = envelopes[0].catalog_entry
        self.assertEqual(entry.schema_name, "tests.catalog_members")
        rows = [
            [m.slot, m.member_name, m.type_name, m.is_reference, m.is_many, m.target_schema_name, m.is_name, m.index_alias]
            for m in entry.members
        ]
        self.assertEqual(rows, TABLE)


if __name__ == "__main__":
    unittest.main()
