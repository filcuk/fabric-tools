# BREAKING.md

## .NET port (unreleased)

- **Manifest rewrite**: `download -m` / `compare -m` now keep each entry's existing `displayName` and `semanticModelId` (the Python CLI dropped both when rewriting the `.ftdep`)
- **Paginated report overwrite**: `paginated-report deploy` onto an existing report now works; the Python CLI always failed with "do not pass --name". An explicit `--name` / `-n` is still rejected
- **Dataflow Gen1 copy**: `dataflow-gen1 deploy` from a remote origin now works without `--name` / `-n` and keeps the origin's name; the Python CLI failed with "display name must be non-empty"

## v0.6.0

- **Item id/path**: `--origin / -o`, `--target / -t` are polymorphic flags replacing `--remote / -r`, `--file / -f`
- **Inspect**: `--artifact / -a` replaces `--item / -i`
