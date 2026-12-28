# FLAGS.md

Rules for CLI flags and short aliases. Follow them before introducing a new short
letter or long name.

The inventory (every option, its short letter, and the commands that have it) is
generated from the code, so it is not repeated here:

- [CLI map](https://filcuk.github.io/fabric-tools/) — Short letters (clashes, free
  letters, long-only options) and Flag matrix views
- [cli-map.json](https://filcuk.github.io/fabric-tools/cli-map.json) — the same data
  as JSON
- Locally: `dotnet run scripts/cli_map/cli_map.cs` → `dist/cli-map.html` and
  `dist/cli-map.json`

What `--origin` / `--target` / `--filter` mean in each mode is in the
[AGENTS.md](AGENTS.md) CLI contract. Migrations go in [BREAKING.md](BREAKING.md).

## Short-alias rule

1. A short option letter must match its long option (primary word initial):
   `--origin`→`-o`, `--target`→`-t`, `--filter`→`-f`, `--artifact`→`-a`, etc.
2. A short option never means a different long option.
3. No hidden rename aliases (do not accept removed names as synonyms).
4. Within one command, one short flag maps to exactly one long flag.
5. Before adding or renaming a flag, regenerate the map and check Short letters.
   An intended exception to rule 2 goes in the section below **and** in
   `ALLOWED_SHARED` in `scripts/cli_map/cli_map.html`.

## Intended shared letters

### `-i` (include family)

`-i` is shared by `--include-schedules`, `--include-outputs` and the root
`--interactive`, on different commands. That is intentional: the `include-*` flags
add optional parts to the sync scope. New `-i` usages should stay in this pattern.
The inspect type filter is **`--artifact` / `-a`**, not `-i`.

### `-e` (exclude family)

`-e` is shared by `--exclude-model` (`report`, `pack`: skip the joined semantic
model) and `--exclude-report` (`semantic-model deploy`: skip the packaged report).
Both drop the paired item from the sync scope.

### `-r` and `-c` (unrelated, never together)

Each word gets its own initial, and no command has both flags of a pair:

- `-r`: `--remap` (deploy commands, `pack deploy`) and `--role`
  (`semantic-model role …` commands that change one role)
- `-c`: `--cells` (`notebook deploy`) and `--check` (`setup update`)
- `-p`: `--publish` (`dataflow deploy`, `pack deploy`) and `--parameter`
  (`notebook run`, `pipeline run`)

If a command ever needs both flags of a pair, one of them must change.

## Deliberately without a short, or unusual

| Option | Why |
|--------|-----|
| `--no-wait` / `-w` | Primary word is `wait`; there is no `--wait` flag |
| `--notify` | `-n` is `--name` |
| `--member` | `-m` stays `--manifest` everywhere |
| `--table`, `--column`, `--access`, `--permission` (`semantic-model role …`) | `-t`, `-c`, `-a`, `-p` are taken by other options |
| `--expression`, `--description` (`semantic-model role …`) | `-e` is the exclude family; `-d` is `--dry-run` |
| `--prune` (`semantic-model role apply\|compare`) | `-p` is `--publish` / `--parameter` |
| `--include-members` (`semantic-model role export\|compare\|apply`) | Long-only for now; it would fit the `-i` include family |

## Disabled flags

A `/` after the dashes turns an option off without deleting it: `-/t <value>`, `--/target=<value>`, `-/s`, `--/dry-run`. The option and its value are removed before parsing, as if never typed (a spaced CSV value `a, b, c` goes with it). An unknown name after the slash is still a usage error (`No such option: -/x`); tokens after `--` are never touched.

## Removed (do not reintroduce)

| Former | Notes |
|--------|--------|
| `--file` / `-f` (as path) | Paths are `--origin` or `--target` by mode; `-f` is `--filter` only |
| `--item` / `-i` (inspect) | Replaced by `--artifact` / `-a` |
| `--independent` / `-i` | Replaced by `--exclude-model` / `-e` (report, pack) and `--exclude-report` / `-e` (semantic-model) |
