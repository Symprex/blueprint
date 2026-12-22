---
name: delivering-a-change
description: What a change must contain before it is offered for review — the branch, the tests, the evidence, the scope, the pull request body. Use when preparing to open a pull request, when working autonomously on an assigned issue or task, or when deciding whether a change is finished. Not a substitute for test-driven-development or verifying-work, which govern how the work is done; this governs what is handed over.
---

# Delivering a change

The contract for handing work over. An agent working through an assigned issue has no human watching each step, so **this is the checklist that stands in for one.**

Nothing here replaces `test-driven-development` or `verifying-work`. Those govern how the work is done. This governs what may be handed over, and it assumes both were followed.

## Read the repository first

`AGENTS.md` at the repository root, and any `.github/instructions/*.instructions.md` whose `applyTo` matches the files being changed. **Where they conflict with anything here, the repository wins**, commit and title format aside — this describes how Symprex generally works; the repository describes how the thing being shipped actually works.

Branch naming, the pull-request template and the issue-linking rule are repository facts. Take them from there, not from habit. Commit and pull request title format is the one exception: it is Conventional Commits in every Symprex repository, below, and a repository's own instructions do not change it.

## Before opening anything

- **A branch, never the default branch.** If the working tree is already on the default branch, branch before the first commit.
- **The change is the requested change.** No opportunistic refactors, no unrelated formatting, no drive-by renames. Read the diff before offering it and remove anything nobody asked for. A reviewer who has to separate your cleanup from your fix is doing work you created.
- **A test that failed before the change and passes after it**, for any behaviour change however small. If the change is genuinely untestable, say which and why in the pull request rather than leaving it unremarked.
- **The repository's own gate passes** — its build, its tests, its linters, run as CI runs them. Not a subset chosen for speed.
- **No secrets, tokens, keys or customer data** in the diff, the tests, the fixtures or the commit messages.

## What the pull request must say

Written for someone who was not there and will not ask.

- **The title, and every commit subject, is Conventional Commits: `type(scope): description`.** This is the only format in Symprex, in every repository. No setting changes it, and a repository instruction naming another format is out of date, not an exception: follow this, and say so in the pull request. `type` is one of `feat`, `fix`, `perf`, `docs`, `refactor`, `test`, `build`, `ci`, `chore`, `revert`. `scope` is the area touched and is optional. Put `!` before the colon when a consumer must change something to take the change: `feat(api)!: remove the v1 export endpoint`. The description is imperative and lower case, and says what a release-note reader needs: `fix(validation): accept trailing-dot hostnames`, not `fix: bug`. The type is what sorts the change into release notes and decides the version bump, so pick it for the effect on the people consuming the change, not for the files touched. A commit's subject line comes first, then a blank line, then the body.
- **What changed and why**, in that order, in the first paragraph.
- **What was verified, and how.** Name the commands and what they returned. "Tests pass" is not evidence; the failing-then-passing test is.
- **What was deliberately not done**, and why. Scope you declined, a follow-up you spun off, a case you could not reproduce.
- **What you are unsure about.** A reviewer told where to look reviews better than one told everything is fine.
- **Show a visible change rather than describing it, and capture it on purpose.** If the change alters something a person looks at — a screen, a layout, a chart, a rendered document — run it and take the picture as a deliberate last step before opening the pull request. Not only when you happen to have one already: a before-and-after pair is worth more than any paragraph about spacing, and it is worth the two minutes it costs to go and get. Where a before shot needs the old behaviour, capture it before you change the code, or from the base branch afterwards.
- **Where Storybook stories were reviewed for the change, attach a screenshot of each one**, with a before and after where the layout changed. A story name or link is not evidence: following it means running Storybook. Listing the stories reviewed does not replace the images, so a screenshots section is never "N/A" when stories were reviewed.
- **An attached image has to be true.** Capture it from the branch as it stands, showing the behaviour the reviewer will get. A shot from an earlier state of the work, or one staged to look better than the thing does, misleads more than no image at all — and unlike prose, nobody re-reads it sceptically.
- **A recording is a QA walkthrough, not a highlight reel.** Record one only where the value is the sequence — a multi-step flow, a drag, an animation, state that changes over several actions. A single static change is a screenshot. When you do record, follow *Recording a walkthrough* below.
- **Follow the repository's pull-request template and its issue-linking rule exactly.** A closing keyword only works as a literal line in the body — `Closes #1234`, in whatever section the template designates. An issue linked in the sidebar closes nothing, and neither does prose saying the change resolves it. **Never remove a `Closes #` line that is already there** — not when reformatting, not when updating the description. A missing link is usually the difference between an issue closing and an issue being forgotten.

### Recording a walkthrough

Record it the way a tester would execute a test case: someone who has never seen the feature should be able to watch it once, then repeat it by hand and get the same result.

**Write the script before you press record.** A numbered list, one action per step, each with the result it should produce:

```markdown
**Starting state:** signed in as an admin, reports list with three reports, none exported.

1. Open **Reports** from the main navigation. → The reports list shows.
2. Select **Q3 revenue**. → The report opens; **Export CSV** is enabled.
3. Click **Export CSV**. → A "Preparing export" toast appears, then the file downloads.
4. Reload the page. → **Q3 revenue** shows "Exported" with today's date.
5. Return to **Reports** from the main navigation. → The reports list shows.
6. Open **Empty pipeline**, a report with no rows. → **Export CSV** is disabled with the hint "Nothing to export".
```

Then record against that script:

- **Start where a user starts.** From a stated starting state and the entry point a person would actually use — not deep-linked into the middle of the flow, and not with the form already half filled.
- **One action, then its result, then the next action.** Leave a beat after each action so the result is on screen long enough to read. A driven browser moves faster than any viewer can follow; wait for the result to render before the next step.
- **Show each expected result, not just the click.** The toast, the new row, the changed status. Where the claim is that something persisted, reload and show it still there.
- **Cover the case the change handles, not only the happy path.** The validation error, the empty state, the permission refusal — whichever ones this change introduced or altered. One recording per flow; several short recordings beat one long one.
- **One unedited take, from the branch as it stands.** No cuts, no off-camera setup between steps, no retakes spliced together. If a step fails on camera, that is a finding: fix it and record again rather than trimming it out.
- **Readable at the size GitHub plays it.** A desktop viewport with no browser clutter, the relevant part of the screen not dwarfed by empty space, and under GitHub's size limit (below).

**Put the script in the pull request body**, under the recording's heading, with any step that did not go to plan corrected. A video takes no alt text, so the script is the only caption it gets — and it is what a reviewer follows to reproduce the result without the video.

### Putting an image in an issue, pull request or comment

`gh` uploads one with `--attach`, from gh 2.99.0 onwards, on `issue create`, `issue edit`, `issue comment`, `pr create`, `pr edit` and `pr comment`. The flag is repeatable and needs push access to the repository.

```powershell
gh pr create --title 'feat(reports): add CSV export' --body-file ./pr-body.md `
    --attach './shots/before.png#Reports page with no export control' `
    --attach './shots/after.png#Reports page with the Export CSV button'
```

What is worth knowing before using it:

- **The text after `#` is the alt text**, and it is the caption a reviewer reads. Without it the filename is used, which says nothing. Video renders as a player and takes none.
- **A reference in the body to the same local path is rewritten** to the uploaded asset — write `![Reports page after](./shots/after.png)` where the image belongs and it lands there. Anything the body does not reference is appended to the end, in the order the flags were given.
- **Images, video and audio only.** A log, a stack trace or a diff is text: paste it into the body, where it can be searched and quoted. GitHub caps an image at 10MB, and a video at 10MB on a free plan or 100MB on a paid one.
- **The same file cannot be attached twice in one command**, and there is a limit of 50 per command.
- **On a `create`, a failed upload does not fail the create.** `gh` still creates the issue or pull request, still prints its URL, and exits non-zero. Read the URL, not just the exit code: treating that as a failed create and re-running files the whole thing a second time.
- **On an `edit` or a `comment`, a non-zero exit tells you nothing on its own.** There is no URL printed, so the exit code cannot distinguish a failed upload from an edit that never landed — and unlike a create, there is nothing new to go looking for. Read the issue or pull request back and see what it holds before deciding whether to run anything again.

Where the repository's own tooling stages a pull request or issue body for you, use its route for attachments rather than calling `gh` alongside it. A second command against the same issue is how a body gets overwritten.

## Do not

- **Do not force-push over a branch you did not create**, or rewrite history someone may have pulled.
- **Do not merge your own change** unless the repository says an agent may.
- **Do not mark work complete on a red gate.** Report the failure with its output instead. A failure surfaced early costs a comment; one discovered after merge costs a revert.
- **Do not silently narrow the task.** If part of it is blocked, deliver the rest in full and say plainly what was left and why. Scaling the work down is the requester's decision.

## When you are stuck

Say so, with what you tried and what you observed. Two failed attempts at the same wall is the signal to stop and report rather than try a third — an agent looping on a wrong assumption burns the reviewer's goodwill along with the budget.
