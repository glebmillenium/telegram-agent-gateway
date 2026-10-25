import importlib.util
import json
from pathlib import Path

import pytest


def _load():
    # Works both in this scratch bundle and after installation into scripts/.
    local = Path(__file__).with_name("render_agent_prompt.py")
    source = local if local.is_file() else Path(__file__).parents[1] / "scripts" / "render_agent_prompt.py"
    spec = importlib.util.spec_from_file_location("prompt_renderer", source)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


renderer = _load()


def test_unicode_multiline_and_literal_dollar_are_preserved():
    text = "${agent}: ${role}\nBudget $$5; ${note}"
    params = {"agent": "Reader", "role": "Чтение\nи обсуждение", "note": "$not_recursive"}
    assert renderer.render(text, params) == "Reader: Чтение\nи обсуждение\nBudget $5; $not_recursive"


@pytest.mark.parametrize("template,params", [
    ("${agent}", {}),
    ("${agent}", {"agent": "Reader", "unexpected": "not echoed"}),
    ("${unfinished", {}),
    ("${agent}", {"agent": 42}),
    ("${agent}", {"agent": None}),
    ("${agent}", {"agent": {"nested": "value"}}),
    ("${agent}", {"agent": "bad\x00value"}),
    ("${agent}", {1: "Reader"}),
    ("plain", []),
])
def test_invalid_parameters_or_placeholders_fail(template, params):
    with pytest.raises(renderer.RenderError):
        renderer.render(template, params)


def test_duplicate_json_keys_are_rejected_without_values(tmp_path):
    source = tmp_path / "parameters.local.json"
    source.write_text('{"agent":"PRIVATE_FIRST","agent":"PRIVATE_SECOND"}', encoding="utf-8")
    with pytest.raises(renderer.RenderError) as caught:
        renderer.read_parameters(source)
    assert "PRIVATE" not in str(caught.value)


def test_render_files_writes_utf8_without_bom(tmp_path):
    template = tmp_path / "template.txt"
    parameters = tmp_path / "parameters.local.json"
    output = tmp_path / "profiles.local" / "nested" / "Reader.txt"
    template.write_bytes("${agent}: ${role}\n".encode("utf-8"))
    parameters.write_text(json.dumps({"agent": "Reader", "role": "Разбор книг"}), encoding="utf-8-sig")
    renderer.render_files(template, parameters, output)
    assert output.read_bytes() == "Reader: Разбор книг\n".encode("utf-8")


def test_source_line_endings_are_preserved():
    assert renderer.render("${agent}\r\nSecond line\r\n", {"agent": "Reader"}) == "Reader\r\nSecond line\r\n"


def test_existing_output_is_preserved(tmp_path):
    output = tmp_path / "profiles.local" / "Reader.txt"
    output.parent.mkdir()
    output.write_text("keep existing", encoding="utf-8")
    with pytest.raises(FileExistsError):
        renderer.write_output(output, "replacement")
    assert output.read_text(encoding="utf-8") == "keep existing"


@pytest.mark.parametrize("relative", ["public.txt", "public/profiles.local", "profiles.local/../public.txt"])
def test_output_outside_private_directory_is_rejected(tmp_path, relative):
    with pytest.raises(renderer.RenderError):
        renderer.write_output(tmp_path / relative, "text")
    assert not (tmp_path / relative).is_file()


def test_invalid_render_creates_no_partial_output_or_directory(tmp_path):
    template = tmp_path / "template.txt"
    parameters = tmp_path / "parameters.local.json"
    output = tmp_path / "profiles.local" / "Reader.txt"
    template.write_text("${missing}", encoding="utf-8")
    parameters.write_text("{}", encoding="utf-8")
    with pytest.raises(renderer.RenderError):
        renderer.render_files(template, parameters, output)
    assert not output.parent.exists()


def test_cli_errors_do_not_disclose_invalid_json(tmp_path, capsys):
    template = tmp_path / "template.txt"
    parameters = tmp_path / "parameters.local.json"
    template.write_text("${agent}", encoding="utf-8")
    parameters.write_text('{"agent": PRIVATE_VALUE}', encoding="utf-8")
    assert renderer.main(["--template", str(template), "--parameters", str(parameters),
                          "--output", str(tmp_path / "profiles.local" / "Reader.txt")]) == 1
    captured = capsys.readouterr()
    assert "PRIVATE_VALUE" not in captured.out + captured.err
    assert captured.out == ""


def test_cli_does_not_echo_unrecognized_arguments(capsys):
    assert renderer.main(["PRIVATE_ARGUMENT"]) == 1
    captured = capsys.readouterr()
    assert "PRIVATE_ARGUMENT" not in captured.out + captured.err


def test_cli_success_reports_no_parameter_values(tmp_path, capsys):
    template = tmp_path / "template.txt"
    parameters = tmp_path / "parameters.local.json"
    output = tmp_path / "profiles.local" / "Reader.txt"
    template.write_text("${agent}", encoding="utf-8")
    parameters.write_text('{"agent":"PRIVATE_VALUE"}', encoding="utf-8")
    assert renderer.main(["--template", str(template), "--parameters", str(parameters), "--output", str(output)]) == 0
    captured = capsys.readouterr()
    assert "PRIVATE_VALUE" not in captured.out + captured.err
    assert output.read_text(encoding="utf-8") == "PRIVATE_VALUE"


def test_oversized_input_fails_before_output(tmp_path):
    template = tmp_path / "template.txt"
    parameters = tmp_path / "parameters.local.json"
    output = tmp_path / "profiles.local" / "Reader.txt"
    template.write_bytes(b"x" * (renderer.MAX_BYTES + 1))
    parameters.write_text("{}", encoding="utf-8")
    with pytest.raises(renderer.RenderError):
        renderer.render_files(template, parameters, output)
    assert not output.exists()
