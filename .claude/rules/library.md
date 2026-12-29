---
paths:
  - "src/**"
---

# Library code

- Public types and members have XML doc comments and are listed in `PublicAPI.Unshipped.txt`.
- Keep types `internal` unless a user needs them.
- Async methods take a `CancellationToken` and pass it on.
- No provider SDK references. Use `Microsoft.Extensions.AI` abstractions.
- Never log row text, chunk text or prompts by default.
