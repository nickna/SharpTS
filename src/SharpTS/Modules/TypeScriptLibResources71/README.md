# TypeScript 7.1.2 standard library declarations

These 116 declarations are verbatim copies of
[`tsc/internal/bundled/libs`](https://github.com/microsoft/TypeScript/tree/v7.1.2/tsc/internal/bundled/libs)
at commit `715a8bf8d11b6ffac48be74167ea8caefa09e7a7`. TypeScript is copyright
Microsoft Corporation and licensed under Apache-2.0. See [LICENSE.txt](LICENSE.txt)
and [NOTICE.txt](NOTICE.txt) for the upstream license and notices.

Programs and the conformance suite use this embedded bundle by default.
Package `typesVersions` resolution also targets 7.1.2. Builds and published
binaries use the checked-in files without the TypeScript submodule.

Run these commands from the repository root with PowerShell 7.2 or later.

```powershell
# Verify both embedded bundles offline.
./scripts/sync-typescript-libs71.ps1

# Compare against the same checkout used by the conformance gate.
git submodule update --init --depth 1 external/typescript
./scripts/sync-typescript-libs.ps1

# Restore the current bundle from that checkout and verify again.
./scripts/sync-typescript-libs.ps1 -Update
```

The gate checks the staged gitlink and checkout against the release commit.
It verifies the compiler version in `tsc/internal/core/version.go` and
`TypeScriptLibProvider.CompilerVersion`. The root `package.json` has the
placeholder version `0.0.0`. Git archives the declarations, license and
notices directly from the commit so checkout line endings cannot affect the
hashes. The release manifest must match before the script writes any files.

Without the submodule, use `./scripts/sync-typescript-libs71.ps1 -VerifyUpstream`
or `-Update` to fetch the tag into `obj/typescript-v7.1.2-source` on first use.
All checks also verify the [legacy 6.0.3 bundle](../TypeScriptLibResources/README.md)
against its own pinned manifest.
