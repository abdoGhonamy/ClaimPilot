"""Offline Chromium regression tests for the Rev 2 documents UI.

Run with Python 3 and Playwright: python -m unittest discover -s tests/browser/rev2 -v
Set CHROMIUM_EXECUTABLE to a system Chromium if Playwright's bundled browser is absent.
"""
import json
import os
from email import policy
from email.parser import BytesParser
from pathlib import Path
import unittest
from urllib.parse import parse_qs, urlsplit

from playwright.sync_api import sync_playwright, expect


HTML = Path(__file__).resolve().parents[3] / "src/ClaimPilot.API/wwwroot/index.html"
BASE = "http://127.0.0.1:8080"
CLAIMS = [
    {"id": "11111111-1111-4111-8111-111111111111", "claimNumber": "CL-FIRST",
     "policyNumber": "OLD", "incidentDate": "2025-01-01", "claimAmount": 100, "status": "Submitted"},
    {"id": "22222222-2222-4222-8222-222222222222", "claimNumber": "CL-SECOND",
     "policyNumber": "OLD", "incidentDate": "2025-02-01", "claimAmount": 200, "status": "Submitted"},
]
OLD = {"policyNumber": "OLD", "name": "Old wording", "productLine": "Property"}
NEW = {"policyNumber": "NEW", "name": "New wording", "productLine": "Property"}
SUCCESS = {"status": "Completed", "chunksCreated": 0, "chunksSkipped": 3, "error": None,
           "documentReference": "wording.md"}
ERROR = 'Extraction failed <img src=x onerror="window.injected=true">'


def multipart(request):
    header = request.headers["content-type"]
    message = BytesParser(policy=policy.default).parsebytes(
        ("Content-Type: " + header + "\r\nMIME-Version: 1.0\r\n\r\n").encode()
        + request.post_data_buffer)
    return {part.get_param("name", header="content-disposition"):
            (part.get_filename(), part.get_payload(decode=True)) for part in message.iter_parts()}


class DocumentsUiTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.pw = sync_playwright().start()
        executable = os.getenv("CHROMIUM_EXECUTABLE")
        cls.browser = cls.pw.chromium.launch(headless=True, executable_path=executable or None,
                                            args=["--no-sandbox", "--disable-dev-shm-usage"])

    @classmethod
    def tearDownClass(cls):
        cls.browser.close()
        cls.pw.stop()

    def setUp(self):
        self.context = self.browser.new_context()
        self.page = self.context.new_page()
        self.calls = []
        self.errors = []
        self.review_status = "Pending"
        self.draft = {"decision": "InsufficientInformation", "proposed_amount": None}
        self.policy_loads = 0
        self.ingested = False
        self.refresh_failure = False
        self.response_status = 200
        self.response = SUCCESS
        self.page.on("pageerror", lambda err: self.errors.append(str(err)))
        self.context.route("**/*", self.route)
        self.page.goto(BASE)
        self.page.locator('[data-demo-login="supervisor"]').click()
        expect(self.page.locator("#app")).to_be_visible()
        expect(self.page.locator('#policy option[value="OLD"]')).to_have_count(1)
        expect(self.page.locator("#claim-list tbody tr")).to_have_count(2)

    def tearDown(self):
        self.context.close()
        self.assertEqual([], self.errors)

    def route(self, route):
        req = route.request
        url = urlsplit(req.url)
        if url.scheme == "file":
            route.continue_()
            return
        if url.hostname != "127.0.0.1":
            route.abort()
            return
        path = url.path
        method = req.method
        if path == "/":
            route.fulfill(status=200, content_type="text/html", body=HTML.read_text())
            return

        def respond(body, status=200):
            route.fulfill(status=status, content_type="application/json", body=json.dumps(body))

        self.calls.append((method, path))
        if path == "/api/auth/login":
            respond({"token": "local-test-token", "username": "supervisor", "roles": ["Supervisor"]})
        elif path == "/api/policies":
            self.policy_loads += 1
            if self.ingested and self.refresh_failure:
                respond({"detail": "Catalogue unavailable"}, 503)
            else:
                respond([OLD, NEW] if self.ingested else [OLD])
        elif path == "/api/policies/OLD":
            respond({**OLD, "status": "Active", "wordings": [
                {"version": 0, "status": "Active", "effectiveDate": "2025-01-01", "sections": [],
                 "coverageItems": [], "exclusions": [], "isSearchable": True, "isAdjudicationReady": False},
                {"version": 1, "status": "Draft", "effectiveDate": "2025-02-01", "sections": [],
                 "coverageItems": [], "exclusions": [], "isSearchable": False, "isAdjudicationReady": True},
            ]})
        elif path == "/api/claims":
            respond(CLAIMS)
        elif path == "/api/review":
            selected = parse_qs(url.query).get("status", ["Pending"])[0]
            respond([{"id": "review-1", "claimNumber": "CL-SECOND", "status": self.review_status, "priority": "High",
                      "summary": json.dumps(self.draft)}] if selected == self.review_status else [])
        elif path == "/api/review/review-1":
            respond({"id": "review-1", "claimNumber": "CL-SECOND", "status": self.review_status, "priority": "High",
                     "proposedAmount": self.draft["proposed_amount"], "currentDraftJson": json.dumps(self.draft)})
        elif method == "POST" and path.startswith("/api/review/review-1/"):
            action = path.split("/")[-1]
            if action == "edit":
                self.draft = json.loads(req.post_data_json["editedDecisionJson"])
                self.assertEqual(self.draft["proposed_amount"], req.post_data_json["editedAmount"])
            self.review_status = {"edit": "Edited", "re-review": "Pending", "approve": "Approved"}[action]
            respond({"newStatus": self.review_status})
        elif path == "/api/review/review-1/explanation":
            respond({"exclusions": [], "anomalies": [], "computationSteps": [], "insufficiencyReason": "Missing terms"})
        elif path == "/api/documents/ingest":
            self.upload = (method, path, multipart(req))
            self.ingested = self.response_status == 200 and self.response.get("status") == "Completed" and not self.response.get("error")
            respond(self.response, self.response_status)
        elif path.startswith("/api/claims/") and path.endswith("/documents"):
            self.attachment = (method, path, multipart(req))
            respond({"id": "doc-1", "fileName": "evidence.heic", "claimId": CLAIMS[1]["id"]}, 201)
        else:
            respond({"detail": "Unexpected test request " + path}, 404)

    def open_ingest(self, explorer):
        if explorer:
            self.page.locator('[data-view="api-explorer"]').click()
            self.page.locator("[data-endpoint]").filter(has_text="Ingest policy document").click()
            prefix, button, result = "upload", "#upload-endpoint", "#endpoint-result"
        else:
            self.page.locator('[data-view="ingest"]').click()
            prefix, button, result = "ingest", "#ingest-submit", "#ingest-result"
        self.page.locator(f"#{prefix}-policy").fill("NEW")
        self.page.locator(f"#{prefix}-version").fill("0")
        self.page.locator(f"#{prefix}-date").fill("2025-03-01")
        self.page.locator(f"#{prefix}-file").set_input_files(
            {"name": "wording.md", "mimeType": "text/markdown", "buffer": b"# Coverage\nFire."})
        self.page.locator(button).click()
        return self.page.locator(result)

    def check_ingest(self, explorer, status, response, error=None, refresh_failure=False):
        self.response_status, self.response = status, response
        self.refresh_failure = refresh_failure
        before = self.policy_loads
        result = self.open_ingest(explorer)
        expect(result.locator(".badge")).to_be_visible()
        method, path, fields = self.upload
        self.assertEqual(("POST", "/api/documents/ingest"), (method, path))
        self.assertEqual({"policyNumber", "version", "effectiveDate", "file"}, set(fields))
        self.assertEqual(b"0", fields["version"][1])
        self.assertEqual(b"NEW", fields["policyNumber"][1])
        self.assertEqual(b"2025-03-01", fields["effectiveDate"][1])
        self.assertEqual("wording.md", fields["file"][0])
        if error:
            expect(result.locator(".badge.failed")).to_have_text("Failed")
            expect(result).to_contain_text(error)
            expect(result).not_to_contain_text("Chunks created")
            expect(self.page.locator("#toast")).to_have_class("toast show bad")
            expect(self.page.locator("#toast")).to_contain_text(error)
            self.assertEqual(before, self.policy_loads)
            self.assertFalse(self.page.evaluate("Boolean(window.injected)"))
            expect(result.locator("img")).to_have_count(0)
        else:
            expect(result.locator(".badge.approved")).to_have_text("Ingested")
            expect(result).to_contain_text("Chunks created")
            expect(result.locator(".detail-row").filter(has_text="Chunks created").locator("span")).to_have_text(str(response["chunksCreated"]))
            expect(result).to_contain_text("Chunks skipped")
            expect(result.locator(".detail-row").filter(has_text="Chunks skipped").locator("span")).to_have_text(str(response["chunksSkipped"]))
            if refresh_failure:
                expect(result).to_contain_text("Ingestion succeeded. Could not refresh")
                expect(result.locator(".badge.failed")).to_have_count(0)
                expect(self.page.locator("#toast")).to_contain_text("Ingestion succeeded")
            else:
                expect(self.page.locator('#policy option[value="NEW"]')).to_have_count(1)
                expect(self.page.locator('#claim-policy option[value="NEW"]')).to_have_count(1)
                expect(self.page.locator('#policy-catalogue [data-policy-detail="NEW"]')).to_have_count(1)
                expect(self.page.locator("#toast")).to_contain_text("Policy wording ingested")
            self.assertGreater(self.policy_loads, before)

    def open_attachment(self):
        self.page.locator('[data-view="api-explorer"]').click()
        self.page.locator("[data-endpoint]").filter(has_text="Attach claim document").click()

    def test_attach_selected_second_claim(self):
        self.open_attachment()
        select = self.page.locator("#claim-doc-claim")
        expect(select).to_have_value("")
        expect(select.locator("option")).to_have_count(3)
        select.select_option(CLAIMS[1]["id"])
        expect(select.locator("option:checked")).to_contain_text("CL-SECOND")
        self.assertEqual(CLAIMS[1]["id"], self.page.evaluate("selectedClaim().id"))
        self.page.locator("#claim-doc-type").select_option("Photo")
        self.assertEqual(["", "PoliceReport", "Photo", "Receipt", "MedicalReport", "Invoice", "Other"],
                         self.page.locator("#claim-doc-type option").evaluate_all("(opts)=>opts.map(o=>o.value)"))
        expect(self.page.locator("#claim-doc-file")).to_have_attribute("accept", ".pdf,.jpg,.jpeg,.png,.webp,.heic")
        self.page.locator("#claim-doc-file").set_input_files(
            {"name": "evidence.heic", "mimeType": "image/heic", "buffer": b"mock-image"})
        self.page.locator("#attach-endpoint").click()
        expect(self.page.locator("#endpoint-result")).to_contain_text("attached to CL-SECOND")
        method, path, fields = self.attachment
        self.assertEqual(("POST", f"/api/claims/{CLAIMS[1]['id']}/documents"), (method, path))
        self.assertEqual({"documentType", "file"}, set(fields))
        self.assertEqual(b"Photo", fields["documentType"][1])
        self.assertEqual("evidence.heic", fields["file"][0])
        self.assertFalse(any(p.startswith("/api/claims/") and m == "GET" for m, p in self.calls))

    def test_selected_claim_from_workspace_and_no_implicit_first(self):
        self.assertIsNone(self.page.evaluate("selectedClaim()"))
        self.page.locator('[data-view="claims"]').click()
        self.page.locator("#claim-list button.use").nth(1).click()
        self.open_attachment()
        expect(self.page.locator("#claim-doc-claim")).to_have_value(CLAIMS[1]["id"])

    def test_no_attachment_without_explicit_selection(self):
        self.open_attachment()
        self.page.locator("#claim-doc-type").select_option("PoliceReport")
        self.page.locator("#claim-doc-file").set_input_files(
            {"name": "report.pdf", "mimeType": "application/pdf", "buffer": b"%PDF"})
        self.page.locator("#attach-endpoint").click()
        expect(self.page.locator("#claim-doc-claim")).to_be_focused()
        # Also exercise the handler's guard, independent of native validation.
        self.page.locator("#claim-doc-form").evaluate("(f)=>f.noValidate=true")
        self.page.locator("#attach-endpoint").click()
        expect(self.page.locator("#endpoint-result")).to_contain_text("Select a claim first")
        self.assertFalse(hasattr(self, "attachment"))

    def test_claim_attachment_rejects_policy_file(self):
        self.open_attachment()
        self.page.locator("#claim-doc-claim").select_option(CLAIMS[1]["id"])
        self.page.locator("#claim-doc-type").select_option("Other")
        self.page.locator("#claim-doc-file").set_input_files(
            {"name": "policy.docx", "mimeType": "application/octet-stream", "buffer": b"mock"})
        self.page.locator("#attach-endpoint").click()
        expect(self.page.locator("#endpoint-result")).to_contain_text("Choose a non-empty PDF or supported image")
        self.assertFalse(hasattr(self, "attachment"))

    def test_readiness_flags_are_independent(self):
        self.page.locator('[data-view="policies"]').click()
        self.page.locator('[data-policy-detail="OLD"]').click()
        flags = self.page.locator(".wording-readiness")
        expect(flags).to_have_count(2)
        expect(flags.nth(0)).to_have_text("Searchable Adjudication requires review")
        expect(flags.nth(1)).to_have_text("Not searchable Adjudication ready")

    def test_incomplete_draft_requires_review_and_blocks_approve(self):
        self.page.locator('[data-view="review"]').click()
        self.page.locator("[data-review-id]").click()
        expect(self.page.locator(".draft-hero")).to_contain_text("InsufficientInformation")
        expect(self.page.locator(".draft-amount")).to_have_text("Review required")
        expect(self.page.locator('[data-review-action="approve"]')).to_be_disabled()
        self.page.evaluate("showReviewForm('approve')")
        expect(self.page.locator("#review-form")).to_be_hidden()
        self.assertFalse(any(p.endswith("/approve") for _, p in self.calls))
        self.assertIn("Review required", self.page.evaluate(
            "readableWorkflowEvent({type:'engine_completed', payload:{Payable:0, Sufficient:false, InsufficiencyReason:'Missing terms'}})"))
        self.assertNotIn("$0", self.page.evaluate(
            "readableWorkflowEvent({type:'engine_completed', payload:{Payable:null}})"))

    def test_edited_draft_is_discoverable_and_requires_re_review_before_approval(self):
        self.page.locator('[data-view="review"]').click()
        item = self.page.locator("[data-review-id]")
        item.click()
        self.page.locator('[data-review-action="edit"]').click()
        self.page.locator("#review-comment").fill("Verified the pricing schedule")
        self.page.locator("#edited-json").fill('{"decision":"Approve","proposed_amount":4000}')
        self.page.locator("#edited-amount").fill("4500")
        self.page.locator("#confirm-review").click()
        expect(item).to_contain_text("Edited")
        item.click()
        expect(self.page.locator('[data-review-action="approve"]')).to_have_count(0)
        self.page.locator('[data-review-action="re-review"]').click()
        self.page.locator("#confirm-review").click()
        expect(item).to_contain_text("Pending")
        item.click()
        expect(self.page.locator(".draft-amount")).to_contain_text("4,500")
        self.page.locator('[data-review-action="approve"]').click()
        self.page.locator("#confirm-review").click()
        expect(item).to_have_count(0)
        self.assertEqual(["edit", "re-review", "approve"], [
            path.split("/")[-1] for method, path in self.calls if method == "POST" and path.startswith("/api/review/")])

    def test_escalated_incomplete_draft_is_discoverable_and_recoverable(self):
        self.review_status = "Escalated"
        self.page.locator('[data-view="review"]').click()
        item = self.page.locator("[data-review-id]")
        expect(item).to_contain_text("Escalated")
        item.click()
        expect(self.page.locator('[data-review-action="approve"]')).to_have_count(0)
        expect(self.page.locator('[data-review-action="re-review"]')).to_have_count(0)
        self.page.locator('[data-review-action="edit"]').click()
        self.page.locator("#review-comment").fill("Supervisor verified schedule")
        self.page.locator("#edited-json").fill('{"decision":"Approve","proposed_amount":4500}')
        self.page.locator("#edited-amount").fill("4500")
        self.page.locator("#confirm-review").click()
        expect(item).to_contain_text("Edited")
        item.click()
        self.page.locator('[data-review-action="re-review"]').click()
        self.page.locator("#confirm-review").click()
        expect(item).to_contain_text("Pending")
        item.click()
        self.page.locator('[data-review-action="approve"]').click()
        self.page.locator("#confirm-review").click()
        expect(item).to_have_count(0)
        self.assertEqual(["edit", "re-review", "approve"], [
            path.split("/")[-1] for method, path in self.calls if method == "POST" and path.startswith("/api/review/")])

    def test_explicit_zero_payout_is_not_missing_information(self):
        self.assertEqual("Calculation complete: payable amount $0 — Exclusion applies.", self.page.evaluate(
            "readableWorkflowEvent({type:'engine_completed', payload:{Payable:0, Sufficient:true, InsufficiencyReason:'Exclusion applies'}})"))
        self.assertFalse(self.page.evaluate("incompleteDraft({decision:'Reject',proposed_amount:0},{proposedAmount:0})"))
        self.assertTrue(self.page.evaluate("incompleteDraft({decision:'Approve',proposed_amount:100},{proposedAmount:null})"))

    def test_api_root_uses_origin_and_file_preview(self):
        expect(self.page.locator("#app")).to_be_visible()
        self.assertEqual("/api", self.page.evaluate("API_ROOT"))
        # No external HTTP requests: these other origins are fulfilled from disk.
        self.context.route("https://127.0.0.1:8443/", lambda route: route.fulfill(
            status=200, content_type="text/html", body=HTML.read_text()))
        self.page.goto("https://127.0.0.1:8443/")
        self.assertEqual("/api", self.page.evaluate("API_ROOT"))
        self.page.goto(HTML.as_uri())
        self.assertEqual("http://localhost:5028/api", self.page.evaluate("API_ROOT"))


# Run each response on both real screens as an independent browser test.
def make_ingest_test(explorer, status, response, error=None, refresh_failure=False):
    def test(self):
        self.check_ingest(explorer, status, response, error, refresh_failure)
    return test


for screen, explorer in [("dedicated", False), ("explorer", True)]:
    for case, status, response, error, refresh in [
        ("200_success", 200, {**SUCCESS, "chunksCreated": 2}, None, False),
        ("200_replay", 200, SUCCESS, None, False),
        ("200_failure", 200, {**SUCCESS, "status": "Failed", "error": ERROR}, ERROR, False),
        ("200_error", 200, {**SUCCESS, "error": ERROR}, ERROR, False),
        ("400", 400, {"title": "Bad Request", "detail": ERROR}, ERROR, False),
        ("422", 422, {"status": "Failed", "error": ERROR}, ERROR, False),
        ("refresh_failure", 200, SUCCESS, None, True),
    ]:
        setattr(DocumentsUiTests, f"test_{screen}_{case}", make_ingest_test(explorer, status, response, error, refresh))


if __name__ == "__main__":
    unittest.main(verbosity=2)
