"""Generate golden fixtures under ``fixtures/`` from the Python reference implementation.

The .NET port (``dotnet/tests``) asserts the same outputs, and
``tests/test_golden_fixtures.py`` fails when Python behaviour drifts from the files.

Usage (repo root)::

    py -3 scripts/gen_fixtures.py
"""

from __future__ import annotations

import base64
import json
import sys
import tempfile
import warnings
from pathlib import Path
from typing import Any

ROOT = Path(__file__).resolve().parents[1]
FIXTURES = ROOT / "fixtures"
sys.path.insert(0, str(ROOT / "src"))

from fabric_tools.definition_parts import (  # noqa: E402
    DefinitionPartsError,
    decode_part,
    encode_part,
)
from fabric_tools.guid_map import (  # noqa: E402
    apply_guid_map_to_definition,
    replace_guids_in_text,
)
from fabric_tools.manifest import (  # noqa: E402
    KIND_NOTEBOOK,
    KIND_PACK,
    KIND_PIPELINE,
    KIND_REPORT,
    DeploymentManifest,
    ManifestEntry,
    ManifestError,
    format_inspect_line,
    load_manifest,
    save_manifest,
)
from fabric_tools.notebook.definition import (  # noqa: E402
    merge_remote_dependencies,
    normalize_ipynb,
    strip_preserved_dependencies,
)
from fabric_tools.parsing import (  # noqa: E402
    CommandMode,
    ParseError,
    Target,
    WorkItem,
    build_work_items_from_cli,
    default_download_paths,
    ensure_kind_path_suffix,
    rejoin_spaced_csv_argv,
    sanitize_download_filename,
)
from fabric_tools.remote_expand import ExpandError, expand_targets  # noqa: E402

WS = "11111111-1111-1111-1111-111111111111"
WS2 = "44444444-4444-4444-4444-444444444444"
A = "22222222-2222-2222-2222-222222222222"
B = "33333333-3333-3333-3333-333333333333"
SRC = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"
DST = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"
OTHER = "cccccccc-cccc-cccc-cccc-cccccccccccc"

# (name, mode, origin values, target values, dry_run, deploy_create_only)
PARSING_INPUTS: list[
    tuple[str, str, list[str] | None, list[str] | None, bool, bool]
] = [
    ("download single", "download", [f"{WS}:{A}"], None, False, False),
    (
        "download csv broadcast path",
        "download",
        [f"{WS}:{A},{B}"],
        ["one.ipynb"],
        False,
        False,
    ),
    (
        "download pair paths",
        "download",
        [f"{WS}:{A},{B}"],
        ["a.ipynb,b.ipynb"],
        False,
        False,
    ),
    (
        "download path count mismatch",
        "download",
        [f"{WS}:{A},{B}"],
        ["a.ipynb", "b.ipynb", "c.ipynb"],
        False,
        False,
    ),
    (
        "download two workspaces",
        "download",
        [f"{WS}:{A}", f"{WS2}:{B}"],
        None,
        False,
        False,
    ),
    ("download remote target", "download", [f"{WS}:{A}"], [f"{WS}:{B}"], False, False),
    ("download local origin", "download", ["a.ipynb"], None, False, False),
    ("download missing origin", "download", None, ["a.ipynb"], False, False),
    ("download workspace only origin", "download", [WS], None, False, False),
    ("download missing artifact colon", "download", [f"{WS}:"], None, False, False),
    ("download wildcard unexpanded", "download", [f"{WS}:*"], None, False, False),
    ("download dry run origin", "download", [f"{WS}:{A}"], None, True, False),
    (
        "download braces and upper",
        "download",
        ["{" + WS.upper() + "}:" + A.replace("-", "")],
        None,
        False,
        False,
    ),
    ("deploy create", "deploy", ["./nb.ipynb"], [WS], False, False),
    (
        "deploy create multi workspace csv",
        "deploy",
        ["nb.ipynb"],
        [f"{WS}, {WS2}"],
        False,
        False,
    ),
    (
        "deploy overwrite shorthand",
        "deploy",
        ["nb.ipynb"],
        [f"{WS}:{A},{B}"],
        False,
        False,
    ),
    (
        "deploy overwrite two workspaces one flag",
        "deploy",
        ["nb.ipynb"],
        [f"{WS}:{A},{WS2}:{B}"],
        False,
        False,
    ),
    (
        "deploy mix create and overwrite",
        "deploy",
        ["a.ipynb", "b.ipynb"],
        [WS, f"{WS}:{A}"],
        False,
        False,
    ),
    ("deploy download shaped", "deploy", [f"{WS}:{A}"], ["one.ipynb"], False, False),
    (
        "deploy remote origin workspace only",
        "deploy",
        [WS],
        [f"{WS2}:{B}"],
        False,
        False,
    ),
    (
        "deploy origin broadcast",
        "deploy",
        [f"{WS}:{A}"],
        [f"{WS}:{A}", f"{WS2}:{B}"],
        False,
        False,
    ),
    (
        "deploy origin count mismatch",
        "deploy",
        [f"{WS}:{A},{B}"],
        [f"{WS2}:{A},{B},{SRC}"],
        False,
        False,
    ),
    (
        "deploy path count mismatch",
        "deploy",
        ["a.ipynb,b.ipynb"],
        [f"{WS}:{A},{B},{SRC}"],
        False,
        False,
    ),
    (
        "deploy mixed origin flag",
        "deploy",
        ["a.ipynb", f"{WS}:{A}"],
        [f"{WS}:{A}"],
        False,
        False,
    ),
    (
        "deploy mixed origin csv",
        "deploy",
        [f"a.ipynb,{WS}:{A}"],
        [f"{WS}:{A}"],
        False,
        False,
    ),
    ("deploy local both sides", "deploy", ["a.ipynb"], ["b.ipynb"], False, False),
    ("deploy no remote", "deploy", ["a.ipynb"], None, False, False),
    (
        "deploy invalid remote selector",
        "deploy",
        ["a.ipynb"],
        [f"{WS}:not-a-guid"],
        False,
        False,
    ),
    (
        "deploy malformed guid is path",
        "deploy",
        ["a.ipynb"],
        ["11111111-1111-1111-1111-11111111111g"],
        False,
        False,
    ),
    ("deploy empty value", "deploy", ["a.ipynb"], [" , "], False, False),
    ("deploy create only ok", "deploy", ["model.json"], [WS], False, True),
    (
        "deploy create only artifact",
        "deploy",
        ["model.json"],
        [f"{WS}:{A}"],
        False,
        True,
    ),
    ("deploy create only wildcard", "deploy", ["model.json"], [f"{WS}:*"], False, True),
    ("deploy dry run target path only", "deploy", None, ["a.ipynb"], True, False),
    ("deploy dry run origin path only", "deploy", ["a.ipynb"], None, True, False),
    ("deploy dry run nothing", "deploy", None, None, True, False),
    ("deploy dry run targets only", "deploy", None, [WS], True, False),
    ("deploy dry run remote origin only", "deploy", [f"{WS}:{A}"], None, True, False),
    ("deploy windows path", "deploy", ["C:\\work\\nb.ipynb"], [WS], False, False),
    ("compare one to one", "compare", ["one.ipynb"], [f"{WS}:{A}"], False, False),
    (
        "compare broadcast rejected",
        "compare",
        ["one.ipynb"],
        [f"{WS}:{A},{WS}:{B}"],
        False,
        False,
    ),
    (
        "compare remote origins mismatch",
        "compare",
        [f"{WS}:{A}"],
        [f"{WS}:{A}", f"{WS2}:{B}"],
        False,
        False,
    ),
    ("compare remote pair", "compare", [f"{WS}:{A}"], [f"{WS2}:{B}"], False, False),
    ("compare local both", "compare", ["a.ipynb"], ["b.ipynb"], False, False),
    ("compare workspace only target", "compare", ["a.ipynb"], [WS], False, False),
    (
        "compare dry run targets two workspaces",
        "compare",
        None,
        [f"{WS}:{A}", f"{WS2}:{B}"],
        True,
        False,
    ),
    ("delete targets", "delete", None, [f"{WS}:{A}", f"{WS2}:{B}"], False, False),
    ("delete origin rejected", "delete", ["a.ipynb"], [f"{WS}:{A}"], False, False),
    ("delete workspace only", "delete", None, [WS], False, False),
    ("delete wildcard unexpanded", "delete", None, [f"{WS}:*"], False, False),
    ("delete dry run nothing", "delete", None, None, True, False),
    ("delete no targets", "delete", None, None, False, False),
]

ARGV_INPUTS: list[list[str]] = [
    [
        "notebook",
        "compare",
        "-t",
        f"{WS}:{A},",
        f"{WS}:{B},",
        f"{WS}:{A}",
        "-o",
        "nb.ipynb",
    ],
    ["notebook", "download", "-o", f"{WS}:{A}", "-t", "a.ipynb"],
    ["notebook", "deploy", "-c", "1,", "3,", "5", "-t", WS],
    ["notebook", "deploy", "--target=a,", "b", "-r", "m.json,", "-s"],
    ["pipeline", "deploy", "--remap", "a.json,", "b.json", "x"],
]

SANITIZE_INPUTS = [
    "Sales ETL",
    "  a<b>c:d  ",
    'q"u/o\\t|e?*',
    "trailing. . ",
    "...",
    "",
    "tab\there",
    "Café ✓",
]

DOWNLOAD_NAME_BATCHES: list[tuple[list[str], str]] = [
    (["Notebook1", "Notebook1", "notebook1", "Other"], ".ipynb"),
    (["Flow", "flow (2)", "Flow"], "json"),
]

# (path, canonical suffix, accepted suffixes or None)
SUFFIX_INPUTS: list[tuple[str, str, list[str] | None]] = [
    ("ETL", ".ipynb", None),
    ("ETL.ipynb", ".ipynb", None),
    ("ETL.Notebook", ".ipynb", [".ipynb", ".Notebook"]),
    ("dir/myApp", "OrgApp", None),
    ("myApp.orgapp", ".OrgApp", None),
    ("./a/b.c", ".Report", None),
]


def _item_json(item: WorkItem) -> dict[str, Any]:
    return {
        "target": item.target.label() if item.target is not None else None,
        "file": item.file.as_posix() if item.file is not None else None,
        "origin": item.origin.label() if item.origin is not None else None,
    }


def parsing_cases() -> dict[str, Any]:
    cases: list[dict[str, Any]] = []
    for name, mode, origin, target, dry_run, create_only in PARSING_INPUTS:
        case: dict[str, Any] = {
            "name": name,
            "mode": mode,
            "origin": origin,
            "target": target,
            "dryRun": dry_run,
            "deployCreateOnly": create_only,
        }
        try:
            items = build_work_items_from_cli(
                CommandMode(mode),
                origin_values=origin,
                target_values=target,
                dry_run=dry_run,
                deploy_create_only=create_only,
            )
            case["items"] = [_item_json(item) for item in items]
        except ParseError as exc:
            case["error"] = str(exc)
        cases.append(case)

    argv = [{"argv": a, "expected": rejoin_spaced_csv_argv(a)} for a in ARGV_INPUTS]
    sanitize = [
        {"name": n, "expected": sanitize_download_filename(n)} for n in SANITIZE_INPUTS
    ]
    downloads = [
        {
            "names": names,
            "extension": ext,
            "expected": [
                p.as_posix() for p in default_download_paths(names, extension=ext)
            ],
        }
        for names, ext in DOWNLOAD_NAME_BATCHES
    ]
    suffixes = [
        {
            "path": path,
            "canonical": canonical,
            "accepted": accepted,
            "expected": ensure_kind_path_suffix(
                path,
                canonical_suffix=canonical,
                accepted_suffixes=tuple(accepted) if accepted else None,
            ).as_posix(),
        }
        for path, canonical, accepted in SUFFIX_INPUTS
    ]
    return {
        "workItems": cases,
        "rejoinArgv": argv,
        "sanitize": sanitize,
        "defaultDownloadPaths": downloads,
        "ensureKindPathSuffix": suffixes,
        "expand": expand_cases(),
    }


def expand_cases() -> list[dict[str, Any]]:
    rows = [
        {"id": A, "displayName": "Sales ETL"},
        {"id": "", "objectId": B, "name": "Gen1 'quoted' Flow"},
        {"id": SRC, "displayName": ""},
    ]
    out: list[dict[str, Any]] = []
    for name_filter in [None, "etl", "FLOW", "'quoted'", "missing", "it's"]:
        case: dict[str, Any] = {"rows": rows, "filter": name_filter, "kind": "Notebook"}
        try:
            expanded = expand_targets(
                [Target(WS, wildcard=True), Target(WS2, A)],
                list_items=lambda _ws: rows,
                name_filter=name_filter,
                kind_label="Notebook",
            )
            case["expected"] = [t.label() for t in expanded]
        except ExpandError as exc:
            case["error"] = str(exc)
        out.append(case)
    return out


def _part(path: str, raw: bytes) -> dict[str, str]:
    return {
        "path": path,
        "payload": base64.b64encode(raw).decode("ascii"),
        "payloadType": "InlineBase64",
    }


def guid_map_cases() -> dict[str, Any]:
    mapping = {SRC: DST}
    content = {"notebookId": SRC.upper(), "workspaceId": OTHER, "list": [SRC, SRC]}
    definition = {
        "format": "ipynb",
        "parts": [
            _part("pipeline-content.json", json.dumps(content).encode("utf-8")),
            _part(".platform", json.dumps({"logicalId": SRC}).encode("utf-8")),
            _part("lib/x.whl", SRC.encode("ascii")),
            _part("bin.dat", b"\xff\xfe" + SRC.encode("ascii")),
            _part("bom.txt", "\ufeffid=".encode() + SRC.encode("ascii")),
            {"path": "bad", "payload": 5},
            "not-a-part",
        ],
    }
    remapped, count = apply_guid_map_to_definition(definition, mapping)
    texts = [
        f'a="{SRC}" b="{SRC.upper()}" c="{OTHER}"',
        f"{SRC}{SRC}",
        "no guids here",
        f"{SRC[:-1]}",
    ]
    return {
        "mapping": mapping,
        "definition": definition,
        "remapped": remapped,
        "count": count,
        "texts": [
            {
                "text": t,
                "expected": replace_guids_in_text(t, mapping)[0],
                "count": replace_guids_in_text(t, mapping)[1],
            }
            for t in texts
        ],
        "partErrors": part_error_cases(),
    }


def part_error_cases() -> list[dict[str, Any]]:
    out: list[dict[str, Any]] = []
    encodes = ["", "/abs", "a\\b", "C:/x", "a/../b", "ok/path.txt", "it's/..", "x\ty"]
    for path in encodes:
        try:
            encode_part(path, b"x")
            out.append({"encode": path, "error": None})
        except DefinitionPartsError as exc:
            out.append({"encode": path, "error": str(exc)})
    decodes: list[Any] = [
        [1],
        {"payload": "eA=="},
        {"path": "a", "payload": 1},
        {"path": "a", "payload": "eA==", "payloadType": "Other"},
        {"path": "a", "payload": "eA==", "payloadType": None},
        {"path": "..\\x", "payload": "eA=="},
        {"path": "a", "payload": "e"},
        {"path": "a\\b.txt", "payload": "e A=="},
    ]
    for part in decodes:
        try:
            path, payload = decode_part(part)
            out.append(
                {"decode": part, "path": path, "payload": payload.decode("latin-1")}
            )
        except DefinitionPartsError as exc:
            out.append({"decode": part, "error": str(exc)})
    return out


def manifest_fixture() -> tuple[str, str]:
    """Return (pack.ftdep text, inspect line) saved by Python from a temp layout."""
    with tempfile.TemporaryDirectory() as tmp:
        base = Path(tmp)
        packs = base / "packs"
        manifest = DeploymentManifest(
            kind=KIND_PACK,
            remap=base / "maps" / "prod.json",
            entries=(
                ManifestEntry(
                    kind=KIND_NOTEBOOK,
                    workspace_id=WS,
                    item_id=A,
                    file=base / "src" / "etl.ipynb",
                    display_name='Café "ETL" \\ ✓ 😀',
                    remap=packs / "entry.json",
                ),
                ManifestEntry(
                    kind=KIND_PIPELINE,
                    workspace_id=WS,
                    item_id=None,
                    file=packs / "Load.DataPipeline",
                ),
                ManifestEntry(
                    kind=KIND_NOTEBOOK,
                    workspace_id=WS2,
                    item_id=B,
                    origin_workspace_id=WS,
                    origin_item_id=A,
                ),
                ManifestEntry(
                    kind=KIND_REPORT,
                    workspace_id=WS,
                    item_id=B,
                    file=packs / "Sales.Report",
                    semantic_model_id=A,
                ),
            ),
        )
        path, _ = save_manifest(packs / "pack", manifest)
        text = path.read_text(encoding="utf-8")
        return text, format_inspect_line(load_manifest(path), path=path)


# Each case: raw JSON text written to ``bad.ftdep``; ``{path}`` stands for that file path.
MANIFEST_ERROR_INPUTS: list[tuple[str, str]] = [
    ("not object", "[]"),
    ("missing schema", '{"kind": "pack", "entries": []}'),
    ("float schema", '{"schemaVersion": 3.0, "kind": "pack"}'),
    ("string schema", '{"schemaVersion": "3", "kind": "pack"}'),
    ("bool schema", '{"schemaVersion": true, "kind": "pack"}'),
    ("v1", '{"schemaVersion": 1, "kind": "notebook", "entries": []}'),
    ("missing kind", '{"schemaVersion": 3, "entries": []}'),
    ("wrong kind", '{"schemaVersion": 3, "kind": "notebook", "entries": []}'),
    ("empty entries", '{"schemaVersion": 3, "kind": "pack", "entries": []}'),
    ("bad remap", '{"schemaVersion": 3, "kind": "pack", "remap": 1, "entries": [{}]}'),
    ("entry not object", '{"schemaVersion": 3, "kind": "pack", "entries": [1]}'),
    ("entry no kind", '{"schemaVersion": 3, "kind": "pack", "entries": [{}]}'),
    (
        "entry bad kind",
        '{"schemaVersion": 3, "kind": "pack", "entries": [{"kind": "lakehouse"}]}',
    ),
    (
        "entry no ws",
        '{"schemaVersion": 3, "kind": "pack", "entries": [{"kind": "notebook"}]}',
    ),
    (
        "entry wildcard item",
        '{"schemaVersion": 3, "kind": "pack", "entries": [{"kind": "notebook", "workspaceId": "w", "itemId": "*", "file": "a"}]}',
    ),
    (
        "entry item number",
        '{"schemaVersion": 3, "kind": "pack", "entries": [{"kind": "notebook", "workspaceId": "w", "itemId": 5, "file": "a"}]}',
    ),
    (
        "entry file and origin",
        '{"schemaVersion": 3, "kind": "pack", "entries": [{"kind": "notebook", "workspaceId": "w", "file": "a", "originWorkspaceId": "o"}]}',
    ),
    (
        "entry no source",
        '{"schemaVersion": 3, "kind": "pack", "entries": [{"kind": "notebook", "workspaceId": "w", "file": "  "}]}',
    ),
    (
        "entry wildcard origin",
        '{"schemaVersion": 3, "kind": "pack", "entries": [{"kind": "notebook", "workspaceId": "w", "originWorkspaceId": "o", "originItemId": "*"}]}',
    ),
    (
        "entry display number",
        '{"schemaVersion": 3, "kind": "pack", "entries": [{"kind": "notebook", "workspaceId": "w", "file": "a", "displayName": 1}]}',
    ),
    (
        "entry sm number",
        '{"schemaVersion": 3, "kind": "pack", "entries": [{"kind": "report", "workspaceId": "w", "file": "a", "semanticModelId": 1}]}',
    ),
    (
        "entry remap number",
        '{"schemaVersion": 3, "kind": "pack", "entries": [{"kind": "notebook", "workspaceId": "w", "file": "a", "remap": []}]}',
    ),
]


def manifest_error_cases() -> list[dict[str, str]]:
    out: list[dict[str, str]] = []
    with tempfile.TemporaryDirectory() as tmp:
        path = Path(tmp) / "bad.ftdep"
        for name, text in MANIFEST_ERROR_INPUTS:
            path.write_text(text, encoding="utf-8")
            try:
                load_manifest(path)
                message = ""
            except ManifestError as exc:
                message = str(exc).replace(str(path), "{path}")
            out.append({"name": name, "json": text, "error": message})
    return out


NOTEBOOK_INPUTS: list[str] = [
    '{"nbformat": 4, "nbformat_minor": 5, "metadata": {"f": 1.50, "e": 1E5, "s": 1e-7,'
    ' "big": 12345678901234567890, "neg": -0, "u": "Café ✓ 😀", "esc": "a\\"b\\n\\u0001"},'
    ' "cells": [{"id": "a1", "cell_type": "code", "source": ["x = 1\\n"],'
    ' "metadata": {}, "outputs": [], "execution_count": null},'
    ' {"id": "a1", "cell_type": "markdown", "source": "dup", "metadata": {}}]}',
    '{"nbformat": 4, "nbformat_minor": 4, "metadata": {}, "cells": [{"cell_type": "code"}]}',
    '{"nbformat": 4, "nbformat_minor": 5, "metadata": {"dependencies": {"lakehouse":'
    ' {"default_lakehouse": "l"}, "environment": {"environmentId": "e"}, "other": 1}},'
    ' "cells": []}',
]

DEPENDENCY_REMOTE = {
    "metadata": {
        "dependencies": {
            "lakehouse": {"default_lakehouse": "remote-lh"},
            "environment": None,
        }
    }
}


def notebook_cases() -> list[dict[str, Any]]:
    out: list[dict[str, Any]] = []
    for text in NOTEBOOK_INPUTS:
        nb = json.loads(text)
        with warnings.catch_warnings():
            warnings.simplefilter("ignore")  # nbformat DuplicateCellId notice
            normalized = normalize_ipynb(nb)
        # Duplicate ids are repaired with random ids: blank them for a stable fixture.
        ids = [c.get("id") for c in normalized["cells"]]
        stable = json.loads(json.dumps(normalized))
        for cell, original in zip(stable["cells"], nb["cells"], strict=True):
            if cell.get("id") != original.get("id"):
                cell["id"] = "<generated>"
        merged, preserved = merge_remote_dependencies(nb, DEPENDENCY_REMOTE)
        out.append(
            {
                "input": text,
                "packed": json.dumps(stable, ensure_ascii=False),
                "generatedIds": sum(
                    1 for i, c in zip(ids, nb["cells"], strict=True) if i != c.get("id")
                ),
                "stripped": strip_preserved_dependencies(nb),
                "merged": merged,
                "preserved": preserved,
            }
        )
    return out


ENDPOINT_INPUTS = [
    {},
    {"FABRIC_TOOLS_ENDPOINT": "   "},
    {"FABRIC_TOOLS_ENDPOINT": "http://127.0.0.1:5080"},
    {"FABRIC_TOOLS_ENDPOINT": " https://localhost:8443// "},
    {"FABRIC_TOOLS_ENDPOINT": "http://[::1]:5080/"},
    {"FABRIC_TOOLS_ENDPOINT": "http://LOCALHOST"},
    {"FABRIC_TOOLS_ENDPOINT": "https://api.fabric.microsoft.com"},
    {"FABRIC_TOOLS_ENDPOINT": "http://10.0.0.5:5080"},
    {"FABRIC_TOOLS_ENDPOINT": "http://127.0.0.1.evil.com"},
    {"FABRIC_TOOLS_ENDPOINT": "ftp://127.0.0.1"},
    {"FABRIC_TOOLS_ENDPOINT": "127.0.0.1:5080"},
    {"FABRIC_TOOLS_ENDPOINT": "http://"},
    {"FABRIC_TOOLS_ENDPOINT": "http://127.0.0.1:notaport"},
    {"FABRIC_TOOLS_ENDPOINT": "http://127.0.0.1:5080/?x=1"},
    {"FABRIC_TOOLS_ENDPOINT": "http://127.0.0.1:5080/#frag"},
    {"FABRIC_TOOLS_TOKEN": "abc"},
    {"FABRIC_TOOLS_ENDPOINT": "http://127.0.0.1:5080", "FABRIC_TOOLS_TOKEN": "abc"},
]
ENDPOINT_WORKSPACE = "10000000-0000-4000-8000-000000000001"


def endpoint_cases() -> list[dict[str, Any]]:
    from fabric_tools.endpoint import (
        EndpointError,
        confirm_note,
        endpoint_override,
        fabric_base_url,
        fake_token,
        powerbi_base_url,
        xmla_data_source,
    )

    out: list[dict[str, Any]] = []
    for env in ENDPOINT_INPUTS:
        get_env = env.get
        case: dict[str, Any] = {"env": env}
        try:
            case["endpoint"] = endpoint_override(get_env)
        except EndpointError as exc:
            case["error"] = str(exc)
            out.append(case)
            continue
        case["fabric"] = fabric_base_url("<default>", get_env)
        case["powerBi"] = powerbi_base_url("<default>", get_env)
        case["xmla"] = xmla_data_source(ENDPOINT_WORKSPACE, get_env)
        case["confirmNote"] = confirm_note(get_env)
        case["token"] = fake_token(get_env) if case["endpoint"] else None
        out.append(case)
    return out


def build_all() -> dict[str, str]:
    """Return fixture file path (relative to ``fixtures/``) → text (LF newlines)."""
    pack_text, inspect_line = manifest_fixture()
    manifest_meta = {"inspectLine": inspect_line, "errors": manifest_error_cases()}
    return {
        "parsing/cases.json": _dump(parsing_cases()),
        "guid_map/cases.json": _dump(guid_map_cases()),
        "manifest/packs/pack.ftdep": pack_text,
        "manifest/cases.json": _dump(manifest_meta),
        "notebook/cases.json": _dump(
            {"remote": DEPENDENCY_REMOTE, "cases": notebook_cases()}
        ),
        "endpoint/cases.json": _dump(
            {"workspaceId": ENDPOINT_WORKSPACE, "cases": endpoint_cases()}
        ),
    }


def _dump(data: Any) -> str:
    return json.dumps(data, indent=2, ensure_ascii=False) + "\n"


def main() -> None:
    for relative, text in build_all().items():
        target = FIXTURES / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(text, encoding="utf-8", newline="\n")
        print(f"wrote {target.relative_to(ROOT).as_posix()}")


if __name__ == "__main__":
    main()
