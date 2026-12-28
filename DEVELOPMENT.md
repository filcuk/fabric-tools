# Development

Contributor guide for `fabric-tools`. End-user CLI usage lives in [README.md](README.md). Agent-oriented project notes live in [AGENTS.md](AGENTS.md). CLI colour and layout design live in [DESIGN.md](DESIGN.md).

## Requirements

- Windows, .NET SDK 10 (pinned via `dotnet/global.json`)
- Access to a Microsoft Fabric tenant, or a [local emulator](README.md#local-emulator) (for API operations)

## Build, test, run

From `dotnet/`:

```powershell
dotnet build
dotnet test
dotnet format
dotnet run --project src/FabricTools.Cli -- --help
```

- Projects: `src/FabricTools.Core` (logic), `src/FabricTools.Cli` (System.CommandLine surface only), `src/FabricTools.Tom` (semantic model roles over XMLA), `tests/FabricTools.Tests` (xUnit, mocked HTTP)
- Warnings are errors; `dotnet format` enforces `dotnet/.editorconfig`
- Package versions are central in `dotnet/Directory.Packages.props`
- Golden fixtures: `fixtures/` pins behaviour (parsing, GUID remap, `.ftdep`, diffs). The files came from the original Python CLI; edit them by hand after an intended behaviour change
- CI: [`.github/workflows/build.yml`](.github/workflows/build.yml) runs format, build, test and publish

## Build the Windows executable

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\build_exe.ps1
.\dist\fabric-tools.exe --version
```

- Writes `dist/fabric-tools.exe` (single file, self-contained) and `dist/fabric-tools.zip` (the same exe, for the release download)
- The exe is precompiled and uncompressed (about 150 MB) because that starts about twice as fast
- `setup install` copies the running exe to `%LOCALAPPDATA%\fabric-tools\app`; it needs this exe, not a `dotnet run` build
- Unsigned binaries may trigger SmartScreen warnings
- Do not commit `dist/`

## CLI map

```powershell
dotnet run scripts/cli_map/cli_map.cs    # → dist/cli-map.html + dist/cli-map.json (optional HTML path as first argument)
```

- Reads the live command tree from `CliApp.Build()`, so it always matches the code; open the HTML in a browser
- Version shown is `git describe --tags --always --dirty` (falls back to the app version without git); generated time is UTC
- Start (default): quick start and "I'm trying to…" tasks that open their command in the Explorer, options filled in; tasks are the `TASKS` list in the template
- Explorer: command tree (expand / collapse all), option table, live command preview (toggle short/long flags) and examples; deep link with `#notebook/deploy`, root with `#@explore`
- Hierarchy: collapsible left-to-right tree of commands down to their options, pinned toolbar, minimap when it overflows (`#@hier`)
- Flag matrix: every runnable command × every option, column/row hover; Short letters: letter clashes, missing shorts, free letters
- `issues` toggle (`#…!issues`): highlights and filters to short-letter clashes, missing shorts, shorts not matching the initial, and options most same-verb commands have
- `cli-map.json` (same data, next to the HTML) is the flag inventory; [FLAGS.md](FLAGS.md) keeps only the rules
- Intended shared short letters (`ALLOWED_SHARED` in the template, mirrored in FLAGS.md) are listed under Short letters instead of reported as clashes
- Examples are curated in `scripts/cli_map/cli_map.html`; ones naming an option a command lacks are dropped, other commands get auto examples
- Published to <https://filcuk.github.io/fabric-tools/> by `.github/workflows/pages.yml` on every push to `main` that touches `dotnet/**` or `scripts/cli_map/**` (or by hand: Actions → pages → Run workflow). Built on Windows (the CLI targets `net10.0-windows`) with full history so `git describe` sees the tags
- One-time setup: repo **Settings → Pages → Source: GitHub Actions**

## Release

1. Raise `Version` in `dotnet/Directory.Build.props`. `setup update` compares it with the release tag, so it must be higher than the last release.
2. Merge, then tag that commit and push the tag. The tag must be `v` plus the version:

   ```powershell
   git tag v0.8.0
   git push origin v0.8.0
   ```

3. [`.github/workflows/release.yml`](.github/workflows/release.yml) tests and builds that commit, then attaches `fabric-tools.zip` and `fabric-tools.exe` to a **draft** pre-release. If the release already exists, it only replaces the files.
4. Review the notes and publish the draft. Publishing starts [`.github/workflows/winget.yml`](.github/workflows/winget.yml) (below).
5. Point the `latest` tag at the release (below) and replace the files on the `latest` release too.

Never replace the files of a published `v*` release: winget pins the SHA256 of its `fabric-tools.zip`, so a new file breaks `winget install` for that version. Fix it with a new version instead.

Keep attaching both files while Python versions (0.7.0 and older) are in use: their `setup update` only looks for `fabric-tools.exe`.

### winget

The package is `filcuk.fabric-tools` in [microsoft/winget-pkgs](https://github.com/microsoft/winget-pkgs): the release `fabric-tools.zip` with `fabric-tools.exe` as a portable command.

- Publishing a `v*` release runs `winget.yml`, which calls `wingetcreate update` with the versioned zip URL and opens a winget-pkgs PR. Microsoft's validation and review take hours to days; until it merges, `winget upgrade` does not see the version.
- It needs the `WINGET_TOKEN` repository secret: a classic personal access token with the `public_repo` scope.
- To retry a failed run, start the workflow by hand (Actions → winget → Run workflow) with the tag.
- `wingetcreate update` needs an existing package; the first version was submitted by hand with `wingetcreate submit`.

### Point the `latest` tag

The install docs use a fixed download URL keyed by the `latest` git tag (`…/releases/download/latest/fabric-tools.zip`). After publishing a version tag (for example `v0.6.0`), repoint `latest` to the same commit and force-push the tag:

```powershell
git tag -f latest v0.6.0
git push origin refs/tags/latest --force
```

Verify both refs match:

```powershell
git rev-parse latest v0.6.0
```

Anyone who already fetched the old `latest` should re-fetch with `git fetch --tags --force`.

## XMLA roles

Product commands: `fabric-tools semantic-model role list|create|delete|rename|set|filter|ols|member|export|compare|apply`.

- **Backend:** TOM (`Microsoft.AnalysisServices`) is built into the exe by `dotnet/src/FabricTools.Tom`. It needs the Windows Desktop framework, so the CLI and the tests target `net10.0-windows` while Core stays `net10.0`. REST dataset permissions are not RLS role members.
- **Timeouts:** connect 15s (`FABRIC_TOOLS_XMLA_CONNECT_TIMEOUT`), overall 25s (`FABRIC_TOOLS_XMLA_TIMEOUT`). `XmlaWatchdog` runs the call on a background thread and gives up on it when `Connect` hangs. An abandoned call cannot start saving afterwards. Failures include the stage and data source.
- **Personal workspace (My workspace):** XMLA requires the v2 URL `powerbi://api.powerbi.com/v2.0/{tenantId}/home/myworkspace/{UPN|oid}` (not `v1.0/myorg/My workspace`, which hangs in client libraries). It is built from workspace `type: Personal` and the signed-in token claims (object id preferred). The workspace must also have a `capacityId`; without one the command stops up front with `xmla_capacity_required`.
- **Capacity / workspace** must allow **XMLA read/write**
- Members are UPNs or Entra groups; service principals are not valid RLS role members
- Changes are idempotent (`changed: false` when the model already matches); the model is saved once, only when something changed
- TOM tests build models offline (`new Database { Model = new Model() }`) and call `TomRoleChanges.Apply` / `TomRoleClient.Snapshot`; no test may reach real sign-in (pass a fake token, as `SemanticModelRoleFileTests` and the pack runner's role token hook do)
