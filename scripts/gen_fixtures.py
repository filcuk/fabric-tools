"""Generate golden fixtures under ``fixtures/`` from the Python reference implementation.

The .NET port (``dotnet/tests``) asserts the same outputs, and
``tests/test_golden_fixtures.py`` fails when Python behaviour drifts from the files.

Usage (repo root)::

    py -3 scripts/gen_fixtures.py
"""

from __future__ import annotations

import base64
import json
import re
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


def _opcodes(matcher: Any) -> list[list[Any]]:
    return [list(op) for op in matcher.get_opcodes()]


def difflib_cases() -> list[dict[str, Any]]:
    """Seeded SequenceMatcher / unified_diff cases (char strings and line lists)."""
    import difflib
    import random

    rng = random.Random(20261224)
    out: list[dict[str, Any]] = []

    def strings(n: int, alphabet: str) -> str:
        return "".join(rng.choice(alphabet) for _ in range(n))

    char_pairs = [("", ""), ("abc", ""), ("", "abc"), ("abc", "abc"), ("é𝄞x", "e𝄞x")]
    for _ in range(40):
        a = strings(rng.randint(0, 30), "abcd ")
        b = list(a)
        for _ in range(rng.randint(0, 6)):
            pos = rng.randint(0, len(b))
            op = rng.choice("ids")
            if op == "i":
                b.insert(pos, rng.choice("abcdxy"))
            elif b and op == "d":
                b.pop(min(pos, len(b) - 1))
            elif b:
                b[min(pos, len(b) - 1)] = rng.choice("xyz")
        char_pairs.append((a, "".join(b)))
    for a, b in char_pairs:
        case: dict[str, Any] = {"kind": "chars", "a": a, "b": b}
        for autojunk in (False, True):
            m = difflib.SequenceMatcher(None, a, b, autojunk=autojunk)
            case[f"autojunk{autojunk}"] = {
                "opcodes": _opcodes(m),
                "ratio": m.ratio(),
                "quickRatio": m.quick_ratio(),
                "realQuickRatio": m.real_quick_ratio(),
            }
        out.append(case)

    vocab = [f"line {i}\n" for i in range(12)] + ["\n", "    pass\n", "}\n"]
    line_pairs: list[tuple[list[str], list[str]]] = [
        ([], []),
        (["a\n"], []),
        ([], ["a\n"]),
        (["a\n", "b"], ["a\n", "c"]),
        (["same\n"] * 5, ["same\n"] * 5),
    ]
    for size in (5, 20, 60, 210, 320):
        for _ in range(4):
            a = [rng.choice(vocab) for _ in range(size)]
            b = list(a)
            for _ in range(rng.randint(1, max(2, size // 8))):
                pos = rng.randint(0, len(b))
                op = rng.choice("ids")
                if op == "i":
                    b.insert(pos, rng.choice(vocab + ["new\n"]))
                elif b and op == "d":
                    b.pop(min(pos, len(b) - 1))
                elif b:
                    b[min(pos, len(b) - 1)] = "changed\n"
            line_pairs.append((a, b))
    for a, b in line_pairs:
        m = difflib.SequenceMatcher(None, a, b)
        out.append(
            {
                "kind": "lines",
                "a": a,
                "b": b,
                "opcodes": _opcodes(m),
                "ratio": m.ratio(),
                "grouped1": [[list(op) for op in g] for g in m.get_grouped_opcodes(1)],
                "unified": "".join(difflib.unified_diff(a, b, "remote/x", "local/x")),
                "unifiedN1Bare": "\n".join(
                    difflib.unified_diff(
                        [x.rstrip("\n") for x in a],
                        [x.rstrip("\n") for x in b],
                        lineterm="",
                        n=1,
                    )
                ),
            }
        )
    return out


def _cell(cell_type: str, source: Any, **extra: Any) -> dict[str, Any]:
    cell: dict[str, Any] = {"cell_type": cell_type, "metadata": {}, "source": source}
    if cell_type == "code":
        cell.setdefault("execution_count", None)
        cell["outputs"] = []
    cell.update(extra)
    return cell


def _nb(cells: list[dict[str, Any]], minor: int = 5, **meta: Any) -> dict[str, Any]:
    for i, cell in enumerate(cells):
        cell.setdefault("id", f"c{i:07d}")
    return {
        "cells": cells,
        "metadata": {"language_info": {"name": "python"}, **meta},
        "nbformat": 4,
        "nbformat_minor": minor,
    }


PNG_A = base64.b64encode(bytes(range(120))).decode()
PNG_B = base64.b64encode(bytes(range(1, 121))).decode()


def _stream(text: Any, name: str = "stdout") -> dict[str, Any]:
    return {"output_type": "stream", "name": name, "text": text}


def _result(
    data: dict[str, Any], count: int | None = 1, **extra: Any
) -> dict[str, Any]:
    return {
        "output_type": "execute_result",
        "execution_count": count,
        "data": data,
        "metadata": extra.pop("metadata", {}),
        **extra,
    }


def _error(tb: list[str], evalue: str = "boom") -> dict[str, Any]:
    return {
        "output_type": "error",
        "ename": "ValueError",
        "evalue": evalue,
        "traceback": tb,
    }


def _code(
    source: Any,
    outputs: list[dict[str, Any]] | None = None,
    count: int | None = 1,
    **extra: Any,
) -> dict[str, Any]:
    return _cell("code", source, execution_count=count, outputs=outputs or [], **extra)


def _md(source: Any, **extra: Any) -> dict[str, Any]:
    return _cell("markdown", source, **extra)


def notebook_diff_inputs() -> list[dict[str, Any]]:
    import copy
    import random

    base = [
        _md(["# Title\n", "Some text"]),
        _code(["import os\n", "x = 1\n", "print(x)"], [_stream(["1\n"])], 1),
        _code(
            "df = load()\ndf.head()",
            [
                _result(
                    {"text/plain": ["   a  b\n", "0  1  2"], "text/html": ["<table/>"]},
                    2,
                )
            ],
            2,
        ),
        _code(
            "plot()",
            [
                {
                    "output_type": "display_data",
                    "data": {"image/png": PNG_A, "text/plain": ["<Figure>"]},
                    "metadata": {},
                }
            ],
            3,
        ),
        _code(
            "raise ValueError()",
            [_error(["Traceback", "  File x", "ValueError: boom"])],
            4,
        ),
    ]

    def variant(fn: Any) -> list[dict[str, Any]]:
        cells = copy.deepcopy(base)
        fn(cells)
        return cells

    cases: list[tuple[str, list[dict[str, Any]], list[dict[str, Any]], bool]] = []

    def add(name: str, fn: Any, ignore: bool = False) -> None:
        cases.append((name, copy.deepcopy(base), variant(fn), ignore))

    add("identical", lambda c: None)
    add(
        "source single line",
        lambda c: c[2].__setitem__("source", "df = load()\ndf.tail()"),
    )
    add("source one-liner", lambda c: c[3].__setitem__("source", "plot(1)"))
    add(
        "source multiline",
        lambda c: c[1].__setitem__(
            "source", ["import os\n", "import sys\n", "x = 2\n", "print(x)"]
        ),
    )
    add(
        "markdown edit",
        lambda c: c[0].__setitem__("source", ["# Title 2\n", "Some text"]),
    )
    add("cell inserted", lambda c: c.insert(2, _code("y = 3", [], None)))
    add("cell deleted", lambda c: c.pop(1))
    add("two cells deleted", lambda c: (c.pop(1), c.pop(1)))
    add("cell moved", lambda c: c.insert(0, c.pop(4)))
    add(
        "cell type changed",
        lambda c: c.__setitem__(0, _code(["# Title\n", "Some text"], [], None)),
    )
    add("execution count only", lambda c: c[1].__setitem__("execution_count", 42))
    add("cell metadata only", lambda c: c[1]["metadata"].__setitem__("tags", ["x"]))
    add("stream text", lambda c: c[1]["outputs"][0].__setitem__("text", ["2\n"]))
    add(
        "stream text ignored",
        lambda c: c[1]["outputs"][0].__setitem__("text", ["2\n"]),
        True,
    )
    add("stream added", lambda c: c[1]["outputs"].append(_stream("warn\n", "stderr")))
    add("outputs cleared", lambda c: c[2].__setitem__("outputs", []))
    add(
        "result text/plain",
        lambda c: c[2]["outputs"][0]["data"].__setitem__(
            "text/plain", ["   a  b\n", "0  9  2"]
        ),
    )
    add("result count", lambda c: c[2]["outputs"][0].__setitem__("execution_count", 7))
    add(
        "result metadata",
        lambda c: c[2]["outputs"][0].__setitem__("metadata", {"isolated": True}),
    )
    add(
        "result json mime",
        lambda c: c[2]["outputs"][0]["data"].__setitem__(
            "application/json", {"a": [1, 2], "b": None}
        ),
    )
    add(
        "image changed",
        lambda c: c[3]["outputs"][0]["data"].__setitem__("image/png", PNG_B),
    )
    add("image mime removed", lambda c: c[3]["outputs"][0]["data"].pop("image/png"))
    add(
        "traceback changed",
        lambda c: c[4]["outputs"][0].__setitem__(
            "traceback", ["Traceback", "  File y", "ValueError: boom"]
        ),
    )
    add("error value", lambda c: c[4]["outputs"][0].__setitem__("evalue", "bang"))
    add("nbformat minor", lambda c: None)
    cases[-1] = (cases[-1][0], cases[-1][1], cases[-1][2], False)
    add("unicode", lambda c: c[0].__setitem__("source", ["# Tïtle 𝄞\n", "Some text"]))
    add("crlf source", lambda c: c[2].__setitem__("source", "df = load()\r\ndf.head()"))
    add(
        "attachments",
        lambda c: c[0].__setitem__("attachments", {"a.png": {"image/png": PNG_A}}),
    )
    add(
        "long list output",
        lambda c: c[4]["outputs"][0].__setitem__(
            "traceback", [f"frame {i} with a fairly long description" for i in range(6)]
        ),
    )

    out: list[dict[str, Any]] = []
    for name, left, right, ignore in cases:
        right_nb = _nb(right, minor=4 if name == "nbformat minor" else 5)
        out.append(
            {
                "name": name,
                "ignoreOutputs": ignore,
                "left": _nb(left),
                "right": right_nb,
            }
        )

    rng = random.Random(4242)
    pool = [copy.deepcopy(c) for c in base] + [
        _md("Notes"),
        _code("a = 1", [], 5),
        _code("for i in range(3):\n    print(i)", [_stream("0\n1\n2\n")], 6),
        _md(["## Section\n", "\n", "More words here, enough to compare."]),
    ]
    sources = [
        "x = 1",
        "x = 2\ny = 3",
        "print('hello world')",
        "# heading",
        "",
        "def f():\n    return 1\n",
    ]
    for k in range(30):
        left = [copy.deepcopy(rng.choice(pool)) for _ in range(rng.randint(0, 6))]
        right = copy.deepcopy(left)
        for _ in range(rng.randint(1, 4)):
            op = rng.choice(["ins", "del", "src", "out", "swap", "type"])
            if op == "ins" or not right:
                right.insert(
                    rng.randint(0, len(right)), copy.deepcopy(rng.choice(pool))
                )
            elif op == "del":
                right.pop(rng.randrange(len(right)))
            elif op == "src":
                right[rng.randrange(len(right))]["source"] = rng.choice(sources)
            elif op == "out":
                cell = right[rng.randrange(len(right))]
                if cell["cell_type"] == "code":
                    cell["outputs"] = [_stream(rng.choice(["a\n", "b\n", "a\nb\n"]))]
            elif op == "swap" and len(right) > 1:
                i, j = rng.sample(range(len(right)), 2)
                right[i], right[j] = right[j], right[i]
            elif op == "type":
                i = rng.randrange(len(right))
                src = right[i]["source"]
                right[i] = _md(src) if right[i]["cell_type"] == "code" else _code(src)
        for cells in (left, right):
            for c in cells:
                c.pop("id", None)
        out.append(
            {
                "name": f"fuzz {k}",
                "ignoreOutputs": k % 5 == 0,
                "left": _nb(left),
                "right": _nb(right),
            }
        )
    return out


def notebook_diff_cases() -> list[dict[str, Any]]:
    """Expected nbdime output (built-in difflib renderer, colours on)."""
    from io import StringIO

    import nbdime.prettyprint as nbpp
    from nbdime.diffing.notebooks import diff_notebooks, set_notebook_diff_targets

    from fabric_tools.notebook.compare import _load_notebook_for_diff

    real_which = nbpp.which
    nbpp.which = lambda _name: None  # force diff_render_with_difflib
    try:
        out = []
        with tempfile.TemporaryDirectory() as tmp:
            for case in notebook_diff_inputs():
                left = Path(tmp) / "left.ipynb"
                right = Path(tmp) / "right.ipynb"
                left.write_text(json.dumps(case["left"]), encoding="utf-8")
                right.write_text(json.dumps(case["right"]), encoding="utf-8")
                set_notebook_diff_targets(
                    sources=True,
                    outputs=not case["ignoreOutputs"],
                    attachments=False,
                    metadata=False,
                    identifier=False,
                    details=False,
                )
                with warnings.catch_warnings():
                    warnings.simplefilter("ignore")
                    nb_left = _load_notebook_for_diff(left)
                    nb_right = _load_notebook_for_diff(right)
                diff = diff_notebooks(nb_left, nb_right)
                buffer = StringIO()
                if diff:
                    nbpp.pretty_print_notebook_diff(
                        "remote:remote.ipynb",
                        "local:nb.ipynb",
                        nb_left,
                        diff,
                        nbpp.PrettyPrintConfig(out=buffer),
                    )
                out.append(
                    {**case, "identical": not diff, "diffText": buffer.getvalue()}
                )
        return out
    finally:
        nbpp.which = real_which


def _b64(raw: bytes) -> str:
    return base64.b64encode(raw).decode("ascii")


DATAFLOW_META = {
    "formatVersion": "202502",
    "name": "Sales",
    "queryGroups": [],
    "queriesMetadata": {"Q1": {"queryId": "1", "loadEnabled": True}},
    "connections": [],
}


def dataflow_diff_cases() -> list[dict[str, Any]]:
    """Dataflow Gen2 diff text (sorted JSON, BOM/CRLF, invalid JSON) and unified diffs."""
    from fabric_tools.dataflow.compare import _diff_texts
    from fabric_tools.dataflow.definition import payloads_to_diff_text

    tricky = {
        "zeta": 1.0,
        "alpha": [1, 2.5, 1e20, -0.0001, True, None],
        "Beta": {"é": "ünïcode ✓", "a": {"z": 1, "b": "\\u2028 tab\t"}},
        "big": 12345678901234567890,
        "_": "",
    }
    payload_sets: list[tuple[str, dict[str, bytes]]] = [
        (
            "basic",
            {
                "queryMetadata.json": json.dumps(DATAFLOW_META).encode(),
                "mashup.pq": b"section Section1;\nshared Q1 = 1;\n",
            },
        ),
        (
            "sorted json, bom, crlf, no trailing newline",
            {
                "queryMetadata.json": b"\xef\xbb\xbf" + json.dumps(tricky).encode(),
                "mashup.pq": b"section Section1;\r\nshared Q1 = 1;\rshared Q2 = 2;",
                ".platform": json.dumps(
                    {"metadata": {"type": "Dataflow"}, "config": {"logicalId": "x"}}
                ).encode(),
                "Transform.mdf": b'{"b": 2, "a": 1}',
                "Bad.mdf": b"{not json",
                "Upper.JSON": b'[3, {"y": 1, "x": 2}]',
            },
        ),
        (
            "empty parts",
            {"queryMetadata.json": b"{}", "mashup.pq": b"", "a.json": b"  "},
        ),
    ]
    texts = []
    for name, payloads in payload_sets:
        texts.append(
            {
                "name": name,
                "payloads": {k: _b64(v) for k, v in payloads.items()},
                "text": payloads_to_diff_text(payloads),
            }
        )
    left = texts[0]["text"]
    right = left.replace("shared Q1 = 1;", "shared Q1 = 2;\nshared Q3 = 3;")
    diffs = []
    for name, a, b in [
        ("change", left, right),
        ("identical", left, left),
        ("other set", left, texts[1]["text"]),
    ]:
        result = _diff_texts(
            "hdr",
            left_text=a,
            right_text=b,
            left_label="remote:ws:item",
            right_label="local:C:\\x\\Sales.Dataflow",
        )
        diffs.append(
            {
                "name": name,
                "left": a,
                "right": b,
                "identical": result.identical,
                "diff": result.diff_text,
            }
        )
    return [{"texts": texts, "diffs": diffs}]


def pipeline_diff_cases() -> list[dict[str, Any]]:
    """DataPipeline diff text: whitelist (content, optional .schedules), .platform excluded."""
    from fabric_tools.pipeline.definition import payloads_to_diff_text

    content = {
        "properties": {
            "activities": [{"name": "Wait_1", "type": "Wait", "dependsOn": []}],
            "description": "é ✓",
        },
        "name": "ETL",
    }
    payload_sets: list[tuple[str, dict[str, bytes]]] = [
        (
            "content and schedules",
            {
                "pipeline-content.json": b"\xef\xbb\xbf" + json.dumps(content).encode(),
                ".schedules": b'{"schedules": [{"z": 1, "a": true}]}',
                ".platform": b'{"config": {"logicalId": "x"}}',
                "extra.json": b"{}",
            },
        ),
        (
            "invalid json, crlf",
            {
                "pipeline-content.json": b"{not json\r\nline",
                ".schedules": b"plain\r",
            },
        ),
        ("schedules only", {".schedules": b"[]"}),
    ]
    return [
        {
            "name": name,
            "payloads": {k: _b64(v) for k, v in payloads.items()},
            "includeSchedules": include,
            "text": payloads_to_diff_text(payloads, include_schedules=include),
        }
        for name, payloads in payload_sets
        for include in (False, True)
    ]


def udf_diff_cases() -> list[dict[str, Any]]:
    """User Data Function diff text: nested paths, wheels as binary, .platform as JSON."""
    from fabric_tools.udf.definition import payloads_to_diff_text

    payload_sets: list[tuple[str, dict[str, bytes]]] = [
        (
            "full folder",
            {
                "definition.json": json.dumps(
                    {"runtime": "PYTHON", "connectedDataSources": [], "é": "✓"}
                ).encode(),
                "function_app.py": b"import fabric\r\ndef hello():\r\n    pass",
                "resources/functions.json": b"{}",
                ".platform": b'{"metadata": {"type": "UserDataFunction"}}',
                "privateLibraries/b.whl": bytes(range(40)),
                "privateLibraries/A.WHL": b"PK",
                "Zeta.json": b"{not json",
            },
        ),
    ]
    return [
        {
            "name": name,
            "payloads": {k: _b64(v) for k, v in payloads.items()},
            "text": payloads_to_diff_text(payloads),
        }
        for name, payloads in payload_sets
    ]


def environment_diff_cases() -> list[dict[str, Any]]:
    """Environment diff text: lower-cased path order, .platform excluded, binaries."""
    from fabric_tools.environment.definition import _parts_to_diff_text

    def part(path: str, payload: bytes) -> dict[str, str]:
        return {"path": path, "payload": _b64(payload), "payloadType": "InlineBase64"}

    parts_sets = [
        (
            "mixed parts",
            [
                part(".platform", b'{"config": {"logicalId": "x"}}'),
                part("Setting/Sparkcompute.yml", b"runtime: 1.3\r\ndriverCores: 4"),
                part(
                    "Libraries/PublicLibraries/environment.yml",
                    b"\xef\xbb\xbfdeps:\n\n\n",
                ),
                part("Libraries/CustomLibraries/a.whl", bytes(range(10))),
                part(
                    "Libraries/CustomLibraries/Z.json",
                    b'{"b": [1, 2], "a": "\xc3\xa9"}',
                ),
                part("libraries/lower.py", b"print(1)\n"),
                part("Libraries/bad.yml", b"\xff\xfe"),
                part("Libraries/empty.json", b""),
            ],
        ),
    ]
    return [
        {"name": name, "parts": parts, "text": _parts_to_diff_text(parts)}
        for name, parts in parts_sets
    ]


def variable_library_diff_cases() -> list[dict[str, Any]]:
    """Variable Library diff text: legacy valueSet/ normalized, unknown parts dropped."""
    from fabric_tools.variable_library.definition import definition_to_diff_text

    def part(path: str, payload: bytes) -> dict[str, str]:
        return {"path": path, "payload": _b64(payload), "payloadType": "InlineBase64"}

    parts_sets = [
        (
            "known parts",
            [
                part(
                    "variables.json", b'{"variables": [{"name": "b"}, {"name": "a"}]}'
                ),
                part(
                    ".\\settings.json",
                    b'\xef\xbb\xbf{"valueSetsOrder": ["Test", "Prod"]}',
                ),
                part(".platform", b'{"config": {"logicalId": "x"}}'),
                part("valueSet\\Prod.json", b'{"name": "Prod", "\xc3\xa9": 1}'),
                part("valueSets/test.JSON", b'{"name": "test"}'),
                part("valueSets/nested/x.json", b"{}"),
                part("notes.txt", b"ignored"),
            ],
        ),
    ]
    return [
        {
            "name": name,
            "definition": {"parts": parts},
            "text": definition_to_diff_text({"parts": parts}),
        }
        for name, parts in parts_sets
    ]


def org_app_diff_cases() -> list[dict[str, Any]]:
    """Org App diff text: pretty-sorted definition.json only."""
    from fabric_tools.org_app.definition import definition_to_diff_text

    def part(path: str, payload: bytes) -> dict[str, str]:
        return {"path": path, "payload": _b64(payload), "payloadType": "InlineBase64"}

    definition = {
        "parts": [
            part(
                "definition.json",
                b'\xef\xbb\xbf{"elements": [{"z": 1, "a": {"\xc3\xa9": [true, null]}}],'
                b' "$schema": "https://x/1.0.0/schema.json"}',
            ),
            part(".platform", b'{"config": {"logicalId": "x"}}'),
        ]
    }
    return [
        {
            "name": "definition",
            "definition": definition,
            "text": definition_to_diff_text(definition),
        }
    ]


def semantic_model_diff_cases() -> list[dict[str, Any]]:
    """Semantic model diff text: code-point path order, JSON/.pbism/.bim pretty-sorted."""
    from fabric_tools.semantic_model.definition import definition_to_diff_text

    def part(path: str, payload: bytes) -> dict[str, str]:
        return {"path": path, "payload": _b64(payload), "payloadType": "InlineBase64"}

    definition = {
        "format": "TMDL",
        "parts": [
            part("definition.pbism", b'\xef\xbb\xbf{"version": "5.0", "$schema": "s"}'),
            part(
                "definition/tables/product.tmdl", b"table Product\r\n\tcolumn \xc3\xa9"
            ),
            part("definition/model.tmdl", b"model Sales\n"),
            part("Definition/Upper.tmdl", b"upper"),
            part(".platform", b'{"metadata": {"type": "SemanticModel"}, "config": {}}'),
            part("diagramLayout.json", b"not json\r"),
            part("model.bim", b'{"model": {"z": 1, "a": [true, null]}}'),
        ],
    }
    return [
        {
            "name": "tmdl",
            "definition": definition,
            "text": definition_to_diff_text(definition),
        }
    ]


def report_diff_cases() -> list[dict[str, Any]]:
    """Report diff text: StaticResources / non-UTF-8 binaries, .pbir pretty-sorted."""
    from fabric_tools.report.definition import definition_to_diff_text

    def part(path: str, payload: bytes) -> dict[str, str]:
        return {"path": path, "payload": _b64(payload), "payloadType": "InlineBase64"}

    definition = {
        "format": "PBIR",
        "parts": [
            part(
                "definition.pbir",
                b'\xef\xbb\xbf{"version": "4.0", "datasetReference": '
                b'{"byConnection": {"connectionString": "semanticmodelid=x"}}}',
            ),
            part("definition/report.json", b'{"z": [1, 2.5], "a": "\xc3\xa9"}'),
            part("definition/pages/Page1/page.json", b"not json\r\n"),
            part("StaticResources/RegisteredResources/logo.png", bytes(range(8))),
            part("StaticResources/SharedResources/theme.json", b'{"b": 1, "a": 2}'),
            part("Definition/bad.txt", b"\xff\xfe"),
            part(".platform", b'{"metadata": {"type": "Report"}}'),
        ],
    }
    return [
        {
            "name": "pbir",
            "definition": definition,
            "text": definition_to_diff_text(definition),
        }
    ]


def paginated_report_diff_cases() -> list[dict[str, Any]]:
    """RDL diff text (newlines / BOM only) and which bytes are rejected."""
    from fabric_tools.paginated_report.definition import (
        DefinitionError,
        rdl_to_diff_text,
    )

    ns = b'xmlns="http://schemas.microsoft.com/sqlserver/reporting/2016/01/reportdefinition"'
    inputs = {
        "bom_crlf": b"\xef\xbb\xbf<?xml version='1.0'?>\r\n<Report " + ns + b"/>\r\n",
        "lone_cr_no_trailing_newline": b"<Report>\r<Width>\xc3\xa9</Width></Report>",
        "prefixed_root": b'<r:Report xmlns:r="urn:x"><r:Body/></r:Report>',
        "other_encoding_declared": b'<?xml version="1.0" encoding="utf-16"?><Report/>',
        "internal_dtd": b'<!DOCTYPE Report [<!ENTITY a "b">]><Report>&a;</Report>',
        "empty": b"",
        "whitespace": b" \t\r\n\x0b\x0c",
        "bom_only": b"\xef\xbb\xbf",
        "wrong_root": b'<x:Other xmlns:x="urn:x"/>',
        "wrong_case_root": b"<report/>",
        "not_xml": b"nope",
        "mismatched_tag": b"<Report></Repor>",
        "trailing_junk": b"<Report/>x",
        "unbound_prefix": b"<x:Report/>",
        "undefined_entity": b"<Report>&foo;</Report>",
        "late_declaration": b' <?xml version="1.0"?><Report/>',
        "invalid_utf8": b"<Report>\xff</Report>",
    }
    cases: list[dict[str, Any]] = []
    for name, data in inputs.items():
        text: str | None = None
        error: str | None = None
        try:
            text = rdl_to_diff_text(data)
        except DefinitionError as exc:
            # Parser detail differs between runtimes; pin the part we word ourselves.
            error = re.sub(r"(invalid XML|not valid UTF-8): .*", r"\1: ", str(exc))
        cases.append({"name": name, "rdl": _b64(data), "text": text, "error": error})
    return cases


def dataflow_gen1_model_cases() -> list[dict[str, Any]]:
    """Gen1 model.json: file text, import bytes, diff text, or our own error text."""
    from fabric_tools.dataflow_gen1.definition import (
        DefinitionError,
        model_to_bytes,
        model_to_diff_text,
        prepare_model_for_import,
        validate_model_dict,
        write_model,
    )

    inputs = {
        "full": '{"version": "1.0", "name": " Sales \u00e9 ", "partitions": [1],'
        ' "entities": [{"partitions": [{"name": "p"}], "name": "Q\\u0001",'
        ' "attributes": [{"z": 1.50, "a": null}, 1e3, []]}, "text", null],'
        ' "pbi:mashup": {"document": "section \\"S\\";\\r\\n\\tshared <a> & \u4e2d;"}}',
        "name_only": '{"name": "Orders"}',
        "null_entities": '{"name": "Orders", "entities": null}',
        "entities_object": '{"name": "Orders", "entities": {}}',
        "blank_name": '{"name": "  "}',
        "number_name": '{"name": 5}',
        "missing_name": '{"entities": []}',
        "array": "[]",
        "null": "null",
    }
    cases: list[dict[str, Any]] = []
    with tempfile.TemporaryDirectory() as tmp:
        for name, text in inputs.items():
            case: dict[str, Any] = {"name": name, "json": text}
            try:
                model = validate_model_dict(json.loads(text), label="x")
                written = write_model(model, Path(tmp) / "out")
                case["file"] = written.read_text(encoding="utf-8")
                case["import"] = model_to_bytes(prepare_model_for_import(model)).decode(
                    "utf-8"
                )
                case["renamed"] = model_to_bytes(
                    prepare_model_for_import(model, display_name=" New ")
                ).decode("utf-8")
                case["diff"] = model_to_diff_text(model)
            except DefinitionError as exc:
                case["error"] = str(exc)
            cases.append(case)
    return cases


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
        "difflib/cases.json": _dump(difflib_cases()),
        "notebook/diff_cases.json": _dump(notebook_diff_cases()),
        "dataflow/diff_cases.json": _dump(dataflow_diff_cases()[0]),
        "dataflow_gen1/model_cases.json": _dump({"cases": dataflow_gen1_model_cases()}),
        "pipeline/diff_cases.json": _dump({"texts": pipeline_diff_cases()}),
        "udf/diff_cases.json": _dump({"texts": udf_diff_cases()}),
        "environment/diff_cases.json": _dump({"texts": environment_diff_cases()}),
        "variable_library/diff_cases.json": _dump(
            {"texts": variable_library_diff_cases()}
        ),
        "org_app/diff_cases.json": _dump({"texts": org_app_diff_cases()}),
        "paginated_report/diff_cases.json": _dump(
            {"cases": paginated_report_diff_cases()}
        ),
        "report/diff_cases.json": _dump({"texts": report_diff_cases()}),
        "semantic_model/diff_cases.json": _dump({"texts": semantic_model_diff_cases()}),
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
