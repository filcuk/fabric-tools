"""Shared pytest fixtures."""

from __future__ import annotations

import pytest
from azure.identity import DeviceCodeCredential, InteractiveBrowserCredential

from fabric_tools.update_check import (
    DISABLE_UPDATE_CHECK_ENV,
    reset_background_update_check,
)


@pytest.fixture(autouse=True)
def _disable_background_update_checks(monkeypatch: pytest.MonkeyPatch) -> None:
    """Keep CLI tests offline and isolated from GitHub / day-cache state."""
    monkeypatch.setenv(DISABLE_UPDATE_CHECK_ENV, "1")
    reset_background_update_check()
    yield
    reset_background_update_check()


_INTERACTIVE_CREDENTIALS: list[type] = [
    InteractiveBrowserCredential,
    DeviceCodeCredential,
]
try:
    from azure.identity.broker import InteractiveBrowserBrokerCredential

    _INTERACTIVE_CREDENTIALS.append(InteractiveBrowserBrokerCredential)
except ImportError:  # pragma: no cover - broker extra not installed
    pass


def _blocked_sign_in(*_args: object, **_kwargs: object) -> None:
    raise RuntimeError(
        "test attempted a real Azure sign-in; inject a fake client or credential"
    )


@pytest.fixture(autouse=True)
def _block_real_sign_in(monkeypatch: pytest.MonkeyPatch) -> None:
    """Fail fast instead of opening a browser / WAM prompt when a test forgets a fake."""
    for name in (
        "AZURE_TENANT_ID",
        "AZURE_CLIENT_ID",
        "AZURE_CLIENT_SECRET",
        "FABRIC_TOOLS_ENDPOINT",
        "FABRIC_TOOLS_TOKEN",
    ):
        monkeypatch.delenv(name, raising=False)
    for cls in _INTERACTIVE_CREDENTIALS:
        for method in ("get_token", "get_token_info", "authenticate"):
            if hasattr(cls, method):
                monkeypatch.setattr(cls, method, _blocked_sign_in)
