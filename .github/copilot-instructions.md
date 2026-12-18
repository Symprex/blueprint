# GitHub Copilot instructions for `blueprint`

The canonical, tool-neutral repository instructions live in **[`/AGENTS.md`](../AGENTS.md)**
at the repository root. Copilot code review and the Copilot coding agent read `AGENTS.md`
natively, so this file is intentionally a thin pointer to avoid maintaining two copies.

**Read `/AGENTS.md` for all repository conventions, build and test commands, the test matrix a
pipeline slice owes, and the docs entry points.**

Other shared configuration:

- **Skills**: `.agents/skills/`, which Copilot gives precedence, holds this repository's own
  skills (`using-blueprint`, `extending-blueprint`, the `dotnet-*` library) beside the vendored
  `symprex-practices` pack. `.claude/skills/` holds the same vendored pack for Claude Code.
- **Path-scoped instructions**: `.github/instructions/*.instructions.md` (`applyTo:` scoped),
  generated from the vendored pack by the skill sync.
- **Claude Code rules**: `.claude/rules/*.md` are the same rules for Claude.

Never edit the vendored files in place: `.github/workflows/sync-agent-skills.yml` overwrites
them, so a change goes upstream in Symprex/ai-engineering.

> Note: if you use **VS Code Copilot Chat** (which loads this file specifically and does not
> follow the pointer), replace this stub's body with the contents of `/AGENTS.md`, or make
> this file a symlink to `../AGENTS.md`.
