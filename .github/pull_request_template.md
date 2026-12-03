<!--
  Title: Conventional Commits, `type(scope): description`, with `!` before the colon for a breaking
  change. The PR title check fails anything else and labels the PR from the type; fix the title,
  never the label. Types and version rules: docs/releasing.md.
-->

# Issues

<!-- REQUIRED: one or more literal closing lines such as `Closes #12` (use the real issue number). Linked-issue metadata in the sidebar does not close issues. Never remove an existing `Closes #` line. -->

Closes #

<!-- OPTIONAL: non-closing references, such as `Part of #<epic>` for a piece of an epic. Delete these lines if they do not apply. -->

Part of #

Relates to #

# Description

<!-- What changed and why, for a reader who has not seen the issue. -->

## Changes Made

<!-- Key changes. Be specific about packages, public API, generated output, diagnostics and docs. -->

-

## Security Considerations

- [ ] No security implications
- [ ] Changes authentication, authorisation or the operation pipeline's security steps
- [ ] Changes validation, model binding, serialisation or input handling
- [ ] Changes data access, SQL or persistence
- [ ] Adds or upgrades a dependency
- [ ] Changes CI, the Publish workflow, secrets or package signing and publishing

## Screenshots / Videos

<!-- Usually N/A for a library. Generated-code or diagnostic output can go here instead. -->

N/A

## Verification

- [ ] `dotnet build ./Blueprint.sln` passes (warnings are errors; this is the lint)
- [ ] `dotnet test` passes for the affected test projects
- [ ] Snapshot baselines changed only after reading the `.received.*` diff
- [ ] Relevant `/docs` updated in this change

## Reviewer Notes

<!-- Areas to focus on, risks, and anything a consumer must do to upgrade. Say here if the title carries `!`. -->
