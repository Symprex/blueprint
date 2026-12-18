# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

@AGENTS.md

## Claude Code specifics

The repository's canonical instructions are imported from `AGENTS.md` above; everything there
applies, and nothing is repeated here. The notes below cover only how those shared conventions
reach Claude Code's own mechanisms.

- **Skills**: Claude Code discovers skills in `.claude/skills/`, which holds the vendored
  `symprex-practices` pack. Claude invokes one automatically when the task matches its
  `description`, or you can run one directly with `/<skill-name>`. This repository's own skills
  (`using-blueprint`, `extending-blueprint`, `releasing-blueprint`, the `dotnet-*` library) live
  in `.agents/skills/`, which Claude Code does not scan: read their `SKILL.md` directly when
  `AGENTS.md` or the task points at one. The workflow stages come from the `symprex` plugin
  instead and are namespaced: `/symprex:plan`, `/symprex:execute`, `/symprex:create-pr`.
- **Path-scoped rules** live in `.claude/rules/*.md` and load automatically when you read or
  edit files matching their `paths:` globs. They mirror `.github/instructions/*.instructions.md`
  (which Copilot reads via `applyTo:`). Both are generated from the vendored pack by the skill
  sync, so never edit either here: a change goes upstream in Symprex/ai-engineering.
- **Always-on workflow spine** (`test-driven-development` → `diagnosing-bugs` → `verifying-work`)
  is described in `AGENTS.md`; treat it as binding for every change.
- **Run your own commands through the PowerShell tool, not the Bash tool.** This is a Windows
  machine, and the two tools take different syntax: a Bash-ism does not fail here so much as
  quietly do something else. (What you hand a *human* is a separate rule, and the
  `shell-powershell` rule owns it.)
