# Inferred-type pilot measurement

The [7.1.2 migration](migration-7.1.2.md) retains the twelve cases in
[types-subset.json](config/types-subset.json). All twelve pass their diagnostic
comparisons on both versions. All twelve still have the inferred-type outcome
`Mismatch`. The tests check that each measured difference stays visible.

| TypeScript | Observations | Exact | Text differs | Missing | Unsupported | Extra |
|---|---:|---:|---:|---:|---:|---:|
| [6.0.3](https://github.com/nickna/SharpTS/blob/ca4af5e35c6d10ab9c47619944f844fa08612a10/tests/conformance/SharpTS.TypeScriptConformance/baselines/types.txt) | 584 | 221 | 17 | 159 | 187 | 0 |
| [7.1.2](baselines/types.txt) | 784 | 343 | 49 | 204 | 188 | 0 |

Each arrow compares 6.0.3 with 7.1.2. The fingerprint covers the complete
comparison, including expected and actual text in each difference. Neither run
had a harness error or a missing baseline.

| Case under `tests/cases/conformance/` | Exact | Text differs | Missing | Extra | Unsupported | Fingerprint |
|---|---:|---:|---:|---:|---:|---|
| `es2017/es2017DateAPIs.ts` | 3 | 0 | 2 | 0 | 0 | Same |
| `es2019/globalThisTypeIndexAccess.ts` | 1 | 0 | 1 | 0 | 0 | Same |
| `es2020/constructBigint.ts` | 13 | 0 | 11 | 0 | 4 | Same |
| `es2021/logicalAssignment/logicalAssignment9.ts` | 11 | 0 | 1 | 0 | 0 | Same |
| `es6/Symbols/symbolDeclarationEmit1.ts` | 4 | 0 | 1 | 0 | 0 | Same |
| `types/conditional/inferTypes1.ts` | 52 → 175 | 1 → 32 | 79 → 124 | 0 | 89 → 90 | Changed |
| `types/conditional/inferTypesWithExtends2.ts` | 0 | 0 | 4 | 0 | 2 | Same |
| `types/keyof/keyofIntersection.ts` | 0 | 0 | 2 | 0 | 18 | Changed |
| `types/literal/literalTypes1.ts` | 58 | 3 | 2 | 0 | 0 | Changed |
| `types/typeRelationships/assignmentCompatibility/intersectionIncludingPropFromGlobalAugmentation.ts` | 6 → 5 | 3 → 4 | 2 | 0 | 4 | Changed |
| `types/typeRelationships/subtypesAndSuperTypes/stringLiteralTypeIsSubtypeOfString.ts` | 60 | 9 | 3 | 0 | 70 | Changed |
| `types/typeRelationships/subtypesAndSuperTypes/subtypesOfUnion.ts` | 13 | 1 | 51 | 0 | 0 | Same |

## Review of changed fingerprints

- `inferTypes1` accounts for all 200 additional reference observations. The expanded
  upstream file exercises conditional arguments, local type variables and callbacks.
  Comparing corresponding parts of deferred conditionals removes a spurious TS2345
  in `f112`. The 7.1 writer also omits underlines for conditional type displays.
  Splitting at the last ` : ` misread 68 source keys. The parser now matches the
  source expression before separating the expected type.
- In `keyofIntersection` the reference reordered two unions on lines 4–5.
  The displays remain unsupported. Two reference unions in `literalTypes1`
  also changed order on lines 46–47. They still differ from SharpTS. Its third
  text difference is the expanded `Falsy` alias.
- In `intersectionIncludingPropFromGlobalAugmentation` a single-quoted string
  literal in the new object-spread display replaces a double-quoted one. This
  costs one exact match on line 6. Three union-order differences remain at line 8.
- In `stringLiteralTypeIsSubtypeOfString` overload displays changed quote style.
  The nine text differences remain two empty-object spacing differences and
  seven optional-parameter displays. The unchanged `subtypesOfUnion` difference
  is `typeof f` versus a callable signature.

### The 32 text differences in inferTypes1

| Lines | Count | Review |
|---|---:|---|
| 181, 184 | 2 | Spread argument context and tuple-rest display |
| 198–201 | 6 | Named `Boxed` alias versus its expanded record |
| 217–219 | 6 | Intersection versus a merged record |
| 223–226 | 9 | Mapped member formatting and `f105` retaining a mapped type where TypeScript infers `U` |
| 229–237 | 6 | Parentheses around nested conditionals |
| 255–256 | 3 | In `f110` SharpTS infers `any` for the plain target where TypeScript infers `U` |

The two inference gaps in `f105` and `f110` need further checker work.
The comparator retains all 49 text differences without normalizing away
quotes, aliases, order, or type information. Missing source facts and
unsupported displays stay separate. The [previous pilot notes](https://github.com/nickna/SharpTS/blob/ca4af5e35c6d10ab9c47619944f844fa08612a10/tests/conformance/SharpTS.TypeScriptConformance/types-pilot.md)
describe the earlier declaration, display and source-coverage investigations.

## Verification

The [runner guide](README.md#inferred-type-pilot) explains the opt-in JSON
reports, explicit regeneration and failure dumps. The standalone integration
test parses all 529 compatible `.types` references from the diagnostic set.
The smaller pilot checks inferred types only for its twelve selected files.
Review the structured differences and add focused tests before accepting
changes to the [type baseline](baselines/types.txt).
