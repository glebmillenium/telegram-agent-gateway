"""One temporary .NET host, the original Python CLI and a loopback Bot API double."""
from argparse import ArgumentParser
from contextlib import redirect_stdout, redirect_stderr
from hashlib import sha256
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from importlib.util import module_from_spec, spec_from_file_location
from io import StringIO
from pathlib import Path
import json
import os
import sys
import socket
import subprocess
import tempfile
import threading
import time
import uuid

import httpx

root = Path(__file__).resolve().parents[2]
original = Path(__file__).with_name("gateway_local_client.py")

bot_name = "client_smoke"
chat, topic, original_mid = -1000000000901, 71, 23
event_id = f"bot:{bot_name}:tg-{chat}-{topic}-{original_mid}"
token = "912345:local_smoke_only"
bearer = "smoke." + uuid.uuid4().hex
texts_sent = []


class TelegramStub(BaseHTTPRequestHandler):
    def read_body(self):
        if self.headers.get("Transfer-Encoding", "").lower() != "chunked":
            return self.rfile.read(int(self.headers["Content-Length"]))
        body = bytearray()
        while True:
            size = int(self.rfile.readline().partition(b";")[0].strip(), 16)
            if size == 0:
                self.rfile.readline()
                return body
            body.extend(self.rfile.read(size))
            assert self.rfile.read(2) == b"\r\n"

    def do_POST(self):
        assert self.path.startswith("/bot" + token + "/") and self.client_address[0] == "127.0.0.1"
        method = self.path.rsplit("/", 1)[1]
        req = json.loads(self.read_body())
        if method == "getMe":
            result = {"id": 912345, "is_bot": True, "username": bot_name}
        elif method == "getWebhookInfo":
            result = {"url": ""}
        elif method == "getChat":
            result = {"id": chat, "type": "supergroup"}
        elif method == "getChatMember":
            result = {"user": {"id": 912345}, "status": "member"}
        elif method == "getUpdates":
            result = [] if req["offset"] > 17 else [{"update_id": 17, "message": {
                "message_id": original_mid, "chat": {"id": chat, "type": "supergroup"},
                "from": {"id": 111, "is_bot": False}, "text": "@client_smoke account fixture",
                "is_topic_message": True, "message_thread_id": topic, "date": 1770000000
            }}]
        elif method == "sendMessage":
            assert req["chat_id"] == chat and req["message_thread_id"] == topic
            assert req["reply_parameters"] == {"message_id": original_mid, "allow_sending_without_reply": False}
            assert req["link_preview_options"] == {"is_disabled": True} and req["protect_content"] is True
            texts_sent.append(req["text"])
            result = {"message_id": 100 + len(texts_sent), "chat": {"id": chat, "type": "supergroup"},
                      "message_thread_id": topic, "reply_to_message": {"message_id": original_mid}}
        else:
            raise ValueError(f"unexpected fake Telegram method {method}")
        data = json.dumps({"ok": True, "result": result}).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def log_message(self, *args):
        pass


def invoke(client, command, auth, *, text=None):
    args = ["--auth-file", str(auth), command]
    if command not in {"ping", "status"}:
        args += ["--event-id", event_id]
    if text is not None:
        args += ["--text", text]
    stdout, stderr = StringIO(), StringIO()
    with redirect_stdout(stdout), redirect_stderr(stderr):
        code = client.main(args)
    return code, json.loads(stdout.getvalue()) if stdout.getvalue() else {}, stderr.getvalue()


def main():
    parser = ArgumentParser()
    parser.add_argument("gateway_exe", type=Path)


    args = parser.parse_args()
    sys.dont_write_bytecode = True
    spec = spec_from_file_location("legacy_client_readonly", original)
    client = module_from_spec(spec)
    spec.loader.exec_module(client)
    assert client.ENDPOINT == "http://127.0.0.1:8765/mcp"
    source_hash = sha256(original.read_bytes()).digest()
    with tempfile.TemporaryDirectory(prefix="pyclient-smoke-") as tmp, \
            ThreadingHTTPServer(("127.0.0.1", 0), TelegramStub) as telegram:
        fixture = Path(tmp)
        threading.Thread(target=telegram.serve_forever, daemon=True).start()
        with socket.socket() as reservation:
            reservation.bind(("127.0.0.1", 0))
            port = reservation.getsockname()[1]
        assert port not in {8765, 8876, telegram.server_port}
        config = fixture / "config.json"
        config.write_text(json.dumps({"port": port, "stateDirectory": str(fixture / "db"),
            "bots": [{"id": bot_name, "polling": True, "tokenEnv": "TMP_SMOKE_BOT",
                      "options": {"username": bot_name, "expected_bot_id": 912345, "api_base": f"http://127.0.0.1:{telegram.server_port}",
                                  "scopes":[{"chat_id":chat,"topic_id":topic}], "allowed_sender_ids":[111]},
                      "routes": [], "replySources": [{"id": "incoming", "tokenEnv": "TMP_SMOKE_REPLY"}]}]}))
        auth = fixture / "fake-auth.json"
        auth.write_text(json.dumps({"version":1, "bearer":bearer}))
        client.ENDPOINT = f"http://127.0.0.1:{port}/mcp"
        flags = ["--config", str(config)]
        env = {**os.environ, "TMP_SMOKE_BOT":token,"TMP_SMOKE_REPLY":bearer}
        log = fixture / "host.txt"
        with log.open("w+") as trace:
            host = subprocess.Popen([str(args.gateway_exe.resolve()), *flags], env=env, cwd=fixture,
                                    stdout=trace, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL)
            try:
                deadline = time.monotonic() + 30
                while time.monotonic() < deadline:
                    code, initial, err = invoke(client, "event-status", auth)
                    if code == 0 and initial.get("event_id") == event_id:
                        break
                    if host.poll() is not None:
                        trace.seek(0)
                        raise RuntimeError(f"temporary host exit {host.returncode}: " + trace.read().replace(token, "***").replace(bearer, "***")[-1600:])
                    time.sleep(.2)
                else:
                    trace.seek(0)
                    raise RuntimeError("host poll timed out: " + trace.read().replace(token,"***").replace(bearer,"***")[-1600:] + str((initial,err)))
                assert not initial["deliveries"] and initial["state"] == "accepted"
                for command in ("ping", "status"):
                    code, snapshot, err = invoke(client, command, auth)
                    assert code == 0 and snapshot["bot_reference"] == bot_name, (command,code,snapshot,err)
                first = "Первый ответ 😀"
                second = "Другой ответ тому же сообщению"
                for command, message, target_mid in [("reply-event", first, 101), ("reply-event", first, 101),
                                                      ("reply-routed-event", second, 102)]:
                    code, data, err = invoke(client, command, auth, text=message)
                    assert code == 0 and data["status"] == "sent" and data["receipt"]["message_id"] == target_mid, (command,code,data,err)
                code, status, err = invoke(client, "routed-event-status", auth)
                assert code == 0 and len(status["replies"]) == 2 and len(texts_sent) == 2 and texts_sent == [first,second]
                assert [r["state"] for r in status["replies"]] == ["sent", "sent"]
                for shell in ("powershell", "pwsh"):
                    out = subprocess.run([shell, "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                        str(root / "scripts" / "client.ps1"), "--auth-file", str(auth), "reply-event",
                        "--event-id", event_id, "--text", first, "--port", str(port)], capture_output=True, timeout=15)
                    assert out.returncode == 0 and json.loads(out.stdout)["receipt"]["message_id"] == 101, (shell,out.stderr)
                with httpx.Client(trust_env=False) as http:
                    base = client.ENDPOINT.removesuffix("/mcp")
                    local = http.post(base+"/local/reply-status", headers={"Authorization":"Bearer "+bearer},json={"eventId":event_id})
                    assert local.status_code == 200 and len(local.json()["replies"]) == 2
                    spoof = http.post(base+"/local/reply",headers={"Authorization":"Bearer "+bearer},json={"eventId":event_id,"text":"spoof","chat_id":-100001})
                    assert 400 <= spoof.status_code < 500
                assert texts_sent == [first,second] and sha256(original.read_bytes()).digest() == source_hash
                print(f"PASS original client on temporary host 127.0.0.1:{port}: ping, status, event-status, reply-event, replay, reply-routed-event, routed-event-status, local status and invalid target; PowerShell 5.1/7 replays; 2 verified Telegram stub sends.")
            finally:
                if host.poll() is None:
                    host.terminate()
                host.wait(timeout=15)
                telegram.shutdown()

if __name__ == "__main__":
    main()
