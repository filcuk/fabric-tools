# BREAKING.md

## .NET port (unreleased)

- **Manifest rewrite**: `download -m` / `compare -m` now keep each entry's existing `displayName` and `semanticModelId` (the Python CLI dropped both when rewriting the `.ftdep`)
- **Paginated report overwrite**: `paginated-report deploy` onto an existing report now works; the Python CLI always failed with "do not pass --name". An explicit `--name` / `-n` is still rejected
- **Dataflow Gen1 copy**: `dataflow-gen1 deploy` from a remote origin now works without `--name` / `-n` and keeps the origin's name; the Python CLI failed with "display name must be non-empty"
- **Role members without PowerShell**: `semantic-model role …` no longer needs PowerShell or the SqlServer module, and never offers to install it. `role list --silent` / `-s` is still accepted but has nothing to skip
- **Role member timeouts**: a timeout while saving now says that the change may still have been saved. Ctrl+C stops the remaining models; the Python CLI carried on with them
- **Run / refresh network errors**: a lost connection now shows an Error panel for that item ("status unknown", with the job id) and the remaining targets still run; the Python CLI stopped at the first one
- **Removed**: `FABRIC_TOOLS_XMLA_SCRIPT` (also gone from `env list` / `set` / `unset`) and the hidden `debug xmla-roles` commands

## v0.6.0

- **Item id/path**: `--origin / -o`, `--target / -t` are polymorphic flags replacing `--remote / -r`, `--file / -f`
- **Inspect**: `--artifact / -a` replaces `--item / -i`
