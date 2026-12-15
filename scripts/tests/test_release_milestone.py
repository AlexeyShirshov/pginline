"""Offline release automation tests. No network or real credentials."""
from copy import deepcopy
from contextlib import redirect_stdout
import io
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import release_milestone as release

COMMIT = "a" * 40
TAG_OBJECT = "b" * 40
TAG = "v0.1.1"
SUMMARY = {
    "overview": "This release adds native ABI checks.",
    "breaking_changes": [],
    "changed": [],
    "fixed": [],
    "added": ["Added ABI checks #6"],
}


class FakeApi:
    def __init__(self):
        self.pr = {
            "number": 40,
            "title": "0.1.1 - native ABI",
            "body": "Implement the native ABI.",
            "merged": True,
            "merge_commit_sha": COMMIT,
            "head": {"ref": "release/0.1.1", "repo": {"full_name": release.REPOSITORY}},
            "base": {"ref": "main", "repo": {"full_name": release.REPOSITORY}},
            "milestone": None,
        }
        self.milestones = [{"title": "0.1.1", "number": 2, "description": "Native ABI.", "state": "open"}]
        self.issues = [
            {"number": 6, "title": "Define ABI", "state": "closed", "state_reason": "completed",
             "labels": [{"name": "enhancement"}]},
            {"number": 4, "title": "Contain host state", "state": "open", "labels": []},
            {"number": 40, "title": "PR", "state": "closed", "pull_request": {}, "labels": []},
        ]
        for issue in self.issues:
            issue["milestone"] = {"number": 2, "title": "0.1.1"}
        self.comparison = {"status": "ahead", "merge_base_commit": {"sha": COMMIT}}
        self.files = [{
            "filename": "native/bridge.c", "status": "modified",
            "additions": 1, "deletions": 0, "patch": "+" * 8000,
        }]
        self.commits = [{"sha": COMMIT, "commit": {"message": "Native ABI"}}]
        self.ref = None
        self.annotation = None
        self.release = None
        self.writes = []

    def get(self, path, *, missing_ok=False):
        current_tag = "v" + self.milestones[0]["title"] if self.milestones else TAG
        result = {
            **{f"issues/{i['number']}": i for i in self.issues},
            **{f"milestones/{m['number']}": m for m in self.milestones},
            "pulls/40": self.pr,
            f"compare/{COMMIT}...main": self.comparison,
            f"git/ref/tags/{current_tag}": self.ref,
            f"git/tags/{TAG_OBJECT}": self.annotation,
            f"releases/tags/{current_tag}": self.release,
        }[path]
        if result is None and not missing_ok:
            raise AssertionError(f"Unexpected missing path: {path}")
        return deepcopy(result)

    def pages(self, path):
        return deepcopy({
            "milestones?state=all": self.milestones,
            "issues?state=all&milestone=2": self.issues,
            "pulls/40/files": self.files,
            "pulls/40/commits": self.commits,
        }[path])

    def patch(self, path, body):
        self.writes.append((path, deepcopy(body)))
        if path == "milestones/2":
            self.milestones[0].update(body)
            return deepcopy(self.milestones[0])
        for issue in self.issues:
            if path == f"issues/{issue['number']}":
                issue.update(body)
                return deepcopy(issue)
        raise AssertionError(f"Unexpected patch: {path}")

    def post(self, path, body):
        self.writes.append((path, deepcopy(body)))
        if path == "git/tags":
            self.annotation = {
                "tag": body["tag"], "message": body["message"],
                "object": {"type": body["type"], "sha": body["object"]},
            }
            return {"sha": TAG_OBJECT}
        if path == "git/refs":
            self.ref = {"object": {"type": "tag", "sha": body["sha"]}}
        elif path == "releases":
            self.release = {"tag_name": body["tag_name"]}
        elif path != "actions/workflows/publish-nuget.yml/dispatches":
            raise AssertionError(f"Unexpected write: {path}")


class ReleaseTests(unittest.TestCase):
    def setUp(self):
        self.api = FakeApi()
        self.env = patch.dict("os.environ", {"OPENROUTER_API_KEY": "", "HF_TOKEN": "", "OPENCODE_API_KEY": ""})
        self.env.start()
        self.addCleanup(self.env.stop)

    def test_exact_and_legacy_branch(self):
        self.assertEqual(release.branch_version("release/0.1.1"), "0.1.1")
        self.assertEqual(release.branch_version("release/0.1.0-foundation"), "0.1.0")
        for branch in ["main", "release/0.01.1", "release/0.1", "release/0.1.1/extra"]:
            with self.assertRaises(release.ReleaseError):
                release.branch_version(branch)

    def test_annotated_tag_is_independent_of_dispatch(self):
        release.prepare(self.api, 40)
        self.assertEqual([path for path, _ in self.api.writes],
                         ["git/tags", "git/refs"])
        notes = self.api.annotation["message"]
        self.assertIn("PgInline 0.1.1", notes)
        self.assertIn("Native ABI.", notes)
        self.assertIn("- Contain host state (#4)", notes)
        self.assertIn("- Define ABI (#6)", notes)
        self.assertIn("## Installation and upgrade", notes)
        self.assertIn("## Changelog", notes)
        self.assertNotIn("Implement the native ABI.", notes)
        self.assertNotIn("(closed: completed)", notes)
        self.assertNotIn("(open)", notes)
        self.assertNotIn("Commit:", notes)
        self.assertNotIn("#40", notes)
        self.assertIsNone(self.api.release)

    def test_retry_does_not_replace_tag(self):
        release.prepare(self.api, 40)
        original = deepcopy(self.api.annotation)
        self.api.writes.clear()
        release.prepare(self.api, 40)
        self.assertEqual(self.api.annotation, original)
        self.assertEqual(self.api.writes, [])

    def test_conflicting_tag_rejected(self):
        self.api.ref = {"object": {"type": "commit", "sha": "c" * 40}}
        with self.assertRaises(release.ReleaseError):
            release.prepare(self.api, 40)
        self.assertEqual(self.api.writes, [])

    def test_unmerged_and_fork_rejected(self):
        self.api.pr["merged"] = False
        with self.assertRaises(release.ReleaseError):
            release.prepare(self.api, 40)
        self.api.pr["merged"] = True
        self.api.pr["head"]["repo"]["full_name"] = "someone/pginline"
        with self.assertRaises(release.ReleaseError):
            release.prepare(self.api, 40)
        self.assertEqual(self.api.writes, [])

    def test_missing_milestone_and_unreachable_commit(self):
        self.api.milestones = []
        with self.assertRaises(release.ReleaseError):
            release.prepare(self.api, 40)
        self.api.comparison["status"] = "diverged"
        with self.assertRaises(release.ReleaseError):
            release.prepare(self.api, 40)
        self.assertEqual(self.api.writes, [])

    def test_evidence_context_includes_bounded_code_changes(self):
        evidence = release.evidence_context(self.api, self.api.pr, self.api.milestones[0],
                                            self.api.issues)
        self.assertNotIn("commits", evidence)
        self.assertNotIn("merge_commit", evidence["pull_request"])
        self.assertEqual(evidence["issues"][0]["labels"], ["enhancement"])
        self.assertEqual(evidence["version"], "0.1.1")
        self.assertEqual(len(evidence["code_changes"]), 1)
        self.assertEqual(evidence["code_changes"][0]["path"], "native/bridge.c")
        self.assertEqual(len(evidence["code_changes"][0]["patch"]), 1200)
        self.assertTrue(evidence["code_changes"][0]["patch_incomplete"])

    def test_summary_validation(self):
        valid = ('{"overview":"Native ABI checks.","breaking_changes":[],'
                 '"changed":["ABI checks changed #6"],"fixed":[],"added":[]}')
        summary = release.validate_summary(valid, [6])
        self.assertEqual(summary["changed"], ["ABI checks changed #6"])
        for bad in [
            '{"summary":[],"limitations":[]}',
            '{"overview":"","breaking_changes":[],"changed":[],"fixed":[],"added":[]}',
            '{"overview":"o","breaking_changes":[],"changed":["https://example.com"],"fixed":[],"added":[]}',
            '{"overview":"o","breaking_changes":[],"changed":["@someone"],"fixed":[],"added":[]}',
            '{"overview":"o","breaking_changes":[],"changed":["<img>"],"fixed":[],"added":[]}',
            '{"overview":"o","breaking_changes":[],"changed":[],"fixed":[],"added":[],"version":"9.0.0"}',
            '{"overview":"o","breaking_changes":[],"changed":["Updated the branch workflow"],"fixed":[],"added":[]}',
            '{"overview":"o","breaking_changes":[],"changed":["Based on the latest commit #6"],"fixed":[],"added":[]}',
        ]:
            with self.assertRaises(release.ReleaseError):
                release.validate_summary(bad, [6])
        # A code-derived bullet without a linked issue is valid; an invented
        # issue number is not.
        no_ref = ('{"overview":"o","breaking_changes":[],'
                  '"changed":["ABI checks changed"],"fixed":[],"added":[]}')
        self.assertEqual(release.validate_summary(no_ref, [6])["changed"],
                         ["ABI checks changed"])
        with self.assertRaises(release.ReleaseError):
            release.validate_summary(
                '{"overview":"o","breaking_changes":[],"changed":["ABI checks changed #99"],"fixed":[],"added":[]}',
                [6])
        self.assertEqual(release.validate_summary(
            '{"overview":"o","breaking_changes":[],"changed":[],"fixed":[],"added":[]}',
            [6])["overview"], "o")

    def test_ai_summary_cannot_change_release_metadata(self):
        ai_summary = {
            "overview": "Adds ABI checks for startup.",
            "breaking_changes": ["Startup now rejects an unknown ABI version #6"],
            "changed": [],
            "fixed": [],
            "added": ["Added ABI checks #6"],
        }
        with patch.object(release, "model_summary", return_value=ai_summary):
            summary = release.generate_notes(self.api, 40, COMMIT)
        self.assertEqual(self.api.writes, [])
        release.prepare(self.api, 40, COMMIT, release.decode_summary(release.encode_summary(summary)))
        notes = self.api.annotation["message"]
        self.assertIn("Adds ABI checks for startup.", notes)
        self.assertIn("## Changes", notes)
        self.assertIn("### Breaking changes", notes)
        self.assertIn("Added ABI checks #6", notes)
        self.assertLess(notes.index("Startup now rejects"), notes.index("Added ABI checks"))
        self.assertEqual(self.api.annotation["object"]["sha"], COMMIT)
        self.assertEqual(self.api.writes[-1][1]["ref"], f"refs/tags/{TAG}")

    def test_prepare_falls_back_on_unknown_issue_reference(self):
        bogus = {
            "overview": "Adds ABI checks.",
            "breaking_changes": [],
            "changed": [],
            "fixed": [],
            "added": ["Added ABI checks #99"],
        }
        release.prepare(self.api, 40, COMMIT, bogus)
        notes = self.api.annotation["message"]
        self.assertNotIn("#99", notes)
        self.assertIn("- Define ABI (#6)", notes)

    def test_model_failure_falls_back(self):
        with patch.dict("os.environ", {"OPENROUTER_API_KEY": "test-key"}), \
                patch.object(release.urllib.request, "build_opener", side_effect=TimeoutError):
            summary = release.generate_notes(self.api, 40, COMMIT)
        release.prepare(self.api, 40, COMMIT, summary)
        self.assertIn("- Define ABI (#6)", self.api.annotation["message"])
        self.assertNotIn("Pull request description", self.api.annotation["message"])

    def test_fenced_json_is_accepted(self):
        fence = chr(96) * 3
        self.assertEqual(release.validate_summary(
            fence + 'json\n{"overview":"o","breaking_changes":[],"changed":[],'
                    '"fixed":[],"added":["Added ABI checks #6"]}\n' + fence
        )["added"], ["Added ABI checks #6"])

    def test_provider_fallback_and_safe_diagnostics(self):
        calls = []

        def request(provider, url, key, model, prompt, evidence, issue_numbers=None):
            calls.append((provider, url, key, model))
            if provider == "OpenRouter":
                raise release.NotesValidationError(
                    "Expected exactly the overview, breaking_changes, changed, fixed and added keys")
            return SUMMARY

        with patch.dict("os.environ", {
            "OPENROUTER_API_KEY": "router-test-token",
            "RELEASE_NOTES_MODEL": "openrouter/free",
            "HF_TOKEN": "hf-test-token",
            "HF_RELEASE_NOTES_MODEL": "Qwen/Qwen3-Coder-Next:cheapest",
        }), patch.object(release, "request_summary", side_effect=request), \
                redirect_stdout(io.StringIO()) as output:
            result = release.model_summary(self.api, self.api.pr, self.api.milestones[0],
                                           self.api.issues)
        self.assertEqual(result["added"], ["Added ABI checks #6"])
        self.assertEqual(calls, [
            ("OpenRouter", release.OPENROUTER_URL, "router-test-token", "openrouter/free"),
            ("Hugging Face", release.HF_URL, "hf-test-token", "Qwen/Qwen3-Coder-Next:cheapest"),
        ])
        self.assertIn("Expected exactly the overview", output.getvalue())
        self.assertIn("generated by Hugging Face", output.getvalue())
        self.assertNotIn("test-token", output.getvalue())

    def test_provider_http_error_only_logs_status(self):
        error = release.urllib.error.HTTPError(
            release.OPENROUTER_URL, 429, "secret-server-message", None,
            io.BytesIO(b"secret-response-body"),
        )
        with patch.dict("os.environ", {"OPENROUTER_API_KEY": "test-key"}), \
                patch.object(release, "request_summary", side_effect=error), \
                redirect_stdout(io.StringIO()) as output:
            result = release.model_summary(self.api, self.api.pr, self.api.milestones[0],
                                           self.api.issues)
        self.assertIsNone(result)
        self.assertIn("OpenRouter HTTP 429", output.getvalue())
        self.assertNotIn("secret-", output.getvalue())

    def test_evidence_failure_does_not_call_provider(self):
        with patch.dict("os.environ", {"OPENROUTER_API_KEY": "test-key"}), \
                patch.object(release, "evidence_context", side_effect=release.ReleaseError("untrusted-data")), \
                patch.object(release, "request_summary") as request, \
                redirect_stdout(io.StringIO()) as output:
            self.assertIsNone(release.model_summary(
                self.api, self.api.pr, self.api.milestones[0], self.api.issues))
        request.assert_not_called()
        self.assertIn("GitHub evidence preparation failed", output.getvalue())
        self.assertNotIn("untrusted-data", output.getvalue())

    def test_opencode_fallback_precedes_hugging_face(self):
        with patch.dict("os.environ", {
            "OPENROUTER_API_KEY": "router-key",
            "OPENCODE_API_KEY": "opencode-key",
            "HF_TOKEN": "hf-key",
            "OPENCODE_RELEASE_NOTES_MODEL": release.OPENCODE_MODEL,
        }), patch.object(release, "request_summary", side_effect=TimeoutError) as direct, \
                patch.object(release, "request_opencode_summary", return_value=SUMMARY) as cli:
            notes = release.generate_notes(self.api, 40, COMMIT)
        self.assertEqual(notes["added"], ["Added ABI checks #6"])
        self.assertEqual(direct.call_count, 1)
        self.assertEqual(cli.call_args.args[:2], ("opencode-key", release.OPENCODE_MODEL))
        self.assertEqual(self.api.writes, [])

    def test_opencode_failure_continues_to_hugging_face(self):
        with patch.dict("os.environ", {
            "OPENROUTER_API_KEY": "", "OPENCODE_API_KEY": "opencode-key",
            "HF_TOKEN": "hf-key", "OPENCODE_RELEASE_NOTES_MODEL": release.OPENCODE_MODEL,
        }), patch.object(release, "request_opencode_summary", side_effect=TimeoutError), \
                patch.object(release, "request_summary", return_value={
                    **SUMMARY, "added": ["HF fallback #6"],
                }) as direct:
            notes = release.generate_notes(self.api, 40, COMMIT)
        self.assertEqual(notes["added"], ["HF fallback #6"])
        self.assertEqual(direct.call_args.args[0], "Hugging Face")

    def test_opencode_does_not_run_on_successful_openrouter(self):
        with patch.dict("os.environ", {"OPENROUTER_API_KEY": "router-key",
                                        "OPENCODE_API_KEY": "opencode-key"}), \
                patch.object(release, "request_summary", return_value=SUMMARY), \
                patch.object(release, "request_opencode_summary") as cli:
            notes = release.generate_notes(self.api, 40, COMMIT)
        self.assertEqual(notes["overview"], "This release adds native ABI checks.")
        cli.assert_not_called()

    def test_opencode_output_and_secret_isolation(self):
        text = release.json.dumps(SUMMARY)
        events = [
            {"type": "step_start"},
            {"type": "reasoning", "part": {"text": "not release content"}},
            {"type": "text", "part": {"text": text[:17]}},
            {"type": "text", "part": {"text": text[17:]}},
            {"type": "step_finish"},
        ]
        output = "\n".join(release.json.dumps(event) for event in events)
        self.assertEqual(release.parse_opencode_output(output)["added"], ["Added ABI checks #6"])
        for event in ({"type": "error"}, {"type": "tool_use"}, {"type": "text", "part": {}}):
            with self.assertRaises(release.NotesValidationError):
                release.parse_opencode_output(output + "\n" + release.json.dumps(event))
        with patch.dict("os.environ", {"GH_TOKEN": "write-token", "HF_TOKEN": "hf-key",
                                        "OPENROUTER_API_KEY": "router-key"}):
            env = release.opencode_environment(Path("/tmp/isolated"), "opencode-key")
        self.assertEqual(env["OPENCODE_API_KEY"], "opencode-key")
        for name in ("GH_TOKEN", "GITHUB_TOKEN", "HF_TOKEN", "OPENROUTER_API_KEY", "GITHUB_OUTPUT"):
            self.assertNotIn(name, env)

    def test_opencode_rejects_nonfree_model_before_download(self):
        with patch.object(release, "download_opencode") as download:
            with self.assertRaises(release.NotesValidationError):
                release.request_opencode_summary("key", "opencode/kimi-k3", "prompt", {})
        download.assert_not_called()

    def test_generate_skip_existing_tag_and_prepare_no_provider(self):
        release.prepare(self.api, 40, COMMIT)
        self.api.writes.clear()
        with patch.object(release, "model_summary") as model:
            self.assertIsNone(release.generate_notes(self.api, 40, COMMIT))
            release.prepare(self.api, 40, COMMIT)
        model.assert_not_called()
        self.assertEqual(self.api.writes, [])

    def test_summary_transfer_invalid_data_falls_back(self):
        for bad in ("not-base64!", "a" * 70000, release.base64.b64encode(b"{}").decode()):
            self.assertIsNone(release.decode_summary(bad))
        self.assertIsNone(release.decode_summary(""))
        sample = {**SUMMARY, "added": ["ABI — native #6"]}
        self.assertEqual(release.decode_summary(release.encode_summary(sample)), sample)

    def test_close_only_snapshot_then_milestone(self):
        release.prepare(self.api, 40)
        metadata, _ = release.decode_metadata(self.api.annotation["message"])
        self.assertEqual(metadata["issues"], [4, 6])
        self.api.writes.clear()
        release.close_milestone(self.api, TAG, COMMIT)
        self.assertEqual(self.api.writes, [
            ("issues/4", {"state": "closed", "state_reason": "completed"}),
            ("milestones/2", {"state": "closed"}),
        ])
        self.assertEqual(self.api.issues[1]["state"], "closed")
        self.assertEqual(self.api.milestones[0]["state"], "closed")
        self.api.writes.clear()
        release.close_milestone(self.api, TAG, COMMIT)
        self.assertEqual(self.api.writes, [])

    def test_package_milestone_defers_until_successful_push(self):
        self.api.pr["head"]["ref"] = "release/0.1.2"
        self.api.milestones[0]["title"] = "0.1.2"
        release.prepare(self.api, 40)
        self.api.writes.clear()
        release.close_milestone(self.api, "v0.1.2", COMMIT)
        self.assertEqual(self.api.writes, [])
        self.assertEqual(self.api.milestones[0]["state"], "open")
        release.finalize(self.api, "v0.1.2", COMMIT)
        self.assertEqual(self.api.release["tag_name"], "v0.1.2")
        release.close_milestone(self.api, "v0.1.2", COMMIT, package_pushed=True)
        self.assertEqual(self.api.milestones[0]["state"], "closed")
        self.assertEqual(self.api.issues[1]["state"], "closed")

    def test_changed_membership_rejected_before_writes(self):
        release.prepare(self.api, 40)
        self.api.issues.append({"number": 99, "title": "Later work", "state": "open"})
        self.api.writes.clear()
        with self.assertRaises(release.ReleaseError):
            release.close_milestone(self.api, TAG, COMMIT)
        self.assertEqual(self.api.writes, [])

    def test_open_pull_request_prevents_closure(self):
        release.prepare(self.api, 40)
        self.api.issues[2]["state"] = "open"
        self.api.writes.clear()
        with self.assertRaises(release.ReleaseError):
            release.close_milestone(self.api, TAG, COMMIT)
        self.assertEqual(self.api.writes, [])

    def test_manual_tags_never_close_issues(self):
        self.api.ref = {"object": {"type": "commit", "sha": COMMIT}}
        release.close_milestone(self.api, TAG, COMMIT)
        self.assertEqual(self.api.writes, [])
        self.api.ref = {"object": {"type": "tag", "sha": TAG_OBJECT}}
        self.api.annotation = {
            "tag": TAG, "message": "Manual notes",
            "object": {"type": "commit", "sha": COMMIT},
        }
        release.close_milestone(self.api, TAG, COMMIT)
        self.assertEqual(self.api.writes, [])

    def test_mismatched_metadata_rejected(self):
        release.prepare(self.api, 40)
        metadata, notes = release.decode_metadata(self.api.annotation["message"])
        metadata["milestone"] = 99
        self.api.annotation["message"] = notes + release.METADATA_PREFIX + release.json.dumps(metadata)
        self.api.writes.clear()
        with self.assertRaises(release.ReleaseError):
            release.close_milestone(self.api, TAG, COMMIT)
        self.assertEqual(self.api.writes, [])

    def test_closed_issue_reason_is_preserved(self):
        self.api.issues[0]["state_reason"] = "not_planned"
        release.prepare(self.api, 40)
        self.api.writes.clear()
        release.close_milestone(self.api, TAG, COMMIT)
        self.assertEqual(self.api.issues[0]["state_reason"], "not_planned")
        self.assertNotIn("issues/6", [path for path, _ in self.api.writes])

    def test_verified_commit_mismatch_rejected(self):
        with self.assertRaises(release.ReleaseError):
            release.prepare(self.api, 40, "c" * 40)
        self.assertEqual(self.api.writes, [])

    def test_dispatch_requires_github_release(self):
        release.prepare(self.api, 40, COMMIT)
        self.api.writes.clear()
        with self.assertRaises(release.ReleaseError):
            release.dispatch(self.api, TAG, COMMIT)
        self.assertEqual(self.api.writes, [])
        release.finalize(self.api, TAG, COMMIT)
        release.dispatch(self.api, TAG, COMMIT)
        self.assertEqual([path for path, _ in self.api.writes], [
            "releases", "actions/workflows/publish-nuget.yml/dispatches",
        ])
        self.assertEqual(self.api.writes[-1][1], {"ref": TAG})

    def test_publish_dispatch_failure_does_not_undo_release(self):
        release.prepare(self.api, 40, COMMIT)
        release.close_milestone(self.api, TAG, COMMIT)
        release.finalize(self.api, TAG, COMMIT)
        with patch.object(self.api, "post", side_effect=release.ReleaseError("Dispatch failed")):
            with self.assertRaises(release.ReleaseError):
                release.dispatch(self.api, TAG, COMMIT)
        self.assertEqual(self.api.release["tag_name"], TAG)
        self.assertEqual(self.api.milestones[0]["state"], "closed")
        self.assertIsNotNone(self.api.ref)

    def test_deterministic_notes_classify_issues_for_users(self):
        issues = [
            {"number": 10, "title": "Fix crash on startup", "state": "closed",
             "labels": [{"name": "bug"}]},
            {"number": 11, "title": "Rename the timeout option", "state": "closed",
             "labels": [{"name": "breaking-change"}]},
            {"number": 12, "title": "Add streaming support", "state": "open", "labels": []},
            {"number": 13, "title": "Change the default timeout", "state": "open", "labels": []},
            {"number": 14, "title": "Add the abandoned idea", "state": "closed",
             "state_reason": "not_planned", "labels": []},
        ]
        notes = release.make_notes("0.2.0", self.api.pr, {"description": ""}, issues)
        self.assertIn("PgInline 0.2.0.", notes)
        self.assertLess(notes.index("Rename the timeout option (#11)"),
                        notes.index("Change the default timeout (#13)"))
        self.assertLess(notes.index("Fix crash on startup (#10)"),
                        notes.index("## New features"))
        self.assertLess(notes.index("Add streaming support (#12)"),
                        notes.index("## Installation and upgrade"))
        self.assertLess(notes.index("## Installation and upgrade"),
                        notes.index("## Changelog"))
        self.assertIn("dotnet add package PgInline --version 0.2.0", notes)
        self.assertIn("https://github.com/AlexeyShirshov/pginline/releases", notes)
        self.assertNotIn("#14", notes)
        self.assertNotIn("Commit:", notes)

    def test_installation_notes_use_exact_tag_version(self):
        for tag in ("v0.1.1", "v0.2.0-alpha.2"):
            with self.subTest(tag=tag):
                version = tag[1:]
                notes = release.installation_notes(tag)
                self.assertIn(f"https://www.nuget.org/packages/PgInline/{version}", notes)
                self.assertIn(f"dotnet add package PgInline --version {version}", notes)
                self.assertIn(f"Install-Package PgInline -Version {version}", notes)
                self.assertIn(f"Update-Package PgInline -Version {version}", notes)
                self.assertIn("once this exact version", notes)
        with self.assertRaises(release.ReleaseError):
            release.installation_notes("latest")

    def test_finalize_is_idempotent(self):
        release.prepare(self.api, 40)
        release.finalize(self.api, TAG, COMMIT)
        self.assertEqual(self.api.writes[-1][0], "releases")
        _, notes = release.decode_metadata(self.api.annotation["message"])
        body = self.api.writes[-1][1]["body"]
        self.assertTrue(body.startswith(notes))
        self.assertIn("NuGet publishing runs independently", body)
        self.assertIn(release.installation_notes(TAG), body)
        self.assertNotIn(release.METADATA_PREFIX, body)
        self.api.writes.clear()
        release.finalize(self.api, TAG, COMMIT)
        self.assertEqual(self.api.writes, [])


if __name__ == "__main__":
    unittest.main()
