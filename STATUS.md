# SharpTS implementation status

This document is the canonical present-tense capability matrix for SharpTS. It describes public
behavior, not the history of how a feature landed. Detailed usage belongs in the
[documentation hub](docs/README.md), and changes over time belong in Git history and releases.

Legend: ✅ supported, ⚠️ supported with a documented deviation, ❌ not supported.

## 1. Execution engines

SharpTS has one lexer, parser, type checker, project resolver, and declaration pipeline feeding two
execution backends. The interpreter walks the checked syntax tree. The compiler independently
emits .NET IL and an application-specific runtime. Neither backend is implemented in terms of the
other, so shared tests and conformance baselines enforce their parity contract.

| Capability | Interpreter | Compiled IL | Notes |
| --- | :---: | :---: | --- |
| Run a script or module graph | ✅ | ✅ | Compiled output can target a DLL or executable. |
| Async functions, promises, generators, and top-level module work | ✅ | ✅ | Hosted output has additional lifecycle rules. |
| TypeScript-source debugging | ✅ | ✅ | Interpreter uses the DAP server; compiled mode uses `--debug`/`-g` portable PDBs. |
| Project checking and declarations | ✅ | ✅ | These use the shared front end rather than an execution backend. |
| External .NET interop | ✅ | ✅ | Deployment requirements differ; see [.NET types](docs/dotnet-types.md). |
| Node-compatible built-ins | ✅ | ✅ | Per-API ceilings and deviations are documented below and in the API guide. |

The contract is equal observable behavior for supported language and library features. Intentional
deviations—such as compiled indirect `eval`, selected compiled-only Node ceilings, and hosted ABI
rules—must be documented and tested rather than described as unconditional equivalence. See
[Execution modes](docs/execution-modes.md).

## 2. TypeScript language and type system

| Area | Status | Current surface |
| --- | :---: | --- |
| Primitive and special types | ✅ | `string`, `number`, `boolean`, `bigint`, `symbol`, `null`, `undefined`, `void`, `any`, `unknown`, `never`, `object` |
| Structured types | ✅ | Objects, arrays, tuples, readonly forms, index signatures, optional properties, call and construct signatures |
| Type composition | ✅ | Unions, intersections, aliases, literal types, `keyof`, indexed access, mapped/conditional types, `typeof` in type position |
| Template literal types | ⚠️ | Each expansion supports up to 10,000 combinations (TS2590), 1,048,576 UTF-16 code units of aggregate text and 100,000 placeholders (TS2589). See [limits and measurements](docs/performance/typescript-checker-4194-4195.md). |
| Generics | ✅ | Generic functions, classes, interfaces, constraints, inference, variance annotations, and variadic tuples |
| Narrowing | ✅ | `typeof`, `instanceof`, discriminants, property checks, user predicates, assertion functions, and control-flow narrowing |
| Classes and interfaces | ✅ | Inheritance, structural compatibility, private/protected branding, abstract members, accessors, static blocks, `#private`, parameter properties |
| Functions | ✅ | Declarations, expressions, arrows, closures, overloads, defaults, rest/spread, explicit `this`, async functions, and generators |
| Enums | ✅ | Numeric, string, heterogeneous, and `const enum` forms |
| Decorators | ✅ | TC39 Stage 3 and legacy experimental decorators; metadata is opt-in. |
| Modules | ✅ | ESM imports/exports, re-exports, dynamic import, CommonJS `require`, `export =`/`import =`, namespaces, ambient modules, augmentation |
| [Import attributes](docs/execution-modes.md#ambient-modules-and-import-attributes) | ⚠️ | Ambient patterns select types by attribute. Declaration output preserves `with` clauses. Both engines diagnose unsupported value loads. |
| [Source-phase imports](docs/execution-modes.md#source-phase-imports) | ⚠️ | Check `import source` and `import.source()` with `esnext.modulesource` and emit declarations. Both engines reject execution. |
| JSX/TSX | ✅ | Automatic and classic runtimes, pragmas, intrinsic/component prop checking; SharpTS defaults to `react-jsx`. |
| Projects | ✅ | `tsconfig` discovery/extends, files/include/exclude, references/build mode, incremental/watch, paths/baseUrl, declaration inputs |
| [Shared TypeScript configuration](docs/execution-modes.md#shared-typescript-configuration) | ⚠️ | SharpTS recognizes `contentMappers` and JavaScript import extension options. It skips mapper execution and preserves import paths. |
| Declaration output | ✅ | `.d.ts`, declaration-only output, declaration directories, root/out directory mapping |
| Standard libraries | ✅ | [ES2026 and ESNext library selection](docs/execution-modes.md#standard-libraries) uses embedded TypeScript 7.1.2 declarations. The default remains ES5-rooted. |

SharpTS deliberately keeps its own defaults where .NET output makes TypeScript emit settings
irrelevant: `strictNullChecks` defaults on, most other strictness flags default off,
`strictFunctionTypes` defaults off, and `target`/`module` do not select IL behavior.

In distributive conditional types, SharpTS follows TypeScript 7.1 when checking dependent
constraints. A bound on the original union alone cannot prove that a type argument satisfies
the constraint for each member. An invalid argument produces TS2344.

## 3. JavaScript runtime APIs

| Area | Status | Notes |
| --- | :---: | --- |
| Control flow and exceptions | ✅ | Loops, labels, switch, `try`/`catch`/`finally`, guest `throw`, optional catch binding |
| Operators and destructuring | ✅ | Optional chaining, nullish and logical assignment, spread/rest, array/object patterns |
| [Iterator helpers](docs/execution-modes.md#esnext-iterator-helpers) | ✅ | Both engines support `Iterator.from`, lazy `Iterator.concat` and the ESNext helpers `zip`, `zipKeyed`, `chunks`, `join` and `includes`. |
| Core objects | ✅ | Object/Array/String/Number/Boolean/BigInt/Symbol/Math/JSON/Reflect APIs used by the maintained suite |
| JSON source and raw values | ✅ | Both engines preserve primitive token text for revivers and support exact round trips with `JSON.rawJSON` and `JSON.isRawJSON`. [Library availability](docs/execution-modes.md#json-source-text-and-raw-values) |
| `Array.fromAsync` | ✅ | Both engines collect async iterables, sync iterables and array-like inputs sequentially. [Ordering and compiled limitations](docs/execution-modes.md#collecting-values-with-arrayfromasync) |
| Collections | ✅ | Map, Set, WeakMap, WeakSet, iterators, and async iterators. Map and WeakMap support `getOrInsert` and `getOrInsertComputed`. |
| Date, RegExp, and Intl | ✅ | Broad current surface; locale results follow the host .NET globalization data. |
| Binary data | ✅ | ArrayBuffer, SharedArrayBuffer, DataView, typed arrays, Atomics |
| Uint8Array text conversions | ⚠️ | `fromHex`, `fromBase64`, `toHex`, `toBase64`, `setFromHex` and `setFromBase64` work in both modes. Subclassing Uint8Array remains unsupported. |
| Promises and scheduling | ✅ | Promise combinators, timers, microtasks, abort signals/controllers. Select [ESNext](docs/execution-modes.md#standard-libraries) for per-key inference on `Promise.allKeyed` and `Promise.allSettledKeyed`. |
| Web-shaped APIs | ✅ | URL, URLSearchParams, TextEncoder/Decoder, fetch primitives, streams, Blob, FormData |
| `eval` | ⚠️ | Direct lexical eval in the interpreter; compiled mode uses indirect runtime eval and cannot see compiled locals. |
| `Function` constructor | ⚠️ | Zero-argument construction and a bounded `return this` global-discovery body work in both modes; all other source construction is rejected. See the [execution contract](docs/execution-modes.md#function-construction). |

Map and WeakMap insertion methods keep an existing entry even if its value is `undefined`.
`getOrInsertComputed` validates its callback on every call and invokes it only for a missing
key. A successful callback supplies the final value, including when it inserted the same key
itself. If it throws, its own changes remain visible.

Uint8Array conversions support the standard and URL-safe Base64 alphabets, optional output
padding and the `loose`, `strict` and `stop-before-partial` decoding modes. The two
`setFrom` methods return `{ read, written }` and write only inside the target view.
Complete chunks written before a syntax error stay in the view.

## 4. Node.js built-in modules

SharpTS recognizes bare and `node:` forms for 44 maintained Node module specifiers. This is a
compatible subset, not a claim to implement every export in the corresponding Node release. The
[Node API guide](docs/node-modules-api.md) is the user reference; breadth and depth work is tracked
on [#1282](https://github.com/nickna/SharpTS/issues/1282).

| Category | Modules | Status and boundaries |
| --- | --- | --- |
| Files, paths, and process | `fs`, `fs/promises`, `path`, `path/posix`, `path/win32`, `os`, `process`, `tty`, `module` | ✅ Core sync/async filesystem operations, explicit path variants, process lifecycle and stdio, compiled promise-rejection lifecycle events, host-appropriate POSIX identity calls, real standalone `ppid`, built-in discovery, and scoped literal `createRequire`. |
| Data and utilities | `assert`, `assert/strict`, `buffer`, `console`, `crypto`, `querystring`, `string_decoder`, `url`, `util`, `util/types`, `v8`, `zlib` | ✅ Broad tested subsets. Crypto includes dual-mode KeyObject JWK/DER parity, ECDH conversion/agreement, one-shot Diffie-Hellman, and X.509 inspection; algorithms remain bounded by .NET. `v8` uses a SharpTS-private serialization format and approximate managed-heap statistics. |
| Events and scheduling | `events`, `async_hooks`, `diagnostics_channel`, `timers`, `timers/promises`, `perf_hooks`, `readline`, `readline/promises` | ✅ Includes EventEmitter, AsyncLocalStorage, synchronous diagnostics publication/tracing, timer promises, performance entries/observer, and callback/promise readline surfaces. |
| Streams and networking | `stream`, `stream/consumers`, `stream/promises`, `stream/web`, `http`, `https`, `net`, `tls`, `dgram`, `dns`, `dns/promises` | ✅ HTTP/TCP/TLS/UDP/DNS and stream subsets, including shared TypeScript `dns` and partial `net` facades, strict Node-style IP parsing, asynchronous callbacks, resolver cancellation, and consumers for already-queued Node/Web readables. Live pull-source consumption and a few platform facilities have documented deviations. |
| Processes and isolation | `child_process`, `cluster`, `worker_threads`, `vm` | ⚠️ Main APIs are available. `Worker` uses dedicated OS threads in both modes; eligible compiled workers use isolated collectible realms, while documented cross-realm gaps retain an interpreter-backed compatibility path. See the [worker contract](docs/worker-threads.md). The .NET model does not reproduce every Node isolation or resource-limit option. Some compiled operations require the co-located managed runtime and source payload. |

Modules absent from the maintained surface include `http2`, `inspector`, `repl`,
`sqlite`, and `node:test`. Per-export signatures and examples are in the
[Node API guide](docs/node-modules-api.md).

Several user-facing modules are TypeScript sources embedded from `src/SharpTS/stdlib/node`; host I/O remains
behind narrow primitives or C#/IL implementations. The provider chain and contribution rules are
documented in [`src/SharpTS/stdlib/CONTRIBUTING.md`](src/SharpTS/stdlib/CONTRIBUTING.md).

## 5. .NET integration and hosting

| Capability | Status | Notes |
| --- | :---: | --- |
| `dotnet:` named imports | ✅ | Single-type and namespace forms synthesize a checked surface from reflection. |
| `@DotNetType` declarations | ✅ | Manual curated declarations, closed generics, and overload hints. |
| External DLL/NuGet references | ✅ | `sharpts.json` and repeatable `-r`; used dependencies are copied for compiled output unless suppressed. |
| Delegates and events | ⚠️ | Both modes support them; callbacks follow the source .NET thread, and event deployment may require the managed runtime. |
| Exception mapping | ⚠️ | Interpreter maps common CLR exceptions to JS-style errors; compiled mode currently propagates raw CLR exceptions. |
| Generate interop declarations | ✅ | Managed CLI only: `--gen-decl` inspects types, namespaces, or assemblies. |
| Compile TypeScript for C# | ✅ | Consumers can use normal reflection or a direct assembly reference where the emitted public surface permits it. |
| Managed embedding API | ✅ | Structured compile/run and bounded single-source execution services. It is not a security sandbox. |
| Native AOT host | ✅ | Closed generated interop catalog; open-world reflection and managed-only tooling are excluded. |
| Hosted compiled ABI | ✅ | `--hosted --target dll` emits the versioned hosting contract and requires `SharpTS.Hosting.Abstractions`. |

See [.NET types](docs/dotnet-types.md), [.NET integration](docs/dotnet-integration.md),
[Embedding](docs/embedding.md), and [Native AOT](docs/native-aot.md).

## 6. GUI and tooling

| Capability | Status | Notes |
| --- | :---: | --- |
| Avalonia TypeScript/TSX applications | Supported | Retained/reactive application API, interpreted and compiled guests, Headless tests, Windows publishing, experimental Apple Silicon candidate. |
| Public custom controls | ❌ | No supported public third-party provider or descriptor-registration API; internal provider seams have no compatibility promise. |
| TypeScript-source PDBs | ✅ | Portable PDBs with source documents, sequence points, locals/scopes, and async metadata. |
| Interpreter debug adapter | ✅ | Standalone DAP tool with cooperative breakpoints, stepping, inspection, exceptions, and worker threads. |
| VS Code extension | ✅ | Diagnostics, interop IntelliSense, and separate interpreted and compiled debug commands. |
| Standalone language server | ✅ | Full-mode checked hover, lexical/member completion, call/new signatures, source definitions/references, lexical rename and a bounded ECMAScript `#private` rename domain; interop features in both modes. |
| General property/member rename | Deferred | Public/protected/TypeScript-private, structural and parameter-property rename remains unavailable, including in complete workspaces. |
| Editor formatting | ✅ | The formatter tests pin Prettier 3.9.10. SharpTS advertises no formatting provider. See the [recorded TS/TSX save checks](docs/formatting.md#recorded-shipping-and-native-editing-smoke) for the versions tested. |
| Editor contract validation | ✅ | Six real-stdio suites, formatter evidence and exact installed-tool checks share an Ubuntu/Windows CI aggregate. Shipping VS Code activation, native Neovim full/two-server editing and native Helix full-mode editing have separate recorded evidence. |

See the [GUI overview](docs/gui/README.md), [language server guide](docs/language-server.md), and the
[interpreted](docs/debugging-interpreter.md) and [compiled](docs/debugging-typescript.md) debugging
guides.

For a sole TypeScript server, use `sharpts-lsp --language-features full --diagnostics all`.
For coexistence, use `interop-only --diagnostics sharpts-only`. CLI defaults remain independently
`full` features and `sharpts-only` diagnostics; diagnostics can change live, while feature mode is
fixed at initialization. The [verified editor matrix](docs/language-server.md#verified-editor-arrangements)
records the actual clients, pinned adapter and capability limits. These supported domains do not
claim TypeScript language-service parity.

## 7. Conformance baselines

Both corpora use committed path-by-path baselines. Percentages below are recalculated from the
committed files; `Skipped` entries are policy exclusions rather than passes.

### Test262

The selected Test262 subset has 11,384 entries in each mode and 879 skips in each baseline.

| Mode | Pass | Fail | RuntimeError | ParseError | HarnessError | Timeout | Skipped | Pass / all | Pass / non-skipped |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Interpreted | **9,291** | 878 | 326 | 10 | 0 | 0 | 879 | **81.61%** | **88.44%** |
| Compiled | **8,090** | 1,779 | 606 | 10 | 18 | 2 | 879 | **71.06%** | **77.01%** |

These totals establish current capability; they do not make one engine the reference
implementation for the other. Any disagreement can identify a bug in either backend. The completed
interpreter parity effort is recorded in [#1279](https://github.com/nickna/SharpTS/issues/1279);
ongoing harness and coverage work is tracked in
[#1280](https://github.com/nickna/SharpTS/issues/1280). See the
[Test262 runner guide](tests/conformance/SharpTS.Test262/README.md).

### TypeScript conformance

The [pinned TypeScript 7.1.2 baseline](tests/conformance/SharpTS.TypeScriptConformance/baselines/interpreted.txt)
covers 545 cases, including the 36 cases in the CI smoke check. All 545 match the configured
diagnostics. The [migration report](tests/conformance/SharpTS.TypeScriptConformance/migration-7.1.2.md)
compares both corpora and describes six uncovered JSX variants and the separate 12-file inferred-type pilot.
See the [runner guide](tests/conformance/SharpTS.TypeScriptConformance/README.md)
for the comparison rules. Separate tests cover [intentional TypeScript 7.1 differences](docs/performance/typescript-checker-4194-4195.md).

## 8. Performance

The [checker experiments](benchmarks/checker-optimization/README.md) isolate type checking
and compare diagnostics, inferred types and editor results across four independent trials.

SharpTS maintains two complementary suites: an external whole-program comparison against Node/Bun
and managed BenchmarkDotNet microbenchmarks against C# ceilings. Current measurements and exact
reproduction commands live in [`benchmarks/cross-runtime/README.md`](benchmarks/cross-runtime/README.md); this status page does
not freeze historical benchmark magnitudes.

## 9. Current known gaps

- Type aliases are validated lazily in some paths, so an error in an unused alias can be reported
  later than `tsc` reports it.
- A compiled dynamic-index miss on a plain object can produce `null` rather than `undefined`.
- Compiled indirect `eval` cannot access compiled local variables.
- General source construction through `Function` is unsupported; only the bounded forms documented above work.
- Compiled .NET interop propagates raw CLR exceptions rather than applying the interpreter's
  JavaScript error-name mapping.
- `AsyncLocalStorage.run`/`exit` do not yet forward optional trailing arguments through the
  embedded TypeScript facade.
- Node compatibility is intentionally a maintained subset; unsupported modules and per-export
  ceilings should be checked before porting a Node application.
- GUI custom-control providers are internal implementation seams, not a public extension API.
