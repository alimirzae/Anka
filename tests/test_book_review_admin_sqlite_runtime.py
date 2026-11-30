"""Runtime SQLite regression tests for admin-only book moderation.

The SQL is extracted from the production service. All fixtures are in-memory;
no deployed SQLite database or real EPUB file is accessed.
"""
import pathlib
import re
import sqlite3
import unittest

SOURCE = pathlib.Path(__file__).resolve().parents[1] / "AnkaAccountService.cs"


def review_sql():
    source = SOURCE.read_text(encoding="utf-8")
    match = re.search(
        r"public async Task<bool> ReviewBookAsync\(.*?cmd\.CommandText=\"([^\"]+)\";",
        source,
        re.S,
    )
    if not match:
        raise AssertionError("ReviewBookAsync SQL not found")
    return match.group(1)


class BookReviewAuthorizationTests(unittest.TestCase):
    def setUp(self):
        self.db = sqlite3.connect(":memory:")
        self.db.executescript("""
            CREATE TABLE books(id TEXT PRIMARY KEY);
            INSERT INTO books(id) VALUES ('pending'),('approved'),('rejected'),('no_rights'),('no_uploader');
            CREATE TABLE anka_users(id TEXT PRIMARY KEY, role TEXT NOT NULL,
                                    disabled INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE anka_publisher_requests(user_id TEXT PRIMARY KEY, state TEXT NOT NULL);
            INSERT INTO anka_publisher_requests VALUES ('publisher','approved');
            CREATE TABLE anka_book_moderation(
                book_id TEXT PRIMARY KEY, state TEXT NOT NULL,
                rights_statement TEXT, uploader_id TEXT,
                reviewed_by TEXT, reviewed_utc TEXT);
            CREATE TABLE anka_book_rights_evidence(
                id TEXT PRIMARY KEY, book_id TEXT NOT NULL,
                uploader_id TEXT NOT NULL, pdf_bytes BLOB NOT NULL,
                created_utc TEXT NOT NULL);
            INSERT INTO anka_book_rights_evidence VALUES
                ('e1','pending','publisher',X'255044462D74657374','now'),
                ('e2','no_rights','publisher',X'255044462D74657374','now'),
                ('e3','no_uploader','missing',X'255044462D74657374','now');
            INSERT INTO anka_users(id,role,disabled) VALUES
                ('admin','Admin',0),('second_admin','Admin',0),('disabled_admin','Admin',1),
                ('reader','Reader',0),('publisher','Publisher',0);
            INSERT INTO anka_book_moderation(book_id,state,rights_statement,uploader_id) VALUES
                ('pending','pending','Licensed by the copyright holder','publisher'),
                ('approved','approved','Licensed by the copyright holder','publisher'),
                ('rejected','rejected','Licensed by the copyright holder','publisher'),
                ('no_rights','pending',NULL,'publisher'),
                ('no_uploader','pending','Licensed by the copyright holder','missing');
        """)
        self.sql = review_sql()

    def tearDown(self):
        self.db.close()

    def review(self, book, reviewer, state="approved"):
        return self.db.execute(
            self.sql, {"id": book, "reviewer": reviewer, "state": state}
        ).rowcount

    def state(self, book):
        return self.db.execute(
            "SELECT state,reviewed_by FROM anka_book_moderation WHERE book_id=?",
            (book,),
        ).fetchone()

    def test_active_admin_can_approve_pending(self):
        self.assertEqual(1, self.review("pending", "admin"))
        self.assertEqual(("approved", "admin"), self.state("pending"))

    def test_active_admin_can_reject_pending(self):
        self.assertEqual(1, self.review("pending", "admin", "rejected"))
        self.assertEqual(("rejected", "admin"), self.state("pending"))

    def test_non_admin_disabled_admin_and_unknown_user_denied(self):
        for reviewer in ("reader", "publisher", "disabled_admin", "missing"):
            with self.subTest(reviewer=reviewer):
                self.assertEqual(0, self.review("pending", reviewer))
                self.assertEqual(("pending", None), self.state("pending"))

    def test_approval_requires_rights_and_active_uploader(self):
        for book in ('no_rights', 'no_uploader'):
            with self.subTest(book=book):
                self.assertEqual(0, self.review(book, 'admin'))
                self.assertEqual(('pending', None), self.state(book))

    def test_approval_requires_matching_evidence(self):
        self.db.execute("DELETE FROM anka_book_rights_evidence WHERE book_id='pending'")
        self.assertEqual(0, self.review("pending", "admin"))
        self.db.execute("INSERT INTO anka_book_rights_evidence VALUES(?,?,?,?,?)",
                        ("foreign", "pending", "reader", b"%PDF-test", "now"))
        self.assertEqual(0, self.review("pending", "admin"))
        self.assertEqual(("pending", None), self.state("pending"))
        self.assertEqual(1, self.review("pending", "admin", "rejected"))

    def test_rejection_allowed_without_valid_rights(self):
        self.assertEqual(1, self.review('no_rights', 'admin', 'rejected'))
        self.assertEqual(('rejected', 'admin'), self.state('no_rights'))

    def test_approval_denied_after_uploader_role_revoked_or_disabled(self):
        for change in ("UPDATE anka_users SET role='Reader' WHERE id='publisher'",
                       "UPDATE anka_users SET disabled=1 WHERE id='publisher'"):
            with self.subTest(change=change):
                self.db.execute(change)
                self.assertEqual(0, self.review("pending", "admin"))
                self.assertEqual(("pending", None), self.state("pending"))
                self.db.execute("UPDATE anka_users SET role='Publisher',disabled=0 WHERE id='publisher'")

    def test_publisher_license_revocation_blocks_approval_but_allows_rejection(self):
        for state in ("pending", "rejected"):
            with self.subTest(state=state):
                self.db.execute("UPDATE anka_publisher_requests SET state=? WHERE user_id='publisher'", (state,))
                self.assertEqual(0, self.review("pending", "admin"))
                self.assertEqual(("pending", None), self.state("pending"))
        self.db.execute("DELETE FROM anka_publisher_requests WHERE user_id='publisher'")
        self.assertEqual(0, self.review("pending", "admin"))
        self.assertEqual(1, self.review("pending", "admin", "rejected"))

    def test_rights_statement_length_and_whitespace_boundaries(self):
        for statement, allowed in (("", False), ("   ", False),
                                   ("x" * 11, False), ("x" * 12, True),
                                   ("x" * 2000, True), ("x" * 2001, False)):
            with self.subTest(length=len(statement)):
                self.db.execute(
                    "UPDATE anka_book_moderation SET state='pending',reviewed_by=NULL,rights_statement=? WHERE book_id='pending'",
                    (statement,),
                )
                self.assertEqual(int(allowed), self.review("pending", "admin"))
                self.assertEqual("approved" if allowed else "pending", self.state("pending")[0])

    def test_admin_owned_submission_requires_independent_active_reviewer(self):
        """An admin may submit a book, but cannot approve their own submission."""
        self.db.execute(
            "UPDATE anka_book_moderation SET uploader_id='admin' WHERE book_id='pending'"
        )
        self.db.execute("UPDATE anka_book_rights_evidence SET uploader_id='admin' WHERE book_id='pending'")
        self.assertEqual(0, self.review("pending", "admin"))
        self.assertEqual(("pending", None), self.state("pending"))
        self.db.execute("UPDATE anka_users SET disabled=1 WHERE id='admin'")
        self.assertEqual(0, self.review("pending", "second_admin"))
        self.assertEqual(("pending", None), self.state("pending"))
        self.db.execute("UPDATE anka_users SET disabled=0 WHERE id='admin'")
        self.assertEqual(1, self.review("pending", "second_admin"))
        self.assertEqual(("approved", "second_admin"), self.state("pending"))

    def test_publisher_reinstatement_does_not_auto_approve(self):
        """Restoring a publisher account must not silently publish pending content."""
        self.db.execute("UPDATE anka_users SET disabled=1 WHERE id='publisher'")
        self.assertEqual(0, self.review("pending", "admin"))
        self.db.execute("UPDATE anka_users SET disabled=0 WHERE id='publisher'")
        self.assertEqual(("pending", None), self.state("pending"))
        self.assertEqual(1, self.review("pending", "admin"))
        self.assertEqual(("approved", "admin"), self.state("pending"))

    def test_rejection_does_not_require_active_uploader(self):
        """An administrator can reject invalid submissions without granting access."""
        for book in ("no_rights", "no_uploader"):
            with self.subTest(book=book):
                self.assertEqual(1, self.review(book, "admin", "rejected"))
                self.assertEqual(("rejected", "admin"), self.state(book))
                self.assertEqual(0, self.review(book, "admin"))

    def test_revoked_reviewer_cannot_reject_either(self):
        """Revocation applies to rejection as well as approval."""
        for reviewer in ("reader", "disabled_admin", "missing"):
            with self.subTest(reviewer=reviewer):
                self.assertEqual(0, self.review("pending", reviewer, "rejected"))
                self.assertEqual(("pending", None), self.state("pending"))

    def test_orphaned_moderation_record_cannot_be_reviewed(self):
        self.db.execute(
            "INSERT INTO anka_book_moderation(book_id,state,rights_statement,uploader_id) VALUES (?,?,?,?)",
            ("orphan", "pending", "Licensed by the copyright holder", "publisher"),
        )
        for state in ("approved", "rejected"):
            with self.subTest(state=state):
                self.assertEqual(0, self.review("orphan", "admin", state))
                self.assertEqual(("pending", None), self.state("orphan"))

    def test_moderation_identifiers_are_parameterized(self):
        """Untrusted book and reviewer identifiers must not alter moderation SQL."""
        for book, reviewer in (
            ("pending' OR 1=1 --", "admin"),
            ("pending", "admin' OR 1=1 --"),
            ("pending", "reader' OR role='Admin"),
            ("pending; UPDATE anka_users SET role='Admin' WHERE id='reader'; --", "admin"),
        ):
            with self.subTest(book=book, reviewer=reviewer):
                self.assertEqual(0, self.review(book, reviewer))
                self.assertEqual(("pending", None), self.state("pending"))
                self.assertEqual(("Reader",), self.db.execute(
                    "SELECT role FROM anka_users WHERE id='reader'"
                ).fetchone())

    def test_denied_review_does_not_stamp_reviewer_or_timestamp(self):
        """Failed approval must not leave an audit trail claiming admin review."""
        for reviewer, book in (("reader", "pending"), ("admin", "no_rights"),
                               ("admin", "missing"), ("disabled_admin", "pending")):
            with self.subTest(reviewer=reviewer, book=book):
                before = self.db.execute(
                    "SELECT state,reviewed_by,reviewed_utc FROM anka_book_moderation WHERE book_id=?",
                    (book,),
                ).fetchone()
                self.assertEqual(0, self.review(book, reviewer))
                after = self.db.execute(
                    "SELECT state,reviewed_by,reviewed_utc FROM anka_book_moderation WHERE book_id=?",
                    (book,),
                ).fetchone()
                self.assertEqual(before, after)

    def test_successful_review_records_reviewer_and_utc_timestamp(self):
        self.assertEqual(1, self.review("pending", "admin"))
        state, reviewer, timestamp = self.db.execute(
            "SELECT state,reviewed_by,reviewed_utc FROM anka_book_moderation WHERE book_id='pending'"
        ).fetchone()
        self.assertEqual(("approved", "admin"), (state, reviewer))
        self.assertRegex(timestamp, r"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$")

    def test_invalid_review_state_cannot_publish_or_stamp_audit(self):
        """Even an active administrator cannot write an arbitrary publication state."""
        for state in ("published", "Approved", "", "approved' OR 1=1 --"):
            with self.subTest(state=state):
                before = self.db.execute(
                    "SELECT state,reviewed_by,reviewed_utc FROM anka_book_moderation WHERE book_id='pending'"
                ).fetchone()
                self.assertEqual(0, self.review("pending", "admin", state))
                after = self.db.execute(
                    "SELECT state,reviewed_by,reviewed_utc FROM anka_book_moderation WHERE book_id='pending'"
                ).fetchone()
                self.assertEqual(before, after)

    def test_already_reviewed_and_missing_books_denied(self):
        for book in ("approved", "rejected", "missing"):
            with self.subTest(book=book):
                self.assertEqual(0, self.review(book, "admin"))
        self.assertEqual(("approved", None), self.state("approved"))
        self.assertEqual(("rejected", None), self.state("rejected"))


if __name__ == "__main__":
    unittest.main()
