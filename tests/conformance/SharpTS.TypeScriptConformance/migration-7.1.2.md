# TypeScript 6.0.3 to 7.1.2 conformance review

[Issue #4208](https://github.com/nickna/SharpTS/issues/4208) moves the diagnostic gate and the separate inferred-type pilot together.
The [case report](migration-7.1.2.tsv) retains all 534 old results and 545 new results, including the two smoke selections.
The old run used SharpTS `ca4af5e35c6d10ab9c47619944f844fa08612a10` before changing the submodule.
Both runs used Release on Windows x64, .NET SDK 10.0.405 and runtime 10.0.16.

| Corpus | Revision | Smoke | Full | Full with expected errors | Skipped |
|---|---|---:|---:|---:|---:|
| 6.0.3 | [050880ce5](https://github.com/microsoft/TypeScript/tree/050880ce59e30b356b686bd3144efe24f875ebc8) | 32/32 in 11.0 s | 534/534 in 139.3 s | 352 | 0 |
| 7.1.2 | [715a8bf8d](https://github.com/microsoft/TypeScript/tree/715a8bf8d11b6ffac48be74167ea8caefa09e7a7) | 36/36 in 10.5 s | 545/545 in 134.0 s | 357 | 0 |

The TSV joins the two gate runs on the case ID relative to the test data root.
`fixture` compares source text after newline normalization. `smoke6` and `smoke7` mark smoke membership.
Both smoke reports matched the corresponding full results case by case. Columns ending in 6 and 7
record each result, expected diagnostics and SharpTS diagnostics as distinct `TSnnnn@line` pairs.
`none` means an empty set under the runner's selected configuration. A dash marks an absent case.
The gate ignores columns, message text and duplicate entries at the same line and code.

## Selection and comparison

- All 533 shared IDs stayed in `Pass`. Of these, 509 fixtures have the same source and 24 changed.
  There were no regressions, newly passing existing cases, new skips, timeouts or checker crashes in the final comparison.
- The former AMD test `jsx/tsxPreserveEmit1.tsx` disappeared. There was no matching rename.
  The two remaining preserve-emit fixtures are separate existing cases. The focused JSX test now covers both.
- The selected ES2023 folder gained `intlPluralRulesSelectRangeES2023.ts`.
  Eleven explicit additions cover a constrained switch, static and dynamic source imports, the ordinary identifier
  `source`, re-exports, and six ES2026 declaration cases. All twelve additions pass.
  Smoke retains all 32 previous cases and adds the switch, static source imports, `Math.sumPrecise` and `Array.fromAsync`.
  The smoke split changed from 21 expected-error and 11 valid inputs to 22 and 14.

The comparison used a second checkout of the tag and temporary baseline outputs before switching the pin.
The 7.1.2 tag and `tsc/internal/core/version.go` agreed. The trial exposed stale module/target selectors in
`importMeta`, `exportAsNamespace1–3` and `arbitraryModuleNamespaceIdentifiers_module`. Selecting a supported variant
restored their expected errors. The new DOM inheritance graph also exposed repeated members in 93 JSX cases.
Deduplicating inherited keys fixed the crash. The harness still checks the exact TS2339 pair in
`globalThisAmbientModules`. Negative runs rejected a missing sentinel, an empty case directory and an empty reference directory.

### All 15 changed expected diagnostic sets

| Fixture | Change in the selected reference |
|---|---|
| `globalThisPropertyAssignment` | Checked JS adds TS7017 at lines 1 and 6 for writes through the global object. |
| `es2020IntlAPIs` | The missing display-name option changes TS2345 to TS2741 at line 50. |
| `symbolDeclarationEmit12` | TS2300 now includes the method at line 5. The conflicting getter loses TS2322 at line 9. |
| `symbolProperty37`, `symbolProperty44` | Duplicate symbol declarations add TS2300 at lines 2 and 3, and line 2 respectively. |
| `esnextSharedMemory` | The new zero-argument declaration for `Atomics.pause` adds TS2554 at line 2. |
| `checkJsxChildrenProperty5` | The inherited JSX element shape changes TS2740 to TS2322 at line 27. |
| `unicodeEscapesInJsxtags` | TS17021 drops lines 16–17 and adds 25–26 and 31–34 in the expanded fixture. |
| `conditionalTypes1` | TS2403 moves 263 → 279 and TS2322 moves 288 → 304. New negative assignments add TS2322 at 463–465. Matching local infer variables must remain compatible. |
| `subtypingWithNumericIndexer2/3/4`, `subtypingWithStringIndexer2/3/4` | For each indexer family the missing member changes TS2344 to TS2741 at lines 24, 24 and 20 respectively. |

### Coverage limits

Both runs use the same single-configuration comparison policy. Six full-only cases have references
qualified solely by an additional `jsx=` axis that this resolver does not select. Both columns in the TSV therefore
show an empty diagnostic set for those cases. These are `jsxAttributeInitializer` (TS1145), the four
`jsxJsxsCjsTransform*CustomImport*` cases (TS2875) and `tsxSpreadChildrenInvalidType` (TS2609,
plus TS7026 and TS2875 in automatic mode). A pass here does not establish parity for those extra variants.

Exploratory runs also found discrepancies outside the selected folders in `templateLiteralTypes1`,
`importAttributes1`, `iteratorConcat`, `jsonParseWithSource` and `jsonRawJSON2–4`.
They remain outside this bounded selection. No old case was excluded to avoid a failure.

## Inferred types and reproduction

The [pilot review](types-pilot.md) compares all twelve files, including the five changed fingerprints.
All continue to pass the diagnostic gate and have measured type mismatches. The two baseline formats are unchanged.
Use the [runner guide](README.md) for the smoke, full and inferred-type commands. To reproduce the old half,
use a separate checkout of the SharpTS revision above with its own submodule.
Collect each profile's `cases.jsonl` and `summary.json`, and set `SHARPTS_TSTYPES_REPORT_DIR` for the type differences.
Compare the raw reports before regenerating either SharpTS baseline. The final checks ran without update flags
in a separate checkout with the reviewed source changes and a freshly initialized, clean 7.1.2 submodule.
