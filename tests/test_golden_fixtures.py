"""Golden fixtures in ``fixtures/`` must match the Python reference behaviour.

The .NET port asserts the same files. Regenerate after an intended behaviour change with
``py -3 scripts/gen_fixtures.py``.
"""

from __future__ import annotations

import importlib.util
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]


def _generator():
    spec = importlib.util.spec_from_file_location(
        "gen_fixtures", ROOT / "scripts" / "gen_fixtures.py"
    )
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


_FILES = _generator().build_all()


@pytest.mark.parametrize("relative", sorted(_FILES))
def test_fixture_matches_python(relative: str) -> None:
    stored = (ROOT / "fixtures" / relative).read_text(encoding="utf-8")
    assert stored.replace("\r\n", "\n") == _FILES[relative], (
        f"fixtures/{relative} is stale; run py -3 scripts/gen_fixtures.py"
    )
