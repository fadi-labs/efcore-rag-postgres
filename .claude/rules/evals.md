---
paths:
  - "eval/**"
---

# Evaluations

- Replay never calls a live model and fails on a missing recording.
- Keep recordings in a few files per dataset, so a re-record stays within the 50-file limit.
- A lower score is reported to the maintainer, never hidden by changing the dataset or baseline.
