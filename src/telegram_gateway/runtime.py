"""Foreground gateway runtime. Live I/O requires explicit configuration AND CLI opt-in."""
from __future__ import annotations

import argparse
import asyncio
from contextlib import asynccontextmanager
import json
from pathlib import Path
import time

from .auth import FakeAuthenticator, OwnerApprovalVerifier, PrincipalAuthority
from .bot_api import BotApiAdapter, FakeBotTransport, BotRejected
from .events import EventHub, SQLiteSecretStore, WebhookResponse
from .policy import GatewayDenied, Scope
from .protocol import Protocol, parse_jsonrpc
from .runtime_auth import OAuthAuthenticator, StaticBearerAuthenticator
from .runtime_config import RuntimeConfig, load_secret
from .service import Gateway, ProcessLock, StateStore


class RuntimeBlocked(ValueError):
    """Safe operator diagnostic, never raw credentials or request data."""


def configuration_status(cfg):
    return {"mode": cfg.mode, "configured_principals": len(cfg.principals),
            "network_enabled": cfg.network_enabled, "outbound_enabled": cfg.outbound_enabled,
            "authentication": cfg.auth_mode, "secrets_read": False,
            "telegram_checked": False, "dot_wakeup_verified": False,
            "ready_to_start": cfg.mode == "fake" or (cfg.mode == "live" and cfg.network_enabled)}


def make_authenticator(cfg):
    if cfg.auth_mode == "fake" and cfg.mode == "fake":
        return FakeAuthenticator(cfg.auth["credentials"])
    if cfg.auth_mode == "static":
        return StaticBearerAuthenticator(cfg.auth["token_digests"])
    if cfg.auth_mode == "oauth":
        # Public JWKS only. There is no token acquisition or online key discovery.
        path = cfg.auth["jwks_file"]
        if path.stat().st_size > 256 * 1024:
            raise RuntimeBlocked("Public JWKS file exceeds limit")
        jwks = parse_jsonrpc(path.read_bytes())
        return OAuthAuthenticator(**{key: value for key, value in cfg.auth.items()
                                    if key not in {"mode", "jwks_file"}}, jwks=jwks)
    raise RuntimeBlocked("Runtime authentication is not configured")


async def verify_bot_identity(cfg, transport):
    """Read-only preflight; no webhook deletion, chats discovery, or identity guessing."""
    def result(value):
        if type(value) is not dict or value.get("ok") is not True or type(value.get("result")) is not dict:
            raise RuntimeBlocked("Bot identity preflight failed")
        return value["result"]
    me = result(await transport.get_me())
    if me.get("id") != cfg.expected_bot_id or me.get("is_bot") is not True:
        raise RuntimeBlocked("Bot identity does not match approved configuration")
    webhook = result(await transport.get_webhook_info())
    if webhook.get("url") != "":
        raise RuntimeBlocked("Existing webhook prevents exclusive polling; no webhook was changed")
    for expected in cfg.approved_groups:
        chat = result(await transport.get_chat(expected["chat_id"]))
        if (chat.get("id") != expected["chat_id"] or chat.get("type") != expected["type"]
                or chat.get("title") != expected["title"] or chat.get("username")
                or chat.get("active_usernames")):
            raise RuntimeBlocked("Group identity does not match approved private group")
        own_member = result(await transport.get_chat_member(expected["chat_id"], cfg.expected_bot_id))
        if own_member.get("user", {}).get("id") != cfg.expected_bot_id or own_member.get("status") not in {"member", "administrator", "creator"}:
            raise RuntimeBlocked("Bot is not a member of an approved group")
    if cfg.review_scope is not None:
        for owner_id in cfg.owner_ids:
            member = result(await transport.get_chat_member(cfg.review_scope.chat_id, owner_id))
            if (member.get("user", {}).get("id") != owner_id or member.get("user", {}).get("is_bot") is not False
                    or member.get("status") not in {"member", "administrator", "creator"}):
                raise RuntimeBlocked("Approval owner identity could not be verified")


class RuntimeGateway(Gateway):
    def __init__(self, *args, mode, outbound_enabled, **kwargs):
        super().__init__(*args, **kwargs)
        self.mode, self.outbound_enabled = mode, outbound_enabled
        self.last_poll_at = None
        self.poll_state = "starting"

    def ping(self, p):
        result = super().ping(p)
        result.update(backend="bot-api" if self.mode == "live" else "fake", mode=self.mode,
                      telegram_connected=self.mode == "live" and self.poll_state == "ok")
        return result

    def status(self, p):
        result = super().status(p)
        result.update(mode=self.mode, live_transport_configured=self.mode == "live",
                      outbound_enabled=self.outbound_enabled, poll_state=self.poll_state,
                      last_poll_at=self.last_poll_at, cloud_delivery_confirmed=False)
        return result

    async def send_draft(self, p, draft_id):
        if not self.outbound_enabled:
            raise GatewayDenied("Outbound delivery is disabled by runtime configuration")
        return await super().send_draft(p, draft_id)


class Runtime:
    def __init__(self, cfg, *, allow_live=False, transport=None, sender=None, resolver=None):
        if cfg.mode == "disabled":
            raise RuntimeBlocked("Runtime is disabled")
        if cfg.mode == "live" and not (allow_live and cfg.network_enabled):
            raise RuntimeBlocked("Live mode needs approved configuration and --allow-live-network")
        self.cfg, self.transport, self.sender, self.resolver = cfg, transport, sender, resolver
        self.auth = make_authenticator(cfg)
        self.principals = tuple(PrincipalAuthority().restore(name) for name in cfg.principals)
        self.store = self.hub = self.secrets = self.gateway = self.lock = None
        self.tasks = []
        self.fake_callbacks = []
        self.stopping = False

    async def start(self):
        cfg = self.cfg
        cfg.state_dir.mkdir(parents=True, exist_ok=True)
        self.lock = ProcessLock(cfg.state_dir / "runtime.lock")
        self.lock.__enter__()
        try:
            if cfg.mode == "live":
                from .network import BotHTTPTransport, PinnedWebhookSender, resolve_public
                if self.transport is None:
                    token = load_secret(cfg.bot_token_ref, secrets_dir=cfg.secrets_dir, live_mode=True)
                    self.transport = BotHTTPTransport(token)
                await verify_bot_identity(cfg, self.transport)
                self.sender = self.sender or PinnedWebhookSender()
                self.resolver = self.resolver or resolve_public
                # Pre-existing, separately protected directory. No ACLs or OS identity changes.
                if not cfg.secrets_dir.is_dir():
                    raise RuntimeBlocked("Protected secrets directory must exist before live startup")
                secret_path = cfg.secrets_dir / "callback-secrets.sqlite"
            else:
                self.transport = self.transport or FakeBotTransport()
                secret_path = cfg.state_dir / "fake-callback-secrets.sqlite"
                self.sender = self.sender or self._fake_receiver
                self.resolver = self.resolver or (lambda _: ["8.8.8.8"])
            scopes = {(scope.chat_id, scope.topic_id) for principal in self.principals
                      for action in ("history", "events", "draft", "send", "forward")
                      for scope in cfg.policy.allowed_scopes(principal, action)}
            if cfg.review_scope is not None:
                scopes.add((cfg.review_scope.chat_id, cfg.review_scope.topic_id))
            bot = BotApiAdapter(self.transport, allowed_scopes=scopes)
            owner = OwnerApprovalVerifier(cfg.owner_ids, [cfg.review_scope]) if cfg.review_scope is not None else None
            self.store = StateStore(cfg.state_dir / "gateway.sqlite")
            namespace = json.dumps({"mode": cfg.mode, "bot_id": cfg.expected_bot_id if cfg.mode == "live" else None}, sort_keys=True)
            with self.store.transaction() as db:
                previous = db.execute("SELECT value FROM gw_meta WHERE key='runtime_namespace'").fetchone()
                if previous is None:
                    occupied = any(db.execute("SELECT COUNT(*) FROM " + table).fetchone()[0]
                                   for table in ("gw_messages", "gw_events", "gw_drafts"))
                    if occupied:
                        raise RuntimeBlocked("Existing state requires an explicit migration; fake drafts cannot become live")
                    db.execute("INSERT INTO gw_meta VALUES('runtime_namespace',?)", (namespace,))
                elif previous[0] != namespace:
                    raise RuntimeBlocked("State belongs to another backend or bot")
            self.gateway = RuntimeGateway(self.store, cfg.policy, self.principals, bot, owner_verifier=owner,
                                          mode=cfg.mode, outbound_enabled=cfg.outbound_enabled)
            self.gateway.recover_uncertain()
            self.secrets = SQLiteSecretStore(secret_path)
            self.hub = EventHub(cfg.state_dir / "events.sqlite", self._event_authorize,
                                sender=self.sender, resolver=self.resolver, secret_store=self.secrets,
                                principal_factory=PrincipalAuthority().restore,
                                catalog_authorizer=lambda p: bool(cfg.policy.allowed_scopes(p, "events")),
                                callback_authorizer=self._callback_authorize)
            self.protocol = Protocol(self.auth, self.gateway, self.hub)
            self._write_status("running")
        except BaseException:
            await self.close()
            raise

    def _event_authorize(self, p, name, arguments):
        if name != "telegram.message.created":
            raise GatewayDenied("Event unavailable")
        self.cfg.policy.require(p, "events", Scope(arguments["chat_id"], arguments.get("topic_id")))

    def _callback_authorize(self, p, url):
        self.cfg.policy.tools_for(p)
        if url not in self.cfg.allowed_callbacks.get(p.id, ()):
            raise GatewayDenied("Callback is not approved for this principal")

    async def _fake_receiver(self, target, body, headers):
        value = json.loads(body)
        if value.get("type") == "verification":
            return WebhookResponse(200, json.dumps({"challenge": value["challenge"]}).encode())
        self.fake_callbacks.append(value)
        return WebhookResponse(204)

    def _write_status(self, state):
        # No messages, subjects, URLs, token material, callback secrets or chat IDs.
        data = {"state": state, "mode": self.cfg.mode, "timestamp": time.time(),
                "poll_state": self.gateway.poll_state if self.gateway else "not_started",
                "dot_wakeup_verified": False}
        path = self.cfg.state_dir / "runtime-status.json"
        tmp = self.cfg.state_dir / "runtime-status.tmp"
        tmp.write_text(json.dumps(data), encoding="utf-8")
        tmp.replace(path)

    async def poll_loop(self):
        delay = 1
        while not self.stopping:
            try:
                await self.gateway.poll_once()
                self.gateway.last_poll_at = time.time()
                self.gateway.poll_state = "ok"
                delay = 1
            except asyncio.CancelledError:
                raise
            except Exception as error:
                self.gateway.poll_state = "retrying"
                delay = min(60, max(delay * 2, getattr(error, "retry_after", None) or 0))
            self._write_status("running")
            await asyncio.sleep(delay if self.gateway.poll_state != "ok" else self.cfg.poll_interval_seconds)

    async def delivery_loop(self):
        while not self.stopping:
            try:
                for principal in self.principals:
                    self.gateway.export_events(principal, self.hub)
                await self.hub.deliver_due()
            except asyncio.CancelledError:
                raise
            except Exception:
                # Queue retains retry/expiry. Never log event or credential values.
                pass
            await asyncio.sleep(1)

    def start_workers(self):
        if not self.tasks:
            self.tasks = [asyncio.create_task(self.poll_loop()), asyncio.create_task(self.delivery_loop())]

    async def close(self):
        self.stopping = True
        for task in self.tasks:
            task.cancel()
        if self.tasks:
            await asyncio.gather(*self.tasks, return_exceptions=True)
        self.tasks.clear()
        try:
            if self.lock is not None:
                self._write_status("stopped")
        finally:
            try:
                for value in (self.hub, self.secrets, self.store):
                    if value is not None:
                        value.close()
            finally:
                self.hub = self.secrets = self.store = None
                if self.lock is not None:
                    self.lock.__exit__(None, None, None)
                    self.lock = None


async def serve(cfg, *, allow_live=False):
    import uvicorn
    from .http_server import create_app
    runtime = Runtime(cfg, allow_live=allow_live)
    await runtime.start()
    @asynccontextmanager
    async def lifecycle(app):
        runtime.start_workers()
        try:
            yield
        finally:
            await runtime.close()
    try:
        resource = runtime.auth.protected_resource_metadata() if cfg.auth_mode == "oauth" else None
        host = "[" + cfg.bind_host + "]" if ":" in cfg.bind_host else cfg.bind_host
        base = cfg.public_base_url or f"http://{host}:{cfg.bind_port}"
        metadata_url = base.rstrip("/") + "/.well-known/oauth-protected-resource/mcp"
        app = create_app(runtime.protocol, runtime.auth, resource_metadata=resource, metadata_url=metadata_url,
                         allowed_hosts=set(cfg.allowed_hosts), allowed_origins=set(cfg.allowed_origins), lifecycle=lifecycle)
        server = uvicorn.Server(uvicorn.Config(app, host=cfg.bind_host, port=cfg.bind_port, access_log=False,
                                log_level="critical", proxy_headers=False, timeout_graceful_shutdown=60))
        await server.serve()
    finally:
        if runtime.lock is not None:
            await runtime.close()


async def approval_command(cfg, principal_id, draft_id, *, allow_live=False, confirm_send=False):
    # Exclusive instance: stop the foreground server first. Restarts retain drafts/cursor.
    from .approvals import request_owner_approval
    if not cfg.outbound_enabled or cfg.review_scope is None or not confirm_send:
        raise RuntimeBlocked("Approval prompt delivery needs configured review scope and --confirm-send")
    runtime = Runtime(cfg, allow_live=allow_live)
    await runtime.start()
    try:
        principal = next((p for p in runtime.principals if p.id == principal_id), None)
        if principal is None:
            raise RuntimeBlocked("Principal is not configured")
        return await request_owner_approval(runtime.gateway, principal, draft_id, cfg.review_scope, allow_send=True)
    finally:
        await runtime.close()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=["check", "serve", "status", "request-approval"])
    parser.add_argument("--config", required=True, type=Path)
    parser.add_argument("--allow-live-network", action="store_true")
    parser.add_argument("--confirm-send", action="store_true")
    parser.add_argument("--principal")
    parser.add_argument("--draft-id")
    args = parser.parse_args()
    try:
        cfg = RuntimeConfig.load(args.config)
        if args.action == "check":
            print(json.dumps(configuration_status(cfg), ensure_ascii=False))
        elif args.action == "status":
            if cfg.state_dir is None:
                raise RuntimeBlocked("State directory is not configured")
            data = json.loads((cfg.state_dir / "runtime-status.json").read_text(encoding="utf-8"))
            print(json.dumps({key: data.get(key) for key in ("state", "mode", "timestamp", "poll_state", "dot_wakeup_verified")}))
        elif args.action == "serve":
            asyncio.run(serve(cfg, allow_live=args.allow_live_network))
        else:
            result = asyncio.run(approval_command(cfg, args.principal, args.draft_id,
                                 allow_live=args.allow_live_network, confirm_send=args.confirm_send))
            print(json.dumps({"status": result.get("status"), "reused": result.get("reused", False)}))
    except KeyboardInterrupt:
        pass
    except Exception:
        parser.exit(2, "Gateway action rejected; check configuration, approved identities and local state. No raw errors are logged.\n")


if __name__ == "__main__":
    main()
