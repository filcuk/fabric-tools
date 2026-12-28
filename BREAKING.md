# BREAKING.md

## Unreleased

- **Link selectors**: `--origin` / `-o` and `--target` / `-t` accept item URLs and `<workspaceId>/<type>/<itemId>` paths. A relative local path that is exactly `<guid>/<name>/<guid>` or `<guid>/`, or starts with `groups/<guid>` / `workspaces/<guid>`, is now read as a remote selector; prefix it with `.\` to keep it local. An `http://` / `https://` value that is not an item link is now an error instead of a local path
- **Download into a folder**: `download --target` / `-t` with a trailing `\` or `/` (`-t .\out\`) now saves under the remote name inside that folder; it used to name the artifact `out`. `-t .` and `-t ..` are no longer errors. Without the trailing slash nothing changes
- **Model / report opt-out renamed**: `report --independent` / `-i` is now `--exclude-model` / `-e` (also on `pack download|deploy|compare`, which gains the `-e` short); `semantic-model deploy --independent` / `-i` is now `--exclude-report` / `-e`. The old names are rejected

## v0.8.0

`fabric-tools` is now a .NET app. The commands and flags stay the same, apart from the changes below.

- **Manifest rewrite**: `download -m` / `compare -m` now keep each entry's existing `displayName` and `semanticModelId` (the Python CLI dropped both when rewriting the `.ftdep`)
- **Paginated report overwrite**: `paginated-report deploy` onto an existing report now works; the Python CLI always failed with "do not pass --name". An explicit `--name` / `-n` is still rejected
- **Dataflow Gen1 copy**: `dataflow-gen1 deploy` from a remote origin now works without `--name` / `-n` and keeps the origin's name; the Python CLI failed with "display name must be non-empty"
- **Role members without PowerShell**: `semantic-model role …` no longer needs PowerShell or the SqlServer module, and never offers to install it. `role list --silent` / `-s` is still accepted but has nothing to skip
- **Role member timeouts**: a timeout while saving now says that the change may still have been saved. Ctrl+C stops the remaining models; the Python CLI carried on with them
- **Run / refresh network errors**: a lost connection now shows an Error panel for that item ("status unknown", with the job id) and the remaining targets still run; the Python CLI stopped at the first one
- **Pack checks first**: `pack` validates every entry before the first kind starts; the Python CLI could stop on a bad entry with part of the pack already applied
- **Pack created ids**: `pack deploy` writes new `itemId`s (and report `semanticModelId`s) back to the `.ftdep` after each kind, so a second deploy overwrites instead of creating duplicates
- **Pack compare / dry-run**: now report every kind; the Python CLI stopped at the first kind with a difference or failure
- **Download dry-run**: `download --dry-run` / `-d` with a local path (`--target` / `-t`, `--manifest` / `-m`) now says whether the path "will be created" or "will be overwritten"; the Python CLI failed when it did not exist yet
- **Manifest move**: `manifest move` to another folder rewrites relative `file` / `remap` paths so they still point at the same files
- **Manifest delete filter**: `manifest delete --filter` / `-f` is now an error; the Python CLI ignored it and deleted the file
- **Inspect output**: `inspect` lists are no longer wrapped, so piped output keeps one item per line
- **Setup install**: the installed app is now a single exe. Installing works while an older `fabric-tools` is running, and removes the files of the Python version, including the exe that its `setup update` downloaded. It needs the release exe: a development build can no longer register a `.cmd` launcher
- **Release download**: releases now offer `fabric-tools.zip`; unzip it and run `fabric-tools.exe`. `setup update` downloads and unzips it by itself
- **Setup uninstall**: works when run from the installed exe; its folder is deleted right after the command exits
- **Setup clean / status cache**: only cover files unpacked by Python versions. The stored update check no longer counts as cache and is kept by `setup clean`
- **Setup update**: the background install writes `update\install.log` under `%LOCALAPPDATA%\fabric-tools`
- **Update notice**: no longer shown for the rest of the day after you have updated, nor after `setup` commands
- **Interactive**: the summary now comes after all questions and lists every option; saving a manifest asks before replacing an existing one; without a terminal, `--interactive` / `-i` stops with an error. A bare `fabric-tools` with redirected input or output always prints help
- **Removed**: `FABRIC_TOOLS_XMLA_SCRIPT` (also gone from `env list` / `set` / `unset`) and the hidden `debug xmla-roles` commands

## v0.6.0

- **Item id/path**: `--origin / -o`, `--target / -t` are polymorphic flags replacing `--remote / -r`, `--file / -f`
- **Inspect**: `--artifact / -a` replaces `--item / -i`
