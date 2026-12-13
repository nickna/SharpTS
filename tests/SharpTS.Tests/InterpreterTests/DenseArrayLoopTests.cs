using SharpTS.Execution;
using SharpTS.Runtime;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Types;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.InterpreterTests;

public sealed class DenseArrayLoopTests
{
    [Theory]
    [InlineData("values[i] = i")]
    [InlineData("values.push(i)")]
    [InlineData("values.unshift(i)")]
    public void GrowingAndDrainingAvoidsPerIndexPropertyWork(string write)
    {
        var source = $$"""
            function run(n: number): number {
                const values: number[] = [];
                for (let i = 0; i < n; i = i + 1) {{write}};
                let sum = 0;
                while (values.length) sum = sum + values.shift();
                return sum;
            }
            run;
            """;
        // The deque and each boxed number remain. No per-append enumerators.
        CheckAllocations(source, 1_000, 499_500, 80_000);
    }

    [Theory]
    [InlineData("values.indexOf(-1)", -100)]
    [InlineData("values.lastIndexOf(-1)", -100)]
    [InlineData("values.includes(-1) ? 1 : 0", 0)]
    public void MissesAvoidPerElementKeysAndBoundMethods(string search, double expected)
    {
        var source = $$"""
            const values: number[] = [];
            for (let i = 0; i < 1000; i++) values.push(i);
            function run(n: number): number {
                let sum = 0;
                for (let i = 0; i < n; i = i + 1) sum = sum + ({{search}});
                return sum;
            }
            run;
            """;
        CheckAllocations(source, 100, expected, 10_000);
    }

    private static void CheckAllocations(string source, int n, double expected, long limit)
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow(source);
        new VariableResolver(interpreter).Resolve(statements);
        var run = Assert.IsType<SharpTSFunction>(interpreter.InterpretRepl(statements));
        RuntimeValue[] args = [RuntimeValue.FromNumber(n)];
        var samples = AllocationTestHelper.MeasureRunAllocations(
            () => run.CallV2(interpreter, args).AsNumber(), expected);
        Assert.True(samples.Min() < limit, $"Allocated {samples.Min()} bytes");
    }

    [Fact]
    public void AppendChecksInheritedSettersAfterEvaluatingTheRightHandSide()
    {
        const string source = """
            const values: number[] = [0];
            let seen = 0;
            function install(): number {
                Object.defineProperty(Array.prototype, "1", {
                    set(value: number) { seen = value; }, configurable: true
                });
                return 7;
            }
            const result = (values[1] = install());
            delete Array.prototype[1];
            console.log(result, seen, values.length);
            values[1] = 3;
            values[3] = 4;
            console.log(values.length, 2 in values, values[1]);
            """;
        Assert.Equal("7 7 1\n4 false 3\n", TestHarness.RunInterpreted(source));
    }

    [Fact]
    public void HostMethodTemplatesResolveToTheSameGuestFunctionAcrossReadsAndSearches()
    {
        var values = new SharpTSArray();
        values.Add(ArrayBuiltIns.GetPrototypeMethod("shift"));
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        interpreter.Environment.Define("values", values);
        var guest = TestHarness.ParseOrThrow("""
            const fn = Reflect.get(values, "0");
            values[0] === fn && values["0"] === fn && values.at(0) === fn &&
                values.includes(fn) && values.indexOf(fn) === 0 && values.lastIndexOf(fn) === 0;
            """);
        Assert.Equal(true, interpreter.InterpretRepl(guest));
    }

    [Fact]
    public void SearchesObserveArgumentEffectsHolesAndLaterGetters()
    {
        const string source = """
            const a: any = [NaN, -0, undefined, 4];
            console.log(a.includes(NaN), a.indexOf(NaN), a.lastIndexOf(+0));
            delete a[2];
            console.log(a.indexOf(undefined), a.includes(undefined));
            Object.defineProperty(a, "1", { get() { a[2] = 7; return 0; } });
            console.log(a.indexOf(7), a.lastIndexOf(7, undefined));
            const b: any = [1, 2, 3];
            function replace() {
                b.indexOf = () => 99;
                return 3;
            }
            console.log(b.indexOf(replace()), b.indexOf(3));
            const from = { valueOf() { b[1] = 4; b[3] = 4; return 3; } };
            console.log(b.lastIndexOf(4, from), b.length);
            """;
        Assert.Equal("true -1 1\n-1 true\n2 -1\n2 99\n1 4\n", TestHarness.RunInterpreted(source));
    }

    [Fact]
    public void WhileAndDoWhileRetestOnContinueAndPropagateOuterTransfers()
    {
        const string source = """
            let i = 0, sum = 0;
            outer: while (++i <= 4) {
                let j = 0;
                do {
                    if (++j === 1) continue;
                    if (i === 2) continue outer;
                    if (i === 4) break outer;
                    sum = sum + i;
                } while (j < 3);
            }
            while (false) sum = -1;
            do { sum = sum + 1; } while (false);
            console.log(i, sum);
            """;
        Assert.Equal("4 9\n", TestHarness.RunInterpreted(source));
    }
}
