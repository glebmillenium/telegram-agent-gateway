"""Configuration checks use disposable synthetic paths and fixtures only."""
import copy
import hashlib
import json
import os
from pathlib import Path

import pytest

from telegram_gateway.policy import Scope
from telegram_gateway.runtime_config import RuntimeConfig, RuntimeConfigError, SecretRef, SecretUnavailable, load_secret


@pytest.fixture
def config_data(tmp_path):
    return {
        "version": 1, "mode": "fake", "state_dir": str(tmp_path / "state"),
        "policy": {"principals": {
            "kira": [{"chat_id": -1001, "topic_id": 7, "permissions": ["history", "events", "draft", "send"]}],
            "bpm": [{"chat_id": -1002, "permissions": ["history", "events"]}],
        }},
        "auth": {"mode": "fake", "credentials": {"fixture-kira": "kira", "fixture-bpm": "bpm"}},
        "bot": {"approved_groups": [
            {"chat_id": -1001, "type": "supergroup", "title": "Fake Kira group"},
            {"chat_id": -1002, "type": "group", "title": "Fake BPM group"},
        ]},
        "approval": {"owner_ids": [9001], "review_scope": {"chat_id": -1001, "topic_id": 7}},
    }


def parse(data, tmp_path):
    return RuntimeConfig.from_dict(data, project_root=tmp_path / "code")


def live_data(config_data, tmp_path):
    data = copy.deepcopy(config_data)
    data.update(mode="live", secrets_dir=str(tmp_path / "secrets"))
    data["auth"] = {"mode": "static", "token_digests": {hashlib.sha256(b"PUBLIC_FIXED_SYNTHETIC_TOKEN_FOR_TESTS").hexdigest(): "kira"}}
    data["bot"].update(token_ref={"env": "SYNTHETIC_GATEWAY_BOT_TOKEN"}, expected_bot_id=5001)
    return data


def oauth_data(config_data, tmp_path):
    data = live_data(config_data, tmp_path)
    data["public_base_url"] = "https://gateway.test.example"
    data["auth"] = {
        "mode": "oauth", "issuer": "https://issuer.test.example", "audience": "https://gateway.test.example/mcp",
        "jwks_file": str(tmp_path / "public-config" / "jwks.json"),
        "subjects": [{"issuer": "https://issuer.test.example", "sub": "subject-kira", "principal": "kira"}],
    }
    return data


def test_disabled_default_is_empty_and_inert(tmp_path):
    cfg = parse({"version": 1}, tmp_path)
    assert cfg.mode == "disabled" and cfg.principals == () and cfg.auth_mode == "disabled"
    assert cfg.state_dir is None and cfg.secrets_dir is None and cfg.bot_token_ref is None
    assert not cfg.network_enabled and not cfg.outbound_enabled and not cfg.allowed_callbacks


def test_fake_normalized_contract(config_data, tmp_path):
    cfg = parse(config_data, tmp_path)
    assert cfg.principals == ("bpm", "kira")
    assert cfg.bind_host == "127.0.0.1" and cfg.bind_port == 8765
    assert cfg.allowed_hosts == ("127.0.0.1:8765",) and cfg.allowed_origins == ()
    assert cfg.auth_mode == "fake" and cfg.auth["credentials"]["fixture-kira"] == "kira"
    assert cfg.review_scope == Scope(-1001, 7) and cfg.owner_ids == (9001,)
    assert cfg.state_dir == tmp_path / "state" and cfg.poll_interval_seconds == 1
    config_data["bot"]["approved_groups"][0]["title"] = "changed after parse"
    assert cfg.approved_groups[0]["title"] == "Fake Kira group"


def test_live_without_network_flag_can_be_checked(config_data, tmp_path):
    cfg = parse(live_data(config_data, tmp_path), tmp_path)
    assert cfg.mode == "live" and cfg.network_enabled is False and cfg.outbound_enabled is False
    assert cfg.expected_bot_id == 5001 and cfg.bot_token_ref.kind == "env"


def test_oauth_normalized_without_jwks_read(config_data, tmp_path):
    cfg = parse(oauth_data(config_data, tmp_path), tmp_path)
    assert cfg.auth_mode == "oauth"
    assert cfg.auth["subject_principals"] == {("https://issuer.test.example", "subject-kira"): "kira"}
    assert cfg.auth["jwks_file"] == tmp_path / "public-config" / "jwks.json"
    assert cfg.auth["required_scope"] == "mcp:gateway"
    assert cfg.allowed_hosts == ("127.0.0.1:8765", "gateway.test.example")


def test_parser_does_not_touch_reference_files_environment_or_resolve(config_data, tmp_path, monkeypatch):
    data = oauth_data(config_data, tmp_path)
    data["bot"]["token_ref"] = {"file": str(tmp_path / "secrets" / "not-created.token")}
    def denied(*args, **kwargs):
        raise AssertionError("config parsing must not inspect referenced filesystem/environment")
    monkeypatch.setattr(Path, "open", denied)
    monkeypatch.setattr(Path, "stat", denied)
    monkeypatch.setattr(Path, "resolve", denied)
    monkeypatch.setattr(os, "getenv", denied)
    assert parse(data, tmp_path).mode == "live"


@pytest.mark.parametrize("patch", [
    {"unknown": True}, {"version": True}, {"version": 2}, {"mode": "auto"},
    {"bind": {"host": "0.0.0.0"}}, {"bind": {"host": "localhost"}}, {"bind": {"port": True}},
    {"bind": {"port": 80}}, {"bind": {"port": 65536}}, {"bind": {"extra": "x"}},
    {"state_dir": "relative/state"}, {"network_enabled": "false"}, {"network_enabled": True},
    {"outbound_enabled": 1}, {"poll_interval_seconds": 0}, {"poll_interval_seconds": float("nan")},
    {"allowed_hosts": ["*"]}, {"allowed_hosts": ["*.example.com"]}, {"allowed_hosts": []},
    {"allowed_hosts": ["a.example", "a.example"]}, {"allowed_origins": ["https://example.com/path"]},
])
def test_invalid_root_fields_fail_closed(config_data, tmp_path, patch):
    config_data.update(patch)
    with pytest.raises(RuntimeConfigError):
        parse(config_data, tmp_path)


def test_paths_keep_code_state_secrets_separate(config_data, tmp_path):
    for state, secrets in [
        (tmp_path / "code" / "state", tmp_path / "secrets"),
        (tmp_path / "state", tmp_path / "code" / "secrets"),
        (tmp_path / "state", tmp_path / "state" / "secrets"),
        (tmp_path / "secrets" / "state", tmp_path / "secrets"),
        (tmp_path / "same", tmp_path / "same"),
    ]:
        data = live_data(config_data, tmp_path)
        data.update(state_dir=str(state), secrets_dir=str(secrets))
        with pytest.raises(RuntimeConfigError):
            parse(data, tmp_path)


@pytest.mark.parametrize("which", ["token_ref", "expected_bot_id", "approved_groups"])
def test_live_bot_prerequisites_required(config_data, tmp_path, which):
    data = live_data(config_data, tmp_path)
    data["bot"].pop(which)
    with pytest.raises(RuntimeConfigError):
        parse(data, tmp_path)


def test_fake_rejects_real_secret_reference(config_data, tmp_path):
    config_data["bot"]["token_ref"] = {"env": "SYNTHETIC_BOT_TOKEN"}
    with pytest.raises(RuntimeConfigError):
        parse(config_data, tmp_path)


def test_fake_auth_cannot_enter_live_or_disabled(config_data, tmp_path):
    data = live_data(config_data, tmp_path)
    data["auth"] = config_data["auth"]
    with pytest.raises(RuntimeConfigError):
        parse(data, tmp_path)
    config_data["mode"] = "disabled"
    with pytest.raises(RuntimeConfigError):
        parse(config_data, tmp_path)


@pytest.mark.parametrize("bad_group", [
    {"chat_id": 1001, "type": "group", "title": "fake"},
    {"chat_id": -1001, "type": "private", "title": "fake"},
    {"chat_id": -1001, "type": "group", "title": "fake", "username": "guess"},
    {"chat_id": -1001, "type": "supergroup"},
])
def test_only_explicit_group_metadata(config_data, tmp_path, bad_group):
    config_data["bot"]["approved_groups"][0] = bad_group
    with pytest.raises(RuntimeConfigError):
        parse(config_data, tmp_path)


def test_scope_must_belong_to_approved_group_and_topics_to_supergroup(config_data, tmp_path):
    data = copy.deepcopy(config_data)
    data["policy"]["principals"]["kira"][0]["chat_id"] = -9999
    with pytest.raises(RuntimeConfigError):
        parse(data, tmp_path)
    config_data["bot"]["approved_groups"][0]["type"] = "group"
    with pytest.raises(RuntimeConfigError):
        parse(config_data, tmp_path)


def test_auth_cannot_map_unknown_principal(config_data, tmp_path):
    config_data["auth"]["credentials"]["fixture-unknown"] = "outsider"
    with pytest.raises(RuntimeConfigError):
        parse(config_data, tmp_path)


@pytest.mark.parametrize("update", [
    {"owner_ids": [9001, 9001]}, {"owner_ids": [True]}, {"owner_ids": []},
    {"review_scope": {"chat_id": -9000}}, {"review_scope": {"chat_id": -1001, "topic_id": 0}},
])
def test_owner_scope_is_explicit(config_data, tmp_path, update):
    config_data["approval"].update(update)
    with pytest.raises(RuntimeConfigError):
        parse(config_data, tmp_path)


def test_outbound_enabled_needs_owner_review(config_data, tmp_path):
    config_data.pop("approval")
    assert parse(config_data, tmp_path).review_scope is None
    config_data["outbound_enabled"] = True
    with pytest.raises(RuntimeConfigError):
        parse(config_data, tmp_path)


@pytest.mark.parametrize("url", [
    "http://callback.example/event", "https://127.0.0.1/event", "https://10.0.0.1/event",
    "https://localhost/event", "https://x.local/event", "https://user:pass@example.com/event",
    "https://example.com/event#fragment", "https://example.com/event\r\nx:1",
])
def test_callback_allowlist_is_exact_https_public_destination(config_data, tmp_path, url):
    config_data["allowed_callbacks"] = {"kira": [url]}
    with pytest.raises(RuntimeConfigError):
        parse(config_data, tmp_path)


def test_callback_owners_and_sensitive_repr(config_data, tmp_path):
    callback = "https://callback.example/event/fixture-opaque-id"
    config_data["allowed_callbacks"] = {"kira": [callback]}
    cfg = parse(config_data, tmp_path)
    assert cfg.allowed_callbacks["kira"] == (callback,)
    assert callback not in repr(cfg) and "fixture-kira" not in repr(cfg)
    config_data["allowed_callbacks"] = {"outsider": [callback]}
    with pytest.raises(RuntimeConfigError):
        parse(config_data, tmp_path)


@pytest.mark.parametrize("change", [
    {"audience": "https://other.example/mcp"}, {"issuer": "http://issuer.test.example"},
    {"subjects": [{"issuer": "https://other.example", "sub": "subject-kira", "principal": "kira"}]},
    {"subjects": [{"issuer": "https://issuer.test.example", "sub": "subject-kira", "principal": "outsider"}]},
    {"subjects": []}, {"required_scope": "gateway scope"}, {"client_secret": "MUST_NOT_BE_ACCEPTED"},
])
def test_oauth_config_pinned_to_server_resource_and_known_subjects(config_data, tmp_path, change):
    data = oauth_data(config_data, tmp_path)
    data["auth"].update(change)
    with pytest.raises(RuntimeConfigError):
        parse(data, tmp_path)


def test_jwks_public_config_must_not_overlap_code_state_or_secrets(config_data, tmp_path):
    for directory in ("code", "state", "secrets"):
        data = oauth_data(config_data, tmp_path)
        data["auth"]["jwks_file"] = str(tmp_path / directory / "jwks.json")
        with pytest.raises(RuntimeConfigError):
            parse(data, tmp_path)


def test_duplicate_json_members_rejected(tmp_path):
    path = tmp_path / "duplicate-config.json"
    path.write_text('{"version":1,"mode":"disabled","mode":"live"}', encoding="utf-8")
    with pytest.raises(RuntimeConfigError):
        RuntimeConfig.load(path, project_root=tmp_path / "code")
    path.write_text('{"version":1,"bind":{"port":8765,"port":9000}}', encoding="utf-8")
    with pytest.raises(RuntimeConfigError):
        RuntimeConfig.load(path, project_root=tmp_path / "code")


def test_load_reads_only_selected_json(config_data, tmp_path):
    path = tmp_path / "fake-config.json"
    path.write_text(json.dumps(config_data), encoding="utf-8")
    assert RuntimeConfig.load(path, project_root=tmp_path / "code").mode == "fake"


@pytest.mark.parametrize("ref", [{}, {"env": "GOOD", "file": "x"}, {"value": "raw-secret"}, {"env": "BAD NAME"}, {"file": "relative"}])
def test_secret_ref_is_definition_only_and_strict(tmp_path, ref):
    with pytest.raises(RuntimeConfigError):
        SecretRef.from_dict(ref, secrets_dir=tmp_path / "secrets")


def test_secret_ref_file_must_be_lexically_under_secrets(tmp_path):
    with pytest.raises(RuntimeConfigError):
        SecretRef.from_dict({"file": str(tmp_path / "outside.token")}, secrets_dir=tmp_path / "secrets")
    ref = SecretRef.from_dict({"file": str(tmp_path / "secrets" / "fixture.token")}, secrets_dir=tmp_path / "secrets")
    assert ref.kind == "file" and "fixture.token" not in repr(ref)


def test_secret_loader_requires_explicit_live_and_reads_only_synthetic_env():
    ref = SecretRef("env", "SYNTHETIC_GATEWAY_TOKEN")
    with pytest.raises(SecretUnavailable):
        load_secret(ref, environ={"SYNTHETIC_GATEWAY_TOKEN": "PUBLIC_FAKE_ONLY"})
    assert load_secret(ref, live_mode=True, environ={"SYNTHETIC_GATEWAY_TOKEN": "PUBLIC_FAKE_ONLY"}) == "PUBLIC_FAKE_ONLY"
    with pytest.raises(SecretUnavailable, match="^Secret is unavailable$"):
        load_secret(ref, live_mode=True, environ={})


def test_secret_file_loader_only_synthetic_file_and_physical_containment(tmp_path):
    code, private = tmp_path / "code", tmp_path / "secrets"
    code.mkdir()
    private.mkdir()
    path = private / "fixture.token"
    path.write_text("PUBLIC_SYNTHETIC_TEST_VALUE\n", encoding="utf-8")
    ref = SecretRef("file", str(path))
    assert load_secret(ref, secrets_dir=private, project_root=code, live_mode=True) == "PUBLIC_SYNTHETIC_TEST_VALUE"
    with pytest.raises(SecretUnavailable):
        load_secret(SecretRef("file", str(tmp_path / "other.token")), secrets_dir=private, project_root=code, live_mode=True)


def test_secret_loader_rejects_resolved_escape_without_read(tmp_path, monkeypatch):
    code, private = tmp_path / "code", tmp_path / "secrets"
    code.mkdir()
    private.mkdir()
    source = private / "link.token"
    outside = tmp_path / "outside.token"
    original_resolve = Path.resolve
    def resolve(path, strict=False):
        if path == source:
            return outside
        return original_resolve(path, strict=strict)
    def denied(*args, **kwargs):
        raise AssertionError("escaping secret must not be opened")
    monkeypatch.setattr(Path, "resolve", resolve)
    monkeypatch.setattr(Path, "open", denied)
    with pytest.raises(SecretUnavailable):
        load_secret(SecretRef("file", str(source)), secrets_dir=private, project_root=code, live_mode=True)


@pytest.mark.parametrize("field", ["state_dir", "secrets_dir"])
def test_runtime_directories_cannot_contain_the_checkout(config_data, tmp_path, field):
    data = live_data(config_data, tmp_path)
    data[field] = str(tmp_path)
    with pytest.raises(RuntimeConfigError):
        parse(data, tmp_path)


@pytest.mark.parametrize("given,expected", [
    ("https://Receiver.example", "https://receiver.example/"),
    ("https://Receiver.example.:443", "https://receiver.example/"),
    ("https://Receiver.example:443/callback?part=1", "https://receiver.example/callback?part=1"),
])
def test_callback_config_uses_same_canonical_identity_as_event_hub(config_data, tmp_path, given, expected):
    from telegram_gateway.events import _callback_url
    config_data["allowed_callbacks"] = {"kira": [given]}
    cfg = parse(config_data, tmp_path)
    assert cfg.allowed_callbacks["kira"] == (expected,)
    assert _callback_url(given)[0] in cfg.allowed_callbacks["kira"]


def test_callback_config_rejects_non443_and_canonical_duplicates(config_data, tmp_path):
    for values in (["https://receiver.example:8443/event"], ["https://Receiver.example", "https://receiver.example:443/"]):
        config_data["allowed_callbacks"] = {"kira": values}
        with pytest.raises(RuntimeConfigError):
            parse(config_data, tmp_path)
