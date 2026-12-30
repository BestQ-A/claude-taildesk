"""No network, model calls or desktop interactions."""
import io, json, os, sys, tempfile, time, unittest, uuid
from pathlib import Path
from unittest.mock import patch

ROOT=Path(__file__).resolve().parent.parent
sys.path.insert(0,str(ROOT/"remote"))
import reader as r

class TestReader(unittest.TestCase):
    def setUp(self):
        temp=tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        root=Path(temp.name)
        self.idx=root/"index"
        self.projects=root/"projects"
        self.idx.mkdir()
        (self.projects/"p").mkdir(parents=True)
        self.sid="local_"+str(uuid.uuid4())
        self.cli=str(uuid.uuid4())
        self.file=self.projects/"p"/(self.cli+".jsonl")
        self.meta=dict(sessionId=self.sid,cliSessionId=self.cli,title="synthetic",lastActivityAt=500,
                       lastTurnEdgeAt=200,latestUserFrameAt=100,lastAssistantUuid="last",lastAssistantCliSessionId=self.cli)
        self.index()
        self.file.write_bytes(self.line("final"))
        os.utime(self.file,(1,1))
    def index(self):
        (self.idx/(self.sid+".json")).write_text(json.dumps(self.meta),encoding="utf8")
    def cat(self):return r.Catalog(self.idx,self.projects)
    def line(self,text,cli=None):
        return json.dumps(dict(type="assistant",sessionId=cli or self.cli,uuid="last",
            message=dict(role="assistant",content=text,stop_reason="end_turn")),ensure_ascii=False).encode("utf8")+b"\n"
    def test_reject_wrong_owner(self):
        self.file.write_bytes(self.line("other",str(uuid.uuid4()))*58)
        page=self.cat().page(self.sid)
        self.assertEqual((page["foreign"],page["rows"]),(58,[]))
    def test_path_and_duplicates(self):
        self.assertEqual(self.cat().page("../x")["error"],"missing")
        (self.projects/"q").mkdir()
        (self.projects/"q"/self.file.name).write_bytes(self.line("wrong"))
        self.assertTrue(self.cat().page(self.sid)["missing"])
    def test_paging_unicode(self):
        rows=["中文 "+str(i)+"!"*1001 for i in range(180)]
        self.file.write_bytes(b"".join(self.line(s) for s in rows).rstrip())
        c=self.cat();more={};seen=[]
        while more is not None:
            page=c.page(self.sid,**more)
            seen=[row["text"] for row in page["rows"]]+seen
            more=page["next"]
        self.assertEqual(rows,seen)
    def test_segments(self):
        prior=str(uuid.uuid4())
        self.meta["priorCliSessionIds"]=[prior]
        self.index()
        (self.file.parent/(prior+".jsonl")).write_bytes(self.line("before",prior))
        c=self.cat()
        self.assertEqual(c.page(self.sid,**c.page(self.sid)["next"])["rows"][0]["text"],"before")
        self.assertEqual(c.page(self.sid,binding="x")["error"],"changed")
    def test_ignored_blocks(self):
        self.file.write_bytes(b'not-json\n'+self.line([dict(type="thinking",text="omit"),
                dict(type="tool_result",content="omit"),dict(type="text",text="visible")]))
        result=self.cat().page(self.sid)
        self.assertEqual(result["skipped"],1)
        self.assertEqual(result["rows"][0]["text"],"visible")
    def test_redactions(self):
        fixture = "EXAMPLE123456789"
        pem_header = "-----BEGIN RSA " + "PRIVATE KEY-----"
        for s in [f"ANTHROPIC_API_KEY={fixture}", f"Bearer {fixture}",
                  '{"secret":' + json.dumps(fixture) + '}', "sk-" + fixture,
                  f"{pem_header}\n{fixture}\n-----END RSA PRIVATE KEY-----"]:
            self.assertNotIn("EXAMPLE",r.clean(s))
    def test_guard_status(self):
        c=self.cat()
        for state in ("busy","waiting","unknown","history",None):
            self.assertFalse(c.listing({self.cli:state})["items"][0]["ready"])
        self.assertTrue(c.listing({self.cli:"idle"})["items"][0]["ready"])
        self.assertFalse(c.listing()["items"][0]["ready"])
        self.meta["queuedSideSessionNotes"]=[1];self.index()
        self.assertIsNone(self.cat().guard(self.sid))

    def add_session(self, **fields):
        sid="local_"+str(uuid.uuid4())
        meta=dict(sessionId=sid,cliSessionId=str(uuid.uuid4()),title="fixture",**fields)
        (self.idx/(sid+".json")).write_text(json.dumps(meta),encoding="utf8")
        return sid

    def links(self, catalog):
        items=catalog.listing()["items"]
        self.assertCountEqual([x["id"] for x in items],catalog.records)
        self.assertEqual(items,sorted(items,key=lambda x:-x["stamp"]))
        return {x["id"]:(x["parentId"],x["spawnKind"]) for x in items}

    def test_listing_parent_and_spawn_kind(self):
        parent=dict(sessionId=self.sid)
        expected={self.sid:("","")}
        for kind,fields in [
            ("side",dict(spawnedFrom=dict(parent,sideSession=True),forkedFromSessionId=self.sid)),
            ("handoff",dict(spawnedFrom=dict(parent,sideSession=True,handOff=True))),
            ("child",dict(spawnedFrom=dict(parent,handOff=1,sideSession="true"))),
            ("fork",dict(forkedFromSessionId=self.sid)),
            ("fork",dict(spawnedFrom=parent,forkedFromSessionId=self.sid)),
            ("fork",dict(spawnedFrom=dict(sessionId=7,handOff=True),forkedFromSessionId=self.sid)),
        ]:
            expected[self.add_session(lastActivityAt=100*len(expected),**fields)]=(self.sid,kind)
        other=self.add_session(spawnedFrom=parent,forkedFromSessionId=next(reversed(expected)))
        expected[other]=(self.sid,"child")
        self.assertEqual(self.links(self.cat()),expected)

    def test_listing_ignores_untrusted_or_missing_parent(self):
        for bad in [2, [], "spoof", {}, dict(sessionId=self.sid), dict(sessionId="local_"+str(uuid.uuid4())),
                    dict(sessionId="not-a-local-id"), dict(sessionId=[self.sid])]:
            self.meta["spawnedFrom"]=bad
            self.index()
            self.assertEqual(self.links(self.cat()),{self.sid:("","")})
        self.add_session(forkedFromSessionId=[self.sid])
        self.add_session(spawnedFrom=dict(sessionId="invalid"),forkedFromSessionId=self.sid)
        self.add_session(spawnedFrom=7,forkedFromSessionId=self.sid)
        self.add_session(spawnedFrom=dict(sessionId=self.sid),forkedFromSessionId=3)
        self.assertEqual(set(self.links(self.cat()).values()),{("","")})

    def test_listing_breaks_parent_cycles(self):
        for size in (2,3):
            ids=[self.add_session() for _ in range(size)]
            leaf=self.add_session(forkedFromSessionId=ids[0])
            c=self.cat()
            for i,sid in enumerate(ids):
                c.records[sid]["spawnedFrom"]=dict(sessionId=ids[i-1],sideSession=True)
            links=self.links(c)
            self.assertEqual(links[leaf],(ids[0],"fork"))
            for sid,(parent,kind) in links.items():
                self.assertEqual(bool(parent),bool(kind))
                seen=set()
                while sid:
                    self.assertNotIn(sid,seen)
                    seen.add(sid)
                    sid=links[sid][0]

    def test_listing_parent_does_not_leak_metadata_or_affect_guard(self):
        parent=self.add_session()
        c=self.cat()
        guard=c.guard(self.sid)
        self.assertIsNotNone(guard)
        def child():
            return next(x for x in c.listing({self.cli:"idle"})["items"] if x["id"]==self.sid)
        old=child()
        self.assertTrue(old["ready"])
        m=c.records[self.sid]
        m.update(cwd=str(self.idx.parent/"demo"),spawnedFrom=dict(sessionId=parent,title="private-title",
                 name="private-name",taskId="private-task",extra="private-extra"))
        self.assertEqual(child(),dict(old,parentId=parent,spawnKind="child",project="demo"))
        self.assertNotIn("private-",json.dumps(c.listing()))
        self.assertEqual(c.guard(self.sid),guard)
        m["interruptedAwaitingPerson"]=True
        self.assertIsNone(c.guard(self.sid))
        self.assertFalse(child()["ready"])

    def test_listing_multilevel_real_shape_ignores_stale_start_chain(self):
        mid=self.add_session(spawnedFrom=dict(sessionId=self.sid))
        leaf=self.add_session(spawnedFrom=dict(sessionId=mid,sideSession=True),isArchived=True,
                              startChain=dict(depth=1,firstSessionId=self.sid))
        self.assertEqual(self.links(self.cat()),{self.sid:("",""),mid:(self.sid,"child"),leaf:(mid,"side")})

    def test_recent_or_invalid_turn(self):
        self.file.write_bytes(self.line("new"))
        self.assertIsNone(self.cat().guard(self.sid))
        self.file.write_bytes(self.line("other").replace(b"end_turn",b"tool_use"))
        os.utime(self.file,(1,1))
        self.assertIsNone(self.cat().guard(self.sid))
    def test_guard_refuses_busy_action(self):
        with patch.object(r,"agent_states",return_value={self.cli:"busy"}), patch.object(r.subprocess,"run") as call:
            result=r.desktop(self.cat(),dict(id=self.sid,current=self.sid,action="select"),{})
            self.assertEqual(result,dict(error="not_idle"))
            call.assert_not_called()
    def test_no_unconfirmed_send_route(self):
        source=(ROOT/"remote"/"window.ps1").read_text(encoding="utf-8")
        invokes=[x.strip().split(".")[0] for x in source.splitlines() if ".Invoke()" in x]
        self.assertEqual(invokes,["$it","$go[0]","$final"])
        self.assertEqual(source.count("$final.invoke.Invoke()"),1)
        self.assertIn("$req.decision -cne 'confirm-original-send-v1'",source)
        self.assertIn("$final.pair -cne $first",source)
        self.assertNotIn("SendKeys",source)
        self.assertIn("SetValue([string][char]10)",source)
        self.assertIn("StringComparison]::Ordinal",source)
        with patch.dict(os.environ,{"COMPUTERNAME":"WORKSTATION-A","LOCALAPPDATA":str(self.idx)}), \
             patch.object(r,"Catalog",return_value=self.cat()),patch.object(r,"desktop") as call, \
             patch.object(sys,"stdin",io.TextIOWrapper(io.BytesIO(b'{}\n{"action":"send"}\n'))), \
             patch.object(sys,"stdout",io.StringIO()) as out:
            r.serve()
            self.assertEqual(json.loads(out.getvalue()),{"error":"unknown"})
            call.assert_not_called()


class TestSourceProbe(unittest.TestCase):
    def test_running_sources_filters_output_and_handles_failure(self):
        with patch.object(r, "run_powershell_readonly") as probe:
            probe.return_value = ["claude-3p", "claude-3p", "unknown", None, {}, "claude-official"]
            self.assertEqual(r.running_sources(), set(r.SOURCES))
            script = probe.call_args.args[0]
            self.assertIn("Get-Process -Name claude ", script)
            for forbidden in ("agents", "MainWindow", "Start-Process", "Invoke-Expression"):
                self.assertNotIn(forbidden, script)
            for unexpected in (None, "claude-3p", {}, []):
                probe.return_value = unexpected
                self.assertEqual(r.running_sources(), set())
            probe.side_effect = OSError()
            self.assertEqual(r.running_sources(), set())


class TestHostProtocol(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        env = patch.dict(os.environ, COMPUTERNAME="WORKSTATION-A", LOCALAPPDATA=str(self.root/"local"),
                         APPDATA=str(self.root/"roaming"), EXAMPLE_SECRET="fixture-" + "hidden-value")
        env.start()
        self.addCleanup(env.stop)
        for target, value in (("home", self.root), ("running_desktop_version", "20.3155.2"),
                              ("agent_states", None)):
            module = Path if target=="home" else r
            stub = patch.object(module, target, return_value=value)
            stub.start()
            self.addCleanup(stub.stop)
        probe = patch.object(r, "running_sources", return_value=set())
        self.running = probe.start()
        self.addCleanup(probe.stop)
        self.window = patch.object(r, "desktop", side_effect=AssertionError("window operation forbidden"))
        self.window.start()
        self.addCleanup(self.window.stop)
        self.flows = {}

    def session(self, source, sid=None, **fields):
        base, directory = r.SOURCES[source]
        index = Path(os.environ[base])/directory/"claude-code-sessions"
        index.mkdir(parents=True, exist_ok=True)
        if sid is None:
            sid = "local_" + str(uuid.uuid4())
        file = index / (sid + ".json")
        file.write_text(json.dumps(dict(sessionId=sid, title="Example", **fields)), encoding="utf8")
        return sid, file

    def request(self, action, **fields):
        return r.handle_request(dict(action=action, **fields), {}, self.flows)

    def test_expected_host_match_and_mismatch(self):
        self.assertEqual(self.request("list", expectedHost="workstation-a")["host"], "WORKSTATION-A")
        self.assertEqual(self.request("read", expectedHost="GPU-NODE-B"),
                         dict(ok=False, error="host", actualHost="WORKSTATION-A"))
        self.assertEqual(self.request("doctor", expectedHost="GPU-NODE-B")["error"], "host")
        self.assertEqual(self.request("list")["items"], [])

    def test_session_source_auto_official_and_3p(self):
        _, third = self.session("claude-3p", cliSessionId=str(uuid.uuid4()))
        official, newer = self.session("claude-official", entrypoint="claude-desktop")
        for path in (third, newer):
            os.utime(path, (10, 10))
        self.assertEqual(self.request("list")["source"], "claude-3p")
        os.utime(newer, (20, 20))
        self.assertEqual(self.request("list")["items"][0]["id"], official)
        _, extra = self.session("claude-3p", cliSessionId=str(uuid.uuid4()))
        os.utime(extra, (10, 10))
        self.assertEqual(self.request("list")["source"], "claude-official")
        os.utime(newer, (10, 10))
        self.assertEqual(self.request("list")["source"], "claude-3p")
        self.assertEqual(self.request("list", sessionSource="claude-official")["sourcePath"], "claude-official")
        self.assertEqual(len(self.request("list", sessionSource="claude-3p")["items"]), 2)

    def test_auto_recent_beats_stale_larger_index(self):
        for _ in range(5):
            self.session("claude-official", lastActivityAt=1000)
        _, path = self.session("claude-3p", cliSessionId=str(uuid.uuid4()), lastActivityAt=2000)
        os.utime(path, (10, 10))
        self.assertEqual(self.request("list")["source"], "claude-3p")
        self.running.assert_called_once_with()

    def test_auto_running_beats_newer_larger(self):
        self.session("claude-3p", cliSessionId=str(uuid.uuid4()), lastActivityAt=1000)
        for _ in range(2):
            self.session("claude-official", lastActivityAt=2000)
        self.running.return_value = {"claude-3p"}
        self.assertEqual(self.request("list")["source"], "claude-3p")
        for _ in range(2):
            self.session("claude-3p", cliSessionId=str(uuid.uuid4()), lastActivityAt=3000)
        self.running.return_value = {"claude-official"}
        self.assertEqual(self.request("list")["source"], "claude-official")

    def test_auto_prefers_non_archived_when_both_running_or_idle(self):
        self.session("claude-3p", cliSessionId=str(uuid.uuid4()), createdAt=2000.9)
        self.session("claude-official", lastActivityAt=1000)
        self.session("claude-official", isArchived=True, lastActivityAt=9000)
        for running in (set(), set(r.SOURCES)):
            self.running.return_value = running
            self.assertEqual(self.request("list")["source"], "claude-3p")
        self.session("claude-official", lastActivityAt=2000)
        self.assertEqual(self.request("list")["source"], "claude-official")

    def test_auto_ignores_duplicate_activity_and_invalid_dates(self):
        _, valid = self.session("claude-official", lastActivityAt=0, createdAt=1000.9)
        for stamp in (-1, "3000", 253402300799999, float("inf")):
            self.session("claude-official", lastActivityAt=stamp)
        sid, duplicate = self.session("claude-official", lastActivityAt=9000)
        other = duplicate.parent/"other"/duplicate.name
        other.parent.mkdir()
        other.write_bytes(duplicate.read_bytes())
        for path in valid.parent.glob("*.json"):
            os.utime(path, (10, 10))
        for path in (duplicate, other):
            os.utime(path, (90, 90))
        cat = r.Catalog(valid.parent, None, "claude-official")
        self.assertNotIn(sid, cat.records)
        self.assertNotIn(sid, cat.paths)
        self.assertEqual((cat.latest_active, cat.latest_activity, cat.latest), (1000, 1000, valid.stat().st_mtime_ns))

    def test_auto_probe_scope_and_empty_source(self):
        self.running.return_value = {"claude-official"}
        sid, _ = self.session("claude-3p", cliSessionId=str(uuid.uuid4()))
        self.assertEqual(self.request("list")["sources"]["claude-official"], {"exists": False, "count": 0})
        _, path = self.session("claude-official")
        path.unlink()
        self.assertEqual(self.request("doctor")["selectedSource"], "claude-3p")
        self.assertEqual(r.choose_source(r.source_catalogs("auto", None), self.running.return_value), "claude-3p")
        self.session("claude-official")
        self.request("read", id=sid)
        self.request("doctor", sessionSource="claude-3p")
        self.request("list", sessionSource="claude-official")
        self.running.assert_not_called()

    def test_list_source_summary(self):
        self.session("claude-3p", cliSessionId=str(uuid.uuid4()))
        self.session("claude-official")
        self.session("claude-official")
        for source in ("auto", *r.SOURCES):
            with patch.object(r, "Catalog", wraps=r.Catalog) as build:
                reply = self.request("list", sessionSource=source)
            self.assertEqual(reply["sources"], {"claude-3p": {"exists": True, "count": 1},
                                                 "claude-official": {"exists": True, "count": 2}})
            self.assertEqual(build.call_count, 2)
            if source != "auto":
                self.assertEqual(reply["source"], source)
                for call in build.call_args_list:
                    self.assertEqual(call.args[1] is None, call.args[2] != source)

    def test_official_session_without_jsonl_handled_safely(self):
        for metadata in ({}, {"entrypoint":"claude-desktop","cliSessionId":None},
                         {"entrypoint":"claude-desktop-3p","cliSessionId":str(uuid.uuid4())}):
            with self.subTest(metadata=metadata):
                sid, _ = self.session("claude-official", **metadata)
                listing = self.request("list", sessionSource="claude-official")
                item = next(row for row in listing["items"] if row["id"]==sid)
                self.assertEqual((item["readable"], item["ready"], item["state"]), (False, False, "history"))
                result = self.request("read", id=sid, sessionSource="claude-official")
                self.assertTrue(result["missing"])
                self.assertEqual(result["rows"], [])

    def test_receipt_paths_are_isolated_by_source(self):
        sid, _ = self.session("claude-3p", cliSessionId=str(uuid.uuid4()))
        self.session("claude-official", sid=sid)
        data_root = self.root / "local" / "ClaudeTailDesk"
        sources = (
            ("claude-3p", "receipts", "a" * 32),
            ("claude-official", "receipts-official", "b" * 32),
        )
        override = self.root / "client-data"
        with patch.dict(os.environ, CLAUDE_TAILDESK_DATA_DIR=str(override)):
            for source, folder, attempt in sources:
                with self.subTest(source=source):
                    request = dict(id=sid, sessionSource=source)
                    self.assertEqual(self.request("track", **request), dict(delivery="none", attempt=""))
                    receipt_dir = data_root / folder
                    self.assertEqual(self.flows[source].root, receipt_dir)
                    receipt_dir.mkdir(parents=True)
                    r.store_receipt(receipt_dir / (r.digest(sid) + ".json"),
                                    dict(state="refused", attempt=attempt))
                    for action in ("read", "track"):
                        result = self.request(action, **request)
                        self.assertEqual((result["delivery"], result["attempt"]), ("refused", attempt))
            self.assertFalse(override.exists())

    def test_doctor_readonly_report_and_redaction(self):
        self.session("claude-official")
        self.session("claude-3p", cliSessionId=str(uuid.uuid4()), lastActivityAt=3000)
        self.running.return_value = {"claude-official"}
        install = self.root/"local"/"AnthropicClaude"/"app-20.3155.2"
        install.mkdir(parents=True)
        (install/"claude.exe").touch()
        with patch.object(r, "agent_states") as states:
            diagnosis = self.request("doctor", expectedHost="workstation-a")
            states.assert_not_called()
            self.running.assert_called_once_with()
        self.assertTrue(diagnosis["ok"])
        self.assertTrue(diagnosis["expectedHostMatch"])
        self.assertEqual(diagnosis["selectedSource"], "claude-official")
        self.assertEqual(diagnosis["sources"]["claude-official"], {"count":1,"exists":True})
        self.assertEqual(diagnosis["desktopVersions"], ["20.3155.2"])
        self.assertTrue(diagnosis["allowedVersionMatch"])
        self.assertFalse(self.flows)
        serialized = json.dumps(diagnosis)
        for value in (self.root.name, "EXAMPLE_SECRET", "fixture-hidden-value", "AnthropicClaude"):
            self.assertNotIn(value, serialized)

    def test_workspace_actions_enforce_expected_host(self):
        with patch.object(r, "Catalog") as catalog:
            for action in r.WORKSPACE_ACTIONS:
                self.assertEqual(self.request(action, expectedHost="GPU-NODE-B")["error"], "host")
            catalog.assert_not_called()

    def test_invalid_session_source_rejected(self):
        with patch.object(r, "Catalog") as catalog:
            for value in ("../claude", "Claude-3p", "", {}, None):
                for action in ("list", "doctor", *r.WORKSPACE_ACTIONS, *r.WINDOW_ACTIONS):
                    self.assertEqual(self.request(action, expectedHost="workstation-a",
                                                  sessionSource=value)["error"], "invalid_source")
            catalog.assert_not_called()

    def test_window_guards_block_before_desktop(self):
        with patch.object(r, "Catalog") as catalog:
            for action in r.WINDOW_ACTIONS:
                self.assertEqual(self.request(action)["error"], "host_unpinned")
                self.assertEqual(self.request(action, expectedHost="WORKSTATION-A")["error"], "invalid_source")
                fields = dict(expectedHost="WORKSTATION-A", sessionSource="claude-official")
                outcome = self.request(action, **fields, allowedVersions=["20.1"])
                self.assertEqual(outcome, dict(error="version_unsupported", version="20.3155.2"))
                for malformed in ("20.3155.2", ["20.3\n"], [20], [None], [".20"]):
                    self.assertEqual(self.request(action, **fields, allowedVersions=malformed)["error"],
                                     "invalid_versions")
            catalog.assert_not_called()

    def test_running_release_differs_from_installed_release(self):
        with patch.object(r, "running_desktop_version", return_value="20.1"), \
             patch.object(r, "desktop_versions", return_value=["20.1", "20.3155.2"]):
            default = self.request("list")
            trusted = self.request("list", allowedVersions=["20.1"])
            self.assertEqual(default["runningVersion"], "20.1")
            self.assertFalse(default["writableDefault"])
            self.assertFalse(default["allowedVersionMatch"])
            self.assertTrue(trusted["allowedVersionMatch"])
            self.assertFalse(trusted["writableDefault"])

if __name__=="__main__":unittest.main(verbosity=2)
