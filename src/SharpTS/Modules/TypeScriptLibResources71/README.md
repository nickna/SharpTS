# TypeScript 7.1.2 standard library declarations

These 116 declarations are verbatim copies of
[`tsc/internal/bundled/libs`](https://github.com/microsoft/TypeScript/tree/v7.1.2/tsc/internal/bundled/libs)
at commit `715a8bf8d11b6ffac48be74167ea8caefa09e7a7`. TypeScript is copyright
Microsoft Corporation and licensed under Apache-2.0. See [LICENSE.txt](LICENSE.txt)
and [NOTICE.txt](NOTICE.txt) for the upstream license and notices.

SharpTS embeds this bundle for ES2026 library selection. Normal builds and
published binaries use the checked-in files. The [6.0.3 bundle](../TypeScriptLibResources/README.md),
conformance submodule and package `typesVersions` selection have separate pins.

Run these commands from the repository root with PowerShell 7.2 or later.

```powershell
# Check the pinned SHA256SUMS and the complete file set offline.
./scripts/sync-typescript-libs71.ps1

# Compare the files with the tagged release.
./scripts/sync-typescript-libs71.ps1 -VerifyUpstream

# Restore the pinned files and SHA256SUMS, then verify them.
./scripts/sync-typescript-libs71.ps1 -Update
```

The last two commands use Git to fetch a shallow clone into
`obj/typescript-v7.1.2-source` on first use. The script checks the release tag's
commit and reads the compiler version in `tsc/internal/core/version.go`. The
root `package.json` has the placeholder version `0.0.0`. The script archives
the declarations, license and notices directly from the commit and verifies
their SHA-256 manifest before writing any resources.
