"""Manual MCP2 client for an already authorized local gateway.

Reads only the explicitly selected credential file when invoked. Never starts a
server, creates credentials, changes grants, or contacts a configurable address.
send-draft submits only an existing immutable draft ID; server policy decides
whether delivery is authorized. Every invocation makes one request, never an
automatic retry. Repeated create-draft calls can create different drafts.
reply-wake resolves one local opaque signal and makes one gateway request. It
does not send email, claim unrelated events, or issue a separate ACK request.
complete-wake records explicit event completion without sending a message.
"""
from __future__ import annotations

import argparse
from datetime import date
import json
from pathlib import Path
import re
import sys

import httpx

ENDPOINT = "http://127.0.0.1:8765/mcp"
VERSION = "2026-07-28"
REQUEST_ID = "local-gateway-client"
_BEARER = re.compile(r"[A-Za-z0-9._~+/-]+=*\Z")
_DRAFT_ID = re.compile(r"[0-9a-f]{32}\Z")
_TARGET_REF = re.compile(r"[0-9a-f]{64}\Z")
_COMPLETION_REASONS = ("conversation_complete", "informational", "no_action_needed")
_TOOLS = {"reply-event": "reply_to_slack_event", "event-status": "get_slack_event_status",
          "reply-routed-event": "reply_to_routed_event", "routed-event-status": "get_routed_event_status",
          "ping": "ping", "status": "status", "list-scopes": "list_allowed_scopes", "read-history": "read_history",
          "search-history": "search_history", "next-events": "next_events", "ack-event": "ack_event",
          "create-draft": "create_draft", "send-draft": "send_draft", "draft-status": "get_draft_status",
          "reply-wake": "reply_to_signal_event", "complete-wake": "complete_signal_event",
          "create-topic": "create_forum_topic", "topic-status": "get_forum_topic_status",
          "lesson-plan": "create_lesson_plan", "lesson-status": "get_lesson_reminders", "personal-read": "personal_day_read",
          "personal-create": "personal_day_create", "personal-report": "personal_day_report"}
_MAX_AUTH_BYTES = 65536
_MAX_RESPONSE_BYTES = 1048576


class LocalClientError(ValueError):
    pass


class GatewayToolError(LocalClientError):
    """A tool error does not determine whether a side effect occurred."""

    def __init__(self, message, *, diagnostic=None):
        super().__init__(message)
        self.diagnostic = diagnostic


def _draft_creation_diagnostic(tool, result):
    """Accept only the server's narrow pre-insert contract, never raw error text."""
    data = result.get("structuredContent")
    reasons = {"reply_target_unavailable", "chain_expired", "chain_depth_limit", "chain_step_limit"}
    if (tool != "create_draft" or type(data) is not dict
            or set(data) != {"operation", "reason_code", "draft_created"}
            or data["operation"] != "create_draft" or data["draft_created"] is not False
            or type(data["reason_code"]) is not str or data["reason_code"] not in reasons):
        return None
    return {"operation": "create_draft", "reason_code": data["reason_code"], "draft_created": False}


def _pairs(items):
    result = {}
    for key, value in items:
        if key in result:
            raise ValueError()
        result[key] = value
    return result


def _invalid_number(_):
    raise ValueError()


def _json(raw):
    return json.loads(raw.decode("utf-8"), object_pairs_hook=_pairs, parse_constant=_invalid_number)


def _load_bearer(path):
    try:
        with Path(path).open("rb") as stream:
            raw = stream.read(_MAX_AUTH_BYTES + 1)
        if len(raw) > _MAX_AUTH_BYTES:
            raise ValueError()
        data = _json(raw)
        if type(data) is not dict or set(data) != {"version", "bearer"}:
            raise ValueError()
        token = data["bearer"]
        if (type(data["version"]) is not int or data["version"] != 1 or type(token) is not str
                or not 1 <= len(token) <= 8192 or not _BEARER.fullmatch(token)):
            raise ValueError()
        return token
    except (OSError, ValueError, TypeError, UnicodeError, RecursionError):
        raise LocalClientError("Local credential is unavailable") from None


def _redact(value, bearer):
    if isinstance(value, str):
        return value.replace(bearer, "[REDACTED]")
    if isinstance(value, list):
        return [_redact(item, bearer) for item in value]
    if isinstance(value, dict):
        return {_redact(key, bearer): _redact(item, bearer) for key, item in value.items()}
    # A numeric bearer can be echoed as a JSON number; booleans/null also have
    # serialized spellings. Replace the entire primitive, preserving valid JSON.
    if bearer in json.dumps(value, ensure_ascii=False, allow_nan=False):
        return "[REDACTED]"
    return value


def _call(tool, arguments, bearer):
    if tool not in _TOOLS.values():
        raise LocalClientError("Local command is unavailable")
    if tool in {"personal_day_read", "personal_day_create", "personal_day_report"}:
        from telegram_gateway.personal_day import tool_schema
        from telegram_gateway.protocol import _matches
        if not _matches(arguments, tool_schema(tool)["inputSchema"]):
            raise LocalClientError("Invalid Personal arguments")
    if tool in {"create_lesson_plan", "get_lesson_reminders"}:
        try:
            required = {"local_date", "task", "extension"} if tool == "create_lesson_plan" else set()
            allowed = required if required else {"local_date"}
            if type(arguments) is not dict or set(arguments) - allowed or not required <= set(arguments):
                raise ValueError()
            if arguments.get("local_date") is not None:
                _lesson_date(arguments["local_date"])
            elif tool == "create_lesson_plan":
                raise ValueError()
            if tool == "create_lesson_plan":
                _lesson_text(2000)(arguments["task"])
                _lesson_text(1000)(arguments["extension"])
        except (ValueError, TypeError, argparse.ArgumentTypeError):
            raise LocalClientError("Invalid lesson arguments") from None
    if tool in {"send_draft", "get_draft_status"} and (type(arguments) is not dict or set(arguments) != {"draft_id"}
            or type(arguments["draft_id"]) is not str or not _DRAFT_ID.fullmatch(arguments["draft_id"])):
        raise LocalClientError("Invalid draft reference")
    if tool == "ack_event" and (type(arguments) is not dict or set(arguments) != {"event_id"}
            or type(arguments["event_id"]) is not int or not 1 <= arguments["event_id"] <= 2**63 - 1):
        raise LocalClientError("Invalid event reference")
    if tool == "reply_to_signal_event" and (
            type(arguments) is not dict or set(arguments) != {"event_id", "target_ref", "text"}
            or type(arguments["event_id"]) is not int or not 1 <= arguments["event_id"] <= 2**53 - 1
            or type(arguments["target_ref"]) is not str or not _TARGET_REF.fullmatch(arguments["target_ref"])
            or type(arguments["text"]) is not str or not 1 <= len(arguments["text"]) <= 4000
            or "\x00" in arguments["text"]):
        raise LocalClientError("Invalid wake reply reference")
    if tool == "complete_signal_event" and (
            type(arguments) is not dict or not {"event_id", "target_ref", "disposition"} <= set(arguments)
            or set(arguments) - {"event_id", "target_ref", "disposition", "draft_id", "reason"}
            or type(arguments["event_id"]) is not int or not 1 <= arguments["event_id"] <= 2**53 - 1
            or type(arguments["target_ref"]) is not str or not _TARGET_REF.fullmatch(arguments["target_ref"])
            or not _valid_completion(arguments["disposition"], arguments.get("draft_id"), arguments.get("reason"))):
        raise LocalClientError("Invalid wake completion reference")
    payload = {"jsonrpc": "2.0", "id": REQUEST_ID, "method": "tools/call", "params": {
        "name": tool, "arguments": arguments,
        "_meta": {"io.modelcontextprotocol/protocolVersion": VERSION,
                  "io.modelcontextprotocol/clientCapabilities": {},
                  "io.modelcontextprotocol/clientInfo": {"name": "telegram-gateway-local-client", "version": "1"}},
    }}
    headers = {"Authorization": "Bearer " + bearer, "Content-Type": "application/json",
               "Accept": "application/json, text/event-stream", "MCP-Protocol-Version": VERSION,
               "Mcp-Method": "tools/call", "Mcp-Name": tool}
    try:
        # Fixed loopback, one attempt: no DNS, proxies, redirects or retries.
        # Message sends share a 30s upstream DNS/HTTP budget. Allow 10s for
        # final bookkeeping; topic creation retains its prior 20s read margin.
        # These are phase limits, not an overall wall-clock cap.
        read_timeout = 40.0 if tool in {"send_draft", "reply_to_signal_event"} else (
            20.0 if tool == "create_forum_topic" else 10.0)
        if tool in {"personal_day_read", "personal_day_create", "personal_day_report"}:
            read_timeout = 200.0  # Bounded fresh-read + one native write; no retry.
        timeout = httpx.Timeout(10.0, read=read_timeout)
        with httpx.Client(timeout=timeout, trust_env=False, follow_redirects=False) as client:
            with client.stream("POST", ENDPOINT, json=payload, headers=headers) as response:
                if response.status_code != 200:
                    raise ValueError()
                if response.headers.get("content-type", "").split(";", 1)[0].strip().lower() != "application/json":
                    raise ValueError()
                raw = bytearray()
                for chunk in response.iter_bytes(chunk_size=8192):
                    if len(raw) + len(chunk) > _MAX_RESPONSE_BYTES:
                        raise ValueError()
                    raw.extend(chunk)
        body = _json(bytes(raw))
        if (type(body) is not dict or set(body) != {"jsonrpc", "id", "result"}
                or body["jsonrpc"] != "2.0" or body["id"] != REQUEST_ID):
            raise ValueError()
        result = body["result"]
        if type(result) is dict and result.get("isError") is True:
            raise GatewayToolError("Gateway tool reported an error", diagnostic=_draft_creation_diagnostic(tool, result))
        if type(result) is not dict or result.get("isError", False) is not False:
            raise ValueError()
        output = result.get("structuredContent", result)
        if type(output) is not dict:
            raise ValueError()
        return _redact(output, bearer)
    except GatewayToolError:
        raise
    except (httpx.HTTPError, OSError, ValueError, TypeError, UnicodeError, RecursionError):
        raise LocalClientError("Gateway request failed") from None


class _Parser(argparse.ArgumentParser):
    def error(self, message):
        # Never echo unknown arguments, which might contain pasted credentials.
        self.exit(2, "Invalid local client command\n")


def _integer(low, high):
    def convert(value):
        try:
            result = int(value)
        except (TypeError, ValueError):
            raise argparse.ArgumentTypeError("Invalid integer") from None
        if not low <= result <= high:
            raise argparse.ArgumentTypeError("Invalid integer")
        return result
    return convert


def _text(value):
    if not 1 <= len(value) <= 4000 or "\x00" in value:
        raise argparse.ArgumentTypeError("Invalid draft text")
    return value


def _draft_id(value):
    if not _DRAFT_ID.fullmatch(value):
        raise argparse.ArgumentTypeError("Invalid draft reference")
    return value


def _lesson_date(value):
    try:
        if type(value) is not str or len(value) != 10 or date.fromisoformat(value).isoformat() != value:
            raise ValueError()
    except (TypeError, ValueError):
        raise argparse.ArgumentTypeError("Invalid lesson date") from None
    return value


def _lesson_text(limit):
    def convert(value):
        if (type(value) is not str or not 1 <= len(value) <= limit
                or any((ord(c) < 32 and c not in "\n\r\t") or ord(c) == 127 for c in value)):
            raise argparse.ArgumentTypeError("Invalid lesson text")
        return value
    return convert


def _wake_id(value):
    if not _DRAFT_ID.fullmatch(value):
        raise argparse.ArgumentTypeError("Invalid wake reference")
    return value


def _valid_completion(disposition, draft_id, reason):
    if type(disposition) is not str:
        return False
    if disposition == "answered":
        return type(draft_id) is str and _DRAFT_ID.fullmatch(draft_id) is not None and reason is None
    if disposition == "no_response":
        return draft_id is None and type(reason) is str and reason in _COMPLETION_REASONS
    return False


def _resolve_wake(path, wake_id, text=None):
    # Lazy imports keep other commands independent of email tooling. Loading
    # MailConfig and lookup_signal never reads an OAuth grant or sends mail.
    try:
        from telegram_gateway.email_wake import MailConfig, lookup_signal
        config = MailConfig.load(path)
        resolved = lookup_signal(config, wake_id)
        if (type(resolved) is not dict or resolved.get("found") is not True
                or resolved.get("wake_id") != wake_id
                or type(resolved.get("source_id")) is not int
                or not 1 <= resolved["source_id"] <= 2**53 - 1
                or type(resolved.get("chat_id")) is not int or resolved["chat_id"] != config.chat_id
                or type(resolved.get("message_id")) is not int or not 1 <= resolved["message_id"] <= 2**31 - 1
                or "topic_id" not in resolved
                or (resolved["topic_id"] is not None and (type(resolved["topic_id"]) is not int
                    or not 1 <= resolved["topic_id"] <= 2**31 - 1))
                or type(resolved.get("target_ref")) is not str
                or not _TARGET_REF.fullmatch(resolved["target_ref"])):
            raise ValueError()
        # currently_eligible is not an unprocessed flag. A confirmed reply must
        # remain recoverable after ACK or expiry; the server checks its binding.
        arguments = {"event_id": resolved["source_id"], "target_ref": resolved["target_ref"]}
        if text is not None:
            arguments["text"] = text
        expected = {"chat_id": resolved["chat_id"], "topic_id": resolved["topic_id"],
                    "bot_reference": config.bot_reference, "event_id": resolved["source_id"]}
        return arguments, expected
    except Exception:
        # Do not reflect local paths, configuration, database or driver errors.
        raise LocalClientError("Wake reference unavailable") from None


def _matching_receipt(receipt, draft, expected):
    return (type(draft) is str and _DRAFT_ID.fullmatch(draft) is not None
            and type(receipt) is dict and type(receipt.get("message_id")) is int
            and 1 <= receipt["message_id"] <= 2**31 - 1
            and type(receipt.get("chat_id")) is int and receipt["chat_id"] == expected["chat_id"]
            and "topic_id" in receipt and type(receipt["topic_id"]) is type(expected["topic_id"])
            and receipt["topic_id"] == expected["topic_id"]
            and receipt.get("bot_reference") == expected["bot_reference"]
            and receipt.get("operation_id") == f"bot:{expected['bot_reference']}:{draft}"
            and type(receipt.get("synthetic")) is bool)


def _confirmed_reply(result, expected):
    return (result.get("status") == "sent" and type(result.get("event_id")) is int
            and result["event_id"] == expected["event_id"]
            and _matching_receipt(result.get("receipt"), result.get("draft_id"), expected))


def _confirmed_completion(result, expected, arguments):
    if (type(result.get("event_id")) is not int or result["event_id"] != expected["event_id"]
            or result.get("acknowledged") is not True
            or type(result.get("reused")) is not bool or type(result.get("completion_recorded")) is not bool
            or result.get("disposition") != arguments["disposition"]
            or "draft_id" not in result or result["draft_id"] != arguments.get("draft_id")
            or "reason" not in result or result["reason"] != arguments.get("reason")
            or "receipt" not in result):
        return False
    if not result["completion_recorded"] and not result["reused"]:
        return False
    if arguments["disposition"] == "answered":
        return _matching_receipt(result["receipt"], result["draft_id"], expected)
    return result["receipt"] is None


def _confirmed_topic(result, arguments):
    if (type(result) is not dict
            or set(result) != {"operation_id", "status", "attempt_started", "retry_allowed", "receipt"}
            or result["status"] != "created"
            or type(result["operation_id"]) is not str
            or result["operation_id"] != arguments["operation_id"]
            or result["attempt_started"] is not True or result["retry_allowed"] is not False):
        return False
    receipt = result["receipt"]
    return (type(receipt) is dict
            and set(receipt) == {"operation_id", "chat_id", "topic_id", "name", "synthetic"}
            and type(receipt["operation_id"]) is str
            and receipt["operation_id"] == arguments["operation_id"]
            and type(receipt["chat_id"]) is int and receipt["chat_id"] == arguments["chat_id"]
            and type(receipt["topic_id"]) is int and 1 <= receipt["topic_id"] <= 2**31 - 1
            and type(receipt["name"]) is str and receipt["name"] == arguments["name"]
            and type(receipt["synthetic"]) is bool)


def _query(value):
    if not 1 <= len(value) <= 200 or "\x00" in value:
        raise argparse.ArgumentTypeError("Invalid search query")
    return value


def _topic_name(value):
    if type(value) is not str or not 1 <= len(value) <= 128 or not value.isprintable():
        raise argparse.ArgumentTypeError("Invalid topic name")
    try:
        value.encode("utf-8")
    except UnicodeError:
        raise argparse.ArgumentTypeError("Invalid topic name") from None
    return value


def _scope_options(parser, *, aggregate):
    parser.add_argument("--chat-id", required=True, type=_integer(-(2**52 - 1), -1))
    scope = parser.add_mutually_exclusive_group(required=True)
    scope.add_argument("--topic-id", type=_integer(1, 2**31 - 1))
    scope.add_argument("--unthreaded", action="store_true")
    if aggregate:
        scope.add_argument("--all-topics", action="store_true")


def main(argv=None):
    parser = _Parser(description="Manual client for the fixed local Telegram gateway.")
    parser.add_argument("--auth-file", required=True, type=Path)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("ping")
    commands.add_parser("status")
    commands.add_parser("list-scopes")
    for name in ("reply-event", "event-status", "reply-routed-event", "routed-event-status"):
        command = commands.add_parser(name, allow_abbrev=False)
        command.add_argument("--event-id", required=True)
        if name in {"reply-event", "reply-routed-event"}:
            command.add_argument("--text", required=True, type=_text)
    lesson_plan = commands.add_parser("lesson-plan", allow_abbrev=False, description=(
        "Store one day's Sofi lesson content in the configured queue. This command does not "
        "send or activate a schedule. Check lesson-status after an uncertain result."))
    lesson_plan.add_argument("--date", required=True, type=_lesson_date)
    lesson_plan.add_argument("--task", required=True, type=_lesson_text(2000))
    lesson_plan.add_argument("--extension", required=True, type=_lesson_text(1000))
    lesson_status = commands.add_parser("lesson-status", allow_abbrev=False, description=(
        "Read the configured Sofi lesson queue without changing it or sending."))
    lesson_status.add_argument("--date", type=_lesson_date)
    commands.add_parser("personal-read", allow_abbrev=False)
    for personal in ("personal-create", "personal-report"):
        command = commands.add_parser(personal, allow_abbrev=False,
            description="ISOLATED SYNTHETIC TEST ONLY. Read the day first. One request; unknown writes must not be retried.")
        command.add_argument("--request-file", required=True, type=Path)
    for name in ("read-history", "search-history", "next-events"):
        command = commands.add_parser(name)
        _scope_options(command, aggregate=True)
        command.add_argument("--limit", type=_integer(1, 100), default=20)
        if name == "search-history":
            command.add_argument("--query", required=True, type=_query)
    ack = commands.add_parser("ack-event", allow_abbrev=False)
    ack.add_argument("--event-id", required=True, type=_integer(1, 2**63 - 1))
    draft = commands.add_parser("create-draft", description=(
        "Create a new draft. Repeated requests can create different drafts; "
        "do not automatically retry after an uncertain result."))
    _scope_options(draft, aggregate=False)
    draft.add_argument("--text", required=True, type=_text)
    draft.add_argument("--reply-to-message-id", type=_integer(1, 2**31 - 1))
    send = commands.add_parser("send-draft", allow_abbrev=False, description=(
        "Submit one existing draft ID under server policy. "
        "Do not automatically retry an unknown delivery result."))
    send.add_argument("--draft-id", required=True, type=_draft_id)
    draft_status = commands.add_parser("draft-status", allow_abbrev=False, description=(
        "Read metadata for one owned draft ID; does not send, retry or reconcile it."))
    draft_status.add_argument("--draft-id", required=True, type=_draft_id)
    wake = commands.add_parser("reply-wake", allow_abbrev=False, description=(
        "Resolve one opaque local wake ID and reply to its exact event in one gateway request. "
        "A repeated request keeps the same immutable reply; do not retry an uncertain outcome automatically."))
    wake.add_argument("--mail-config", required=True, type=Path)
    wake.add_argument("--wake-id", required=True, type=_wake_id)
    wake.add_argument("--text", required=True, type=_text)
    complete = commands.add_parser("complete-wake", allow_abbrev=False, description=(
        "Complete one exact wake event without sending. Supply a confirmed reply draft for answered, "
        "or one fixed reason for no_response. No force ACK, transport retry, or unknown-send recovery."))
    complete.add_argument("--mail-config", required=True, type=Path)
    complete.add_argument("--wake-id", required=True, type=_wake_id)
    complete.add_argument("--disposition", required=True, choices=("answered", "no_response"))
    complete.add_argument("--draft-id", type=_draft_id)
    complete.add_argument("--reason", choices=_COMPLETION_REASONS)
    for name in ("create-topic", "topic-status"):
        command = commands.add_parser(name, allow_abbrev=False, description=(
            "Create one forum topic or inspect its durable local operation. No automatic retry. "
            "Keep the same operation ID after any lost response; inspect topic-status first."))
        command.add_argument("--chat-id", required=True, type=_integer(-(2**52 - 1), -1))
        command.add_argument("--operation-id", required=True, type=_draft_id)
        if name == "create-topic":
            command.add_argument("--name", required=True, type=_topic_name)
    args = parser.parse_args(argv)
    if args.command == "complete-wake" and not _valid_completion(args.disposition, args.draft_id, args.reason):
        parser.error("Invalid completion arguments")
    arguments = {}
    if args.command in {"reply-event", "event-status", "reply-routed-event", "routed-event-status"}:
        if not re.fullmatch(r"[A-Za-z0-9_.:-]{1,128}", args.event_id):
            parser.error("Invalid event reference")
        arguments = {"event_id": args.event_id}
        if args.command in {"reply-event", "reply-routed-event"}:
            arguments["text"] = args.text
    if args.command in ("read-history", "search-history", "next-events", "create-draft"):
        arguments = {"chat_id": args.chat_id, "topic_id": args.topic_id}
        if args.command == "create-draft":
            arguments["text"] = args.text
            if args.reply_to_message_id is not None:
                arguments["reply_to_message_id"] = args.reply_to_message_id
        else:
            arguments["limit"] = args.limit
            if args.command == "search-history":
                arguments["query"] = args.query
            if args.all_topics:
                arguments["all_topics"] = True
    elif args.command in ("send-draft", "draft-status"):
        arguments = {"draft_id": args.draft_id}
    elif args.command in ("create-topic", "topic-status"):
        arguments = {"chat_id": args.chat_id, "operation_id": args.operation_id}
        if args.command == "create-topic":
            arguments["name"] = args.name
    elif args.command == "ack-event":
        arguments = {"event_id": args.event_id}
    elif args.command == "lesson-plan":
        arguments = {"local_date": args.date, "task": args.task, "extension": args.extension}
    elif args.command == "lesson-status" and args.date is not None:
        arguments = {"local_date": args.date}
    try:
        if args.command == "reply-wake":
            arguments, expected_reply = _resolve_wake(args.mail_config, args.wake_id, args.text)
        elif args.command == "complete-wake":
            arguments, expected_reply = _resolve_wake(args.mail_config, args.wake_id)
            arguments["disposition"] = args.disposition
            arguments["draft_id" if args.disposition == "answered" else "reason"] = (
                args.draft_id if args.disposition == "answered" else args.reason)
        if args.command in {"personal-create", "personal-report"}:
            with args.request_file.open("rb") as stream:
                raw = stream.read(65537)
            if len(raw) > 65536:
                raise LocalClientError("Bounded Personal input required")
            arguments = _json(raw)
        bearer = _load_bearer(args.auth_file)
        result = _call(_TOOLS[args.command], arguments, bearer)
        if args.command in {"reply-event", "reply-routed-event"} and (result.get("status") != "sent" or not result.get("receipt")):
            encoded = json.dumps(result, ensure_ascii=True, allow_nan=False)
            print("{}" if bearer in encoded else encoded)
            print("Reply not confirmed; inspect event-status. Do not resend automatically.", file=sys.stderr)
            return 1
        if (args.command == "create-topic" and result.get("status") == "created"
                and not _confirmed_topic(result, arguments)):
            print("Topic creation is not confirmed; inspect topic-status with this operation ID. Do not retry automatically.", file=sys.stderr)
            return 1
        # Windows redirected stdout may use a legacy code page. ASCII JSON
        # preserves Unicode on decode without failing after a successful mutation.
        encoded = json.dumps(result, ensure_ascii=True, allow_nan=False)
        # Guard serializer-generated escape sequences too, without emitting
        # invalid JSON through a final textual replacement.
        print("{}" if bearer in encoded else encoded)
        if args.command == "create-topic" and not _confirmed_topic(result, arguments):
            print("Topic creation is not confirmed; inspect topic-status with this operation ID. Do not retry automatically.", file=sys.stderr)
            return 1
        if args.command == "complete-wake":
            if _confirmed_completion(result, expected_reply, arguments):
                return 0
            print("Event completion is not confirmed. Inspect the same event; do not automatically retry or force acknowledgment.", file=sys.stderr)
            return 1
        if args.command == "reply-wake":
            if _confirmed_reply(result, expected_reply):
                if (result.get("acknowledged") is True
                        and result.get("ack_status") in {"acknowledged", "already_acknowledged"}):
                    return 0
                print("Reply delivery is confirmed; event acknowledgment is incomplete. Preserve the wake and draft IDs; do not send a replacement.", file=sys.stderr)
            elif result.get("status") in {"unknown", "sending"}:
                print("Reply delivery outcome is unknown; do not resend or acknowledge the event automatically.", file=sys.stderr)
            else:
                print("Reply delivery is not confirmed; inspect its status without automatically retrying or creating a replacement.", file=sys.stderr)
            return 1
        if args.command in {"personal-read", "personal-create", "personal-report"} and result.get("status") != 200:
            print("Personal command was not confirmed. Preserve the operation ID; unknown writes must not be retried automatically.", file=sys.stderr)
            return 1
        if args.command == "send-draft" and result.get("status") != "sent":
            if result.get("status") == "failed":
                print("Gateway rejected the draft; no successful delivery was recorded. Do not automatically retry.", file=sys.stderr)
            elif result.get("status") == "unknown":
                print("Draft delivery outcome is unknown; do not automatically retry.", file=sys.stderr)
            else:
                print("Draft delivery is not confirmed; do not automatically retry.", file=sys.stderr)
            return 1
        return 0
    except GatewayToolError as error:
        if error.diagnostic is not None:
            encoded = json.dumps(_redact(error.diagnostic, bearer), ensure_ascii=True, allow_nan=False)
            print("{}" if bearer in encoded else encoded)
        print("Gateway tool reported an error", file=sys.stderr)
        if args.command in {"personal-create", "personal-report"}:
            print("Personal write may be unknown. Do not retry automatically or generate a new operation ID.", file=sys.stderr)
        if args.command == "send-draft":
            print("Inspect draft-status; do not automatically retry. This does not determine an earlier send outcome.", file=sys.stderr)
        elif args.command == "create-draft":
            print("Do not automatically retry create-draft; repeated requests can create different drafts.", file=sys.stderr)
        elif args.command == "reply-wake":
            print("Inspect the same wake/event binding; do not automatically retry, send a replacement, or acknowledge it.", file=sys.stderr)
        elif args.command == "complete-wake":
            print("Completion was not confirmed. Inspect the same wake/event; do not automatically retry or force acknowledgment.", file=sys.stderr)
        elif args.command == "lesson-plan":
            print("Plan storage is not confirmed. Inspect lesson-status for the same date before retrying; no send was requested by this command.", file=sys.stderr)
        return 1
    except (LocalClientError, ValueError, TypeError, UnicodeError, RecursionError):
        print("Local gateway command failed", file=sys.stderr)
        if args.command in {"personal-create", "personal-report"}:
            print("Personal write may be unknown. Do not retry automatically or generate a new operation ID.", file=sys.stderr)
        if args.command == "create-draft":
            print("Do not automatically retry create-draft; repeated requests can create different drafts.", file=sys.stderr)
        elif args.command == "send-draft":
            print("Draft delivery may be unknown; do not automatically retry.", file=sys.stderr)
        elif args.command == "reply-wake":
            print("This failure does not establish a delivery outcome. Preserve the same wake ID; do not automatically retry or acknowledge it.", file=sys.stderr)
        elif args.command == "complete-wake":
            print("Completion may be unconfirmed. Preserve the same wake ID; do not automatically retry or force acknowledgment.", file=sys.stderr)
        elif args.command == "lesson-plan":
            print("Plan storage may be unconfirmed. Inspect lesson-status for the same date before retrying; no send was requested by this command.", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
