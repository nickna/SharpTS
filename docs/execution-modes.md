# Execution modes and CLI

SharpTS shares one parser, type checker, module resolver, and project model across interpretation
and compilation. Choose a command by the artifact you need, then rely on the parity contract below
for supported behavior.

## Command map

| Goal | Command | Result |
| --- | --- | --- |
| Start the REPL | `sharpts` | Interactive interpreted session |
| Run a program | `sharpts app.ts` | Interprets the module graph immediately |
| Type-check one program | `sharpts --noEmit app.ts` | Diagnostics only |
| Check a project | `sharpts -p .` | Checks roots selected by `tsconfig.json`; no runtime assembly |
| Check project references | `sharpts --build` | Checks the reference graph in dependency order |
| Compile a DLL | `sharpts --compile app.ts` | `app.dll` plus `app.runtimeconfig.json` |
| Compile an executable | `sharpts --compile app.ts --target exe` | Platform executable output |
| Emit declarations | `sharpts --compile app.ts --declaration` | Assembly plus checked `.d.ts` files |
| Emit declarations only | `sharpts --compile app.ts --emitDeclarationOnly` | `.d.ts` files without an assembly |

Arguments after a script are exposed through `process.argv`. Use `--` when a guest argument begins
with `-`:

```bash
sharpts app.ts -- --verbose input.txt
```

## Interpreted programs

```bash
sharpts app.ts
```

The interpreter executes the checked syntax tree and is the shortest development loop. It supports
the same project discovery, external-reference configuration, TypeScript strictness flags, JSX
settings, and module resolver used by compilation. `-r/--reference` and the nearest `sharpts.json`
apply in this mode too.

Interpretation is also used by the REPL. An interpreted program's workers receive isolated
interpreters; a compiled program runs eligible worker graphs as newly compiled IL in isolated
collectible realms and retains a documented compatibility fallback for cross-realm features still
being ported. See [Worker threads](worker-threads.md). Interpretation ships no output artifact.

## Compiled output

```bash
sharpts --compile app.ts -o out/app.dll
dotnet out/app.dll
```

`--compile` emits .NET IL directly. The default target is `dll`; `-t exe` or `--target exe` selects
an executable. Built-in executable bundling is supported on Windows and Linux. DLL output is the
portable choice for hosting, C# references, and other platforms.

| Option | Meaning |
| --- | --- |
| `-o <path>` | Set the output path. |
| `-t, --target dll\|exe` | Select a DLL (default) or executable. |
| `--bundler auto\|sdk\|builtin` | Choose executable bundling. `auto` permits fallback; an explicit mode fails instead of changing technique. |
| `--gc-profile workstation\|adaptive\|throughput` | Select deployment GC policy. Workstation is the conservative default; adaptive is recommended for measured allocation-heavy services; throughput is an expert fixed-server opt-in. |
| `--preserveConstEnums` | Keep `const enum` declarations instead of inlining them. |
| `--ref-asm` | Shape output for use as a C# reference assembly. |
| `--sdk-path <path>` | Override the .NET SDK reference-assembly location. |
| `--verify` | Run IL verification after emission. |
| `--msbuild-errors` | Format compiler diagnostics for MSBuild. |
| `--quiet` | Suppress success messages. |
| `--standalone` | Suppress automatic copies of soft runtime and external interop dependencies. |

### GC deployment profiles

GC selection is deployment policy, not a JavaScript semantic or IL optimization. The default
`workstation` profile minimizes startup and memory risk for interactive, one-shot, and unknown
programs. `adaptive` enables concurrent server GC with dynamic adaptation (DATAS) and is the
recommended starting point for sustained allocation-heavy services:

```bash
sharpts --compile service.ts --gc-profile adaptive -o service.dll
```

`throughput` disables DATAS and uses fixed server heaps. It can consume hundreds of megabytes more
than the other profiles and should be selected only after deployment-specific measurement. The
profile is propagated identically into DLL runtimeconfig files and both executable bundlers. See
the [benchmark decision record](../benchmarks/gc-profiles/decision.md) for cross-platform evidence.

### Conditional runtime dependencies

The emitted program contains its ordinary JavaScript runtime and normally has no metadata
dependency on `SharpTS.dll`. Some features deliberately late-bind to the managed SharpTS runtime,
including compiled `eval`, Proxy/Intl paths, selected `vm` behavior, and dynamic .NET events.
The compiler records these requirements and copies `SharpTS.dll` beside the output only when one is
present. Pure programs do not receive that copy.

External assemblies used by `.NET` interop are hard dependencies. The compiler normally copies
the used assemblies and their copy-local closure. `--standalone` suppresses both kinds of automatic
copy; it does not remove the program's need for them. A soft-dependent feature then raises a clear
runtime error, and hard dependencies must be deployed by the application.

### Hosted DLL output

`--hosted` is an advanced compiler option used by `SharpTS.Hosting` and the GUI host:

```bash
sharpts --compile guest.ts --target dll --hosted -o guest.dll
```

It emits the versioned hosted program factory and lifecycle contract, copies
`SharpTS.Hosting.Abstractions`, and permits host-controlled initialization and event-loop shutdown.
It is valid only with `--target dll`; a hosted DLL is not a normal command-line entry assembly.
Application hosts should consume the public hosting abstractions instead of reflecting over the
generated `$`-prefixed implementation types.

## Projects and build mode

SharpTS discovers `tsconfig.json` next to or above a named script. Use `-p/--project` to select a
file or directory explicitly, or `--no-tsconfig` to disable discovery:

```bash
sharpts -p ./configs/tsconfig.json
sharpts -p . --watch
sharpts --build
sharpts --build packages/app --force
```

Project commands type-check the roots selected by `files` and `include`; they do not produce a
runtime assembly. Imports can still bring an excluded file into the semantic program. Supported
project behavior includes `extends`, references/composite projects, incremental state, watch mode,
`baseUrl`/`paths`, declaration inputs, JavaScript roots, and classic, Node, and bundler module
resolution.

| Option | Meaning |
| --- | --- |
| `-p, --project <path>` | Select a `tsconfig.json` file or containing directory. |
| `-b, --build [projects...]` | Check a project-reference graph. |
| `-w, --watch` | Recheck affected project inputs after changes. |
| `--incremental` | Reuse SharpTS build state when inputs are unchanged. |
| `--force` | Ignore build state and recheck the graph. |
| `--no-tsconfig` | Skip configuration discovery for a script/compile command. |
| `--showConfig` | Print the resolved configuration and value sources as JSON, then exit. |

Command-line settings win over configuration. SharpTS accepts `target` and `module` in
`tsconfig.json` and uses the CLI's `--target` option to select .NET output.

### Shared TypeScript configuration

A shared `tsconfig.json` can include these TypeScript 7.1 settings.

```json
{
  "contentMappers": [],
  "compilerOptions": {
    "rewriteRelativeImportExtensions": true,
    "disableDynamicImportExtensionRewriting": true
  }
}
```

SharpTS recognizes top-level `contentMappers` and skips mapper package resolution and
execution. Both extension options control JavaScript emit. SharpTS ignores them for
.NET IL and preserves the original paths in static imports, dynamic imports and
emitted declarations. For example, `"./dep.ts"` keeps its `.ts` extension.

Normal runs stay quiet about these settings. Misspelled keys and keys in the wrong
section still produce warnings. Run `sharpts --showConfig -p .` to see ignored options
and their source files in `sharpts.notes`, including settings inherited through
`extends`. Set `SHARPTS_TSCONFIG_VERBOSE=1` to print the notes during a regular run.

### Standard libraries

SharpTS defaults to the ES5-rooted `lib.d.ts` graph with DOM, worker import scripts and
Script Host declarations. Select ES2026 explicitly on the command line or in a project.

```bash
sharpts --lib es2026,dom app.ts
sharpts --noEmit --lib es2026,webworker worker.ts
```

```json
{ "compilerOptions": { "lib": ["es2026", "dom"] } }
```

`es2026` includes ES2025 and the array, collection, error, iterator, JSON, math and
typed array additions. Select individual components with names such as `es2026.iterator`.
`es2026.full` adds the browser declarations, DOM iterables, worker import scripts and
Script Host. `esnext` includes ES2026 and proposal declarations. The older names
`esnext.array`, `esnext.collection`, `esnext.error` and `esnext.typedarrays` resolve
to their ES2026 components. The short names `es6` and `es7` select the `es2015` and
`es2016` core libraries, respectively. Add `dom` explicitly for browser APIs.
Use `--noLib` to skip automatic library loading.

With `--lib es2026,dom`, `Math.sumPrecise` accepts an iterable of numbers and returns
a number. `Error.isError` and `JSON.isRawJSON` narrow unknown values to `Error` and
`RawJSON`. The same selection includes the new `Map` and `WeakMap` insertion methods,
`Uint8Array` hex and Base64 conversions, `Array.fromAsync` and `Iterator.concat`.
An explicit `--lib es2025,dom` omits these additions.

The interpreter and compiled output both support lazy concatenation. This program prints
`1,2` with `--lib es2026,dom`.

```ts
console.log(Iterator.concat([1], [2]).toArray().join(","));
```

`Iterator.concat` reads each input's iterator method when called and opens each source
only when needed. Inputs must be iterable objects. A primitive string throws a `TypeError`.
Returning early closes the active iterator and leaves later inputs unopened.

Select `--lib esnext,dom` for the proposed `Promise.allKeyed` and
`Promise.allSettledKeyed` declarations. Both infer each key independently, including
symbol keys, and preserve optional properties. The result properties are writable
even for readonly inputs. Check the status of each settled result before reading
its value or rejection reason.

```ts
async function report() {
    const jobs = { label: Promise.resolve("items"), count: 3 } as const;
    const values = await Promise.allKeyed(jobs);
    const label: string = values.label;
    const settled = await Promise.allSettledKeyed(jobs);
    if (settled.count.status === "fulfilled") {
        console.log(label, settled.count.value);
    }
}
report();
```

Library selection controls declarations. It does not implement every declared API or
change the .NET output selected with `--target`. SharpTS embeds the
[TypeScript 7.1.2 files](../src/SharpTS/Modules/TypeScriptLibResources71/README.md)
and can resolve additional custom libraries from a project's `node_modules/typescript/lib`.
Package `typesVersions` resolution and the conformance suite still use TypeScript 6.0.3.

### ESNext iterator helpers

Use `--lib esnext,dom` or add `esnext.iterator` to a library set such as `es2026,dom`.
TypeScript 7.1.2 keeps all five methods outside the ES2026 declarations. They work on
synchronous iterators in the interpreter and compiled output.

```ts
const pairs = Iterator.zip([[1, 2], ["red", "blue"]]);
console.log(pairs.map(row => row[0] + "=" + row[1]).join(", ")); // 1=red, 2=blue

const rows = Iterator.zipKeyed(
    { label: ["a", "b"], count: [3] },
    { mode: "longest", padding: { count: 0 } }
);
console.log(rows.map(row => row.count).includes(0, 1)); // true
console.log(Iterator.concat([1, 2], [3]).chunks(2).join(" / ")); // 1,2 / 3
```

`zip` produces arrays. `zipKeyed` produces objects with a null prototype, using
enumerable own keys including symbols and skipping inputs whose value is `undefined`.
Both acquire inputs when called and pull values from left to right as each row is
requested. Use iterable objects or iterators as inputs. Primitive strings are rejected.
Returning early closes open inputs in reverse order.

Pass custom iterators directly to the zip methods. The interpreter's existing
`Iterator.from` adapter accepts a limited set of built-in objects and generators.
For precise types when a column is a set, specify its element type, for example
`new Set<number>([1, 2])`. SharpTS can infer `any` for an unannotated set.

| Mode | Behavior when lengths differ |
| --- | --- |
| `shortest` (default) | Stop as soon as one input finishes. |
| `strict` | Throw a `TypeError` when a mismatch is observed. |
| `longest` | Fill missing values with `undefined` or the corresponding value from `padding`. Supply an iterable object for `zip` or an object keyed like the inputs for `zipKeyed`. |

`chunks(size)` pulls at most one group per request and keeps the last partial group.
Sizes must be integers from 1 through 4,294,967,295. `join(separator)` consumes the
iterator, defaults to a comma and treats nullish values as empty strings.
`includes(value, skippedElements)` uses SameValueZero, so it can find `NaN`, and closes
the iterator on a match. The optional skip count accepts nonnegative safe integers
and positive infinity.

The implementations follow the [May 29, 2026 joint iteration draft](https://tc39.es/proposal-joint-iteration/),
the [July 6, 2026 chunking draft](https://tc39.es/proposal-iterator-chunking/) for `chunks`,
the [October 10, 2026 join draft](https://tc39.es/proposal-iterator-join/) and the
[August 8, 2026 includes draft](https://tc39.es/proposal-iterator-includes/).

### Ambient modules and import attributes

Include a declaration file such as `assets.d.ts` in the project's `files` or `include`.
Different attribute requirements can describe different types for the same path.

```ts
// assets.d.ts
declare module "*" with { type: "text" } {
    const text: string;
    export default text;
}
declare module "*" with { type: "bytes" } {
    const bytes: Uint8Array;
    export default bytes;
}
```

```ts
// main.ts
import text from "./asset" with { type: "text", lang: "en" };
import bytes from "./asset" with { type: "bytes" };
export { default as content } from "./asset" with { type: "text" };
const title: string = text;
const size: number = bytes.length;
```

Run `sharpts --noEmit main.ts` to check this example without an asset on disk.
An attributed declaration needs one `*` in its name. Each required attribute must
match exactly. Imports can supply extra attributes. SharpTS prefers a strict superset
of matching requirements, then the longest prefix before `*`, then the first
declaration. An ordinary import first tries an exact module or a physical file.

`--emitDeclarationOnly` preserves the attributes on imports, re-exports and ambient
declarations. Type-only bindings disappear at runtime. Both engines report an error
before executing a value import or re-export with nonempty attributes. Ambient
declarations provide types only. SharpTS includes no text, CSS or binary asset loader.

### Source-phase imports

Use `--lib esnext` or add `esnext.modulesource` to a library set such as `es2026`
to check imports of uninstantiated module sources. The static binding has type
`AbstractModuleSource`. The dynamic call returns `Promise<AbstractModuleSource>`.

```ts
import source program from "./module.wasm";
export { program };
export const pending = import.source("./module.wasm");
```

```bash
sharpts --no-tsconfig --noEmit --lib esnext library.ts
sharpts --no-tsconfig --compile library.ts --lib esnext --emitDeclarationOnly --declarationDir types
```

These standalone commands skip project discovery and work without `module.wasm`
on disk. In a project, include `library.ts` in the root files. The emitted declaration preserves
`import source` and the inferred promise type. In `import source from "./dep"`,
`source` is an ordinary default binding. The usual rules for loading `./dep` apply.

TypeScript 7.1 allows source-phase imports with `module` set to `esnext`, `nodenext`
or `preserve`. Static source imports also require an ES module when using `nodenext`.
SharpTS ignores JavaScript module emit settings when checking .NET projects, so it
does not enforce those output restrictions. The interpreter checks each module graph
before executing it. Code in the entry graph can run before a later `import()` or
`require()` loads a graph containing a source-phase import. The interpreter rejects
that graph before executing any of its modules. IL compilation also rejects
source-phase imports. SharpTS never loads or instantiates the source-phase target
and provides no WebAssembly engine.

## Declaration output

Declaration flags apply to `--compile` and project commands:

```bash
sharpts --compile src/library.ts --declaration
sharpts --compile src/library.ts --emitDeclarationOnly --declarationDir types
sharpts -p .
```

`--declaration` emits checked `.d.ts` files; `--emitDeclarationOnly` implies declarations and
suppresses the .NET assembly; `--declarationDir` selects their root. The matching configuration
properties are `declaration`, `emitDeclarationOnly`, `declarationDir`, `rootDir`, and `outDir`.

## Debugging compiled TypeScript

```bash
sharpts --compile app.ts --debug
```

`--debug`/`-g` writes a portable PDB beside the assembly with TypeScript source documents,
checksums, sequence points, scopes, and async mappings. Keep the `.pdb` with the assembly and avoid
moving source files if the debugger does not have source remapping. See
[Debugging compiled TypeScript](debugging-typescript.md).

## Compilation timings

```bash
sharpts --compile app.ts --timings
sharpts --compile app.ts --timings-json > timings.json
```

`--timings` writes a human-readable ordered phase report to stderr. `--timings-json` writes the
report as the only stdout content so it can be piped into tooling. Failures include the phases
reached through the failing phase. The flags are mutually exclusive, cannot be combined with
`--showConfig`, and are not suppressed by `--quiet`.

Conditional phases—such as declaration emission, verification, bundling, runtime/dependency
copying, and packaging—appear only when they execute.

## Parity contract and deviations

For supported language and library features, interpreted and compiled programs should have the
same observable result. Every normal feature test should run in both modes. A backend-specific test
or behavior needs an explicit reason and documentation.

### JSON source text and raw values

Both engines give each `JSON.parse` reviver call a fresh third argument. For an unchanged
primitive, `context.source` contains the exact JSON token, including quotes, escapes and
exponents. Containers, added properties and changed values have no own `source` property.
The parser tracks source only when the reviver is callable.

Use the token to recover an integer that would otherwise round when converted to a JavaScript
number. This example works with `--lib es2026,dom` in both modes.

```ts
const id = JSON.parse("9007199254740993", (key, value, context) =>
    context.source === undefined ? value : BigInt(context.source));
console.log(id.toString()); // 9007199254740993
```

`JSON.rawJSON(id.toString())` creates a frozen value that `JSON.stringify` writes without
rounding or quoting the number. The input must be a single JSON primitive without
surrounding whitespace. The ES2026 declarations give `RawJSON` a readonly `rawJSON`
property of type `string`. Use `JSON.isRawJSON` to narrow a value before reading it.

### Collecting values with Array.fromAsync

With `--lib es2026,dom`, `Array.fromAsync` returns a promise for the collected array.
It prefers the async iterator, then the sync iterator, then indexed properties up to the
initial array-like length. Sync and array-like values are awaited. An async iterator can
return a promise as its `value` and the collector preserves it. Each mapper result is
awaited before the next item is requested. A failed mapper closes the iterator and rejects
the returned promise with the original error.

```ts
async function collect() {
    const input = [Promise.resolve(10), Promise.resolve(20)];
    const values = await Array.fromAsync(input, (value, index) => value + index);
    console.log(values.join(",")); // 10,21
}
collect();
```

Compiled programs have known limitations when a nested generator or async callback
captures locals from an async function expression. Compiled array iterators also lack
the prototype used by code that replaces the intrinsic `next` method.

### Function construction

Both modes support `Function()` and `new Function()` as fresh, empty anonymous functions
with length zero and an `undefined` return value. General construction from source strings
is unsupported and throws at construction time, including empty strings, numeric returns,
invalid source, parameter strings, and non-string arguments. Arguments are evaluated normally
before this check; unsupported source is neither executed nor silently ignored.

For lodash/core-js global discovery, both modes also support a single string containing
`return this`, with optional surrounding ECMAScript whitespace, horizontal whitespace between
the two keywords, and an optional trailing semicolon. This is a bounded compatibility grammar;
comments, additional statements, parentheses, and line terminators between `return` and `this`
are unsupported. `Function('return this')()` returns `globalThis`. The returned function uses
ordinary sloppy function receiver binding: object receivers supplied by a method call, `call`,
`apply`, or `bind` are preserved, and nullish receivers resolve to the global object. It does
not capture the caller's scope, receiver, or strictness.

These rules apply to direct calls, `new`, aliases, and access through `globalThis.Function`.
A local binding named `Function` is invoked normally. Compiled support is emitted into the
output assembly and adds no SharpTS runtime dependency or dynamic-source capability; the same
contract works with `--standalone`. This compatibility surface does not imply support for
general dynamic `Function` bodies or reuse `eval` semantics.

### Backend deviations

Known contractual deviations include:

- Interpreted `eval` is lexical; compiled `eval` is indirect and cannot see compiled locals.
- Compiled .NET calls currently propagate raw CLR exceptions, while the interpreter maps common
  CLR exceptions to JavaScript-style error names.
- Some Node APIs expose platform or backend ceilings documented in the
  [Node API guide](node-modules-api.md) and [status matrix](../STATUS.md#4-nodejs-built-in-modules).
- Hosted output follows host lifecycle and ABI rules rather than the normal console entry-point
  lifecycle.
- Native AOT uses a closed interop catalog and excludes managed-only tooling; see
  [Native AOT](native-aot.md).

A discrepancy outside a documented deviation is a bug; report the source, mode, platform, and
minimal output difference.
