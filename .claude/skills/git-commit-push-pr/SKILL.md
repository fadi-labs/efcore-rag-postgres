---
name: git-commit-push-pr
description: Commit, push and open or update a draft pull request. Only when the maintainer asks.
disable-model-invocation: true
---

1. Count the files: `git fetch origin main`, then `git diff --name-only origin/main...HEAD` plus uncommitted and untracked files. Over 50: stop and propose a split.
2. Update README, XML docs, samples and `CHANGELOG.md` where the change makes them wrong. Tick the task in `docs/tasks.md`.
3. Read `.claude/skills/git-commit/SKILL.md` and follow its steps, then `git push -u origin <branch>`.
4. Open a draft pull request. Title in the commit format. Body: what changed, the task id, public API changes, what was tested and what was not.
