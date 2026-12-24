"""Tests for the FABRIC_TOOLS_ENDPOINT local emulator override."""

from __future__ import annotations

import base64
import json
from pathlib import Path
from unittest.mock import MagicMock

import httpx
import pytest
from typer.testing import CliRunner

from fabric_tools import auth
from fabric_tools.cli import app
from fabric_tools.client import FabricClient
from fabric_tools.endpoint import (
    ENDPOINT_ENV,
    TOKEN_ENV,
    EndpointError,
    confirm_note,
    endpoint_override,
    fabric_base_url,
    fake_token,
    powerbi_base_url,
    xmla_data_source,
)
from fabric_tools.powerbi_client import PowerBiClient

EP = "http://127.0.0.1:5080"
WS = "10000000-0000-4000-8000-000000000001"


def _env(**values: str):  # type: ignore[no-untyped-def]
    return lambda name: values.get(name)


@pytest.mark.parametrize(
    ("raw", "expected"),
    [
        ("", None),
        ("   ", None),
        ("http://127.0.0.1:5080", EP),
        ("http://127.0.0.1:5080/", EP),
        (" https://localhost:8443// ", "https://localhost:8443"),
        ("http://[::1]:5080", "http://[::1]:5080"),
        ("http://LOCALHOST", "http://LOCALHOST"),
    ],
)
def test_endpoint_override_accepts_loopback(raw: str, expected: str | None) -> None:
    assert endpoint_override(_env(**{ENDPOINT_ENV: raw})) == expected


@pytest.mark.parametrize(
    ("raw", "match"),
    [
        ("https://api.fabric.microsoft.com", "loopback"),
        ("http://10.0.0.5:5080", "loopback"),
        ("http://127.0.0.1.evil.com", "loopback"),
        ("ftp://127.0.0.1", "absolute http or https"),
        ("127.0.0.1:5080", "absolute http or https"),
        ("http://", "absolute http or https"),
        ("http://127.0.0.1:notaport", "absolute http or https"),
        ("http://127.0.0.1:5080/?x=1", "query or fragment"),
    ],
)
def test_endpoint_override_rejects(raw: str, match: str) -> None:
    with pytest.raises(EndpointError, match=match):
        endpoint_override(_env(**{ENDPOINT_ENV: raw}))


def test_token_without_endpoint_is_rejected() -> None:
    with pytest.raises(EndpointError, match=TOKEN_ENV):
        endpoint_override(_env(**{TOKEN_ENV: "abc"}))


def test_derived_urls() -> None:
    env = _env(**{ENDPOINT_ENV: EP + "/"})
    assert fabric_base_url("d", env) == f"{EP}/v1"
    assert powerbi_base_url("d", env) == f"{EP}/v1.0/myorg"
    assert xmla_data_source(WS, env) == f"{EP}/xmla/{WS}"
    unset = _env()
    assert fabric_base_url("d", unset) == "d"
    assert powerbi_base_url("d", unset) == "d"
    assert xmla_data_source(WS, unset) is None


def test_fake_token_is_unsigned_jwt_with_claims() -> None:
    token = fake_token(_env(**{ENDPOINT_ENV: EP}))
    header, payload, signature = token.split(".")
    assert signature == ""
    claims = json.loads(base64.urlsafe_b64decode(payload + "=" * (-len(payload) % 4)))
    assert claims["tid"] and claims["oid"]
    assert json.loads(base64.urlsafe_b64decode(header + "=="))["alg"] == "none"
    assert fake_token(_env(**{ENDPOINT_ENV: EP, TOKEN_ENV: "mine"})) == "mine"


def test_confirm_note() -> None:
    assert confirm_note(_env()) is None
    assert confirm_note(_env(**{ENDPOINT_ENV: "http://example.com"})) is None
    note = confirm_note(_env(**{ENDPOINT_ENV: EP}))
    assert note is not None and EP in note and ENDPOINT_ENV in note


def _block_credential_construction(monkeypatch: pytest.MonkeyPatch) -> None:
    import azure.identity

    def refuse(*_args: object, **_kwargs: object) -> None:
        raise AssertionError("Azure credential created under endpoint override")

    for name in (
        "EnvironmentCredential",
        "InteractiveBrowserCredential",
        "DeviceCodeCredential",
        "ChainedTokenCredential",
    ):
        monkeypatch.setattr(azure.identity, name, refuse)
    monkeypatch.setattr(auth, "_broker_credential", refuse)


def test_override_creates_no_azure_credential_and_skips_sp(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setenv(ENDPOINT_ENV, EP)
    monkeypatch.setenv("AZURE_TENANT_ID", "t")
    monkeypatch.setenv("AZURE_CLIENT_ID", "c")
    monkeypatch.setenv("AZURE_CLIENT_SECRET", "s")
    _block_credential_construction(monkeypatch)

    cred = auth.create_credential()
    assert isinstance(cred, auth.LocalEndpointCredential)
    assert auth.get_access_token(cred).token == fake_token()
    assert auth.token_provider(scope=auth.POWER_BI_SCOPE)() == fake_token()
    assert auth.service_principal_configured() is False


def test_override_sends_requests_only_to_loopback(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setenv(ENDPOINT_ENV, EP)
    monkeypatch.setenv(TOKEN_ENV, "local-token")
    _block_credential_construction(monkeypatch)
    seen: list[httpx.Request] = []

    def handler(request: httpx.Request) -> httpx.Response:
        seen.append(request)
        if "/jobs/applyChanges/instances" in request.url.path:
            return httpx.Response(
                202,
                headers={
                    "Location": f"{EP}/v1/workspaces/{WS}/items/df/jobs/instances/j1",
                    "Retry-After": "1",
                },
            )
        if request.url.path.endswith("/jobs/instances/j1"):
            return httpx.Response(200, json={"status": "Completed"})
        return httpx.Response(200, json={"id": WS, "displayName": "Dev", "value": []})

    transport = httpx.MockTransport(handler)
    with FabricClient(
        client=httpx.Client(transport=transport), sleep=lambda _s: None
    ) as fc:
        assert fc.base_url == f"{EP}/v1"
        fc.get_workspace(WS)
        fc.list_items(WS)
        fc.run_dataflow_apply_changes(WS, "df")
    with PowerBiClient(client=httpx.Client(transport=transport)) as pc:
        assert pc.base_url == f"{EP}/v1.0/myorg"
        pc.get_group(WS)

    assert seen
    for request in seen:
        assert request.url.host == "127.0.0.1"
        assert request.headers["Authorization"] == "Bearer local-token"


def test_explicit_base_url_wins(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv(ENDPOINT_ENV, EP)
    client = FabricClient(get_token=lambda: "t", base_url="http://127.0.0.1:9/v1/")
    try:
        assert client.base_url == "http://127.0.0.1:9/v1"
    finally:
        client.close()


def test_invalid_override_fails_client_construction(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setenv(ENDPOINT_ENV, "https://api.fabric.microsoft.com")
    with pytest.raises(EndpointError):
        FabricClient(get_token=lambda: "t")


def test_cli_invalid_override_is_user_error_before_requests(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setenv(ENDPOINT_ENV, "http://example.com")

    def no_client(*_a: object, **_k: object) -> None:
        raise AssertionError("client created with invalid override")

    monkeypatch.setattr("fabric_tools.client.FabricClient.__init__", no_client)
    result = CliRunner().invoke(app, ["inspect", "workspace", "list"])
    assert result.exit_code == 1
    assert "loopback" in result.output


def test_cli_env_list_works_with_invalid_override(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setenv(ENDPOINT_ENV, "http://example.com")
    result = CliRunner().invoke(app, ["env", "list"])
    assert result.exit_code == 0
    assert ENDPOINT_ENV in result.stdout
    assert "endpoint=invalid" in result.stdout


def test_cli_env_list_shows_active_override(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv(ENDPOINT_ENV, EP)
    monkeypatch.setenv(TOKEN_ENV, "secret-value")
    result = CliRunner().invoke(app, ["env", "list"])
    assert result.exit_code == 0
    assert f"endpoint={EP}" in result.stdout
    assert "secret-value" not in result.stdout


def test_confirm_prompt_names_override(monkeypatch: pytest.MonkeyPatch) -> None:
    from fabric_tools import confirm

    prompts: list[str] = []
    monkeypatch.setattr(
        confirm, "prompt_confirm", lambda message, **_k: prompts.append(message) or True
    )
    confirm.confirm_or_abort("Delete X?", silent=False)
    confirm.confirm_or_abort("Delete local manifest?", silent=False, remote=False)
    monkeypatch.setenv(ENDPOINT_ENV, EP)
    confirm.confirm_or_abort("Delete X?", silent=False)
    confirm.confirm_or_abort("Delete local manifest?", silent=False, remote=False)

    assert prompts[0] == "Delete X?"
    assert prompts[1] == "Delete local manifest?"
    assert prompts[2].startswith(f"Local endpoint {EP} ") and prompts[2].endswith(
        "\nDelete X?"
    )
    assert prompts[3] == "Delete local manifest?"


def test_xmla_uses_override_data_source(
    monkeypatch: pytest.MonkeyPatch, tmp_path: Path
) -> None:
    from fabric_tools.xmla_roles import invoke_xmla_roles

    monkeypatch.setenv(ENDPOINT_ENV, EP)
    script = tmp_path / "xmla_role_members.ps1"
    script.write_text("# stub", encoding="utf-8")
    monkeypatch.setattr("fabric_tools.xmla_roles.sys.platform", "win32")
    monkeypatch.setattr(
        "fabric_tools.xmla_roles.find_powershell", lambda: "powershell.exe"
    )
    captured: dict[str, str] = {}

    def fake_run(*, payload_json: str, **_k: object) -> MagicMock:
        captured["payload"] = payload_json
        return MagicMock(
            returncode=0,
            stdout=json.dumps({"ok": True, "changed": False, "message": "ok"}),
            stderr="",
        )

    monkeypatch.setattr("fabric_tools.xmla_roles._run_xmla_script", fake_run)
    # Personal workspace: no tid/oid lookup is needed under the override.
    invoke_xmla_roles(
        action="list",
        workspace_name="My workspace",
        workspace_type="Personal",
        workspace_id=WS,
        database_name="Model",
        access_token="not-a-jwt",
        script_path=script,
        check_module=False,
    )
    assert json.loads(captured["payload"])["dataSource"] == f"{EP}/xmla/{WS}"
