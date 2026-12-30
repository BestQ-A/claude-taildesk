"""Offline workspace protocol, containment, read-only Git and delivery regressions."""
import base64
import io
import json
import os
import subprocess
import sys
import tempfile
import unittest
import uuid
from pathlib import Path
from unittest.mock import patch

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "remote"))
import reader as r


class TestWorkspace(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.temp = Path(temp.name)
        self.root = self.temp / "workspace"
        self.index = self.temp / "index"
        self.projects = self.temp / "projects"
        for directory in (self.root, self.index, self.projects / "p"):
            directory.mkdir(parents=True, exist_ok=True)
        self.sid = "local_" + str(uuid.uuid4())
        self.cli = str(uuid.uuid4())
        self.meta = dict(sessionId=self.sid, cliSessionId=self.cli, title="fixture", cwd=str(self.root),
                         lastTurnEdgeAt=200, latestUserFrameAt=100, lastAssistantUuid="last",
                         lastAssistantCliSessionId=self.cli)
        (self.index / (self.sid + ".json")).write_text(json.dumps(self.meta), encoding="utf-8")
        transcript = self.projects / "p" / (self.cli + ".jsonl")
        transcript.write_text(json.dumps(dict(type="assistant", sessionId=self.cli, uuid="last",
                              message=dict(role="assistant", content="visible", stop_reason="end_turn"))) + "\n",
                              encoding="utf-8")
        os.utime(transcript, (1, 1))
        self.cat = r.Catalog(self.index, self.projects)

    def write(self, name, data=b"data\n"):
        file = self.root / name
        file.parent.mkdir(exist_ok=True, parents=True)
        file.write_bytes(data)
        return file

    def read(self, action, name=""):
        return self.cat.workspace(action, self.sid, name)

    def git(self, *args, input=None):
        exe = r.workspace_git_executable()
        self.assertIsNotNone(exe, "Git is required for the real temporary Git fixture")
        env = dict(os.environ, GIT_AUTHOR_NAME="Release fixture", GIT_AUTHOR_EMAIL="fixture@example.invalid",
                   GIT_COMMITTER_NAME="Release fixture", GIT_COMMITTER_EMAIL="fixture@example.invalid")
        return subprocess.run([exe, *args], cwd=self.root, env=env, input=input, stdout=subprocess.PIPE,
                              stderr=subprocess.PIPE, timeout=12, check=True).stdout.strip()

    def init_git(self):
        self.git("init", "-b", "main")

    def baseline(self):
        # Create fixture history via Git plumbing. The product repository is never a target.
        self.git("add", "--", ".")
        tree = self.git("write-tree").decode("ascii")
        commit = self.git("commit-tree", tree, "-m", "temporary test fixture").decode("ascii")
        self.git("update-ref", "refs/heads/main", commit)

    def directory_link(self, link, target):
        try:
            link.symlink_to(target, target_is_directory=True)
        except OSError:
            if os.name != "nt":
                raise
            subprocess.run(["cmd.exe", "/d", "/c", "mklink", "/J", str(link), str(target)],
                           stdout=subprocess.PIPE, stderr=subprocess.PIPE, check=True, timeout=10)

    def test_fs_list_sandbox_and_sorting(self):
        for name in ("z-folder/child.txt", "A-folder/nested/item.txt", ".cache/data.txt",
                     "node_modules/pkg/index.js", ".git/config", ".env", "a-first.txt", "C-second.txt"):
            self.write(name)
        for i in range(220):
            self.write(f"z{i:03}.txt")
        reply = self.read("fs_list")
        self.assertTrue(reply["truncated"])
        self.assertEqual((len(reply["entries"]), reply["total"]), (200, 227))
        self.assertEqual([item["name"] for item in reply["entries"][:7]],
                         ["A-folder", "z-folder", ".cache", "node_modules", ".env", "a-first.txt", "C-second.txt"])
        self.assertEqual(reply["rootHash"], r.digest(self.root.as_posix().upper()))
        self.assertTrue(reply["entries"][4]["sensitive"])
        self.assertEqual([item["path"] for item in self.read("fs_list", "A-folder")["entries"]],
                         ["A-folder/nested"])

    def test_fs_rejects_traversal_and_symlink_escape(self):
        outside = self.temp / "other"
        outside.mkdir()
        (outside / "outside.txt").write_text("outside", encoding="utf-8")
        self.directory_link(self.root / "escape", outside)
        for action in ("fs_read", "fs_raw", "fs_list"):
            drive_path = chr(90) + r":\outside.txt"
            for name in ("../other/outside.txt", str(outside), drive_path, "escape/outside.txt", "escape"):
                with self.subTest(action=action, name=name):
                    self.assertEqual(self.read(action, name), dict(error="outside_workspace"))
            self.assertEqual(self.read(action, "bad\x7fpath"), dict(error="invalid_path"))
        self.assertEqual(self.read("fs_list")["entries"], [])
        self.assertEqual(self.cat.workspace("fs_list", "../index", ""), dict(error="missing"))
        self.assertEqual(self.read("git_diff", "escape/outside.txt"), dict(error="outside_workspace"))

    def test_fs_blocks_sensitive_files(self):
        blocked = (".env", ".env.production", "id_rsa", "server.key", "cert.pem", "credentials.json",
                   "appsettings.Secrets.json", ".npmrc", ".git/config", "dev.P12", "id_ecdsa.pub",
                   "foo.cookie", "old-passwd.csv", "access-token.json", ".netrc", ".pypirc",
                   "secret-folder/innocent.txt", r".git\config", ".key")
        for action in ("fs_read", "fs_raw", "git_diff"):
            for name in blocked:
                with self.subTest(action=action, name=name):
                    self.assertEqual(self.read(action, name), dict(error="blocked_secret"))
        for allowed in (".env.example", ".env.sample", ".env.template"):
            self.write(allowed, b"describe the expected settings")
            self.assertEqual(self.read("fs_read", allowed)["kind"], "text")
        self.write(".git/config", b"never read")
        self.directory_link(self.root / "innocent", self.root / ".git")
        self.assertEqual(self.read("fs_list", "innocent"), dict(error="blocked_secret"))
        self.assertEqual(self.read("fs_read", "innocent/config"), dict(error="blocked_secret"))
        self.assertEqual(self.read("fs_raw", "innocent/config"), dict(error="blocked_secret"))

    def test_fs_blocks_hard_link_and_checks_resolved_names(self):
        secret = self.write(".env", b"token=MUSTNOTLEAK\n")
        os.link(secret, self.root / "alias.txt")
        for action in ("fs_read", "fs_raw", "git_diff"):
            self.assertEqual(self.read(action, "alias.txt"), dict(error="blocked_secret"))
        alias = next(row for row in self.read("fs_list")["entries"] if row["name"] == "alias.txt")
        self.assertTrue(alias["sensitive"])
        # Model the long name returned by resolve() for an alternate Windows short name.
        with patch.object(r, "workspace_resolve", return_value=secret.resolve(strict=True)):
            self.assertEqual(self.read("fs_read", "ENV~1"), dict(error="blocked_secret"))

    def test_fs_read_text_redacts_and_truncates(self):
        data = (b"welcome\ntoken=OFFLINE-EXAMPLE\n"
                + (b"-----BEGIN RSA " + b"PRIVATE KEY-----\nPRIVATE-EXAMPLE\n-----END RSA PRIVATE KEY-----\n")
                + b"not secret\n" * 28000)
        self.write("sample.html", data)
        reply = self.read("fs_read", "sample.html")
        self.assertEqual((reply["kind"], reply["size"], reply["ext"]), ("text", len(data), ".html"))
        self.assertTrue(reply["isHtml"] and reply["truncated"])
        self.assertIn("welcome", reply["content"])
        self.assertNotIn("EXAMPLE", reply["content"])
        self.assertIn("•••", reply["content"])
        self.assertLessEqual(len(reply["content"].encode("utf-8")), r.WORKSPACE_TEXT)
        self.assertEqual(reply["lines"], len(reply["content"].splitlines()))

    def test_fs_read_image_and_binary(self):
        for name, mime, data in (("tiny.png", "image/png", b"\x89PNG\r\n\x1a\n"),
                                 ("tiny.jpg", "image/jpeg", b"\xff\xd8\xff\xd9")):
            self.write(name, data)
            reply = self.read("fs_read", name)
            self.assertEqual((reply["kind"], reply["mime"], base64.b64decode(reply["base64"])),
                             ("image", mime, data))
        wide = self.write("large.png")
        with wide.open("ab") as stream:
            stream.truncate((2 << 20) + 1)
        self.assertEqual(self.read("fs_read", "large.png")["kind"], "too_large")
        self.write("binary.dat", b"hello\x00world")
        self.assertEqual(self.read("fs_read", "binary.dat")["kind"], "binary")
        fake = self.write("fake.png", b"token=FAKEIMAGEEXAMPLE\n")
        content = self.read("fs_read", fake.name)
        self.assertEqual(content["kind"], "text")
        self.assertNotIn("FAKEIMAGEEXAMPLE", content["content"])
        target = self.write("plain.txt", b"token=IMAGEALIASEXAMPLE\n")
        with patch.object(r, "workspace_target", return_value=target):
            content = self.read("fs_read", "innocent.png")
            self.assertEqual(content["kind"], "text")
            self.assertNotIn("IMAGEALIASEXAMPLE", content["content"])
            self.assertEqual(self.read("fs_raw", "innocent.png"), dict(error="unsupported_type"))

    def test_text_and_diff_redact_credentials_crossing_byte_limit(self):
        self.init_git()
        for prefix in (b"Bearer ABCDE", b"sk-ABCDEFGHI"):
            suffix = b"JKLMNOPQRSTUVW\n"
            with self.subTest(prefix=prefix):
                self.write("read.txt", b"." * (r.WORKSPACE_TEXT - len(prefix)) + prefix + suffix)
                read = self.read("fs_read", "read.txt")
                header = b"--- /dev/null\n+++ b/untracked.txt\n@@ -0,0 +1,1 @@\n+"
                padding = r.WORKSPACE_TEXT - len(header) - len(prefix)
                self.write("untracked.txt", b"." * padding + prefix + suffix)
                diff = self.read("git_diff", "untracked.txt")
                self.assertTrue(read["truncated"] and diff["truncated"])
                for output in (read["content"], diff["diff"]):
                    self.assertNotIn(prefix.decode("ascii"), output)
                    self.assertNotIn(suffix.decode("ascii").strip(), output)
                    self.assertGreater(len(output), r.WORKSPACE_TEXT - 32)
                    self.assertLessEqual(len(output.encode("utf-8")), r.WORKSPACE_TEXT)
        self.write("plain.txt", b"." * (r.WORKSPACE_TEXT + 20))
        read = self.read("fs_read", "plain.txt")
        self.assertTrue(read["truncated"])
        self.assertEqual(read["content"], "." * r.WORKSPACE_TEXT)

    def test_fs_raw_whitelist_and_size_limit(self):
        supported = {"网页.html": "text/html", "page.js": "text/javascript", "main.css": "text/css",
                     "shape.svg": "image/svg+xml", "data.json": "application/json", "img.png": "image/png"}
        for name, mime in supported.items():
            data = f"原始字节 {name}".encode("utf-8")
            self.write(name, data)
            reply = self.read("fs_raw", name)
            self.assertEqual((reply["size"], reply["mime"], base64.b64decode(reply["base64"])),
                             (len(data), mime, data))
        for name in ("bad.exe", "bad.dll", "bad.ps1"):
            self.write(name)
            self.assertEqual(self.read("fs_raw", name)["error"], "unsupported_type")
        self.assertEqual(self.read("fs_raw", ".git/config"), dict(error="blocked_secret"))
        large = self.write("wide.js")
        with large.open("ab") as stream:
            stream.truncate((8 << 20) + 1)
        self.assertEqual(self.read("fs_raw", "wide.js"), dict(error="too_large"))

    def test_git_status_non_repo_and_real_repo(self):
        self.assertFalse(self.read("git_status")["isGit"])
        self.init_git()
        self.write("staged.txt")
        self.write("modified.txt")
        self.git("add", "staged.txt", "modified.txt")
        self.write("modified.txt", b"unstaged large modification")
        self.write("vendor/packs/one.txt")
        self.write("vendor/packs/two.txt")
        self.write(".env")
        before = (self.root / ".git" / "index").read_bytes()
        result = self.read("git_status")
        self.assertTrue(result["isGit"], result)
        self.assertEqual(result["branch"], "main")
        entries = result["changes"]
        self.assertEqual([item["path"] for item in entries], ["modified.txt", "staged.txt", ".env", "vendor"])
        self.assertTrue(entries[0]["unstaged"] and entries[0]["staged"])
        self.assertTrue(entries[1]["staged"] and not entries[1]["unstaged"])
        self.assertTrue(entries[2]["sensitive"] and not entries[2]["staged"])
        self.assertEqual((self.root / ".git" / "index").read_bytes(), before)
        self.assertFalse((self.root / ".git" / "index.lock").exists())

    def test_git_status_subdirectory_isolation_and_cap(self):
        self.init_git()
        self.write("sub/track.txt")
        self.write("sibling/secret-path.txt")
        self.baseline()
        self.write("sub/track.txt", b"modified")
        self.write("sibling/secret-path.txt", b"changed")
        for i in range(270):
            self.write(f"sub/new{i:03}.txt")
        self.cat.records[self.sid]["cwd"] = str(self.root / "sub")
        result = self.read("git_status")
        self.assertTrue(result["isGit"], result)
        self.assertEqual((result["total"], len(result["changes"]), result["truncated"]), (271, 250, True))
        self.assertEqual(result["changes"][0]["path"], "track.txt")
        self.assertNotIn("sibling", json.dumps(result))
        self.assertIn("+modified", self.read("git_diff", "track.txt")["diff"])

    def test_git_diff_redacts_and_blocks_secrets(self):
        self.init_git()
        self.write("tracked.md", b"old text\n")
        self.baseline()
        self.write("tracked.md", b"hello\nBearer TESTTOKENEXAMPLE\npassword=OFFLINE-EXAMPLE\n")
        self.write("added.md", b"new untracked\n")
        diff = self.read("git_diff", "tracked.md")
        self.assertIn("+hello", diff["diff"])
        self.assertIn("-old text", diff["diff"])
        self.assertNotIn("EXAMPLE", diff["diff"])
        self.assertIn("+new untracked", self.read("git_diff", "added.md")["diff"])
        self.assertEqual(self.read("git_diff", ".env"), dict(error="blocked_secret"))
        self.assertEqual(self.read("git_diff", "../outside"), dict(error="outside_workspace"))

    def test_workspace_actions_never_affect_delivery_or_guard(self):
        self.write("tracked.txt")
        guard = self.cat.guard(self.sid)
        self.assertIsNotNone(guard)
        delivery = r.Delivery(self.temp / "receipts", None)
        sentinel = object()
        delivery.ticket = sentinel
        original_handle = delivery.handle

        def check_ticket(catalog, request):
            self.assertIs(delivery.ticket, sentinel)
            return original_handle(catalog, request)

        requests = [dict(action=action, id=self.sid, path="" if action in ("fs_list", "git_status")
                         else "tracked.txt") for action in r.WORKSPACE_ACTIONS]
        requests.extend([dict(action="fs_list", id=self.sid, cwd=str(self.temp)),
                         dict(action="commit", id=self.sid, expectedHost="WORKSTATION-A", sessionSource="claude-3p"),
                         dict(action="send", id=self.sid)])
        payload = b"{}\n" + b"".join(json.dumps(item).encode("ascii") + b"\n" for item in requests)
        with patch.dict(os.environ, {"COMPUTERNAME": "WORKSTATION-A", "LOCALAPPDATA": str(self.temp)}), \
             patch.object(r, "Catalog", return_value=self.cat), patch.object(r, "Delivery", return_value=delivery), \
             patch.object(r, "desktop") as desktop, patch.object(r, "agent_states") as states, \
             patch.object(r, "running_desktop_version", return_value="20.3155.2"), \
             patch.object(delivery, "handle", side_effect=check_ticket) as handle, \
             patch.object(sys, "stdin", io.TextIOWrapper(io.BytesIO(payload))), \
             patch.object(sys, "stdout", io.StringIO()) as out:
            r.serve()
            results = [json.loads(line) for line in out.getvalue().splitlines()]
            desktop.assert_not_called()
            states.assert_not_called()
            handle.assert_called_once_with(self.cat, requests[-2])
        self.assertEqual(results[-3:], [dict(error="invalid_path"), dict(error="text"), dict(error="unknown")])
        self.assertEqual(self.cat.guard(self.sid), guard)
        self.assertFalse(delivery.root.exists())
        self.assertEqual(results[0]["entries"][0]["path"], "tracked.txt")

    def test_git_content_filter_commands_are_disabled(self):
        keys = b"filter.lfs.clean\0filter.lfs.process\0filter.lfs.required\0filter.lfs.process\0"
        with patch.object(r, "workspace_git", return_value=(keys, 0, False)):
            args = r.workspace_git_filters(self.root, "git")
        self.assertEqual(args, ["-c", "filter.lfs.clean=", "-c", "filter.lfs.process=",
                                "-c", "filter.lfs.required=false"])

    def test_git_diff_pathspec_is_literal_and_output_bounded(self):
        self.init_git()
        self.write("ab.txt", b"neighbor\n")
        self.write("a[b].txt", b"baseline\n")
        self.baseline()
        self.write("ab.txt", b"other path must stay out\n")
        self.write("a[b].txt", b"bounded output\n" * 30000)
        result = self.read("git_diff", "a[b].txt")
        self.assertTrue(result["truncated"], result.get("error"))
        self.assertIn("+bounded output", result["diff"])
        self.assertNotIn("other path", result["diff"])
        self.assertLessEqual(len(result["diff"].encode("utf-8")), r.WORKSPACE_TEXT)

    def test_git_status_deleted_file_keeps_strict_diff_boundary(self):
        self.init_git()
        file = self.write("d/gone.txt")
        self.baseline()
        file.unlink()
        file.parent.rmdir()
        self.assertEqual([(row["code"], row["path"]) for row in self.read("git_status")["changes"]],
                         [(" D", "d/gone.txt")])
        self.assertEqual(self.read("git_diff", "d/gone.txt"), dict(error="missing"))

    def test_git_diff_unborn_head_combines_index_and_worktree(self):
        self.init_git()
        self.write("staged.txt", b"index content\n")
        self.git("add", "staged.txt")
        self.write("staged.txt", b"worktree content\n")
        diff = self.read("git_diff", "staged.txt")["diff"]
        self.assertIn("+index content", diff)
        self.assertIn("+worktree content", diff)


if __name__ == "__main__":
    unittest.main()
