import asyncio
import json
import sqlite3
from pathlib import Path

import pytest

from telegram_gateway.auth import FakeAuthenticator, OwnerApprovalVerifier
from telegram_gateway.policy import Policy, Scope, GatewayDenied
from telegram_gateway.bot_api import BotApiAdapter, FakeBotTransport, DeliveryUncertain
from telegram_gateway.service import Gateway, StateStore, ProcessLock, ConsumerBusy
from telegram_gateway.events import EventHub, MemorySecretStore, WebhookResponse
from telegram_gateway.protocol import Protocol


def raw(update,chat=-1001,mid=None,text="fixture",sender=41,bot=False,reply=None,topic=None,**extra):
    message={"message_id":mid or update,"date":1700000000,"chat":{"id":chat,"type":"supergroup"},"from":{"id":sender,"is_bot":bot},"text":text}
    if reply is not None:
        message["reply_to_message"]={"message_id":reply}
    if topic is not None:
        message["message_thread_id"]=topic
    message.update(extra)
    return {"update_id":update,"message":message}


class Wire:
    def __init__(self,updates=()):
        self.updates=list(updates)
        self.sends=[]
        self.fail=None

    async def request(self,method,params):
        if method=="getUpdates":
            return {"ok":True,"result":[u for u in self.updates if u["update_id"]>=params["offset"]][:params["limit"]]}
        if method=="sendMessage":
            self.sends.append(dict(params))
            if self.fail:
                raise self.fail
            return {"ok":True,"result":{"message_id":1000+len(self.sends),"chat":{"id":params["chat_id"],"type":"supergroup"}}}
        raise AssertionError("Unexpected RPC")


@pytest.fixture
def setup(tmp_path):
    now=[1000.0]
    policy=Policy.from_dict({"principals":{
        "kira":[{"chat_id":-1001,"permissions":["history","events","draft","send"]}],
        "bpm":[{"chat_id":-1002,"topic_id":7,"permissions":["history","events"]}]}})
    auth=FakeAuthenticator({"fixture-kira":"kira","fixture-bpm":"bpm"})
    a=auth.authenticate("Bearer fixture-kira")
    b=auth.authenticate("Bearer fixture-bpm")
    store=StateStore((tmp_path/"state"/"gateway.sqlite").resolve())
    wire=Wire()
    adapter=BotApiAdapter(wire,allowed_scopes={(-1001,None),(-1002,7)})
    verifier=OwnerApprovalVerifier([99],[Scope(-1001)],clock=lambda:now[0])
    gateway=Gateway(store,policy,[a,b],adapter,owner_verifier=verifier,clock=lambda:now[0])
    yield gateway,wire,auth,a,b,now
    store.close()


@pytest.mark.asyncio
async def test_cursor_namespaces_search_and_duplicate(setup):
    g,w,_,a,b,_=setup
    w.updates=[raw(1,text="Kira-only"),raw(2,chat=-1002,topic=7,text="BPM-only"),raw(3,chat=-1999,text="foreign secret")]
    result=await g.poll_once()
    assert result["next_offset"]==4
    assert g.read_history(a,-1001)["messages"][0]["text"]=="Kira-only"
    assert g.search_history(b,-1002,"BPM",topic_id=7)["messages"][0]["text"]=="BPM-only"
    with pytest.raises(GatewayDenied): g.read_history(a,-1002,topic_id=7)
    with pytest.raises(GatewayDenied): g.search_history(b,-1001,"Kira")
    with pytest.raises(GatewayDenied): g.read_history(b,-1002)
    await g.poll_once()
    assert g.store.db.execute("SELECT COUNT(*) FROM gw_messages").fetchone()[0]==2
    assert "foreign secret" not in " ".join(str(tuple(r)) for r in g.store.db.execute("SELECT * FROM gw_messages"))


@pytest.mark.asyncio
async def test_queue_redelivery_ack_cross_owner_expiry_and_revocation(setup):
    g,w,_,a,b,now=setup
    w.updates=[raw(1)]
    await g.poll_once()
    event=g.next_events(a,-1001)["events"][0]
    assert not g.next_events(a,-1001)["events"]
    with pytest.raises(GatewayDenied): g.ack_event(b,event["event_id"])
    now[0]+=3
    again=g.next_events(a,-1001)["events"][0]
    assert again["event_id"]==event["event_id"] and again["attempt"]==2
    g.ack_event(a,event["event_id"])
    g.ack_event(a,event["event_id"])
    g.policy=Policy.from_dict({"principals":{"kira":[],"bpm":[]}})
    with pytest.raises(GatewayDenied): g.next_events(a,-1001)


@pytest.mark.asyncio
async def test_queue_expiry(setup):
    g,w,_,a,_,now=setup
    w.updates=[raw(1)]
    await g.poll_once()
    now[0]+=4000
    assert g.next_events(a,-1001)["events"]==[]


def test_single_consumer_os_lock(setup):
    g,*_=setup
    path=g.store.path.with_suffix(".consumer.lock")
    with ProcessLock(path):
        with pytest.raises(ConsumerBusy):
            with ProcessLock(path): pass
    with ProcessLock(path): pass


@pytest.mark.asyncio
async def test_cursor_commit_rolls_back_on_ingestion_failure(setup,monkeypatch):
    g,w,_,_,_,_=setup
    w.updates=[raw(1)]
    monkeypatch.setattr(g,"_ingest_owner_decision",lambda *_: (_ for _ in ()).throw(RuntimeError("fake failure")))
    with pytest.raises(RuntimeError): await g.poll_once()
    assert g.store.db.execute("SELECT value FROM gw_meta WHERE key='cursor'").fetchone()[0]=="0"
    assert g.store.db.execute("SELECT COUNT(*) FROM gw_seen").fetchone()[0]==0


async def approve(g,w,a,*,text="reviewed",extra=None,bot=False):
    draft=g.create_draft(a,-1001,text)
    did=draft["draft"]["draft_id"]
    challenge=g.bind_owner_challenge(a,did,-1001,800)
    w.updates=[raw(1,mid=801,text=challenge["approval_text"],sender=99,bot=bot,reply=800,**(extra or {}))]
    await g.poll_once()
    return did


@pytest.mark.asyncio
async def test_owner_approval_exact_once_and_no_cross_agent(setup):
    g,w,_,a,b,_=setup
    did=await approve(g,w,a)
    with pytest.raises(GatewayDenied): await g.send_draft(b,did)
    first=await g.send_draft(a,did)
    second=await g.send_draft(a,did)
    assert first["status"]==second["status"]=="sent" and second["reused"]
    assert len(w.sends)==1 and w.sends[0]["text"]=="reviewed"


@pytest.mark.asyncio
@pytest.mark.parametrize("extra,bot",[({},True),({"sender_chat":{"id":-1001}},False),({"forward_origin":{"type":"user"}},False),({"via_bot":{"id":4}},False)])
async def test_untrusted_provenance_cannot_approve(setup,extra,bot):
    g,w,_,a,_,_=setup
    did=await approve(g,w,a,extra=extra,bot=bot)
    with pytest.raises(GatewayDenied): await g.send_draft(a,did)
    assert w.sends==[]


@pytest.mark.asyncio
async def test_expired_or_revoked_send_rejected(setup):
    g,w,_,a,_,now=setup
    did=await approve(g,w,a)
    now[0]+=301
    with pytest.raises(GatewayDenied): await g.send_draft(a,did)
    assert not w.sends


@pytest.mark.asyncio
async def test_unknown_send_never_automatically_retries(setup):
    g,w,_,a,_,_=setup
    did=await approve(g,w,a)
    w.fail=TimeoutError("private transport detail")
    assert (await g.send_draft(a,did))["status"]=="unknown"
    with pytest.raises(GatewayDenied): await g.send_draft(a,did)
    assert len(w.sends)==1


@pytest.mark.asyncio
async def test_restart_recovery_marks_sending_unknown(setup):
    g,w,_,a,_,_=setup
    did=await approve(g,w,a)
    g.store.db.execute("UPDATE gw_drafts SET status='sending',consumed=1000 WHERE id=?",(did,))
    assert g.recover_uncertain()=={"recovered_as_unknown":1}
    with pytest.raises(GatewayDenied): await g.send_draft(a,did)
    assert not w.sends


@pytest.mark.asyncio
async def test_read_does_not_grant_forward_or_draft(setup):
    g,w,_,a,b,_=setup
    w.updates=[raw(1)]
    await g.poll_once()
    with pytest.raises(GatewayDenied): g.create_forward_draft(a,-1001,1,-1002,topic_id=7)
    with pytest.raises(GatewayDenied): g.create_draft(b,-1002,"text",topic_id=7)


@pytest.mark.asyncio
async def test_immutable_attachment_digest_after_approval(setup):
    g,w,_,a,_,_=setup
    did=await approve(g,w,a)
    body=json.loads(g._draft(a,did)["body"])
    body["attachments"]=[{"name":"tampered.txt","sha256":"a"*64}]
    g.store.db.execute("UPDATE gw_drafts SET body=? WHERE id=?",(json.dumps(body),did))
    with pytest.raises(GatewayDenied): await g.send_draft(a,did)
    assert not w.sends


@pytest.mark.asyncio
async def test_reply_chain_limits_and_persistence(setup):
    g,w,_,a,_,_=setup
    g.max_chain_depth=1
    w.updates=[raw(1),raw(2,reply=1),raw(3,reply=2)]
    await g.poll_once()
    events=g.next_events(a,-1001)["events"]
    assert len(events)==2
    assert events[0]["data"]["task_id"]==events[1]["data"]["task_id"]
    with pytest.raises(GatewayDenied): g.create_draft(a,-1001,"reply",reply_to_message_id=3)


@pytest.mark.asyncio
@pytest.mark.parametrize("uncertain",[False,True])
async def test_chain_cap_rechecked_for_precreated_approved_drafts(setup,uncertain):
    g,w,_,a,_,_=setup
    g.max_chain_steps=1
    w.updates=[raw(1)]
    await g.poll_once()
    first=g.create_draft(a,-1001,"first",reply_to_message_id=1)["draft"]["draft_id"]
    second=g.create_draft(a,-1001,"second",reply_to_message_id=1)["draft"]["draft_id"]
    for index,did in enumerate((first,second),800):
        challenge=g.bind_owner_challenge(a,did,-1001,index)
        w.updates.append(raw(index+10,mid=index+10,text=challenge["approval_text"],sender=99,reply=index))
    await g.poll_once()
    if uncertain:
        w.fail=TimeoutError("simulated ambiguity")
    assert (await g.send_draft(a,first))["status"]==("unknown" if uncertain else "sent")
    with pytest.raises(GatewayDenied): await g.send_draft(a,second)
    assert len(w.sends)==1


@pytest.mark.asyncio
async def test_explicit_forward_is_immutable_snapshot_same_principal(setup):
    g,w,_,a,_,_=setup
    g.policy=Policy.from_dict({"principals":{"kira":[{"chat_id":-1001,"permissions":["history","events","draft","send","forward"]}],"bpm":[]}})
    w.updates=[raw(1,text="original")]
    await g.poll_once()
    draft=g.create_forward_draft(a,-1001,1,-1001)
    did=draft["draft"]["draft_id"]
    challenge=g.bind_owner_challenge(a,did,-1001,800)
    w.updates.append(raw(2,mid=801,text=challenge["approval_text"],sender=99,reply=800))
    await g.poll_once()
    g.store.db.execute("UPDATE gw_messages SET body=? WHERE owner=? AND mid=1",(json.dumps({"text":"edited later"}),a.id))
    assert (await g.send_draft(a,did))["status"]=="sent"
    assert w.sends[0]["text"]=="original"


@pytest.mark.asyncio
async def test_state_restart_keeps_cursor_and_unacked_events(setup):
    g,w,_,a,_,_=setup
    w.updates=[raw(1)]
    await g.poll_once()
    second=StateStore(g.store.path)
    try:
        restarted=Gateway(second,g.policy,g.principals,g.bot,clock=g.clock)
        assert second.db.execute("SELECT value FROM gw_meta WHERE key='cursor'").fetchone()[0]=="2"
        assert len(restarted.next_events(a,-1001)["events"])==1
    finally:
        second.close()


def test_state_inside_checkout_rejected():
    import telegram_gateway.service as module
    with pytest.raises(ValueError): StateStore(Path(module.__file__).resolve().parents[2]/"must-not-create.sqlite")


@pytest.mark.asyncio
async def test_fake_protocol_end_to_end_events_and_owner_send(setup,tmp_path):
    g,w,auth,a,b,_=setup
    deliveries=[]
    async def receiver(target,body,headers):
        obj=json.loads(body)
        if obj.get("type")=="verification":
            return WebhookResponse(200,json.dumps({"challenge":obj["challenge"]}).encode())
        deliveries.append((target,body,headers))
        return WebhookResponse(204)
    def authorize(p,name,args):
        assert name=="telegram.message.created"
        g.policy.require(p,"events",Scope(args["chat_id"],args.get("topic_id")))
    def callback_authorize(p,url):
        if url != "https://events.example.test/"+p.id:
            raise GatewayDenied("Callback not bound to principal")
    hub=EventHub((tmp_path/"events.sqlite").resolve(),authorize,sender=receiver,resolver=lambda _: ["8.8.8.8"],secret_store=MemorySecretStore(),clock=g.clock,catalog_authorizer=lambda p:bool(g.policy.allowed_scopes(p,"events")),callback_authorizer=callback_authorize)
    protocol=Protocol(auth,g,hub)
    async def rpc(method,params=None,credential="fixture-kira"):
        return await protocol.request({"jsonrpc":"2.0","id":1,"method":method,"params":params or {}},authorization="Bearer "+credential)
    assert "result" in await rpc("server/discover")
    tools=(await rpc("tools/list",credential="fixture-bpm"))["result"]["tools"]
    assert "send_draft" not in {t["name"] for t in tools}
    assert "error" in await rpc("tools/call",{"name":"read_history","arguments":{"chat_id":-1001,"agent_id":"bpm"}})
    assert "error" in await rpc("tools/call",{"name":"bind_owner_challenge","arguments":{}})
    assert "error" in await rpc("events/subscribe",{"name":"telegram.message.created","arguments":{"chat_id":-1002,"topic_id":7},"delivery":{"mode":"webhook","url":"https://events.example.test/receiver","secret":"whsec_"+"YWFh"*8}})
    sub={"name":"telegram.message.created","arguments":{"chat_id":-1001,"topic_id":None},"delivery":{"mode":"webhook","url":"https://events.example.test/kira","secret":"whsec_"+"YWFh"*8}}
    subscribed=await rpc("events/subscribe",sub)
    assert "result" in subscribed,subscribed
    w.updates=[raw(1,text="fake protocol event"),raw(2,chat=-1002,topic=7,text="BPM private")]
    await g.poll_once()
    assert g.export_events(a,hub)=={"exported":1}
    await hub.deliver_due(principal=a)
    assert len(deliveries)==1
    assert json.loads(deliveries[0][1])["data"]["text"]=="fake protocol event"
    assert "webhook-signature" in deliveries[0][2]
    assert "result" in await rpc("events/unsubscribe",{k:v for k,v in sub.items() if k!="delivery"}|{"delivery":{"mode":"webhook","url":sub["delivery"]["url"]}})
    assert len(w.sends)==0
    hub.close()
