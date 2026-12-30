"""Offline regressions for reader UI state, attempt identity and opt-in focus."""
import gzip
import json
import os
import sys
import time
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

import test_reader
import reader as r


class InteractionState(unittest.TestCase):
    def setUp(self):
        fixture = test_reader.TestReader()
        fixture.setUp()
        self.addCleanup(fixture.doCleanups)
        self.fixture = fixture
        self.catalog = fixture.cat()
        self.sid, self.cli = fixture.sid, fixture.cli
        self.req = dict(id=self.sid, current=self.sid, text="safe local fixture")
        self.root = fixture.idx.parent / "receipts"
        self.ui = Mock(return_value=dict(eligible=True, pair="pair", current=self.sid))
        self.flow = r.Delivery(self.root, self.ui)
        block = patch.object(r.subprocess, "run", side_effect=AssertionError("no external calls"))
        block.start()
        self.addCleanup(block.stop)

    def state(self, kind="idle"):
        return self.fixture.cat().listing({self.cli: kind})["items"][0]

    def send_mock(self):
        ticket = self.flow.handle(self.catalog, dict(action="prepare", **self.req))
        self.assertNotEqual(ticket["ticket"], ticket["attempt"])
        self.assertEqual(len(ticket["attempt"]), 32)
        result = self.flow.handle(self.catalog, dict(
            action="commit", **self.req, decision=r.DECISION, ticket=ticket["ticket"]))
        self.assertEqual(result["delivery"], "pending")
        return ticket["attempt"]

    def add_reply(self):
        for role, value, key, parent in (("user", self.req["text"], "user1", "last"),
                                         ("assistant", "answer", "reply1", "user1")):
            row = dict(type=role, sessionId=self.cli, uuid=key, parentUuid=parent,
                       entrypoint="claude-desktop-3p", userType="external", turnOrigin="human",
                       message=dict(role=role, content=value, stop_reason="end_turn"))
            with self.fixture.file.open("ab") as f:
                f.write(json.dumps(row).encode() + b"\n")
        self.fixture.meta["lastAssistantUuid"] = "reply1"
        self.fixture.index()
        os.utime(self.fixture.file, (1, 1))
        self.catalog = self.fixture.cat()

    def test_stable_positions_with_duplicate_lines(self):
        self.fixture.file.write_bytes(self.fixture.line("equal")*42)
        recent = self.catalog.page(self.sid)
        prior = self.catalog.page(self.sid, **recent["next"])
        self.assertEqual(len({t["key"] for t in prior["rows"]+recent["rows"]}), 42)
        with self.fixture.file.open("ab") as f:
            f.write(self.fixture.line("equal"))
        self.assertEqual(self.catalog.page(self.sid)["rows"][:-1], recent["rows"][1:])

    def test_reasons_do_not_bypass_server_guard(self):
        self.assertTrue(self.state()["ready"])
        for kind in ["busy", "history", "waiting", "unknown"]:
            self.assertFalse(self.state(kind)["ready"])
            self.assertEqual(self.state(kind)["blockedReason"], kind)
        self.fixture.file.touch()
        data = self.state()
        self.assertEqual(data["blockedReason"], "recent")
        self.assertTrue(0 < data["waitSeconds"] <= r.QUIET_SECONDS + 1)
        self.assertFalse(data["ready"])
        self.fixture.meta["queuedSideSessionNotes"] = ["untrusted"]
        self.fixture.index()
        self.assertEqual(self.state()["blockedReason"], "queued")
        self.fixture.meta["isArchived"] = True
        self.fixture.index()
        self.assertEqual(self.state()["blockedReason"], "archived")

    def test_damaged_prior_list_isolated(self):
        other = "local_00000000-0000-4000-8000-000000000009"
        meta = dict(self.fixture.meta, sessionId=other, cliSessionId=other[6:], title="broken", priorCliSessionIds=7)
        (self.fixture.idx / (other + ".json")).write_text(json.dumps(meta), encoding="utf8")
        data = self.fixture.cat().listing({self.cli: "idle"})
        self.assertEqual([s["id"] for s in data["items"]], [self.sid])
        self.assertEqual(data["invalid"], 1)
        self.assertTrue(data["items"][0]["ready"])

    def test_invalid_clock_cannot_overflow_client_or_enable_writes(self):
        for value in (253402300799990, 10**90, 1e90):
            self.fixture.meta["lastActivityAt"] = value
            self.fixture.index()
            item = self.state()
            self.assertLessEqual(item["waitSeconds"], 2**31 - 1)
            self.assertFalse(item["ready"])
            self.assertEqual(item["blockedReason"], "clock")

    def test_attempt_survives_reconnect_without_plaintext(self):
        key = self.send_mock()
        again = r.Delivery(self.root, self.ui)
        self.assertEqual(again.handle(self.catalog, dict(action="track", id=self.sid)),
                         {"delivery":"pending", "attempt":key})
        self.add_reply()
        summary = r.receipt_summary(self.catalog, self.root, self.sid)
        self.assertEqual(summary, {"delivery":"replied", "attempt":key})
        self.assertNotIn(self.req["text"], next(self.root.glob("*.json")).read_text())
        new = self.flow.handle(self.catalog, dict(action="prepare", **self.req))
        self.assertNotEqual(new["attempt"], key)
        self.assertEqual(r.receipt_summary(self.catalog, self.root, self.sid)["attempt"], key)

    def test_legacy_receipt_never_invents_new_attempt(self):
        self.send_mock()
        self.add_reply()
        f = next(self.root.glob("*.json"))
        data = json.loads(f.read_bytes())
        del data["attempt"]
        r.store_receipt(f, data)
        self.assertEqual(r.receipt_summary(self.catalog, self.root, self.sid),
                         {"delivery":"replied", "attempt":""})
        f.write_bytes(b"{")
        self.assertEqual(r.delivery_status(self.catalog, self.root, self.sid),"conflict")

    def test_refocus_requires_matching_replied_idle_session(self):
        req = dict(action="refocus", id=self.sid, current=self.sid)
        self.assertEqual(self.flow.handle(self.catalog, req)["error"], "not_idle")
        self.ui.assert_not_called()
        self.send_mock()
        self.ui.reset_mock()
        self.assertEqual(self.flow.handle(self.catalog, req)["error"], "not_idle")
        self.add_reply()
        self.assertEqual(self.flow.handle(self.catalog, req | dict(current="other"))["error"], "changed")
        self.fixture.file.touch()
        self.assertEqual(self.flow.handle(self.catalog, req)["error"], "not_idle")
        self.ui.assert_not_called()
        os.utime(self.fixture.file, (1,1))
        self.flow.handle(self.catalog, req)
        self.ui.assert_called_once()
        _, passed, guard = self.ui.call_args.args
        self.assertEqual(guard["id"], self.sid)
        self.assertEqual(passed["action"],"refocus")
        self.assertNotIn("text",passed)
        self.assertEqual(r.digest(passed["salt"] + self.req["text"]),passed["body"])

    def test_refocus_code_has_no_click_write_or_global_input(self):
        source = (test_reader.ROOT / "remote" / "window.ps1").read_text(encoding="utf-8")
        scoped = source.split("if ($req.action -eq 'refocus') {",1)[1].split("$text=$req.text",1)[0]
        self.assertIn("$h -cne $req.body",scoped)
        self.assertIn("!(Ready $id)",scoped)
        self.assertIn(".SetFocus()",scoped)
        for prohibited in (".Invoke(", ".SetValue(", "SendKeys", "Clipboard"):
            self.assertNotIn(prohibited,scoped)
        body = "\n".join(s.strip() for s in source.splitlines() if not s.lstrip().startswith("#"))
        bridge = (test_reader.ROOT / "remote" / "interactive.ps1").read_text(encoding="utf-8")
        loader = bridge.split("$loader = @'\n", 1)[1].split("\n'@", 1)[0]
        packed = gzip.compress(body.replace("__PIPE__", "a"*44).encode("utf8"))
        encoded_loader_chars = (len(loader) + 4*((len(packed)+2)//3))*2*4//3 + 4
        self.assertLess(encoded_loader_chars, 28000)

    def test_stage_rejects_commands_without_desktop(self):
        with patch.object(r, "agent_states", return_value={self.cli:"idle"}):
            for text in ("/resume", "!run", "#other", "<system-reminder>hidden"):
                result = r.desktop(self.catalog, dict(action="draft", **(self.req | {"text":text})), {})
                self.assertEqual(result, {"error":"text"})


if __name__ == "__main__":
    unittest.main()
