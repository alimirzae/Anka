"""Additional publication-revocation regression tests using production edition SQL."""
from pathlib import Path
import re
import sqlite3
import unittest

source = (Path(__file__).resolve().parents[1] / "AnkaAccountService.cs").read_text(encoding="utf-8")
section = source.split("public async Task<IReadOnlyList<AnkaEditionInfo>> OtherEditionsAsync(", 1)[1].split("public async Task<bool> LinkEditionAsync(", 1)[0]
match = re.search(r'cmd\.CommandText="""(.*?)""";', section, re.S)
if not match:
    raise AssertionError("OtherEditionsAsync SQL missing")
SQL = match.group(1)

class EditionRevocationRuntimeTests(unittest.TestCase):
    def setUp(self):
        self.db = sqlite3.connect(":memory:")
        self.db.executescript("""
            CREATE TABLE books(id TEXT PRIMARY KEY,title TEXT);
            CREATE TABLE anka_editions(book_id TEXT PRIMARY KEY,work_id TEXT,
                language TEXT,content_status TEXT,translator TEXT,publisher_name TEXT);
            CREATE TABLE anka_users(id TEXT PRIMARY KEY,role TEXT,disabled INTEGER);
            CREATE TABLE anka_publisher_requests(user_id TEXT,state TEXT);
            CREATE TABLE anka_book_moderation(book_id TEXT PRIMARY KEY,state TEXT,uploader_id TEXT);
            INSERT INTO anka_users VALUES ('p1','Publisher',0),('p2','Publisher',0);
            INSERT INTO anka_publisher_requests VALUES ('p1','approved'),('p2','approved');
            INSERT INTO books VALUES ('az','AZ'),('tr','TR'),('legacy','Legacy'),('other','Other');
            INSERT INTO anka_editions VALUES
                ('az','work','az-Arab','complete','',''),
                ('tr','work','tr','complete','',''),
                ('legacy','work','en','complete','',''),
                ('other','another','en','complete','','');
            INSERT INTO anka_book_moderation VALUES ('az','approved','p1'),('tr','approved','p2');
        """)

    def tearDown(self):
        self.db.close()

    def visible(self, book):
        return [row[0] for row in self.db.execute(SQL, {"id": book})]

    def test_revoked_edition_disappears_and_restores_only_on_approval(self):
        self.assertEqual(self.visible("az"), ["az", "tr", "legacy"])
        self.db.execute("UPDATE anka_book_moderation SET state='rejected' WHERE book_id='tr'")
        self.assertEqual(self.visible("az"), ["az", "legacy"])
        self.db.execute("UPDATE anka_book_moderation SET state='pending' WHERE book_id='tr'")
        self.assertEqual(self.visible("az"), ["az", "legacy"])
        self.db.execute("UPDATE anka_book_moderation SET state='approved' WHERE book_id='tr'")
        self.assertEqual(self.visible("az"), ["az", "tr", "legacy"])

    def test_revoked_source_cannot_list_approved_siblings(self):
        self.db.execute("UPDATE anka_book_moderation SET state='rejected' WHERE book_id='az'")
        self.assertEqual(self.visible("az"), [])
        self.assertEqual(self.visible("tr"), ["tr", "legacy"])

    def test_publisher_revocation_blocks_source_and_sibling(self):
        self.db.execute("UPDATE anka_publisher_requests SET state='rejected' WHERE user_id='p2'")
        self.assertEqual(self.visible("az"), ["az", "legacy"])
        self.assertEqual(self.visible("tr"), [])
        self.db.execute("UPDATE anka_publisher_requests SET state='approved' WHERE user_id='p2'")
        self.assertEqual(self.visible("az"), ["az", "tr", "legacy"])

    def test_edition_lookup_is_parameterized(self):
        self.assertEqual(self.visible("az' OR 1=1 --"), [])
        self.assertEqual(self.visible("unknown"), [])

if __name__ == "__main__":
    unittest.main()
