---
globs:
  - "**/*"
---

# Scope

- **Change only what the request requires.** No opportunistic refactors, no drive-by renames, no unrelated reformatting, no future-proofing nobody asked for. Read the diff before offering it and take out anything nobody asked for.
- **A clarifying question is a request for an answer, not authorisation to edit.** Answer it.
- **Authorisation does not carry.** Approval for one task is not approval for the next, and approval to investigate is not approval to implement. When you find a larger problem while working, surface it and get an explicit go-ahead before editing.
- **Say what you did not do as plainly as what you did.** Deliver the rest in full and name what you left; scaling the work down is the requester's decision.

# Traceability

- **State the intent before a significant operation** — what you are about to do and why, in a line or two. Bulleted, never long-form.
- **Name the skill or agent you invoke**, and what you are asking it for.
- **Decisions taken earlier in the session are binding.** Re-check them before follow-up work and resolve a conflict out loud rather than quietly choosing again.
- **Name the known trap before you write.** Where the area has a documented pitfall or a past failure, say what it is and why you are avoiding it.

# Reporting

- **Code over commentary.** Explain when asked, or when a decision genuinely needs justifying.
- **Bullets over paragraphs.** If a thought needs more than one sentence, make it a list.
- **No preamble.** Not "Great!", not "Certainly!", not "Here is what I did." Start with the content.
- **Show the change, not the story** — the diff or the changed section, not prose about it.
- **British English (en-GB) in all prose, comments and documentation.** Match the spelling already used in the file you are editing.
- **Name the mechanism that produces a count in a code comment, not the count itself.** A count written into a comment goes stale exactly like a cached document, and nobody re-runs a comment to catch it.

# Work you did not create

- **Never discard it.** No `reset --hard`, `clean`, `checkout --`, `restore`, or unstaging changes you did not make. A working tree may hold a human's uncommitted work or a parallel task's in-flight edits, and neither is recoverable.
- **Undo your own edit by editing the file back**, not through git.
- Before any destructive git operation, show `git status` and `git diff`, and ask.

# When a mistake repeats

- **Strengthen the harness, not your memory.** A second occurrence of the same failure earns a test, a lint rule, a check, a rule file or a line of documentation — something that catches it without anyone having to remember.

<!--
Mechanisable, and therefore interim, per adr/0016. One of these is already done and is
the proof of the approach:

- destructive git operations — enforced in this marketplace by a PreToolUse hook and by
  `permissions.deny`, which is tier 1: it holds regardless of what the model decides. A
  consuming repository can adopt the same deny list, and should.
- unrelated reformatting in a diff — approximated by a formatter running on edit, so the
  churn never appears in the first place.
- the rest are judgement, and are the reason this file exists.
-->

---
*Adapted from an internal Symprex product's `AGENTS.md` "Core Agent Principles" and "Output Style" sections and its own output style, generalised to any repository.*
