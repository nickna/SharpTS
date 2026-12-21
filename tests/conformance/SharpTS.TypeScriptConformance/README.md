# SharpTS TypeScript Conformance Runner

Runs SharpTS's type checker against the canonical [microsoft/TypeScript](https://github.com/microsoft/TypeScript) conformance corpus and diffs our diagnostics against `tsc`'s `*.errors.txt` baselines. Mirrors the shape of `tests/conformance/SharpTS.Test262/`.

The diagnostic-parity campaign in [#1281](https://github.com/nickna/SharpTS/issues/1281)
is complete. Per-node inferred-type baseline work is tracked separately in
[#88](https://github.com/nickna/SharpTS/issues/88).

## Pinned TypeScript version

The `external/typescript` submodule pins [v7.1.2](https://github.com/microsoft/TypeScript/tree/v7.1.2)
at `715a8bf8d11b6ffac48be74167ea8caefa09e7a7`. The gate compares the index gitlink,
submodule HEAD and baseline header, verifies `tsc/internal/core/version.go` and rejects
missing, modified or untracked inputs. It reads checked-in references directly.
There is no live `tsc` invocation or Node dependency. See the
[6.0.3 to 7.1.2 review](migration-7.1.2.md) for the report and case selection.

## Bounded CI gate

From the repository root, in PowerShell 7:

```powershell
./scripts/test-typescript-conformance.ps1
```

This is the same command used by CI. It acquires the pinned corpus, builds the
Release harness, runs its gate-policy tests and the baseline fact, and requires a
fresh successful baseline summary and a non-empty TRX result. Other corpus facts
(including the broad inferred-type parser sweep) are excluded by an explicit
test filter so additions to those suites cannot silently expand the smoke budget.
`-NoBuild` reuses a Release build; `-NoAcquire` validates an existing clean checkout
without fetching it. `-ResultsDirectory <path>` relocates artifacts.

The `typescript-conformance` job runs once on Ubuntu on the existing `full` CI
route, for both pull requests and eligible main pushes. The aggregate `Gate`
requires it to succeed. Documentation-only and proven C# trivia-only changes
retain their existing routes and skip this job; the classifier and push path
filters are unchanged. Harness/config/baseline/script/workflow changes select
the full route. Test262 execution remains owned by #1280.

`config/smoke.json` explicitly selects **36 files** from the existing
`baselines/interpreted.txt`; there is no separate smoke baseline. Selected paths
must exist and appear in the committed baseline. Coverage includes:

| Area | Representative cases |
|---|---|
| Parser and recovery diagnostics | `invalidTaggedTemplateEscapeSequences`, `inferTypesInvalidExtendsDeclaration`, `jsxParsingError1`, `jsxUnclosedParserRecovery` |
| Type relationships and inference | tuple/array and optional call signatures, conditional and mapped types, `keyof`/indexed-access valid and error cases, union/intersection/literal/`this` types |
| Declarations and control flow | classes, functions, interfaces with call/construct signatures, generic base types, aliases, enums, decorators, assignment narrowing, `if` flow and constrained switches |
| Libraries and modern syntax | symbols, Object values/entries, Promise finally, bigint library selection, logical assignment, ES2026 Math and Array APIs |
| JSX and programs | tuple children, generic tag inference, ambient global modules and multi-file export-as-namespace and source-phase imports |

Every case retains the harness's `(line, TSnnnn)` diagnostic matching policy.
The gate fails on regressions, new passes, any other bucket/skip-reason changes,
unbaselined selections, or removed entries in a full run. It also fails for a
missing/empty baseline, missing corpus/files/folders, an empty selection, or a
run without meaningful checker comparisons. Both expected-error and valid-input
cases must execute. Baseline-update mode is explicitly rejected by the gate.

The smoke fact has a **120-second total execution budget**, with the existing
**5-second per-case timeout**. A timeout stops the gate; it does not keep launching
checks alongside an abandoned checker task. VSTest has a **3-minute hang timeout**
without memory dumps, the acquisition/build/test step has an **8-minute ceiling**,
and the job has **10 minutes** including artifact upload. These are ceilings, not
performance assertions; normal runs should finish well below them.

The smoke selection includes 22 expected-error inputs and 14 valid inputs. The
gate also checks that `globalThisAmbientModules.ts` loads both TS2339 errors at
lines 8 and 11. CI verifies the embedded declarations and compiler version
with `./scripts/sync-typescript-libs.ps1` after the smoke comparison.

CI always uploads the `typescript-conformance` artifact for seven days. Each run
has its own directory containing:

- `inputs.json`: corpus SHA, reference version, SDK and selected profile.
- `cases.jsonl`: every completed case, old/new bucket, and expected/actual diagnostic tuples; flushed after each case.
- `diagnostic-diff.txt`: changed cases with missing/extra diagnostics and error messages, plus removed entries.
- `summary.json`: completed comparison, counts, elapsed time and all baseline changes.
- `conformance.trx` and `test.log`: test failures and stack traces; `failure.txt` also explains setup or process failures.

An interrupted run may have only partial artifacts. Absence of a fresh completed
summary is itself a gate failure; stale artifacts cannot satisfy a later run.

### Investigating a failed gate

Check `inputs.json` first to confirm the selected profile and reference revision.
For a diagnostic regression, look up the stable case ID in `cases.jsonl` or
`diagnostic-diff.txt`. The latter shows missing and extra codes with line numbers.
A missing reference directory or a broken resolver should fail the policy test for
`globalThisAmbientModules.ts` before any baseline update is considered.

## Broader manual baseline run

```powershell
./scripts/test-typescript-conformance.ps1 -Profile full
```

This uses `config/subset.json` and compares all **545 committed cases**, including
selection additions/removals, with the same acquisition, reporting and baseline
policy. Its fact budget is ten minutes, per-case timeout five seconds, and VSTest
hang timeout twelve minutes. Run it before broad checker refactors, corpus or
selection updates, and during manual baseline reviews. It stays off the normal
PR route. Run the standalone project without the script to include all harness
unit and inferred-type infrastructure tests as well.

## Initial setup

The script handles acquisition. To initialize just the reference checkout manually, run

```bash
git -c core.longpaths=true submodule update --init --depth 1 external/typescript
```

## Running locally

This project is **not** included in `SharpTS.sln`. Solution-level `dotnet build`
and `dotnet test` won't pick it up; CI invokes the bounded gate separately. To run
all harness tests locally, invoke explicitly:

```bash
dotnet test tests/conformance/SharpTS.TypeScriptConformance/SharpTS.TypeScriptConformance.csproj
```

The configured subset covers type relationships, conditional, `keyof`, indexed
access, alias, mapped, union, intersection, literal, and `this` types; symbols;
classes; type parameters; functions; interfaces; expressions; control flow;
enums; decorators; modern ECMAScript libraries; and representative TSX inputs.
It builds each multi-file test as a program, diffs SharpTS diagnostics against
`tsc`'s `*.errors.txt` baseline, and compares the bucket distribution against the
committed baseline at `baselines/interpreted.txt`.

The 545 selected files all match the configured expectations, including
357 expected-error cases and 188 with empty expected sets. The latter include
[six JSX cases](migration-7.1.2.md#coverage-limits) whose additional `jsx=`
variants the runner does not compare. The 7.1 test data lives under `tsc/testdata`. Paths in configs,
skip lists, reports and the baseline stay relative to that directory, starting
with `tests/cases/conformance/`.

Set `SHARPTS_TSCONFORMANCE_DUMP_FAILURES=1` to print every failing test's
missing and extra `(line, TSnnnn)` tuples. Use this before implementing a
diagnostic-parity cluster so the triage reflects the currently pinned corpus.

## Updating the baseline

After an intentional change (new feature, fixed parser bug, refined diagnostic), regenerate the committed baseline:

```bash
SHARPTS_TSCONFORMANCE_UPDATE_BASELINE=1 dotnet test tests/conformance/SharpTS.TypeScriptConformance/SharpTS.TypeScriptConformance.csproj
```

Same shape as `SHARPTS_TEST262_UPDATE_BASELINE=1`. Commit the regenerated `baselines/interpreted.txt` alongside the change so reviewers see what shifted.
Sandboxed runners can additionally set
`SHARPTS_TSCONFORMANCE_BASELINE_OUTPUT` to a writable artifact path, then
copy that generated file into `baselines/interpreted.txt`. Set it to `-` when
the test host has no writable filesystem; entries are emitted to test output
with a `baseline-entry:` prefix and the versioned header with a
`baseline-header:` prefix.

## Bucket model

Each test classifies into one of:

| Bucket | Meaning |
|---|---|
| `Pass` | Diagnostic set matches the baseline (or both empty). |
| `Fail` | Diagnostic set differs from the baseline. |
| `ParseError` | Source failed to lex or parse before the type checker ran. |
| `TypeCheckError` | Checker threw something unrecoverable — distinct from "checker found errors." |
| `Skipped` | Skipped per directive policy or explicit by-path skip. |
| `HarnessError` | Setup error: couldn't read test, baseline parse failed, etc. |

`Skipped` carries a reason suffix (`Skipped:directive:usedefineforclassfields`,
`Skipped:explicitly-skipped`) so
the diff harness can tell different skip causes apart.

## Baseline file contract

The committed baseline is consumed outside this repository, including by the
`sharpts-www` conformance explorer. Its first and only comment line has this
machine-readable shape:

```text
# SharpTS baseline-format=1 suite=TypeScript corpus=<40-character-git-sha> — ...
```

Every remaining non-empty line is `<test-path> <Bucket[:reason]>`. Paths contain
no spaces. The closed bucket vocabulary is `Pass`, `Fail`, `ParseError`,
`TypeCheckError`, `HarnessError`, and `Skipped:<reason>`. Any format or
vocabulary change must bump `baseline-format`; consumers must reject versions
and buckets they do not know.

Official aggregation uses every result except `Skipped:*` in the denominator.
Only `Pass` contributes to the numerator. All other non-skipped buckets count as
not passing, while skipped results are reported separately and never folded into
the percentage.

## Match strategy

Diagnostics match on `(line, tsCode)` tuples. Column is intentionally dropped — TS rewords messages and column drift is endemic. The `tsCode` field on every type-checker diagnostic comes from the work in [#95](https://github.com/nickna/SharpTS/issues/95): each `throw new TypeCheckException(...)` site in `TypeSystem/` is tagged with the closest canonical `TSnnnn` code.

Diagnostics with no `tsCode` (SharpTS-only — e.g. `@DotNetType` integration errors) are excluded from baseline matching for that test rather than forcing a fail.

## Inferred-type pilot

The independent `*.types` track for [#88](https://github.com/nickna/SharpTS/issues/88)
compares checked source types with TypeScript's committed observations. It never
executes a guest program, invokes `tsc`, or regenerates upstream references.

- `TypeScriptBaselineResolver` selects plain or target/module-configured
  `.errors.txt` and `.types` files through the same deterministic algorithm.
  In multi-value directives the last supported target and module win. The
  resolver drops removed ES3/ES5 and AMD/UMD/System variants, ignores negative
  exclusions and maps a wildcard to ESNext. An ES5-only case retains ES5 declarations.
  A missing compatible file is a typed `NoBaseline` result; unsupported
  harness axes are not guessed, and equally specific matches are reported as
  ambiguous.
- `TypesBaselineParser` reads the pinned writer format into ordered,
  source-backed observations containing virtual filename, one-based source
  line, source-line text, observed node text, occurrence ordinal, expected type
  text, and optional underline metadata.
- The parser receives the metadata parser's virtual source files as the
  coordinate authority. This distinguishes real blank source lines from blank
  separators inserted only for baseline readability.

`TypeScriptTypesConformanceRunner` uses the diagnostic runner's same program
construction, compiler options, libraries, directives and virtual file roots.
Every pilot file must still pass its diagnostic comparison, including matching
expected errors. Only the type track opts into checker source metadata.
`EditorSemanticIndex.GetSourceTypeObservations` copies immutable checked displays
for exact source documents; it performs no new checking or name resolution.
Aliases use naturally requested expansions. Unresolved lazy aliases, unavailable
facts and unsupported shapes stay visible instead of becoming `any`.

The shared checked-type renderer also serves declaration emit. Conformance mode
retains literals, union/intersection order, public overloads and generator type
domains. It is culture invariant, does not truncate, detects anonymous cycles,
and returns `UnsupportedTypeDisplay` when a faithful representation is unavailable.
Source order puts a parent before contained expressions. Match keys combine
virtual file, one-based line, exact node text and its occurrence ordinal; ambiguous
keys are harness failures. Only line endings and path separators are normalized.

The fixed 12-file cohort is `config/types-subset.json`. It covers aliases,
conditional inference, intersections, literals, logical assignment, libraries,
bigint and symbol property accesses. Its report is [types-pilot.md](types-pilot.md).
Run it explicitly after acquiring the pinned corpus:

```powershell
dotnet test tests/conformance/SharpTS.TypeScriptConformance/SharpTS.TypeScriptConformance.csproj -c Release `
  --filter FullyQualifiedName~TypeScriptTypesConformanceTests
```

`baselines/types.txt` has its own `suite=TypeScriptTypes` versioned header,
per-file counts and a SHA-256 fingerprint of each complete comparison result.
It does not modify `baselines/interpreted.txt` or the diagnostic
vocabulary consumed by the website. The type outcomes are:

| Outcome | Meaning |
|---|---|
| `Pass` | Every expected observation matches; no extra observations. |
| `Mismatch` | Type text, missing coverage or extra coverage differs. |
| `Unsupported` | All differences are explicitly unsupported checked displays. |
| `NoBaseline` | The pin has no compatible `.types` reference. |
| `HarnessError` | Setup, ambiguous keys, checking or diagnostic prerequisite failed. |

Individual differences retain `TypeTextMismatch`, `MissingSharpTSObservation`,
`ExtraSharpTSObservation`, `UnsupportedSharpTSType` and `HarnessError`, plus source
keys and expected/actual text. `SHARPTS_TSTYPES_DUMP_FAILURES=1` prints those diffs;
`SHARPTS_TSTYPES_REPORT_DIR=<directory>` writes one structured JSON report per file.
Missing and unsupported observations never count as matches. A text mismatch may
be semantic or display-only; the report records that distinction after triage.

Every baseline row, count and result fingerprint must match exactly on normal
runs, so even a changed mismatch with unchanged counts requires review. To review an intentional
change, set `SHARPTS_TSTYPES_UPDATE_BASELINE=1` and rerun the same filter. Inspect
the structured diffs and commit the reviewed baseline with the change. Generate
twice and require no diff before committing. Clear the update variable before
normal verification. The diagnostic update variable has no effect on this track.

## JavaScript inputs

Selected tests that opt into `@allowJs` / `@checkJs` are measured. Their
virtual `.js` and `.jsx` roots use the same parser, resolver, and checker as the
SharpTS CLI; this diagnostics-only runner does not emit JavaScript. JavaScript-
specific semantic gaps remain visible as `Fail` instead of being skipped.

## Library selection

The runner loads the compiler's embedded copy of the pinned TypeScript
distribution's `lib.*.d.ts` graph from `src/SharpTS/Modules/TypeScriptLibResources71`,
including triple-slash library references. `@lib`, `@target`, `@noLib`,
declaration-file roots, and visible `@types` packages flow through the same
program resolver as the CLI. Missing-surface diagnostic differences are
measured as `Fail`; the pinned lib graph makes them actionable checker or
resolver gaps rather than harness skips.

The runner and CLI use the same [7.1.2 declaration bundle](../../../src/SharpTS/Modules/TypeScriptLibResources71/README.md)
and compiler version for `typesVersions`. A fixture with `@target: es2026` selects
`lib.es2026.full.d.ts` unless `@lib` or `@noLib` overrides it. The SharpTS CLI's
`--target` still selects .NET output.

## Configuration

| File | Purpose |
|---|---|
| `config/subset.json` | Folders and explicit files to enumerate, per-test timeout, paths to skip-files. Explicit files support small, reviewable coverage rollouts. |
| `config/skip-directives.txt` | Directive names (lower-cased) whose presence in a test's `// @<key>: <value>` header short-circuits the run as `Skipped:directive:<name>`. |
| `config/skip-tests.txt` | Stable case IDs relative to `tsc/testdata` for explicitly skipped tests. |

## Layout

| Path | Purpose |
|---|---|
| `external/typescript/` | Vendored TS repo (submodule, pinned to v7.1.2) |
| `external/typescript/tsc/testdata/tests/cases/conformance/` | Upstream conformance fixtures |
| `external/typescript/tsc/testdata/baselines/reference/conformance/` | `tsc`'s `*.errors.txt` / `*.js` / `*.types` baselines |
| `external/typescript/tsc/testdata/tests/lib/` | Support fixtures exposed under `/.lib/` |
| `external/typescript/tsc/internal/bundled/libs/` | Embedded `lib.es*.d.ts`, `lib.dom.d.ts`, and WebWorker declaration inputs |
| `tests/conformance/SharpTS.TypeScriptConformance/baselines/interpreted.txt` | Our committed baseline |

## See also

- `tests/conformance/SharpTS.Test262/` — equivalent project for the ECMA-262 / JavaScript spec; this one mirrors its harness shape.
- [#1281](https://github.com/nickna/SharpTS/issues/1281) — completed diagnostic-parity campaign.
- [#88](https://github.com/nickna/SharpTS/issues/88) — per-node inferred-type baseline parity.
