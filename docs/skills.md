# Skills

A skill is a Markdown instruction document discovered at `<skills-root>/<folder>/SKILL.md`. The console reads the optional global directory supplied through `--skills-root` and the project's `<project-root>/.parley/skills` directory. The session's working directory may be a separate worktree. Only immediate child directories are scanned.

```markdown
---
name: inspect-changes
description: Inspect changes in a specified part of the project.
argument-hint: <path>
---

Review changes affecting $ARGUMENTS.
Reference material for this skill lives in ${CLAUDE_SKILL_DIR}.
```

Save documents as UTF-8. The frontmatter requires a `name` and a nonempty `description`, and accepts an optional `argument-hint`. Supported values include plain and quoted strings and folded or literal block text. Other metadata is ignored. The Markdown instructions must contain nonblank text. Names use 1–64 ASCII letters, digits or hyphens and start with a letter or digit. Identity is case-sensitive and independent of the directory name.

The catalog is sorted by name in ordinal order. A valid project definition replaces the entire global definition with the same name. Multiple valid definitions of one name within a scope are all rejected with diagnostics. Invalid and unreadable definitions are reported, and a working global definition remains available if its project override is rejected. Missing roots and folders without `SKILL.md` are treated as empty. The console supports skill file access on macOS and Linux. Discovery rejects linked ancestors, linked directories, linked documents and non-regular documents. On macOS, the system aliases `/tmp`, `/var` and `/etc` map directly to their corresponding paths under `/private`. On other platforms, configured skill roots are unavailable to the console.

## Invocation

```sh
parley session create /path/to/project /path/to/worktree \
  --backend openai --endpoint http://localhost:11434/v1 --model local \
  --skills-root /path/to/global/skills \
  --skill inspect-changes --skill-args src -- "Focus on observable behavior."
```

`--skill` explicitly selects one skill for the turn. The console inserts its rendered instructions before the prompt for any supported backend. Arguments are optional and trimmed at the ends. They replace `$ARGUMENTS` or are appended after the instructions when the token is absent. `${CLAUDE_SKILL_DIR}` expands to the directory containing the skill. Inserted strings are used literally. Resolving and rendering skills does not start processes or grant tool permissions. The effective prompt is part of normal conversation history.

New sessions record `skill:<name>` and a matching `skill-content:<name>:<digest>` feature for each loaded skill. The digest identifies its scope, folder name and document with normalized line endings. The capability snapshot stores neither the Markdown text nor invocation arguments. On `session run` or `session takeover`, supply the same global root if needed and explicitly select the skill again. The selected definition must match its creation snapshot. A missing or changed definition, or one added since session creation, yields an error before sending the turn. Other skills and ordinary prompts remain available. To invoke a newly installed or changed skill, create a new session.

## Host integration

Implement `ISkillFiles` to list immediate child directories and return readable streams for skill documents. The host supplies both roots through `SkillCatalogPaths`, including the actual configuration project root when working inside a separate worktree. The host is responsible for enforcing its filesystem boundaries and rejecting linked entries at access time. `SkillCatalogLoader.LoadAsync` returns an immutable catalog with definitions and diagnostics. Call `SkillCatalog.AddCapabilities` before passing a snapshot to `ISessionStore.CreateAsync`. Use `SkillCatalog.PreparePrompt` with a `SkillInvocation` and the stored snapshot before dispatching a resumed turn. Pass the prepared string as the request prompt to the common session API.
