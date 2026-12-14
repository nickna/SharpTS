using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

/// <summary>
/// Math spreads must consume the individual iterator values before coercion,
/// including when a numeric array overrides the default iterator (#951, #4136).
/// </summary>
public class MathSpreadArgumentTests
{
    internal const string InheritedIteratorSource = """
        const values: number[] = [1, 2];
        Object.setPrototypeOf(values, {
            [Symbol.iterator]: function* () { yield 7; yield 8; }
        });
        console.log(Math.max(...values));
        const second: number[] = [3, 4];
        (Array.prototype as any)[Symbol.iterator] = function* () { yield 5; yield 9; };
        console.log(Math.min(...second));
        """;

    [Theory, ModeData]
    public void NumericSpread_UsesInheritedIterator(ExecutionMode mode)
    {
        Assert.Equal("8\n5\n", TestHarness.Run(InheritedIteratorSource, mode));
    }

    [Theory, ModeData]
    public void NumericSpread_RespectsIteratorAssignedThroughErasedAliases(ExecutionMode mode)
    {
        const string source = """
            const values: number[] = [1, 2];
            const alias: any = values;
            const key: any = Symbol.iterator;
            alias[key] = function* () { yield 7; yield 8; };
            console.log(Math.max(...values), Math.min(...values));
            """;
        Assert.Equal("8 7\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void NumericSpread_PreservesEmptySignedZeroAndCoercionOrder(ExecutionMode mode)
    {
        const string source = """
            const empty: number[] = [];
            console.log(Math.min(...empty), Math.max(...empty));
            const zeros: number[] = [0, -0];
            console.log(Object.is(Math.min(...zeros), -0), Object.is(Math.max(...zeros), 0));
            console.log(Number.isNaN(Math.max(...[1, NaN, 3])));
            let calls = 0;
            const mixed: any[] = [2, { valueOf() { mixed[2] = 99; return 4; } }, 7];
            function getValues(): any[] { calls++; return mixed; }
            console.log(Math.max(...getValues()), calls, mixed[2]);
            """;
        Assert.Equal("Infinity -Infinity\ntrue true\ntrue\n7 1 99\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void Math_Max_Min_Hypot_BasicSpread(ExecutionMode mode)
    {
        var source = @"
            console.log(Math.max(...[1, 2, 3]));
            console.log(Math.min(...[1, 2, 3]));
            console.log(Math.hypot(...[3, 4]));
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("3\n1\n5\n", output);
    }

    [Theory, ModeData]
    public void Math_Spread_MixedWithRegularArgs(ExecutionMode mode)
    {
        var source = @"
            console.log(Math.max(1, ...[5, 2], 4));
            console.log(Math.hypot(...[3, 4], 12));
            console.log(Math.min(...[3], ...[1, 9]));
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("5\n13\n1\n", output);
    }

    [Theory, ModeData]
    public void Math_Spread_EmptyArray(ExecutionMode mode)
    {
        // Spreading an empty array yields the no-argument result: max → -Infinity,
        // min → Infinity, hypot → 0.
        var source = @"
            console.log(Math.max(...[]));
            console.log(Math.min(...[]));
            console.log(Math.hypot(...[]));
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("-Infinity\nInfinity\n0\n", output);
    }

    [Theory, ModeData]
    public void Math_Spread_BoxedAnyArray(ExecutionMode mode)
    {
        // A spread of an `any[]` (boxed-element representation) must expand the
        // same as an inline numeric array literal.
        var source = @"
            const arr: any[] = [10, 20, 5];
            console.log(Math.max(...arr));
            console.log(Math.min(...arr));
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("20\n5\n", output);
    }

    [Theory, ModeData]
    public void Math_Spread_NaNAndInfinitySemantics(ExecutionMode mode)
    {
        // max/min short-circuit to NaN on any NaN; hypot's Infinity check fires
        // BEFORE its NaN check (ECMA-262 21.3.2.16), so a mix returns Infinity.
        var source = @"
            console.log(Math.max(...[1, NaN, 3]));
            console.log(Math.min(...[1, NaN, 3]));
            console.log(Math.hypot(...[NaN, Infinity]));
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("NaN\nNaN\nInfinity\n", output);
    }

    [Theory, ModeData]
    public void Math_Spread_InsideAsyncFunction(ExecutionMode mode)
    {
        // Exercises the async built-in call path (CallBuiltInWithPooledArgs /
        // the async MoveNext emitter): a spread whose element list is produced by
        // an awaited value must still expand correctly.
        var source = @"
            async function f() {
                const arr = [3, 1, 4, 1, 5];
                console.log(Math.max(...arr));
                console.log(Math.max(...[await Promise.resolve(10)], 2));
            }
            f();
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("5\n10\n", output);
    }
}
