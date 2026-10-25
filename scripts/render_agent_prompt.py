"""Render UTF-8 prompt templates locally; this grants no gateway permissions."""
from __future__ import annotations

import argparse
import json
from pathlib import Path
import re
from string import Template
import sys

MAX_BYTES = 2 * 1024 * 1024
_NAME = re.compile(r"[A-Za-z_][A-Za-z0-9_]*\Z")


class RenderError(ValueError):
    """Messages contain no input values or filesystem contents."""


def _read(path: Path) -> str:
    with path.open("rb") as stream:
        data = stream.read(MAX_BYTES + 1)
    if len(data) > MAX_BYTES:
        raise RenderError("Input is too large")
    return data.decode("utf-8-sig")


def _pairs(items):
    result = {}
    for key, value in items:
        if key in result:
            raise RenderError("Duplicate parameter key")
        result[key] = value
    return result


def read_parameters(path: Path) -> dict[str, str]:
    try:
        return json.loads(_read(path), object_pairs_hook=_pairs)
    except (ValueError, UnicodeError):
        raise RenderError("Invalid parameter JSON") from None


def render(template: str, parameters: dict[str, str]) -> str:
    if type(template) is not str or type(parameters) is not dict:
        raise RenderError("Template and parameters have invalid types")
    if any(type(key) is not str or not _NAME.fullmatch(key)
           or type(value) is not str or "\x00" in value
           for key, value in parameters.items()):
        raise RenderError("Invalid parameter name or value")
    source = Template(template)
    if not source.is_valid():
        raise RenderError("Invalid placeholder syntax")
    if set(source.get_identifiers()) != set(parameters):
        raise RenderError("Missing or unexpected parameters")
    output = source.substitute(parameters)
    if "\x00" in output or len(output.encode("utf-8")) > MAX_BYTES:
        raise RenderError("Rendered output is invalid or too large")
    return output


def write_output(path: Path, rendered: str) -> None:
    destination = path.resolve()
    if "profiles.local" not in {part.casefold() for part in destination.parent.parts}:
        raise RenderError("Output must be inside profiles.local")
    data = rendered.encode("utf-8")
    if len(data) > MAX_BYTES:
        raise RenderError("Rendered output is too large")
    destination.parent.mkdir(parents=True, exist_ok=True)
    # Opening happens before the cleanup block: an existing file is never removed.
    stream = destination.open("xb")
    try:
        with stream:
            stream.write(data)
    except OSError:
        destination.unlink(missing_ok=True)
        raise


def render_files(template: Path, parameters: Path, output: Path) -> None:
    # Complete validation before creating any output file or directory.
    rendered = render(_read(template), read_parameters(parameters))
    write_output(output, rendered)


class _Parser(argparse.ArgumentParser):
    def error(self, message):
        raise RenderError("Invalid command arguments")


def main(argv=None) -> int:
    parser = _Parser(description=__doc__)
    parser.add_argument("--template", required=True, type=Path)
    parser.add_argument("--parameters", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    try:
        args = parser.parse_args(argv)
        render_files(args.template, args.parameters, args.output)
    except (OSError, ValueError, TypeError):
        print("Prompt rendering failed; check inputs, output location and existing files.", file=sys.stderr)
        return 1
    print("Prompt saved locally. No credentials, permissions or Routine settings changed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
