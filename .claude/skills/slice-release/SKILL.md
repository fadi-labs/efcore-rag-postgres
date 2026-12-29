---
name: slice-release
description: Split a release in docs/requirements.md into tasks in docs/tasks.md. Use when asked to plan a release.
argument-hint: "<release, e.g. MVP>"
---

Plan only. Write no code.

1. Read the release's row and its requirements in `docs/requirements.md`, the existing code and `docs/tasks.md`.
2. Propose slices. Each gives one working result, depends only on earlier slices, and is estimated at 30 changed files or fewer, so it stays under 50.
3. For each: title, requirement ids, acceptance criteria and how each is tested, non-goals, estimated files, dependencies.
4. Check that every requirement of the release is covered. Put the riskiest slice first.
5. Show the list and STOP. Write it to `docs/tasks.md` only after the maintainer approves, one `- [ ]` item per task with an id (`T01`, `T02`) and the details from step 3.
