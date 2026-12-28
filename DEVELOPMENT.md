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

- Projects: `src/FabricTools.Core` (logic), `src/FabricTools.Cli` (System.CommandLine surface only), `src/FabricTools.Tom` (semantic model role members), `tests/FabricTools.Tests` (xUnit, mocked HTTP)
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
dotnet run scripts/cli_map/cli_map.cs    # → dist/cli-map.html (optional output path as first argument)
```

- Reads the live command tree from `CliApp.Build()`, so it always matches the code; open the HTML in a browser
- Explorer: command tree, option table, live command preview (toggle short/long flags) and examples; deep link with `#notebook/deploy`
- Hierarchy: collapsible left-to-right tree of commands down to their options (`#@hier`)
- Flag matrix: every runnable command × every option; Short letters: letter clashes, missing shorts, free letters
- `inconsistencies` toggle (`#…!issues`): highlights and filters to short-letter clashes, missing shorts, shorts not matching the initial, and options most same-verb commands have
- Examples are curated in `scripts/cli_map/cli_map.html`; ones naming an option a command lacks are dropped, other commands get auto examples

## Release

1. Raise `Version` in `dotnet/Directory.Build.props`. `setup update` compares it with the release tag, so it must be higher than the last release.
2. Merge, then tag that commit and push the tag. The tag must be `v` plus the version:

   ```powershell
   git tag v0.8.0
   git push origin v0.8.0
   ```

3. [`.github/workflows/release.yml`](.github/workflows/release.yml) tests and builds that commit, then attaches `fabric-tools.zip` and `fabric-tools.exe` to a **draft** pre-release. If the release already exists, it only replaces the files.
4. Review the notes and publish the draft.
5. Point the `latest` tag at the release (below) and replace the files on the `latest` release too.

Keep attaching both files while Python versions (0.7.0 and older) are in use: their `setup update` only looks for `fabric-tools.exe`.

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

## XMLA role membership

Product commands: `fabric-tools semantic-model role list|member add|member remove`.

- **Backend:** TOM (`Microsoft.AnalysisServices`) is built into the exe by `dotnet/src/FabricTools.Tom`. It needs the Windows Desktop framework, so the CLI and the tests target `net10.0-windows` while Core stays `net10.0`. REST dataset permissions are not RLS role members.
- **Timeouts:** connect 15s (`FABRIC_TOOLS_XMLA_CONNECT_TIMEOUT`), overall 25s (`FABRIC_TOOLS_XMLA_TIMEOUT`). `XmlaWatchdog` runs the call on a background thread and gives up on it when `Connect` hangs. An abandoned call cannot start saving afterwards. Failures include the stage and data source.
- **Personal workspace (My workspace):** XMLA requires the v2 URL `powerbi://api.powerbi.com/v2.0/{tenantId}/home/myworkspace/{UPN|oid}` (not `v1.0/myorg/My workspace`, which hangs in client libraries). It is built from workspace `type: Personal` and the signed-in token claims (object id preferred). The workspace must also have a `capacityId`; without one the command stops up front with `xmla_capacity_required`.
- **Capacity / workspace** must allow **XMLA read/write**
- Members are UPNs or Entra groups; service principals are not valid RLS role members
- Add/remove are idempotent (`changed: false` when already present / absent)
