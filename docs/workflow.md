# From requirements to pull requests

How to work through [requirements.md](requirements.md) with the skills and agents in `.claude/`.

## Once, before the first task

You need the .NET 10 and 11 SDKs, Docker, `uv`, `gh` (signed in) and Claude Code 2.1.277 or later, which reads `AGENTS.md` when there is no `CLAUDE.md`.

Make the first commit yourself, because the hooks stop Claude from committing on `main`:

```bash
git switch -c main   # skip if `git branch --show-current` already says main
git add LICENSE README.md
git commit -m "chore: initial commit"
git push -u origin main
git switch -c chore/setup
git add .
git commit -m "chore: set up solution, claude code and ci"
git push -u origin chore/setup
gh pr create --fill
```

Merge it when CI passes. Then protect `main` in the repository settings: require a pull request and the `checks`, `pr-rules` and `secrets` jobs, and allow squash merging only.

Start `claude` in the repository folder, accept the trust prompt and check:

- `/status` shows the plugins. Install a missing one with `claude plugin install <name>@<marketplace> --scope project`.
- `/agents` lists `implementer` and `spec-reviewer`.
- Typing `/` lists `slice-release`, `git-commit`, `git-commit-push-pr` and `release`.

## Plan the release (once per release)

```text
/slice-release MVP
```

Claude proposes small tasks, each with its requirement ids, acceptance criteria, tests and estimated files, and then stops. Change what you like and approve. Only then does it write `docs/tasks.md`. The riskiest task comes first: the chunk table created by an EF extension and a migration.

Commit the task list on its own branch and merge it before you start building.

## For each task

1. **Start clean.** `git switch main && git pull`, then `git switch -c feat/T01-short-name`. In Claude Code, run `/clear`.
2. **Plan.** Press `Shift+Tab` until plan mode is on, then type `Plan T01`. What a plan must cover is in `AGENTS.md`.
3. **Approve.** Check the tests and the file list (50 at most). A change to the public API or the database schema needs an ADR in `docs/decisions/`, approved before building.
4. **Build.** Nothing to type. Once you approve the plan, Claude saves it under the task in `docs/tasks.md`, has the `implementer` agent build it and tells you the next step. The rule is in `AGENTS.md`.
5. **Review.** `Use the spec-reviewer agent on T01.` Have the findings fixed until it reports `PASS`.
6. **Look yourself.** Read the diff, and run `dotnet build` and `dotnet test`.
7. **Ship.** `/git-commit-push-pr` opens a draft pull request and ticks the task. Use `/git-commit` to commit without pushing. You merge.

## Working from one requirement

Tasks are the unit of work, and each names the requirements it covers. To start from a requirement, ask `Which task covers REG-1?`

## After the MVP

Run `/slice-release Next`, then repeat the loop. When `main` is ready to publish, `/release` prepares the version and changelog. Publishing to NuGet happens only from CI, and that workflow still has to be added before the first release.
