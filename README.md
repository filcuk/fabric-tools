# <img src="res/app.svg" alt="" width="40" height="40" align="left"> Fabric Tools

_CLI for working with Microsoft Fabric artifacts._  
![Platform](https://img.shields.io/badge/platform-Windows-blue) [![GitHub Issues](https://img.shields.io/github/issues/filcuk/fabric-tools)](https://github.com/filcuk/fabric-tools/issues) [![GitHub Release](https://img.shields.io/github/v/release/filcuk/fabric-tools?include_prereleases)](https://github.com/filcuk/fabric-tools/releases)

![Demo](res/readme/demo.avif)

Have you ever wanted to:

- Work in your preferred IDE
- Push and compare code without using git
- Quickly update specific notebook cells
- Deploy items across multiple workspaces simultaneously
- Efficiently back up or remove large numbers of items
- And a lot more...

[fabric-tools](https://github.com/filcuk/fabric-tools/) is made for ~~lazy~~ _efficient_ developers, intended to _streamline daily tasks_ across Fabric, avoiding clunky online editors and slow deployment pipelines.  

> [!CAUTION]
> This is in early development. Functionality may change, flags may change.  
> Review [BREAKING.md](BREAKING.md) or release notes carefuly on every update.  

## Quick start

1. Install with [winget](https://learn.microsoft.com/windows/package-manager/winget/), then open a new terminal:

  ```powershell
  winget install filcuk.fabric-tools
  ```

  _Update later with `winget upgrade filcuk.fabric-tools`._  
  _Without winget, see [Manual install](#manual-install)._

1. See available commands or use interactive wizard to get started:

  ```powershell
  fabric-tools --help
  fabric-tools --interactive
  ```

### Manual install

1. Download the [latest release](https://github.com/filcuk/fabric-tools/releases/download/latest/fabric-tools.zip)
1. Unblock the zip (File → Properties), then unzip it
1. Install in PowerShell, so that `fabric-tools` works from any folder _(optional but recommended)_:

  ```powershell
  .\fabric-tools.exe setup install
  ```

  _Restart your terminal or IDE to capture PATH change on first time install._  
  _Update later with `fabric-tools setup update`._

> [!TIP]
> Are you working with agents? Use `fabric-tools env` to set `FABRIC_TOOLS_READONLY=1` to block any destructive commands.

> [!TIP]
> Wherever a command takes `<workspaceId>:<itemId>`, you can paste the item's Fabric or Power BI link instead, or just its `<workspaceId>/<type>/<itemId>` part:  
> `fabric-tools dataflow download -o https://app.fabric.microsoft.com/groups/<workspaceId>/dataflows-gen2/<itemId>`  
> A link to another kind of item (for example a report link given to `notebook`) is an error.

> [!TIP]
> Put a `/` after a flag's dashes to switch it off without deleting it: `-/s` or `--/dry-run`, and `-/t <workspaceId>:<itemId>` drops its value too.

## Example workflow

```powershell
# Find notebooks in project workspaces
fabric-tools inspect workspace list -f 'projects'
fabric-tools inspect item list -t <workspaceId> -a Notebook

# Download a notebook to the current folder, or to .\notebooks\, under its Fabric name
fabric-tools notebook download -o <workspaceId>:<notebookId>
fabric-tools notebook download -o <workspaceId>:<notebookId> -t .\notebooks\

# Download a notebook from Fabric and save a deployment manifest
fabric-tools notebook download -s -o <workspaceId>:<notebookId> -t .\etl.ipynb -m etl

# Compare and deploy a local notebook vs the remote Fabric version using the manifest
fabric-tools notebook compare -m etl
fabric-tools notebook deploy -m etl

# Delete every notebook in a workspace whose name contains "etl"
fabric-tools notebook delete -t <workspaceId>:* -f etl
```

## Run and refresh

Notebooks and pipelines have `run`; dataflows (Gen2) and semantic models have `refresh`. All four have `status`, `history` and `watch`, which also cover runs started elsewhere.

```powershell
# Refresh a semantic model and wait for it to finish (-w returns at once)
fabric-tools semantic-model refresh -t <workspaceId>:<modelId>

# Run a notebook with parameters (overrides its parameters cell; default type string)
fabric-tools notebook run -t <workspaceId>:<notebookId> -p env=prod -p batch:int=500

# Latest refresh of every model in a workspace
fabric-tools semantic-model status -t <workspaceId>:*

# Last 20 runs of a pipeline
fabric-tools pipeline history -t <workspaceId>:<pipelineId> -l 20

# Wait for a refresh that is already running (add -j <jobId> to pick one)
fabric-tools semantic-model watch -t <workspaceId>:<modelId>
```

`-p` / `--parameter` takes `name=value` or `name:type=value` (`string`, `int`, `float`, `bool`), one per flag. Pipelines take values as their parameters are declared (including JSON for array / object parameters), so the type can be left out: `fabric-tools pipeline run -t <workspaceId>:<pipelineId> -p days=7 -p tables='["a","b"]'`.

Notebook and pipeline entries in a `.ftdep` can keep their own parameters, used by `run -m` (a `-p` with the same name wins):

```json
{"kind": "pipeline", "workspaceId": "…", "itemId": "…", "file": "Load.DataPipeline", "parameters": {"days": 7, "tables": ["a", "b"]}}
```

Manifests are plain text, so do not store secrets in `parameters`.

Add `--notify` to `run`, `refresh` or `watch` for a Windows notification when it finishes.

_Semantic model history needs write permission on the model._

## Semantic model security

`semantic-model role` manages roles on a deployed model over XMLA: model permission, DAX row filters (RLS), object-level security (OLS) and members. Each change is a single command, or you can keep the roles in a `*.roles.json` file.

```powershell
# Roles with their permissions, filters, OLS and members
fabric-tools semantic-model role list -t <workspaceId>:<modelId>

# Create a role, filter a table and hide a column
fabric-tools semantic-model role create -t <workspaceId>:<modelId> -r Sales --permission Read
fabric-tools semantic-model role filter set -t <workspaceId>:<modelId> -r Sales --table Region --expression '[Country] = "UK"'
fabric-tools semantic-model role ols set -t <workspaceId>:<modelId> -r Sales --table Sales --column Margin --access none
fabric-tools semantic-model role member add -t <workspaceId>:<modelId> -r Sales --member someone@contoso.com

# Keep roles in a file: export from dev, check and apply to prod
fabric-tools semantic-model role export -o <devWorkspaceId>:<modelId> -t sales
fabric-tools semantic-model role compare -o sales -t <prodWorkspaceId>:<modelId>
fabric-tools semantic-model role apply -o sales -t <prodWorkspaceId>:<modelId> -d
```

A roles file looks like this (`role list` prints the same shape):

```json
{"roles": [
  {"name": "Sales", "modelPermission": "Read", "tablePermissions": [
    {"table": "Region", "filterExpression": "[Country] = \"UK\""},
    {"table": "Sales", "columnPermissions": [{"column": "Margin", "metadataPermission": "None"}]}
  ]}
]}
```

- `apply` only changes what the file lists. Add `--prune` to delete roles that are not in the file.
- Members usually differ per environment, so files leave them out. Use `--include-members` / `-i` to export and apply them as well.
- A `.ftdep` can hold `semantic-model-role` entries (`file` and the model's `itemId`, plus optional `"prune": true` / `"includeMembers": true`). Pack deploy applies them right after the models.
- The capacity must allow XMLA read/write. A semantic model's definition can hold roles too, so after `semantic-model deploy` apply the roles file again.

## Support

|Item|One-way|Two-way|Notes|
|---|---|---|---|
|Notebook|✅|✅|Can update individual cells.|
|Dataflow Gen2|✅|✅||
|Dataflow Gen1|✅|🚫|No API support for overwrite.|
|Data Pipeline|✅|✅||
|User Data Function|✅|✅||
|Semantic Model|✅|✅|Roles, RLS filters, OLS and members via XMLA.|
|Report|✅|✅|Standalone or model-joined operations.|
|Paginated Report|✅|✅|No API support for sources & credentials.|
|Org App|✅|✅||
|Environment|✅|✅||
|Variable Library|✅|✅||
|Lakehouse|🚫|🚫|No API support.|
|Warehouse|❔|❔||
|Eventhouse|❔|❔||
|Eventstream|❔|❔||
|KQL Database|❔|❔||
|KQL Queryset|❔|❔||
|KQL Dashboard|❔|❔||
|Reflex (Activator)|❔|❔||
|Mirrored Database|❔|❔||
|Ontology|❔|❔||

**Legend:**  
✅ = Supported  
📅 = Planned  
🚫 = Not supported  

## Authentication

By default, interactive Azure sign-in is used, with Windows attempting silent account login first and falling back to browser or device code if needed.

For automation, set a service principal:

```powershell
$env:AZURE_TENANT_ID="..."
$env:AZURE_CLIENT_ID="..."
$env:AZURE_CLIENT_SECRET="..."

# or use the built-in env manager:
fabric-tools env -h
```

> [!WARNING]
> User Data Function APIs do **not** support service principals.

### Local emulator

To run against a local emulator of the Fabric and Power BI APIs (such as textile) instead of a real tenant, set one loopback base URL:

```powershell
$env:FABRIC_TOOLS_ENDPOINT="http://127.0.0.1:5080"
```

- Fabric, Power BI and XMLA all go to that address (`/v1`, `/v1.0/myorg`, `/xmla/{workspaceId}`).
- No Azure sign-in happens and service principal variables are ignored. A fake bearer token is sent; set `FABRIC_TOOLS_TOKEN` to choose it (only allowed with `FABRIC_TOOLS_ENDPOINT`).
- Only `127.0.0.1`, `::1` or `localhost` are accepted; anything else stops with an error. Prefer `127.0.0.1`.
- Change prompts and `fabric-tools env list` show the active endpoint. `FABRIC_TOOLS_READONLY` still applies.

## Troubleshooting

### Terminal restarted but the command is still not found

If you're in an IDE, restarting a terminal is not enough, the whole IDE must be restarted.  
Otherwise check your PATH to see if it's pointing to the correct target.  
You can run `.\fabric-tools setup status` to see the state of the intallation.  
A winget install is updated and removed with `winget upgrade` / `winget uninstall`; `setup install`, `setup update` and `setup uninstall` refuse to change it.  

### Indefinite authentication

If `Authenticating...` never finishes in Cursor / VS Code, the Windows account prompt is
probably not visible. The CLI should move on to browser sign-in after a short wait; you
can also run the same command in Windows Terminal. To drop a bad cached login:

### Corrupted credential

Clear cached sign-in (auth record + MSAL token cache):

```powershell
Remove-Item "$env:LOCALAPPDATA\fabric-tools\msal-auth-record.json" -ErrorAction SilentlyContinue
Remove-Item "$env:LOCALAPPDATA\.IdentityService\fabric-tools.nocae" -ErrorAction SilentlyContinue
```

## Exit codes

| Code | Meaning |
|------|---------|
| `0` | Success, up to date |
| `1` | Validation error, user abort, compare found differences, or newer release available |
| `2` | API or operation failure, update check failure |

## Reference

- Command map (every command and flag, with examples): [filcuk.github.io/fabric-tools](https://filcuk.github.io/fabric-tools/)
- Flag rules: [FLAGS.md](FLAGS.md)
- License: [LICENSE](LICENSE)
