# AGENTS.md

Guidance for AI agents and contributors working on this repository.

Human contributor setup (build, test, release) is in [DEVELOPMENT.md](DEVELOPMENT.md). End-user CLI docs are in [README.md](README.md). CLI colour and layout design is in [DESIGN.md](DESIGN.md).

## Project goal

`fabric-tools` is a Windows CLI (.NET 10, single `.exe`) for Microsoft Fabric artifacts. Current scope: notebook sync (download/deploy/compare/delete), Dataflow Gen2 sync via Fabric (`dataflow`), Dataflow Gen1 sync via Power BI (`dataflow-gen1`; create-only deploy), DataPipeline sync (`pipeline`), User Data Function sync (`udf`), Environment sync (`environment`), Variable Library sync (`variable-library`), Org App sync (`org-app`), semantic model sync (`semantic-model`; roles, RLS filters, OLS and members via XMLA, imperative or from `*.roles.json` files), report sync (`report`; joins a packable model by default), paginated report sync (`paginated-report`; `.rdl` via Power BI), on-demand run/refresh (`notebook run`, `pipeline run`, `dataflow refresh`, `semantic-model refresh`) with `status` / `history` / `watch` for the same kinds, and read-only `inspect` (list/get workspaces and items).

It replaced a Python CLI (last release 0.7.0). Names starting with `Py` and some odd-looking rules exist to keep its output and file formats; behaviour that differs is listed in [BREAKING.md](BREAKING.md).

## Layout

- `dotnet/src/FabricTools.Cli/` — **System.CommandLine surface only** (parse options → call Core)
  - `Program.cs`, `CliApp.cs` — entry point, root command, command registration, usage errors
  - `InteractiveMode.cs` — starts the wizard
  - `Commands/` — one file per group: kind sync (`<Kind>Command`), `InspectCommand`, `PackCommand`, `ManifestCommand`, `EnvCommand`, `SetupCommand`, hidden `DebugCommand`
    - `SyncOptions.cs` — shared help strings + option factories (`Origin`, `Target`, `Manifest`, `Silent`, `DryRun`, `Name`, `Remap`, `Filter`, …)
    - `ItemJobCommand.cs` — shared by the run / refresh / status / history / watch subcommands
  - `Help/` — `HelpRenderer` (panels, `WithShortHelp`, shown defaults), `HelpProse` (help highlighting, `[metavar]` spans)
- `dotnet/src/FabricTools.Core/` — everything else; targets plain `net10.0`, Windows-only code sits behind interfaces in `Platform/`
  - `Sync/` — **orchestration API** shared by CLI, interactive and pack
    - `SyncOrchestrator.cs` — `KindSpec<TClient>`, `SyncRequest`, `RunSyncCommand` (shared download/deploy/compare/delete/dry-run skeleton; returns the exit code, helpers throw `SyncExitException`)
    - `SyncCommon.cs` — auth/readonly exits, input resolving, `workspaceId:*` expansion, remap pairing, manifest rewrite, result printing
    - `Kinds/<Kind>Sync.cs` — thin facades that build a `KindSpec` (exceptions: `SemanticModelRoleSync` = one-change role commands and `SemanticModelRoleFileSync` = roles file export / compare / apply, both custom XMLA runners)
    - `ItemJobRunner.cs` + `Kinds/ItemJobSpecs.cs` — run / refresh (remote-only: delete-style targets, confirm, start, wait or `--no-wait`)
    - `ItemJobTargets.cs` = shared target resolving and error handling; `ItemJobHistory.cs` = `status` / `history`; `ItemJobWatch.cs` = `watch` (same wait loop as run / refresh, `ItemJobRunner.RunSteps`); `ItemJobRun.cs` = one run, normalized from Fabric or Power BI
    - `PackRunner.cs` — `pack`: validates the whole pack, then runs ordered kind groups; created ids are saved after each deploy group
    - `KindRunners.cs` — kind name → runner (pack, interactive)
    - Fabric kinds: `FabricConfirm` (download paths, prompts), `FabricDryRun`, `TextCompare`, `RemoteChecks`; Power BI-only kinds: `PowerBiItemKind`, `PowerBiNames`, `PowerBiConfirm`, `PowerBiDryRun`, `PowerBiCompare`
    - `CompareTable`, `ConfirmText`, `ItemNames` (remote name lookups), `OpResult`, `CompareResult`
  - `Kinds/<Kind>/` — per-kind domain: `<Kind>Definition` (pack/unpack, local validation), `<Kind>Ops` (download/create/overwrite/delete); `FabricItemKind.cs` = labels and shared item API helpers
    - `Notebook/` also has `NotebookCells` (selective merge), `NotebookDiff` (cell-level diff in nbdime's format), `NotebookValidate`, `NotebookConfirm`, `NotebookCompare`
    - `Pipeline/PipelineProgress` = activity progress for the spinner; `Report/` also has `ReportCompare`, `ReportConfirm`; `SemanticModel/SemanticModelConfirm` = bound-report impact list
    - `Environments/` is plural so it never shadows `System.Environment`
  - `Clients/` — `FabricClient` (REST + LRO polling), `PowerBiClient`, `RestTransport`, `ServiceEndpoints` (`FABRIC_TOOLS_ENDPOINT`, resolved once, loopback only); synchronous, return `System.Text.Json.Nodes`
  - `Auth/` — Azure.Identity chain (service principal, timed WAM broker, browser, device code; persistent cache, `msal-auth-record.json`)
  - `Parsing/` — `EndpointParser` (polymorphic `--origin` / `--target`), `SelectorPath` + `SelectorSlugs` (URL / path selectors), `Target`, `WorkItem`, `RemoteExpand`, `LocalPaths`
  - `Definitions/` — `DefinitionParts` (folder ↔ InlineBase64 parts), `GuidMap` (`--remap`), `PartText`
  - `Manifests/` — `.ftdep` schema v3 `Manifest`, `ManifestCommands` (`manifest inspect|list|delete|move`)
  - `Xmla/` — `RoleSpec` + `RoleJson` (roles, permissions, filters, OLS, members; JSON shape), `RoleChange` (one record per change), `RolePlan` (file vs model diff), addresses, preflight, `XmlaWatchdog` (hard limits), `IXmlaRoleClient`
  - `Setup/` — `Installer`, `HelperScript` (PowerShell that waits for this process to exit), `UpdateCheck` (GitHub Releases, zip or exe download), `BackgroundUpdateCheck` (once a day, started only from `CliApp.Run`), `SetupCommands`
  - `Interactive/` — `Wizard` (steps, summary, `.ftdep` save; only builds a request), `ConsoleWizardPrompts`
  - `Inspect/InspectRunner.cs` — `inspect` lists / details (never wrapped)
  - `Ui/` — `Palette`, `Echo`, `Tables`, `Panels`, `Prose`, `Prompts`, `ActivityStatus` (spinner), `Banner`, `InterruptScope` (Ctrl+C as a `CancellationToken`)
  - `Display/DisplayFormat.cs` — informational GUIDs / paths (`FormatItemRef` → `Name (shortid)`); length from `FABRIC_TOOLS_GUID_LENGTH`
  - `Compat/` — Python-compatible text, JSON, path, repr and difflib behaviour; output and files depend on it byte for byte
  - `ReadOnlyGuard.cs` (`FABRIC_TOOLS_READONLY`), `EnvInfo.cs` (`env list` / `set` / `unset` catalog), `ExitCodes.cs`
- `dotnet/src/FabricTools.Tom/` — `TomRoleClient`, the TOM implementation of `IXmlaRoleClient` (`TomRoleChanges` applies `RoleChange`s to a `Model`); needs the Windows Desktop framework, so it, the CLI and the tests target `net10.0-windows`
- `dotnet/tests/FabricTools.Tests/` — xUnit tests
- `dotnet/spikes/XmlaSpike/` — TOM single-file proof of concept (not in the solution)
- `fixtures/` — golden data asserted by `GoldenFixtureTests` and others; edit by hand after an intended behaviour change
- `scripts/build_exe.ps1` — single-file publish → `dist/fabric-tools.exe` and `dist/fabric-tools.zip`
- `scripts/cli_map/` — `cli_map.cs` fills the `cli_map.html` template from `CliApp.Build()` → `dist/cli-map.html` + `dist/cli-map.json` (flag inventory); published to GitHub Pages from main (`.github/workflows/pages.yml`)

## Conventions

- .NET 10, C#; CLI: System.CommandLine; output: Spectre.Console; auth: Azure.Identity (+ Broker for WAM)
- Warnings are errors; format with `dotnet format`; package versions live in `dotnet/Directory.Packages.props`
- Prefer small, focused types over large catch-all files
- **The CLI project never owns business flow** — `Commands/*` only parse options and call Core
- **Three frontends, one orchestration API** — CLI, interactive and pack all call the same kind runners
- CLI colours / aligned tables: use `Ui.Palette` styles; do not invent new colours without updating [DESIGN.md](DESIGN.md)
- Tests: HTTP through `MockHttp`, console through `ConsoleScope`, files in `TempDir`, environment through the `getEnv` delegate. Setup tests must inject `IUserPathStore` and `SetupPaths`, never the real PATH or `%LOCALAPPDATA%`
- Do not commit secrets, `.env`, or built `dist/` artifacts
- Plan execution: complete one plan step, stop for user review/commit, wait for `continue`
- **Short-alias matching:** a short option letter must match its long option; never reuse a short letter for a different long name; no hidden rename aliases. Follow [FLAGS.md](FLAGS.md); before adding/changing flags, regenerate the CLI map (`dotnet run scripts/cli_map/cli_map.cs`) and check its Short letters view or `dist/cli-map.json`. Intended shared letters go in FLAGS.md and the map's `ALLOWED_SHARED`. Breaking migrations go in [BREAKING.md](BREAKING.md).

## Add a kind checklist

When adding a new syncable Fabric / Power BI artifact kind, wire it end-to-end in this order (paths under `dotnet/src/FabricTools.Core/` unless noted):

1. **Domain** — `Kinds/<Kind>/` with `<Kind>Definition` (pack/unpack + local validate) and `<Kind>Ops` (download/create/overwrite/delete batches). Prefer Fabric Git-style folders unless the service only exposes another format (e.g. Gen1 `model.json`, paginated `.rdl`).
2. **Confirm + validate** — reuse `FabricConfirm` / `FabricDryRun` / `TextCompare` (or the `PowerBi*` versions); name every known affected object unless `-s`. Cascade / shared-consumer wording must follow the Fabric delete-cascade rule.
3. **KindSpec** — `Sync/Kinds/<Kind>Sync.cs` builds a `KindSpec` and calls `SyncOrchestrator.RunSyncCommand`. Put kind-specific flags on the facade / `SyncRequest` / hooks — do not fork the orchestrator control flow. If downloads are written as a single file, add the extension to `SingleFileExtensions`.
4. **Resolve / expand** — extend `SyncCommon.ListItemsFnForKind` / `KindExpandLabels` when `workspaceId:*` applies.
5. **Pack** — add the kind to `ManifestKinds` and `KindRunners`; update `Manifest.KindRank` when deploy order matters.
6. **CLI** — thin `Commands/<Kind>Command.cs` in the CLI project using `SyncOptions` factories; register it in `CliApp.cs`.
7. **Interactive** — tool choice + mode branches in `Interactive/Wizard.cs`.
8. **Docs + tests** — check new short/long options against [FLAGS.md](FLAGS.md) and the CLI map; document the kind in [README.md](README.md) and this file; add tests (help, dry-run, ops/compare).

## CLI contract

### Shared

- **From → to:** `--origin` / `-o` is where content comes from (local path **or** remote selector). `--target` / `-t` is where it goes / the destination (local path **or** remote selector, by mode). Repeatable or comma-separated (spaces after commas OK). Overwrite CSV is one workspace per flag value (bare artifact GUIDs inherit that workspace; use separate flags for other workspaces). Create CSV may list multiple workspaces.
- **Remote selectors:** `workspaceId`, `workspaceId:itemId`, or `workspaceId:*` (all items of the command’s kind in that workspace). Bare item GUID shorthand still works inside a CSV after a qualified piece.
- **Link selectors** (`Parsing/SelectorPath`): `ws/<type>/item`, `ws/`, portal links (`…/groups/ws/<type>/item…`) and REST links (`…/v1/workspaces/…`, `…/v1.0/myorg/groups/…`) mean the same as `ws:item` / `ws`. A bare path must be exactly `ws/<type>/item` or `ws/` (other paths with GUID folders stay local); with a host or a `groups/` / `workspaces/` prefix, query, fragment and trailing segments are ignored. Unparsable `http(s)://` values are errors. `<type>` is checked against the command kind (`Parsing/SelectorSlugs`; `items` fits any kind): a known type of another kind errors, an unknown one warns once before sign-in. `inspect` does not check it. Links are never stored: manifests save `ws:item`.
- **`--filter` / `-f`:** case-insensitive `displayName` substring; **only** valid when at least one remote uses `workspaceId:*` (applied to every `*` side in the invocation). Zero matches → error. Not stored in manifests (`*` / filters rejected in `.ftdep`; expand before save).
- **Download:** `-o <workspaceId:artifactId|workspaceId:*>` required; optional `-t <local path>` (defaults to remote display name + kind extension). Local bare stems also get the kind extension (e.g. `myApp` → `myApp.OrgApp`, `ETL` → `ETL.ipynb`); `-t` names the artifact, unless it is a folder: `.`, `..`, a drive root, or a path ending in `\` / `/` puts the remote name inside it (a path that already names the kind, like `etl.Notebook\`, stays the artifact). Several origins may share one folder; duplicate names get ` (2)`. Manifest `file` always names the artifact. Dry-run treats the local path as a destination (`will be created` / `will be overwritten`).
- **Deploy / compare:** one side local path and one side remote (either flag order; roles inferred from type), or remote-to-remote with `-o` source → `-t` destination (`workspaceId:*` expands to overwrites, never create). Local bare stems get the same kind-extension append as download `-t`. Deploy may broadcast one local/remote source to N remotes; compare is 1:1 (unequal post-expand counts fail).
- **Delete:** `-t` workspace:artifact or `workspaceId:*` only (no `--origin`); optional `-m` load when entries have `itemId` (manifest not rewritten after delete).
- Manifests: `--manifest` / `-m` stem → `.ftdep` (e.g. `etl` / `.\etl` → `etl.ftdep`); alone loads pairs; on success or successful dry-run rewrites when content changed (create execute backfills `itemId`; identical content is left alone with no “Wrote manifest” line). **Schema v3 only** (`kind: "pack"`; each entry has its own `kind`; schemaVersion 1/2 unsupported). Entry `file` and pack/entry `remap` paths are stored relative to the `.ftdep` folder (`../` allowed; absolute only across drives; absolute paths still load and are rewritten relative on the next save). Optional pack-level and per-entry `remap` path refs to GUID map JSON; CLI `--remap` / `-r` overrides for that run. Optional per-entry `parameters` object (notebook / pipeline entries only; strings, numbers, booleans, plus arrays / objects for pipelines) for `run -m`; kept when sync rewrites the file. Optional `prune` / `includeMembers` booleans (`semantic-model-role` entries only; written only when true). Homogeneous packs work with kind-specific commands; mixed packs use `pack download|deploy|compare|delete`. Deploy order starts semantic-model → semantic-model-role → report → variable-library → environment, then consumers and other kinds; delete reverses kind groups. `manifest inspect` one-line summaries in cwd; `manifest inspect -m` dumps one file, or one-line summaries when `-m` is a folder; `manifest list` filenames only; `manifest delete` / `move` local `.ftdep` files (confirm unless `-s`). Interactive may offer save after execute or dry-run (optional pack-level remap path).
- Flags: `--silent` / `-s`, `--dry-run` / `-d` (see [FLAGS.md](FLAGS.md))
- Disabled flags: `-/t value` / `--/target=value` / `-/s` are dropped with their value before parsing (`DisabledOptions.Strip` in the CLI project, after the CSV rejoin); value arity is looked up on the current subcommand path; unknown names stay and fail as `No such option`; nothing after `--` is touched
- Auth: interactive default; Windows WAM silent reuse, then interactive WAM (skipped in IDE/non-TTY, otherwise 45s timeout) then browser then device code; service principal via `AZURE_TENANT_ID` / `AZURE_CLIENT_ID` / `AZURE_CLIENT_SECRET` (not supported for `udf`)
- Local emulator: `FABRIC_TOOLS_ENDPOINT` (loopback `http`/`https` only; invalid → user error before any request, except `env` / `setup` / `manifest`) redirects Fabric `{ep}/v1`, Power BI `{ep}/v1.0/myorg` and XMLA `{ep}/xmla/{workspaceId}`, skips the Azure credential chain (SP vars ignored) and sends a fake bearer token (`FABRIC_TOOLS_TOKEN`, only with the endpoint). Explicit client `base_url` / `get_token` args win. Shown in `env list` and change prompts
- Read-only (agents): `FABRIC_TOOLS_READONLY=1` refuses deploy/delete execute, run/refresh execute, semantic-model role changes and `role apply` execute, and `setup install` / `setup update` (install) / `setup uninstall` / `setup clean`. Allows download, compare, `inspect`, `manifest inspect` / `list` / `delete` / `move`, `--dry-run`, `semantic-model role list` / `export` / `compare`, `setup status`, `setup update --check`. `--silent` does not override.
- Env report: `fabric-tools env list` lists supported env vars (`FABRIC_TOOLS_*`, `AZURE_*`) and current process values (`AZURE_CLIENT_SECRET` redacted). `env set` / `env unset` persist catalogued names in the Windows user environment (new terminal needed for other shells; secret values never echoed). Allowed under read-only.
- Informational IDs: success / error / confirm / dry-run / spinner lines name items as `Name (shortid)` — first 7 GUID characters, no workspace GUID — and show local paths relative to cwd (absolute outside it). `FABRIC_TOOLS_GUID_LENGTH` sets the length (`full` / `0` / `36` for whole GUIDs; invalid values fall back to 7). Command results keep full GUIDs: `inspect` list/get, compare `TARGET`, `manifest inspect` selectors, `role list` JSON, and the cyan `GUID: <workspaceId>:<itemId>` create echo. See [DESIGN.md](DESIGN.md).
- Setup (Windows): `setup install` / `setup update` / `setup update --check` / `setup status` / `setup clean` / `setup uninstall`. Background update notice at most once per local day (opt out: `FABRIC_TOOLS_DISABLE_UPDATE_CHECK=1`). `setup install` copies the running exe; `setup update` downloads the release `fabric-tools.zip` (or a bare `fabric-tools.exe`) and deferred-installs into `%LOCALAPPDATA%\fabric-tools\app` (needs the release exe, not a development build; install dir is prepended on user PATH). `setup status` uses the same key/value layout as inspect get (dim right-aligned keys, no colons; see [DESIGN.md](DESIGN.md)); it shows a Version row (installed PE version when available) and runs an async GitHub update check (yellow `installed < latest` when behind). When the running exe is a winget install (`Setup/WingetInstall`: under `WinGet\Packages\filcuk.fabric-tools_*`), `setup install` / `update` / `uninstall` refuse with a `winget upgrade` / `winget uninstall` hint, `setup status` shows `installed (winget)`, and the update notice suggests `winget upgrade filcuk.fabric-tools`. Releases reach winget through `.github/workflows/winget.yml` (see [DEVELOPMENT.md](DEVELOPMENT.md)).

### Inspect (`inspect`)

- Read-only Fabric Core browse: `inspect workspace list|get`, `inspect item list|get` (not local `manifest inspect`)
- `--target` / `-t`: workspace GUID for workspace get / item list; `workspaceId:itemId` for item get
- `--filter` / `-f`: case-insensitive `displayName` substring
- `--artifact` / `-a`: Fabric type filter — workspace types (`Personal`, `Workspace`, `AdminWorkspace`) or item types (`Notebook`, `Dataflow`, …); inspect-scoped (not root `--interactive`)
- List: aligned columns with header row (Rich: name default, other columns dim; headers blue). Workspace: `NAME ID TYPE CAPACITY DOMAIN`. Item: `NAME TARGET TYPE` (`TARGET` = `workspaceId:itemId`). Get: aligned key/value columns (dim **right-aligned** keys, left-aligned default values; no colons)
- Item list passes `--artifact` through to the Fabric `type` query param; name filter is client-side
- Scope is what the signed-in principal can access (Personal / My workspace included for user auth; typically not for service principal)

### Run / refresh

- Commands: `notebook run`, `pipeline run`, `dataflow refresh`, `semantic-model refresh`. Remote-only; separate from sync (`ItemJobRunner`, not `SyncOrchestrator` / `CommandMode`)
- Targets like delete: `-t` `workspaceId:itemId` / `workspaceId:*` + `-f`, or `-m` entries with `itemId` (manifest never rewritten); no `--origin`. Target item type must match the command (e.g. `DataPipeline` for `pipeline run`)
- `--parameter` / `-p` (`notebook run`, `pipeline run`; via `ItemJobSpec.Parameters`): repeatable `name[:type]=value` (split at the first `=`, type after the last `:` of the name; `string` default, `int`, `float`, `bool`; never CSV-split). Parsed in `Sync/ItemJobParameters.cs` before sign-in; bad value, unknown type or duplicate name → user error. Built per target before dry-run / confirm, so nothing starts when one does not fit (prefixed with the target). With `-m` (and no `-t`), each entry's `parameters` apply to its target (`ItemJobParameters.FromManifest`: numbers → `int` / `float`, booleans → `bool`), and `-p` replaces same-named ones; otherwise `-p` applies to every target. Shown as ` · parameters: a=1, b=x` on confirm and dry-run lines. Jobs without a builder reject it
- Confirm (unless `-s`) names every target; `--dry-run` / `-d` prints `[dry-run] would …` lines and starts nothing; `FABRIC_TOOLS_READONLY` blocks execute
- Waits for completion by default: one Info panel (`Skip waiting with --no-wait / -w.`), then a spinner per target (`n of m ·` prefix when several). `--no-wait` / `-w` prints `… started <item> in <workspace> · job <id>` and returns
- Targets run sequentially; each failure gets an Error panel, the rest still run, exit `2` if any failed. Ctrl+C while waiting prints a Warning that the job continues in the service (with its id)
- Fabric kinds use Job Scheduler `POST .../items/{id}/jobs/{jobType}/instances` and poll the job instance (`Completed` / `Failed` / `Cancelled` / `Deduped`); semantic model uses Power BI dataset refresh (see kind sections)
- `<kind> status` (latest run per item) and `<kind> history` (`--limit` / `-l`, default 10, per item): same targets, read-only (allowed under `FABRIC_TOOLS_READONLY`), no confirm. Columns `NAME STATUS TYPE TRIGGER STARTED DURATION JOB`, then `TARGET` (status) and `ERROR` (when any row has one); full ids, local times, never wrapped. An item without runs shows `never run`. Exit `0` whatever the runs' outcome, `2` when a lookup failed (the rest still print)
- `<kind> watch`: waits for every run in progress of each target, or for `--job` / `-j` `<id>` (GUID, exactly one target; a finished run reports its result at once). Read-only, never starts a job. Nothing in progress → Warning, exit `0`; unknown id → error, exit `1`; exit `2` if any watched run failed. After `--no-wait`, run / refresh prints the matching `watch` command (dim, stderr)
- `--notify` (run / refresh / `watch`, no short form): one Windows notification after all jobs end, also when contact or sign-in is lost; not on Ctrl+C or when nothing was in progress; rejected with `--no-wait`. `Platform/DesktopNotifier.cs` uses a temporary notification-area icon, so the process stays about 5 seconds and the notification is gone afterwards. Failure to show never changes the exit code. Tests must pass an `IDesktopNotifier`
- History sources: Fabric `GET .../items/{id}/jobs/instances` (all job types; about 100 completed runs kept per item), Power BI `GET .../datasets/{id}/refreshes` (needs write permission on the model; `Unknown` without an end time shows as `InProgress`). Neither documents its order, so runs are sorted by start time
- No notebook session config, enhanced refresh, cancel, pack, or interactive support yet

### Notebooks

- Formats: `.ipynb` or Fabric Git `.Notebook` folder
- Deploy: create or overwrite; overwrite may use `--cells` / `-c` (1-based, single local `.ipynb` only)
- Full `.ipynb` overwrite: merge omitted `metadata.dependencies` (`lakehouse`, `environment`) from remote before `updateDefinition`
- Origin overwrite: strip origin `lakehouse`/`environment`, then preserve each target’s dependency metadata
- Deploy `--remap` / `-r`: rewrite source→target GUIDs in definition text before create/update (skips `.platform`); overwrite preserve of lakehouse/environment still runs after remap
- Delete: Fabric soft delete (`DELETE .../notebooks/{id}`)
- Run: `notebook run` → Job Scheduler `RunNotebook` with `--parameter` / `-p` sent as `executionData.parameters` `{name: {value, type}}` (no session config yet)

### Dataflow Gen2 (`dataflow`)

- Format: Fabric Git-style `*.Dataflow` folder (`queryMetadata.json`, `mashup.pq`; optional `.platform`, `*.mdf`)
- API: Fabric Items / Dataflow (`api.fabric.microsoft.com`), item type `Dataflow` (same Fabric auth as notebooks)
- Deploy: create or overwrite (`updateDefinition`; `updateMetadata=true` when `.platform` is present)
- Compare: multi-part unified diff (JSON parts pretty-printed with `sort_keys`; mashup as text)
- Delete: Fabric soft delete (`DELETE .../dataflows/{id}`)
- Connection IDs / lakehouse GUIDs in mashup and metadata are environment-specific; use deploy `--remap` / `-r` to rewrite source→target GUIDs in memory (skips `.platform`)
- Deploy alone does not publish; opt-in `--publish` / `-p` runs Fabric Apply Changes after each successful create/update (prepare for refresh; same preparation as UI Save). User identity only (not service principal)
- Refresh: `dataflow refresh` → Job Scheduler `Refresh` with `executionData.executeOption = ApplyChangesIfNeeded`, so the latest saved definition is refreshed even without deploy `--publish`. `--publish` prepares only; it never refreshes data
- Deploy `--remap` / `-r`: JSON object of GUID→GUID; one file may broadcast to all targets, or pair 1:1 with targets (not on download/compare/delete)

### Dataflow Gen1

- Format: CDM `model.json`
- API: Power BI (`api.powerbi.com`), not Fabric Items (Gen1 is not listed by Fabric Dataflow APIs)
- Deploy: **create only** (workspace targets); import strips entity `partitions`; `nameConflict=Abort`
- Compare: normalized JSON unified diff (partitions ignored)
- Delete: Power BI `DELETE .../dataflows/{id}`
- After create, credentials/connections must be configured in the service (not in JSON)

### DataPipeline (`pipeline`)

- Format: Fabric Git-style `*.DataPipeline` folder (`pipeline-content.json` required; optional `.platform`, `.schedules`)
- API: Fabric DataPipeline (`/workspaces/{ws}/dataPipelines/...` + create via `/items` with type `DataPipeline`), same Fabric auth as notebooks
- Deploy: create or overwrite (`updateDefinition`; `updateMetadata=true` when `.platform` is present); default is pipeline-only (omit source `.schedules`); overwrite without `--include-schedules` reattaches each target's existing `.schedules`
- Compare: normalized JSON unified diff of `pipeline-content.json` by default; `.schedules` when `--include-schedules` (`.platform` always excluded)
- `--include-schedules` / `-i` on download/deploy/compare: sync `.schedules` (download writes them; default download also removes a leftover local `.schedules`)
- Delete: Fabric soft delete (`DELETE .../dataPipelines/{id}`)
- Run: `pipeline run` → Job Scheduler `Pipeline`. `--parameter` / `-p` values are typed from the target's declared `properties.parameters` (`Kinds/Pipeline/PipelineParameters.cs`; one `getDefinition` per target, also on dry-run): `String` / `SecureString`, `Int`, `Float`, `Bool`, `Array` / `Object` (JSON value); unknown name, bad value or a `:type` that differs from the declaration (`int` fits `Float`) → user error; unknown declared types are sent as text. While waiting, the spinner shows activity progress (`pipeline: running (Name) · 3/12 Copy1…`): total = unique top-level activities from `getDefinition` (read once); count = those with a run; label = latest in-progress activity at any depth (`queryactivityruns` each poll). Lookup failures fall back to the plain spinner and never fail the run
- Activity references (notebook / lakehouse / connection GUIDs) are environment-specific; use deploy `--remap` / `-r` to rewrite source→target GUIDs in memory before create/update (skips `.platform`; local folders unchanged)
- Deploy `--remap` / `-r`: JSON object of GUID→GUID; one file may broadcast to all targets, or pair 1:1 with targets (not on download/compare/delete)

### User Data Functions (`udf`)

- Format: Fabric Git-style `*.UserDataFunction` folder (`definition.json`, `function_app.py`, `resources/functions.json`; optional `.platform`, `privateLibraries/*.whl`). Pack also accepts Git aliases `definitions.json` / `function-app.py` and normalizes to REST paths.
- API: Fabric UserDataFunction (`/workspaces/{ws}/userDataFunctions/...`), same Fabric auth scope as notebooks
- Auth: **user identity only** — service principal is rejected up front (`UdfOps`)
- Deploy: create or overwrite; overwrite preserves target `connectedDataSources` (origin overwrite strips origin connections first, then applies each target’s)
- Deploy `--remap` / `-r`: rewrite source→target GUIDs in definition text before create/update (skips `.platform` / `.whl`); overwrite `connectedDataSources` preserve still runs after remap
- Compare: multi-part unified diff (JSON pretty-printed; `.whl` parts reported as `<binary N bytes>`)
- Delete: Fabric soft delete (`DELETE .../userDataFunctions/{id}`)

### Org Apps (`org-app`)

- Format: Fabric Git-style `*.OrgApp` folder (`definition.json` required; optional `.platform`)
- API: Fabric Org App (`/workspaces/{ws}/orgApps/...` + create via `/items` with type `OrgApp`)
- Deploy: create or overwrite (`updateDefinition`; `updateMetadata=true` when `.platform` is present)
- Compare: normalized JSON unified diff of `definition.json`
- Delete: Fabric soft delete (`DELETE .../orgApps/{id}`)
- No GUID remap or publish option

### Variable Libraries (`variable-library`)

- Format: Fabric Git-style `*.VariableLibrary` folder with required `variables.json` and `settings.json`; optional `valueSets/*.json` and `.platform`. Legacy `valueSet/` input is accepted and normalized to `valueSets/`.
- API: Fabric Variable Library (`/workspaces/{ws}/variableLibraries/...` + create via `/items` with type `VariableLibrary`)
- Deploy: create or overwrite (`updateDefinition`; `updateMetadata=true` when `.platform` is present)
- Compare: stable multi-part JSON diff; `.platform` excluded and JSON keys sorted
- Delete: Fabric soft delete (`DELETE .../variableLibraries/{id}`)
- No GUID remap or publish option. Variable Library is the service-native promotion path for values; `--remap` remains for GUID rewriting in other item definitions. Sync does not bind or apply library values to pipelines or notebooks automatically.

### Environments (`environment`)

- Format: Fabric Git-style `*.Environment` folder with one or more definition files under `Libraries/`, `Setting/Sparkcompute.yml`, or `.platform`
- API: Fabric Environment (`/workspaces/{ws}/environments/...` + create via `/items` with type `Environment`)
- Deploy: create or overwrite (`updateDefinition`; `updateMetadata=true` when `.platform` is present)
- Compare: stable multi-part diff; `.platform` excluded, text normalized, binary libraries shown as `<binary N bytes>`
- Delete: Fabric soft delete (`DELETE .../environments/{id}`)
- No GUID remap or publish option. Definition sync updates staging content only; it does not publish. Users may still need `POST .../environments/{id}/staging/publish?beta=false` (or the Fabric UI) after deploy for changes to become effective.

### Semantic models (`semantic-model`)

- Format: Fabric Git-style `*.SemanticModel` folder (`definition.pbism` required; TMDL `definition/` **or** TMSL `model.bim`, not both)
- API: Fabric SemanticModel (`/workspaces/{ws}/semanticModels/...` + create via `/items` with type `SemanticModel`)
- Deploy: create or overwrite (`updateDefinition`; `updateMetadata=true` when `.platform` is present); `--exclude-report` / `-e` reserved for future thick `.pbix` (`skipReport`); no-op for folders
- Compare: multi-part unified diff (relative paths; JSON/`.pbism`/`.bim` pretty-printed)
- Delete: Fabric soft delete; service also removes dependent reports — confirm lists known consumers in the workspace (Power BI report list, best-effort); **no** `--exclude-report` (cascade cannot be opted out)
- Overwrite confirm lists other reports bound to the model (best-effort)
- Refresh: `semantic-model refresh` → Power BI `POST .../groups/{ws}/datasets/{id}/refreshes` (standard refresh, `notifyOption=NoNotification`; not enhanced); waits by matching the refresh history entry by request id (`Unknown` = in progress)
- Roles (`semantic-model role …`): Windows-only; built-in TOM over XMLA; capacity needs XMLA read/write; personal (My) workspace uses XMLA v2 URL from token claims and requires a non-null `capacityId` (preflight `xmla_capacity_required`); staged spinner (`connecting via XMLA` → `loading model` → `applying role changes` / save); hard connect watchdog + timeouts via `FABRIC_TOOLS_XMLA_TIMEOUT` (25s) / `FABRIC_TOOLS_XMLA_CONNECT_TIMEOUT` (15s); failures include stage; `FABRIC_TOOLS_READONLY` blocks changes and `apply` execute (dry-run allowed)
  - One change per command, `-t` / `workspaceId:*` / `-f`, `--role` / `-r`: `list`, `create` (`--description`, `--permission` `None|Read|ReadRefresh|Refresh|Administrator`, default `Read`), `delete` (missing role = no-op), `rename` (`--name` / `-n`), `set` (`--description` and/or `--permission`), `filter set|clear` (`--table`, `--expression`), `ols set|clear` (`--table`, optional `--column`, `--access none|read`), `member add|remove` (`--member`). Names match case-insensitively; one `SaveChanges` per model, only when something changed. Confirm lists every change on every model unless `-s`
  - Roles files (`*.roles.json`, `{"roles": [...]}`, same shape as `role list`): `export` (`-o` models → `-t` path, default `<model>.roles.json`), `compare` (file or model `-o` vs `-t` models; compare exit codes), `apply` (`-o` file or model → `-t` models, may broadcast). `RolePlan.Diff` changes only what the source lists; `--prune` deletes roles missing from it; members are left alone unless `--include-members` / `-i` and the source has `members`. Dry-run of apply reads and prints planned changes; export dry-run does not connect
  - `-m` on `export` / `compare` / `apply`: alone loads `semantic-model-role` entries (`itemId` required; export needs `file`), with `-o` / `-t` saves them. Pack download / deploy / compare = export / apply / compare; pack delete skips role entries (roles go with their model). The entry's `itemId` must already exist (a model created earlier in the same pack is not resolved)
  - Model definitions can also hold roles (TMDL `definition/roles/`), so `semantic-model deploy` may replace them; apply the roles file afterwards (pack order does)

### Reports (`report`)

- Format: Fabric Git-style `*.Report` folder (`definition.pbir` required; PBIR `definition/` **or** PBIR-Legacy `report.json`) or Power BI `.pbix`
- API: Fabric Report Items for folders; Power BI Import/Export for `.pbix`
- Join by default when a packable model is present (sibling / `byPath` `.SemanticModel`, or thick `.pbix` / `IncludeModel`); thin/live-connect → report only
- Opt-out: `--exclude-model` / `-e` on download/deploy/compare (not delete; also on `pack`). Thick `.pbix` + `--exclude-model` → error
- Deploy joined folders: create/update model, rewrite `definition.pbir` to `byConnection`, then report
- Folder download writes a sibling `{stem}.pbip` Power BI Desktop shortcut (not a definition part; not packed). Joined download with a successful model download rewrites local `definition.pbir` to `byPath` (`../{stem}.SemanticModel`) so Desktop opens the local model; otherwise the service bind is kept
- Compare: folders/origins only (reject `.pbix`); a local `byPath` bind is treated as equal to the remote `byConnection` bind
- Delete: report only; confirm notes orphan upstream model when known

### Paginated reports (`paginated-report`)

- Format: Power BI Report Builder ``.rdl`` (XML with root `Report`)
- API: Power BI (`api.powerbi.com`) — Fabric Items does **not** expose Get/Update Definition for `PaginatedReport`
- Download: `GET .../reports/{id}/Export` → `.rdl` (rejects `reportType` other than `PaginatedReport`)
- Deploy: create or overwrite via Imports (`nameConflict=Abort` / `Overwrite`); overwrite keys by remote display name (fetched from Get Report); `--name` / `-n` for create only
- Compare: newline-normalized unified text diff of RDL
- Delete: Power BI `DELETE .../reports/{id}`
- After deploy, datasources/credentials must be configured in the service (not in the RDL sync)

## Commands agents should know

See [DEVELOPMENT.md](DEVELOPMENT.md) for build and release steps.

```powershell
# from dotnet/
dotnet build
dotnet test
dotnet format --verify-no-changes
dotnet run --project src/FabricTools.Cli -- --help
dotnet run --project src/FabricTools.Cli -- notebook --help
dotnet run --project src/FabricTools.Cli -- debug color     # also: debug banner, debug spinner

# from the repo root
powershell -ExecutionPolicy Bypass -File .\scripts\build_exe.ps1
```

Do not commit `dist/`.
