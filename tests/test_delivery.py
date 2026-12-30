"""Purely synthetic delivery tests. No SSH, no Windows UIA, no model."""
import json, sys, unittest, uuid
from unittest.mock import Mock, patch
from pathlib import Path
from concurrent.futures import ThreadPoolExecutor

import test_reader
import reader as r

class DeliveryTests(unittest.TestCase):
    def setUp(self):
        fixture=test_reader.TestReader()
        fixture.setUp()
        self.addCleanup(fixture.doCleanups)
        self.cat=fixture.cat()
        self.sid,self.cli,self.p=fixture.sid,fixture.cli,fixture.file
        self.root=fixture.idx.parent/"receipts"
        self.text="模拟输入 1\n第二行"
        self.click=Mock(return_value={"pressed":True})
        self.before=Mock(return_value=dict(eligible=True,pair="match",current=self.sid))
        self.engine=r.Delivery(self.root,self.fake)
        self.request=dict(id=self.sid,current=self.sid,text=self.text)
        self.block=patch.object(r.subprocess,"run",side_effect=AssertionError("network/desktop forbidden"))
        self.block.start()
        self.addCleanup(self.block.stop)

    def fake(self,catalog,req,guard):
        self.assertEqual(guard["id"],self.sid)
        if req["action"]=="prepare":return self.before()
        self.assertEqual(req["action"],"commit")
        self.assertEqual(req["decision"],r.DECISION)
        self.assertEqual(req["pair"],"match")
        return self.click()
    def arm(self,engine=None):
        obj=(engine or self.engine).handle(self.cat,dict(action="prepare",**self.request))
        return dict(action="commit",ticket=obj["ticket"],decision=r.DECISION,**self.request)
    def deliver(self):
        return self.engine.handle(self.cat,self.arm())
    def status(self):
        return r.delivery_status(self.cat,self.root,self.sid)
    def append(self,role,text,parent=None,**extras):
        key=str(uuid.uuid4())
        row=dict(type=role,entrypoint="claude-desktop-3p",userType="external",sessionId=self.cli,
                 parentUuid=parent,uuid=key,message=dict(role=role,content=text))
        if role=="user":row["turnOrigin"]="human"
        else:row["message"]["stop_reason"]="end_turn"
        row.update(extras)
        with self.p.open("ab") as f:f.write(json.dumps(row).encode("utf8")+b"\n")
        return key
    def test_cancel_then_reuse(self):
        req=self.arm()
        self.engine.handle(self.cat,dict(action="cancel"))
        self.assertEqual(self.engine.handle(self.cat,req)["error"],"confirmation")
        self.click.assert_not_called()
        self.assertFalse(self.root.exists())
    def test_no_ticket_no_click(self):
        result=self.engine.handle(self.cat,dict(action="commit",decision=r.DECISION,**self.request))
        self.assertEqual(result["error"],"confirmation")
        self.click.assert_not_called()
    def test_text_target_or_decision_changed(self):
        for delta in [dict(current="other"),dict(id="other"),dict(text="edited"),dict(ticket="other"),dict(decision=False)]:
            req=self.arm()
            self.assertIn("error",self.engine.handle(self.cat,req|delta))
        self.click.assert_not_called()
    def test_expired(self):
        req=self.arm()
        self.engine.ticket["deadline"]=0
        self.assertEqual(self.engine.handle(self.cat,req)["error"],"expired")
        self.click.assert_not_called()
    def test_disabled_or_wrong_control(self):
        for result in (dict(error="mismatch"),dict(eligible=True,current="other",pair="match"),dict(eligible=True,current=self.sid)):
            self.before.return_value=result
            self.assertIn("error",self.engine.handle(self.cat,dict(action="prepare",**self.request)))
        self.click.assert_not_called()
    def test_secret_or_command(self):
        for t in ("/resume","!ls","sk-EXAMPLE123456789","x\r\nz"," a",""):
            res=self.engine.handle(self.cat,dict(self.request,action="prepare",text=t))
            self.assertIn("error",res)
        self.before.assert_not_called()
    def test_turn_changed(self):
        req=self.arm()
        self.append("user","from another person")
        self.assertEqual(self.engine.handle(self.cat,req)["error"],"changed")
        self.click.assert_not_called()
    def test_double_click_and_two_clients(self):
        other=r.Delivery(self.root,self.fake)
        a,b=self.arm(),self.arm(other)
        with ThreadPoolExecutor(2) as pool:
            results=list(pool.map(lambda args:args[0].handle(self.cat,args[1]),[(self.engine,a),(other,b)]))
        self.assertEqual(sum(x.get("pressed",False) for x in results),1)
        self.assertIn("error",self.engine.handle(self.cat,a))
        self.click.assert_called_once()
    def test_timeout_never_replayed(self):
        self.click.side_effect=TimeoutError
        self.assertEqual(self.deliver()["delivery"],"pending")
        self.assertEqual(self.status(),"pending")
        new=r.Delivery(self.root,self.fake)
        self.assertEqual(new.handle(self.cat,dict(action="prepare",**self.request))["error"],"unresolved")
        self.click.assert_called_once()
    def test_rejection_before_invocation(self):
        self.click.return_value={"error":"mismatch"}
        self.assertEqual(self.deliver()["error"],"mismatch")
        self.assertEqual(self.status(),"refused")
        self.assertTrue(self.arm()["ticket"])
    def test_old_text_does_not_ack(self):
        self.request["text"]="final"
        self.deliver()
        self.assertEqual(self.status(),"pending")
    def test_receipt_and_reply(self):
        self.deliver()
        self.assertEqual(self.status(),"pending")
        for p in self.root.iterdir():
            self.assertNotIn(self.text,p.read_text(encoding="utf8"))
        self.append("user",self.text,turnOrigin="host_synthetic",hostSaysNotTyped=True)
        self.append("user",self.text,isSidechain=True)
        self.assertEqual(self.status(),"pending")
        blocks=[{"type":"text","text":"<system-reminder>ignored</system-reminder>"},{"type":"text","text":self.text}]
        u=self.append("user",blocks)
        self.assertEqual(self.status(),"received")
        self.assertEqual(self.cat.page(self.sid)["rows"][-1]["text"],self.text)
        self.append("assistant","wrong branch","other")
        self.assertEqual(self.status(),"received")
        a=self.append("assistant","working",u,message=dict(role="assistant",content="working",stop_reason="tool_use"))
        self.assertEqual(self.status(),"responding")
        tool=self.append("user",[{"type":"tool_result","content":"private"}],a,turnOrigin=None)
        meta=self.append("user","invisible",tool,isMeta=True)
        self.assertEqual(self.status(),"responding")
        self.append("assistant","done",meta)
        self.assertEqual(self.status(),"replied")
    def test_transcript_replaced(self):
        self.deliver()
        self.p.write_bytes(b"")
        self.assertEqual(self.status(),"conflict")
    def test_other_user_input(self):
        self.deliver()
        self.append("user","not the confirmed text")
        self.assertEqual(self.status(),"conflict")
    def test_unrelated_foreign_session(self):
        self.deliver()
        self.append("user",self.text,sessionId="other")
        self.assertEqual(self.status(),"conflict")
    def test_partial_record(self):
        self.deliver()
        with self.p.open("ab") as f:f.write(b'{"type":"user"')
        self.assertEqual(self.status(),"pending")

if __name__=="__main__":unittest.main(verbosity=2)
