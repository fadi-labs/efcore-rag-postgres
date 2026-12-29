---
name: release
description: Prepare a release of the packages. Only when the maintainer asks.
disable-model-invocation: true
---

1. Confirm `main` is green and propose a semantic version (preview until the API settles).
2. Move `PublicAPI.Unshipped.txt` entries to `PublicAPI.Shipped.txt` and update `CHANGELOG.md`, in a pull request.
3. After the merge, give the maintainer the tag command. Never run `dotnet nuget push`.
