"""Publication moderation regression guards.

These are source-level checks, not substitutes for SQLite/HTTP integration tests.
They guard against accidentally bypassing manual approval and live role checks.
"""
from pathlib import Path
import unittest

SOURCE = (Path(__file__).resolve().parents[1] / "AnkaAccountService.cs").read_text(encoding="utf-8")


def method(name, next_name):
    start = SOURCE.index("public async ", SOURCE.index(name) - 60)
    end = SOURCE.index("public async ", SOURCE.index(next_name) - 60)
    return SOURCE[start:end]


class PublicationModerationGuards(unittest.TestCase):
    def test_publisher_approval_is_transactional_and_pending_only(self):
        body = method("ReviewPublisherAsync(", "IsCurrentRoleAsync(")
        self.assertIn("BeginTransactionAsync()", body)
        self.assertIn("state='pending'", body)
        self.assertIn("applicant.role='Reader' AND applicant.disabled=0", body)
        self.assertIn("role='Publisher' WHERE id=@id AND role='Reader' AND disabled=0", body)
        self.assertIn("transaction.RollbackAsync()", body)
        self.assertIn("transaction.CommitAsync()", body)

    def test_book_approval_requires_live_admin_and_eligible_uploader(self):
        body = method("ReviewBookAsync(", "HasActiveAdminAsync(")
        for clause in (
            "state='pending'",
            "length(trim(rights_statement)) BETWEEN 12 AND 2000",
            "uploader.disabled=0",
            "uploader.role='Admin' OR (uploader.role='Publisher' AND EXISTS",
            "pr.user_id=uploader.id AND pr.state='approved'",
            "e.uploader_id=anka_book_moderation.uploader_id",
            "uploader_id<>@reviewer",
            "reviewer.role='Admin' AND reviewer.disabled=0",
            "reviewed_by=@reviewer",
        ):
            with self.subTest(clause=clause):
                self.assertIn(clause, body)

    def test_read_entitlement_cannot_override_unapproved_moderation(self):
        body = method("CanReadAsync(", "ShelfAsync(")
        moderation = "m.book_id=b.id AND (m.state IS NOT 'approved' OR NOT EXISTS"
        self.assertIn(moderation, body)
        self.assertLess(body.index(moderation), body.index("anka_manual_entitlements"))
        self.assertIn("publisher_request.user_id=publisher_account.id AND publisher_request.state='approved'", body)
        self.assertIn("publisher_account.disabled=0", body)
        self.assertIn("publisher_account.id=m.uploader_id", body)
        self.assertIn("publisher_account.role='Publisher' AND EXISTS", body)
        self.assertLess(body.index("publisher_account.id=m.uploader_id"), body.index("anka_manual_entitlements"))
        self.assertLess(body.index("publisher_request.state='approved'"), body.index("anka_manual_entitlements"))
        self.assertIn("entitled_user.disabled=0", body)
        self.assertIn("u.role='Admin' AND u.disabled=0", body)


if __name__ == "__main__":
    unittest.main()
