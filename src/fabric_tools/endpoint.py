"""Local service endpoint override (``FABRIC_TOOLS_ENDPOINT``) for emulators.

When set, every service (Fabric, Power BI, XMLA) is redirected to one loopback
base URL and no Azure credential is created; a fake bearer token is sent
instead. Unset or empty leaves behaviour unchanged. Values are read when a
client is created, not at import.
"""

from __future__ import annotations

import base64
import json
import os
from collections.abc import Callable
from urllib.parse import quote, urlsplit

ENDPOINT_ENV = "FABRIC_TOOLS_ENDPOINT"
TOKEN_ENV = "FABRIC_TOOLS_TOKEN"

LOOPBACK_HOSTS = frozenset({"127.0.0.1", "::1", "localhost"})

# Unsigned JWT (alg "none") with zero tid/oid claims; emulators accept any
# non-empty bearer value.
_FAKE_CLAIMS = {
    "aud": "fabric-tools-local",
    "tid": "00000000-0000-0000-0000-000000000000",
    "oid": "00000000-0000-0000-0000-000000000000",
}

GetEnv = Callable[[str], str | None]


class EndpointError(ValueError):
    """Invalid ``FABRIC_TOOLS_ENDPOINT`` / ``FABRIC_TOOLS_TOKEN`` configuration."""


def _get(name: str, get_env: GetEnv | None) -> str:
    raw = (get_env or os.environ.get)(name)
    return (raw or "").strip()


def endpoint_override(get_env: GetEnv | None = None) -> str | None:
    """Return the validated override (no trailing slash), or ``None`` when unset.

    Raises :class:`EndpointError` for a malformed or non-loopback value, or when
    ``FABRIC_TOOLS_TOKEN`` is set without the endpoint. Never falls back.
    """
    raw = _get(ENDPOINT_ENV, get_env)
    if not raw:
        if _get(TOKEN_ENV, get_env):
            raise EndpointError(f"{TOKEN_ENV} is only allowed with {ENDPOINT_ENV}.")
        return None
    try:
        parts = urlsplit(raw)
        host = parts.hostname
        parts.port  # noqa: B018 - raises ValueError on a bad port
    except ValueError:
        host = None
        parts = None
    if parts is None or parts.scheme not in ("http", "https") or not host:
        raise EndpointError(
            f"{ENDPOINT_ENV} must be an absolute http or https URL (got {raw!r})."
        )
    if host.lower() not in LOOPBACK_HOSTS:
        raise EndpointError(
            f"{ENDPOINT_ENV} must point at a loopback host "
            f"(127.0.0.1, ::1 or localhost); got {host!r}."
        )
    if parts.query or parts.fragment:
        raise EndpointError(
            f"{ENDPOINT_ENV} must not contain a query or fragment (got {raw!r})."
        )
    return raw.rstrip("/")


def override_active(get_env: GetEnv | None = None) -> bool:
    """True when a valid override is set (raises on an invalid one)."""
    return endpoint_override(get_env) is not None


def fabric_base_url(default: str, get_env: GetEnv | None = None) -> str:
    """Fabric REST base URL: ``{endpoint}/v1`` under the override, else *default*."""
    endpoint = endpoint_override(get_env)
    return f"{endpoint}/v1" if endpoint else default


def powerbi_base_url(default: str, get_env: GetEnv | None = None) -> str:
    """Power BI REST base URL: ``{endpoint}/v1.0/myorg`` under the override."""
    endpoint = endpoint_override(get_env)
    return f"{endpoint}/v1.0/myorg" if endpoint else default


def xmla_data_source(workspace_id: str, get_env: GetEnv | None = None) -> str | None:
    """``{endpoint}/xmla/{workspaceId}`` under the override, else ``None``."""
    endpoint = endpoint_override(get_env)
    if not endpoint:
        return None
    return f"{endpoint}/xmla/{quote(workspace_id.strip(), safe='')}"


def _b64url(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode("ascii")


def fake_token(get_env: GetEnv | None = None) -> str:
    """Bearer token sent under the override (``FABRIC_TOOLS_TOKEN`` or a fake JWT)."""
    supplied = _get(TOKEN_ENV, get_env)
    if supplied:
        return supplied
    header = _b64url(json.dumps({"alg": "none", "typ": "JWT"}).encode())
    payload = _b64url(json.dumps(_FAKE_CLAIMS).encode())
    return f"{header}.{payload}."


def confirm_note(get_env: GetEnv | None = None) -> str | None:
    """One-line notice for change prompts when the override is active."""
    try:
        endpoint = endpoint_override(get_env)
    except EndpointError:
        return None
    if not endpoint:
        return None
    return f"Local endpoint {endpoint} ({ENDPOINT_ENV}); no Azure sign-in."
