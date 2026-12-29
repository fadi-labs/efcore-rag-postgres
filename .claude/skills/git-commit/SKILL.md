---
name: git-commit
description: Commit the current changes. Only when the maintainer asks.
disable-model-invocation: true
---

1. Never commit on `main`. Create a branch named `<type>/<task id>-<name>`.
2. Run the commands in `AGENTS.md`. Stop if one fails.
3. Stop if the changes contain a secret or real data.
4. Add files by name and split into logical commits.
5. Message: `<type>(<scope>): <description>`, lowercase, imperative, 72 characters or fewer. Types: feat, fix, docs, refactor, test, ci, build, chore, perf.
