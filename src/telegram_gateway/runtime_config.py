"""Strict, non-secret runtime config parsing; secret reads are explicit/live only.

Parsing performs lexical path validation, never stat/resolve/reads of referenced
state, secrets, JWKS or personal settings. Runtime loads approved secrets through
load_secret only after its separate live/network gates have passed.
"""
from __future__ import annotations

from collections.abc import Mapping
from dataclasses import dataclass, field
import ipaddress
import json
import math
import os
from pathlib import Path
import re
from types import MappingProxyType
from urllib.parse import urlsplit

from .auth import AuthenticationDenied, FakeAuthenticator
from .policy import GatewayDenied, Policy, Scope
from .events import EventError, _callback_url
from .runtime_auth import StaticBearerAuthenticator, _url as _auth_url

_DEFAULT_PROJECT = Path(__file__).absolute().parents[2]
_ENV = re.compile(r"[A-Za-z_][A-Za-z0-9_]{0,127}\Z")
_SCOPE = re.compile(r"[A-Za-z][A-Za-z0-9:._/-]{0,127}\Z")
_MODES = frozenset({"disabled", "fake", "live"})
_ROOT_FIELDS = frozenset({"version", "mode", "bind", "state_dir", "secrets_dir", "policy", "auth", "bot", "approval", "allowed_callbacks", "public_base_url", "allowed_hosts", "allowed_origins", "network_enabled", "outbound_enabled", "poll_interval_seconds"})


class RuntimeConfigError(ValueError):
    pass


class SecretUnavailable(RuntimeConfigError):
    pass


def _bad(field: str = "configuration"):
    raise RuntimeConfigError(f"Invalid runtime {field}")


def _object(value, allowed: set | frozenset, *, required=(), field="configuration") -> dict:
    if type(value) is not dict or set(value) - allowed or not set(required) <= set(value):
        _bad(field)
    return value


def _integer(value, lo, hi, field):
    if type(value) is not int or not lo <= value <= hi:
        _bad(field)
    return value


def _boolean(value, field):
    if type(value) is not bool:
        _bad(field)
    return value


def _finite(value, lo, hi, field):
    try:
        if type(value) not in (int, float) or not math.isfinite(value) or not lo <= value <= hi:
            _bad(field)
    except OverflowError:
        _bad(field)
    return float(value)


def _text(value, limit, field):
    if not isinstance(value, str) or not 1 <= len(value) <= limit or any(ord(c) < 32 or ord(c) == 127 for c in value):
        _bad(field)
    return value


def _path(value, field) -> Path:
    _text(value, 4096, field)
    path = Path(value)
    # Avoid traversing filesystem aliases while parsing. Physical containment is
    # checked at the later explicit live secret-read boundary.
    if not path.is_absolute() or ".." in path.parts or str(path).startswith(("\\\\", "//")):
        _bad(field)
    return Path(os.path.normpath(str(path)))


def _within(path: Path, root: Path) -> bool:
    return path == root or path.is_relative_to(root)


def _external(path: Path, project: Path, field):
    if _within(path, project) or _within(project, path):
        _bad(field)


def _origin(value, *, https_only=False) -> str:
    try:
        _auth_url(value, issuer=https_only)
        parsed = urlsplit(value)
        if parsed.path not in ("", "/"):
            _bad("origin")
    except (AuthenticationDenied, TypeError, ValueError):
        _bad("origin")
    return value.rstrip("/")


def _callback(value) -> str:
    _text(value, 2048, "callback")
    try:
        if any(ord(c) <= 32 or ord(c) >= 127 for c in value) or any(c in value for c in ('"', "\\", "<", ">")):
            _bad("callback")
        # Shared pure normalization matches EventHub's subscription identity and
        # callback authorizer. This helper does not resolve DNS or open sockets.
        canonical, hostname, _ = _callback_url(value)
        try:
            address = ipaddress.ip_address(hostname)
        except ValueError:
            address = None
        if address is not None and not address.is_global:
            _bad("callback")
    except (EventError, ValueError, TypeError):
        _bad("callback")
    # DNS checks/pinning occur on every real delivery, not during config parsing.
    return canonical


def _host(value):
    _text(value, 300, "allowed host")
    if any(c in value for c in ("*", "/", "\\", "@", "?", "#", " ", '"')):
        _bad("allowed host")
    try:
        parsed = urlsplit("https://" + value)
        if not parsed.hostname or parsed.netloc != value or parsed.path or parsed.query or parsed.fragment:
            _bad("allowed host")
        if parsed.port is not None and not 1 <= parsed.port <= 65535:
            _bad("allowed host")
    except ValueError:
        _bad("allowed host")
    return value


def _unique_strings(value, parser, field, max_count=128):
    if type(value) is not list or len(value) > max_count:
        _bad(field)
    result = tuple(parser(item) for item in value)
    if len(set(result)) != len(result):
        _bad(field)
    return result


@dataclass(frozen=True, slots=True)
class SecretRef:
    kind: str
    value: str = field(repr=False)

    @classmethod
    def from_dict(cls, value, *, secrets_dir: Path | None):
        if type(value) is not dict or len(value) != 1:
            _bad("secret reference")
        if "env" in value:
            if not isinstance(value["env"], str) or not _ENV.fullmatch(value["env"]):
                _bad("secret reference")
            return cls("env", value["env"])
        if "file" in value:
            path = _path(value["file"], "secret reference")
            if secrets_dir is None or path == secrets_dir or not _within(path, secrets_dir):
                _bad("secret reference")
            return cls("file", str(path))
        _bad("secret reference")


@dataclass(frozen=True, slots=True)
class RuntimeConfig:
    version: int
    mode: str
    bind_host: str
    bind_port: int
    state_dir: Path | None
    secrets_dir: Path | None = field(repr=False)
    policy: Policy = field(repr=False)
    principals: tuple[str, ...]
    auth_mode: str
    auth: Mapping = field(repr=False)
    bot_token_ref: SecretRef | None = field(repr=False)
    expected_bot_id: int | None
    approved_groups: tuple[dict, ...]
    owner_ids: tuple[int, ...]
    review_scope: Scope | None
    allowed_callbacks: Mapping = field(repr=False)
    public_base_url: str | None
    allowed_hosts: tuple[str, ...]
    allowed_origins: tuple[str, ...]
    network_enabled: bool
    outbound_enabled: bool
    poll_interval_seconds: float

    @classmethod
    def load(cls, path, *, project_root=None):
        def pairs(items):
            result = {}
            for key, value in items:
                if key in result:
                    _bad("duplicate JSON key")
                result[key] = value
            return result
        try:
            with Path(path).open("rb") as stream:
                raw = stream.read(262145)
            if len(raw) > 262144:
                _bad("configuration size")
            data = json.loads(raw.decode("utf-8"), object_pairs_hook=pairs,
                              parse_constant=lambda _: _bad("JSON number"))
        except (OSError, UnicodeError, json.JSONDecodeError, RecursionError):
            raise RuntimeConfigError("Unable to read runtime configuration") from None
        return cls.from_dict(data, project_root=project_root)

    @classmethod
    def from_dict(cls, data, *, project_root=None):
        data = _object(data, _ROOT_FIELDS, required=("version",), field="configuration")
        if type(data["version"]) is not int or data["version"] != 1:
            _bad("version")
        mode = data.get("mode", "disabled")
        if not isinstance(mode, str) or mode not in _MODES:
            _bad("mode")
        project = _path(str(project_root or _DEFAULT_PROJECT), "project root")
        bind = _object(data.get("bind", {}), {"host", "port"}, field="bind")
        bind_host = bind.get("host", "127.0.0.1")
        if bind_host not in ("127.0.0.1", "::1"):
            _bad("bind host")
        bind_port = _integer(bind.get("port", 8765), 1024, 65535, "bind port")
        state_dir = _path(data["state_dir"], "state directory") if "state_dir" in data else None
        secrets_dir = _path(data["secrets_dir"], "secrets directory") if "secrets_dir" in data else None
        if mode != "disabled" and state_dir is None:
            _bad("state directory")
        if mode == "live" and secrets_dir is None:
            _bad("secrets directory")
        for directory, label in ((state_dir, "state directory"), (secrets_dir, "secrets directory")):
            if directory is not None:
                _external(directory, project, label)
        if state_dir is not None and secrets_dir is not None and (_within(state_dir, secrets_dir) or _within(secrets_dir, state_dir)):
            _bad("state/secrets separation")
        policy_data = data.get("policy", {"principals": {}})
        try:
            policy = Policy.from_dict(policy_data)
        except (GatewayDenied, AuthenticationDenied, TypeError):
            _bad("policy")
        principals = tuple(sorted(policy_data["principals"]))
        if len(principals) > 64:
            _bad("principal limit")
        network_enabled = _boolean(data.get("network_enabled", False), "network flag")
        outbound_enabled = _boolean(data.get("outbound_enabled", False), "outbound flag")
        if mode != "live" and network_enabled:
            _bad("fake/disabled network flag")
        if mode == "disabled" and outbound_enabled:
            _bad("disabled outbound flag")
        poll_interval = _finite(data.get("poll_interval_seconds", 1), 0.1, 300, "poll interval")
        public_base = _origin(data["public_base_url"]) if "public_base_url" in data else None
        auth = cls._parse_auth(data.get("auth"), mode, principals, project, state_dir, secrets_dir, public_base)
        auth_mode = auth.get("mode", "disabled")
        bot = _object(data.get("bot", {}), {"token_ref", "expected_bot_id", "approved_groups"}, field="bot")
        bot_token = SecretRef.from_dict(bot["token_ref"], secrets_dir=secrets_dir) if "token_ref" in bot else None
        bot_id = _integer(bot["expected_bot_id"], 1, 2**52 - 1, "bot ID") if "expected_bot_id" in bot else None
        raw_groups = bot.get("approved_groups", [])
        if type(raw_groups) is not list or len(raw_groups) > 128:
            _bad("approved groups")
        groups, group_types = [], {}
        for item in raw_groups:
            item = _object(item, {"chat_id", "type", "title"}, required=("chat_id", "type", "title"), field="approved group")
            chat_id = _integer(item["chat_id"], -(2**52 - 1), -1, "approved group ID")
            if item["type"] not in ("group", "supergroup") or chat_id in group_types:
                _bad("approved group")
            title = _text(item["title"], 256, "approved group title")
            groups.append({"chat_id": chat_id, "type": item["type"], "title": title})
            group_types[chat_id] = item["type"]
        for grants in policy_data["principals"].values():
            for grant in grants:
                if grant["chat_id"] not in group_types or grant.get("topic_id") is not None and group_types[grant["chat_id"]] != "supergroup":
                    _bad("policy/group scope")
        if mode == "live" and (bot_token is None or bot_id is None or not groups):
            _bad("live bot configuration")
        if mode == "fake" and bot_token is not None:
            _bad("fake bot secret reference")
        approval = _object(data.get("approval", {}), {"owner_ids", "review_scope"}, field="approval")
        owners = approval.get("owner_ids", [])
        if type(owners) is not list or len(owners) > 32:
            _bad("owner IDs")
        owners = tuple(_integer(owner, 1, 2**52 - 1, "owner ID") for owner in owners)
        if len(set(owners)) != len(owners):
            _bad("duplicate owner ID")
        review = None
        if "review_scope" in approval:
            raw_review = _object(approval["review_scope"], {"chat_id", "topic_id"}, required=("chat_id",), field="review scope")
            try:
                review = Scope(raw_review["chat_id"], raw_review.get("topic_id"))
            except GatewayDenied:
                _bad("review scope")
            if review.chat_id not in group_types or review.topic_id is not None and group_types[review.chat_id] != "supergroup":
                _bad("review/group scope")
        if bool(owners) != (review is not None) or outbound_enabled and not owners:
            _bad("owner/review configuration")
        raw_callbacks = data.get("allowed_callbacks", {})
        if type(raw_callbacks) is not dict or set(raw_callbacks) - set(principals):
            _bad("callback owner")
        callbacks = {principal: _unique_strings(urls, _callback, "callbacks", 16) for principal, urls in raw_callbacks.items()}
        bind_authority = f"[{bind_host}]:{bind_port}" if ":" in bind_host else f"{bind_host}:{bind_port}"
        default_hosts = [bind_authority]
        if public_base and urlsplit(public_base).netloc not in default_hosts:
            default_hosts.append(urlsplit(public_base).netloc)
        hosts = _unique_strings(data.get("allowed_hosts", default_hosts), _host, "allowed hosts")
        if not hosts:
            _bad("allowed hosts")
        origins = _unique_strings(data.get("allowed_origins", []), _origin, "allowed origins")
        return cls(1, mode, bind_host, bind_port, state_dir, secrets_dir, policy, principals,
                   auth_mode, MappingProxyType(auth), bot_token, bot_id, tuple(groups), owners,
                   review, MappingProxyType(callbacks), public_base, hosts, origins,
                   network_enabled, outbound_enabled, poll_interval)

    @staticmethod
    def _parse_auth(raw, mode, principals, project, state_dir, secrets_dir, public_base):
        if raw is None:
            if mode != "disabled":
                _bad("authentication")
            return {"mode": "disabled"}
        if type(raw) is not dict or "mode" not in raw:
            _bad("authentication")
        auth_mode = raw["mode"]
        if auth_mode == "fake":
            _object(raw, {"mode", "credentials"}, required=("credentials",), field="fake authentication")
            if mode != "fake":
                _bad("fake authentication mode")
            try:
                FakeAuthenticator(raw["credentials"])
            except (AuthenticationDenied, TypeError):
                _bad("fake authentication")
            if set(raw["credentials"].values()) - set(principals):
                _bad("authentication principal")
            return {"mode": "fake", "credentials": MappingProxyType(dict(raw["credentials"]))}
        if auth_mode == "static":
            _object(raw, {"mode", "token_digests"}, required=("token_digests",), field="static authentication")
            try:
                StaticBearerAuthenticator(raw["token_digests"])
            except (AuthenticationDenied, TypeError):
                _bad("static authentication")
            if set(raw["token_digests"].values()) - set(principals):
                _bad("authentication principal")
            return {"mode": "static", "token_digests": MappingProxyType(dict(raw["token_digests"]))}
        if auth_mode != "oauth":
            _bad("authentication mode")
        _object(raw, {"mode", "issuer", "audience", "jwks_file", "subjects", "required_scope", "leeway_seconds", "max_token_age_seconds", "max_token_lifetime_seconds"}, required=("issuer", "audience", "jwks_file", "subjects"), field="OAuth authentication")
        try:
            issuer = _auth_url(raw["issuer"], issuer=True)
            audience = _auth_url(raw["audience"])
        except AuthenticationDenied:
            _bad("OAuth URLs")
        if public_base is None or audience != public_base + "/mcp":
            _bad("OAuth resource URL")
        if mode == "live" and urlsplit(public_base).scheme != "https":
            _bad("live OAuth HTTPS")
        jwks_file = _path(raw["jwks_file"], "public JWKS file")
        _external(jwks_file, project, "public JWKS file")
        if any(directory is not None and _within(jwks_file, directory) for directory in (state_dir, secrets_dir)):
            _bad("public JWKS separation")
        subjects = raw["subjects"]
        if type(subjects) is not list or not 1 <= len(subjects) <= 128:
            _bad("OAuth subject mappings")
        mappings = {}
        for entry in subjects:
            entry = _object(entry, {"issuer", "sub", "principal"}, required=("issuer", "sub", "principal"), field="OAuth subject mapping")
            subject = _text(entry["sub"], 256, "OAuth subject")
            if entry["issuer"] != issuer or entry["principal"] not in principals or (issuer, subject) in mappings:
                _bad("OAuth subject mapping")
            mappings[(issuer, subject)] = entry["principal"]
        required_scope = raw.get("required_scope", "mcp:gateway")
        if not isinstance(required_scope, str) or not _SCOPE.fullmatch(required_scope):
            _bad("OAuth scope")
        return {"mode": "oauth", "issuer": issuer, "audience": audience, "jwks_file": jwks_file,
                "subject_principals": MappingProxyType(mappings), "required_scope": required_scope,
                "leeway_seconds": _finite(raw.get("leeway_seconds", 0), 0, 300, "OAuth leeway"),
                "max_token_age_seconds": _finite(raw.get("max_token_age_seconds", 3600), 1, 86400, "OAuth max age"),
                "max_token_lifetime_seconds": _finite(raw.get("max_token_lifetime_seconds", 3600), 1, 86400, "OAuth max lifetime")}


def load_secret(ref: SecretRef, *, secrets_dir: Path | None = None, live_mode: bool = False,
                project_root: Path | None = None, environ: Mapping[str, str] | None = None) -> str:
    """Explicit runtime-only bounded secret read. Never call from check/status.

    Test code passes disposable synthetic files/environment mappings. No path,
    variable name, value or underlying OS exception appears in error messages.
    """
    if live_mode is not True:
        raise SecretUnavailable("Secret loading requires explicit live runtime")
    try:
        if type(ref) is not SecretRef:
            raise ValueError()
        if ref.kind == "env":
            if not _ENV.fullmatch(ref.value):
                raise ValueError()
            value = (os.environ if environ is None else environ).get(ref.value)
        elif ref.kind == "file":
            if secrets_dir is None:
                raise ValueError()
            source = _path(ref.value, "secret reference")
            base = _path(str(secrets_dir), "secrets directory")
            if source == base or not _within(source, base):
                raise ValueError()
            physical_base, physical_source = base.resolve(strict=True), source.resolve(strict=True)
            project = Path(project_root or _DEFAULT_PROJECT).resolve(strict=True)
            if not _within(physical_source, physical_base) or physical_source == physical_base or _within(physical_source, project) or _within(physical_base, project) or _within(project, physical_base):
                raise ValueError()
            with physical_source.open("rb") as stream:
                data = stream.read(8193)
            if len(data) > 8192:
                raise ValueError()
            value = data.decode("utf-8")
        else:
            raise ValueError()
        if not isinstance(value, str):
            raise ValueError()
        value = value.rstrip("\r\n")
        if not 1 <= len(value) <= 8192 or any(ord(c) < 33 or ord(c) > 126 for c in value):
            raise ValueError()
        return value
    except (OSError, ValueError, TypeError, UnicodeError, RuntimeConfigError):
        raise SecretUnavailable("Secret is unavailable") from None
