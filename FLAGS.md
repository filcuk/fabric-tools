# FLAGS.md

Living inventory of public CLI flags and short aliases. Update this file whenever
options change. Check it before introducing a new short letter or long name to
avoid conflicts.

See also [BREAKING.md](BREAKING.md) for migrations and [AGENTS.md](AGENTS.md) for
the short-alias matching rule.

## Short-alias rule

1. A short option letter must match its long option (primary word initial):
   `--origin`→`-o`, `--target`→`-t`, `--filter`→`-f`, `--artifact`→`-a`, etc.
2. A short option never means a different long option.
3. No hidden rename aliases (do not accept removed names as synonyms).
4. Within one command, one short flag maps to exactly one long flag.
5. Update this file in the same change that adds or renames a flag.

## Shared short letters

### `-i` (include / exclude family)

`-i` is shared across different long flags on **different** commands. That is
intentional: those flags are include/exclude (scope) modifiers:

| Long | Short | Scope |
|------|-------|--------|
| `--include-schedules` | `-i` | pipeline / pack |
| `--include-outputs` | `-i` | notebook compare |
| `--independent` | `-i` | report / semantic-model / pack (join opt-out) |
| `--interactive` | `-i` | root wizard entry |

New `-i` usages should stay in this include/exclude pattern. Inspect type filter
is **`--artifact` / `-a`**, not `-i`.

## Core sync endpoints (from → to)

| Long | Short | Meaning | Value shape |
|------|-------|---------|-------------|
| `--origin` | `-o` | Where content comes **from** | Local path **or** remote selector |
| `--target` | `-t` | Where content goes **to** / destination | Local path **or** remote selector (by mode) |
| `--filter` | `-f` | `displayName` substring | Text; inspect always; sync only with `workspaceId:*` |

Local artifact paths are stems: a bare name gets the kind extension automatically
(like `-m etl` → `etl.ftdep`), e.g. `-t .\myApp` → `myApp.OrgApp`, `-t .\ETL` → `ETL.ipynb`.
`-t` / `-o` name the artifact, not a parent dump folder. Explicit kind suffixes are unchanged.

Remote selector shapes: `workspaceId`, `workspaceId:itemId`, `workspaceId:*` (and bare-GUID shorthand
inside a CSV after a qualified `workspace:…` piece). Multiplicity: repeat flags and/or
comma-separated lists. Expand `*` after auth (Fabric `list_items` type filter, or Power BI
list APIs for gen1 / paginated reports); zero matches is an error. Manifests stay concrete
(no `*` / filters in `.ftdep`).

### Mode usage

| Mode | `--origin` / `-o` | `--target` / `-t` |
|------|-------------------|-------------------|
| download | required remote | optional local path, or a folder ending in `\` or `/` (default: remote name in the current folder) |
| deploy | required local path or remote | required remote |
| compare | required local path or remote | required remote |
| delete | not used | required remote |
| run / refresh / status / history / watch | not used | required remote (or `-m` with itemId) |

## Global / common

| Long | Short | Scope | Meaning |
|------|-------|--------|---------|
| `--help` | `-h` | everywhere | Show help |
| `--version` | `-v` | root | Show version |
| `--interactive` | `-i` | root | Guided wizard |
| `--manifest` | `-m` | sync / pack / manifest / run / refresh / status / history / watch cmds | `.ftdep` stem or path |
| `--silent` | `-s` | mutating cmds | Skip confirms |
| `--dry-run` | `-d` | sync / pack / run / refresh | Validate only |
| `--no-wait` | `-w` | run / refresh | Return after the job is accepted; do not wait |
| `--job` | `-j` | watch | Watch only this run id |
| `--limit` | `-l` | history | Most recent runs to list per item (default 10) |
| `--notify` | (none) | run / refresh / watch | Windows notification when finished; not with `--no-wait` |
| `--name` | `-n` | create deploy | Display name |
| `--cells` | `-c` | notebook deploy | 1-based cell indices |
| `--remap` | `-r` | deploy (selected kinds) | GUID map JSON |
| `--publish` | `-p` | dataflow deploy | Apply Changes after deploy |

## Disabled flags

A `/` after the dashes turns an option off without deleting it: `-/t <value>`, `--/target=<value>`, `-/s`, `--/dry-run`. The option and its value are removed before parsing, as if never typed (a spaced CSV value `a, b, c` goes with it). An unknown name after the slash is still a usage error (`No such option: -/x`); tokens after `--` are never touched.

## Inspect

| Long | Short | Meaning |
|------|-------|---------|
| `--target` | `-t` | Workspace or `workspaceId:itemId` |
| `--filter` | `-f` | Case-insensitive `displayName` substring |
| `--artifact` | `-a` | Fabric type filter (`Notebook`, `Workspace`, …); maps to API `type` |

## Kind-specific include/exclude

| Long | Short | Scope |
|------|-------|--------|
| `--include-schedules` | `-i` | pipeline download/deploy/compare; pack |
| `--include-outputs` | `-i` | notebook compare |
| `--independent` | `-i` | report / semantic-model / pack |

## Run / refresh

`notebook run`, `pipeline run`, `dataflow refresh`, `semantic-model refresh`.

| Long | Short | Meaning |
|------|-------|---------|
| `--target` | `-t` | `workspaceId:itemId` or `workspaceId:*` (no `--origin`) |
| `--manifest` | `-m` | Load entries with `itemId`; never rewritten |
| `--filter` | `-f` | `displayName` substring; only with `workspaceId:*` |
| `--silent` | `-s` | Skip confirm |
| `--dry-run` | `-d` | Resolve targets only; start nothing |
| `--no-wait` | `-w` | Return after accept (default waits for completion) |
| `--notify` | (none) | Windows notification when everything has finished; error with `--no-wait` |

`-w` is the short form of `--no-wait` (primary word `wait`); there is no `--wait` flag.

## Run / refresh status, history and watch

`<kind> status`, `<kind> history` and `<kind> watch` for `notebook`, `pipeline`, `dataflow`, `semantic-model`. Read-only.

| Long | Short | Scope | Meaning |
|------|-------|--------|---------|
| `--target` | `-t` | all | `workspaceId:itemId` or `workspaceId:*` (no `--origin`) |
| `--manifest` | `-m` | all | Load entries with `itemId`; never rewritten |
| `--filter` | `-f` | all | `displayName` substring; only with `workspaceId:*` |
| `--limit` | `-l` | history | Most recent runs per item, 1 or more (default 10) |
| `--job` | `-j` | watch | One run id (GUID); needs exactly one target. Default: every run in progress |
| `--notify` | (none) | watch | Windows notification when everything has finished |

`--notify` has no short form: `-n` is `--name`.

## Semantic-model role (RLS members)

| Long | Short | Scope | Meaning |
|------|-------|--------|---------|
| `--target` | `-t` | `semantic-model role …` | `workspaceId:itemId` or `workspaceId:*` |
| `--filter` | `-f` | with `workspaceId:*` | `displayName` substring |
| `--role` | `-r` | `role member add\|remove` | Model role name (not deploy `--remap`) |
| `--member` | (none) | `role member add\|remove` | UPN or Entra group; `-m` stays `--manifest` elsewhere |
| `--silent` | `-s` | mutating / install offer | Skip confirms; no Install-Module prompt |
| `--dry-run` | `-d` | all role cmds | Resolve/plan only; no XMLA mutation |

Windows + SqlServer PSGallery module; XMLA read/write capacity required. The .NET port has TOM built in: no module, and `-s` only skips confirms.

## Removed (do not reintroduce)

| Former | Notes |
|--------|--------|
| `--file` / `-f` (as path) | Paths are `--origin` or `--target` by mode; `-f` is `--filter` only |
| `--item` / `-i` (inspect) | Replaced by `--artifact` / `-a` |
