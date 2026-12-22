# TypeScript 7.1 checker changes

## Dependent constraints

The [distribution change](https://github.com/microsoft/TypeScript/pull/64237)
affects the right side of `extends` and both branches of a distributive conditional.
For `Pair<T, U extends T>`, a declaration `B extends A` constrains `B` to the
original `A`. After distributing `A`, a new guard such as `B extends A` can prove
that `Pair<A, B>` is valid in the true branch. A tuple check such as
`[A] extends [B]` preserves the original parameter.

The [focused tests](../../tests/SharpTS.Tests/TypeCheckerTests/DistributiveConstraintTests.cs)
cover this intentional change from TypeScript 6.0.3. The strict-mode comparison below
uses one-based line and column numbers. It was recorded before the corpus moved to 7.1.2.

| Case | TypeScript 6.0.3 | TypeScript 7.1.2 and SharpTS |
| --- | --- | --- |
| [Distributed pair](https://github.com/nickna/SharpTS/issues/4194) | Accepted | TS2344 at 3:33 |
| False branch of `A extends B` in the release example | Accepted | TS2344 at 6:17 |
| Upstream `distributedTypeParameters.ts` | Accepted | Eight TS2344 diagnostics at the same argument positions |

## Template literal types

SharpTS checks each expansion before constructing the result strings. Shared nested
patterns are measured once per expansion and count once for each occurrence.

| Limit | Diagnostic | Accounting |
| --- | --- | --- |
| 10,000 combinations | TS2590 | Product of the concrete interpolation widths, checked by division before multiplication |
| 1,048,576 UTF-16 code units | TS2589 | Total text across all concrete results, including repeated static segments, or accumulated literal text in an open pattern |
| 100,000 placeholders | TS2589 | Interpolation slots, including nested pattern slots and union alternatives in open patterns |

The text limit is specific to SharpTS. It is tighter than the
[TypeScript 7.1 limit](https://github.com/microsoft/TypeScript/pull/64194)
because SharpTS also copies expanded text into alias keys and diagnostics.
For a lazy alias, SharpTS reports the error on the statement that requested expansion.

The [allocation test](../../tests/SharpTS.Tests/TypeCheckerTests/TemplateLiteralGrowthTests.cs)
uses 15 two-way interpolations, or 32,768 possible strings. After one warm-up it
measures a single rejected check with `GC.GetAllocatedBytesForCurrentThread()`.
On Windows with the .NET 10.0.405 SDK in Release, the
[base revision](https://github.com/nickna/SharpTS/commit/63e0d2ecf5f9ca2a852d251586641324cc10b9ef)
allocated 4,608,144 bytes and the updated checker allocated 22,272 bytes.
The test allows up to 512,000 bytes of overhead and then checks an 80-slot
product that would overflow a 64-bit counter.

Run the focused tests from the repository root.

```powershell
dotnet test tests/SharpTS.Tests/SharpTS.Tests.csproj -c Release --filter "FullyQualifiedName~DistributiveConstraintTests|FullyQualifiedName~TemplateLiteralGrowthTests" --logger "console;verbosity=detailed"
```
