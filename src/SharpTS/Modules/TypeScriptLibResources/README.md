# Legacy TypeScript 6.0.3 standard library declarations

These 108 declarations and [LICENSE.txt](LICENSE.txt) come from the
[TypeScript 6.0.3 distribution](https://github.com/microsoft/TypeScript/tree/050880ce59e30b356b686bd3144efe24f875ebc8/lib).
TypeScript is copyright Microsoft Corporation and licensed under Apache-2.0.

SharpTS retains this embedded bundle for historical comparisons through
`TypeScriptLibProvider.Legacy603`. Its parsed declarations have a separate
cache. To reproduce package selection as well, set `TypesVersionsCompilerVersion`
to `new Version(6, 0, 3)` for that program.

Run `./scripts/sync-typescript-libs71.ps1` from the repository root with
PowerShell 7.2 or later to verify both bundles offline. The legacy
`SHA256SUMS` covers every declaration and the original CRLF license.
The [7.1.2 sync commands](../TypeScriptLibResources71/README.md) update
only the current bundle.
