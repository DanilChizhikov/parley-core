# Scripts

---
script: project-status.sh

description: Sets the Status field of one or more repository issues in a GitHub Project. Looks up the project, field, option, and item IDs at runtime.

Options:

- `-i` issue number (required, repeatable)
- `-s` status option name (required)
- `-o` project owner (default `DanilChizhikov`)
- `-p` project number (default `38`)
- `-R` issue repository (default `DanilChizhikov/parley-core`)
- `-h` show usage

Env:

- `GH_TOKEN` GitHub token with the `project` scope (defaults to the local `gh` login)

example:

```sh
./scripts/project-status.sh -i 1 -s 'In Progress'
./scripts/project-status.sh -i 2 -i 3 -s Review
```
___
