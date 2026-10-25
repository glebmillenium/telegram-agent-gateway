"""Synthetic rejected replies remain definite; uncertain sends never retry."""
import json
import sqlite3

import pytest

from telegram_gateway.bot_api import BotRejected
from telegram_gateway.policy import GatewayDenied
from telegram_gateway.service import StateStore
from test_gateway_service import setup, approve, raw


@pytest.mark.asyncio
async def test_deleted_reply_rejection_is_persisted_without_fallback_or_private_description(setup, monkeypatch):
    g, wire, _, actor, _, _ = setup
    wire.updates = [raw(1, mid=20)]
    await g.poll_once()
    draft = g.create_draft(actor, -1001, 'Synthetic reply', reply_to_message_id=20)['draft']['draft_id']
    challenge = g.bind_owner_challenge(actor, draft, -1001, 800)
    wire.updates.append(raw(2, mid=801, text=challenge['approval_text'], sender=99, reply=800))
    await g.poll_once()

    async def rejected(method, params):
        assert method == 'sendMessage'
        wire.sends.append(dict(params))
        return {'ok':False, 'error_code':400,
                'description':'Bad Request: message to be replied not found SYNTHETIC_PRIVATE_DETAIL'}

    monkeypatch.setattr(wire, 'request', rejected)
    result = await g.send_draft(actor, draft)
    expected = {'kind':'telegram_rejected', 'api_error_code':400, 'retry_after_seconds':None}
    assert result['status'] == 'failed' and result['failure'] == expected
    row = g.store.db.execute('SELECT status,receipt,failure FROM gw_drafts WHERE id=?', (draft,)).fetchone()
    assert row['status'] == 'failed' and row['receipt'] is None
    assert json.loads(row['failure']) == expected
    assert 'SYNTHETIC_PRIVATE_DETAIL' not in json.dumps(result) + row['failure']
    with pytest.raises(GatewayDenied):
        await g.send_draft(actor, draft)
    assert len(wire.sends) == 1
    assert wire.sends[0]['reply_parameters'] == {'message_id':20, 'allow_sending_without_reply':False}
    reopened = StateStore(g.store.path)
    try:
        assert json.loads(reopened.db.execute('SELECT failure FROM gw_drafts WHERE id=?',(draft,)).fetchone()[0]) == expected
    finally:
        reopened.close()


@pytest.mark.asyncio
@pytest.mark.parametrize('code,delay', [(None,None),(429,7),(400,True),(400,90000)])
async def test_only_safe_rejection_fields_are_returned_and_saved(setup, code, delay):
    g, wire, _, actor, _, _ = setup
    draft = await approve(g, wire, actor)
    wire.fail = BotRejected('SYNTHETIC_PRIVATE_DETAIL', api_error_code=code, retry_after=delay)
    result = await g.send_draft(actor, draft)
    expected = {'kind':'telegram_rejected' if code else 'rejected_without_api_code',
                'api_error_code':code, 'retry_after_seconds':7 if delay == 7 else None}
    assert result['status'] == 'failed' and result['failure'] == expected
    assert 'SYNTHETIC_PRIVATE_DETAIL' not in json.dumps(result)
    assert len(wire.sends) == 1


@pytest.mark.asyncio
async def test_transport_timeout_remains_unknown_without_false_rejection_metadata(setup):
    g, wire, _, actor, _, _ = setup
    draft = await approve(g, wire, actor)
    wire.fail = TimeoutError('SYNTHETIC_PRIVATE_DETAIL')
    result = await g.send_draft(actor, draft)
    assert result['status'] == 'unknown' and 'failure' not in result
    row = g.store.db.execute('SELECT status,receipt,failure FROM gw_drafts WHERE id=?',(draft,)).fetchone()
    assert tuple(row) == ('unknown',None,None)
    with pytest.raises(GatewayDenied):
        await g.send_draft(actor, draft)
    assert len(wire.sends) == 1


def test_legacy_failed_draft_does_not_acquire_invented_error_details(tmp_path):
    path = (tmp_path/'legacy.sqlite').resolve()
    with sqlite3.connect(path) as db:
        db.execute('CREATE TABLE gw_drafts(id TEXT PRIMARY KEY,owner TEXT,body TEXT NOT NULL,digest TEXT NOT NULL,status TEXT NOT NULL,expires REAL,created REAL,consumed REAL,receipt TEXT,approval_owner INTEGER,approval_message INTEGER)')
        db.execute("INSERT INTO gw_drafts(id,owner,body,digest,status) VALUES('legacy','fixture','{}','fixture','failed')")
    for _ in range(2):
        store = StateStore(path)
        try:
            assert tuple(store.db.execute("SELECT status,failure FROM gw_drafts WHERE id='legacy'").fetchone()) == ('failed',None)
        finally:
            store.close()
