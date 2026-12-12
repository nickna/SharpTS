using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed partial class StableDestructuringLoadTests
{
    private const string AliasLoop = """
        type Point = { x: number; y: number };
        function reduce(n: number): number {
            const point: Point = { x: 1, y: 2 };
            const alias: any = point;
            alias.extra = true;
            let total: number = 0;
            for (let i = 0; i < n; i++) {
                alias.x = i;
                const { x, y } = point;
                total = total + x + y;
            }
            return total;
        }
        """;

    [Fact]
    public void CounterStore_UsesLiveNumericFieldWithoutPerIterationBoxing()
    {
        var method = FindFunction(Compile(AliasLoop), "reduce");
        var loop = method.CreateDelegate<Func<double, double>>();
        var il = ReadInstructions(method).ToArray();
        var guard = Assert.Single(il, i => i.Member?.Name == "IsFrozen");
        Assert.Contains(il, i => i.Offset > guard.Offset && i.Member?.Name is "SetProperty" or "SetPropertyStrict");
        var branch = il.First(i => i.BranchTarget < i.Offset);
        var body = il.Where(i => i.Offset >= branch.BranchTarget && i.Offset <= branch.Offset);
        Assert.Contains(body, i => i.OpCode == OpCodes.Volatile);
        Assert.DoesNotContain(body, i => i.OpCode == OpCodes.Box ||
            i.Member?.Name is "SetProperty" or "SetPropertyStrict" or "GetProperty");
        long small = MeasureMinimumLoopAllocations(loop, 1000, 501_500);
        long large = MeasureMinimumLoopAllocations(loop, 100_000, 5_000_150_000);
        Assert.True(large <= small + 1_024, $"Allocated {small} vs {large} bytes.");
        Assert.Empty(TestHarness.CompileAndVerifyOnly(AliasLoop));
    }

    [Theory, ModeData]
    public void CounterStore_PublishesFinalValueAndPreservesAdditionOrder(ExecutionMode mode)
    {
        const string source = """
            function reduce(n: number) {
                const point = { x: 9, y: -10000000000000000 };
                const alias: any = point;
                alias.extra = true;
                let total = 10000000000000000;
                for (let i = 0; i < n; i++) {
                    alias.x = i;
                    const { x: current, y } = point;
                    total = total + y + current;
                }
                console.log(total, alias.x, point.x);
            }
            reduce(0);
            reduce(1);
            reduce(1.5);
            """;
        Assert.Equal("10000000000000000 9 9\n0 0 0\n-10000000000000000 1 1\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void CounterStore_DoesNotBypassInheritedGetterOrSetter(ExecutionMode mode)
    {
        var source = AliasLoop.Replace("alias.extra = true;", """
            delete alias.x;
            Object.setPrototypeOf(alias, {
                set x(value: number) { console.log("set", value); },
                get x(): number { console.log("get"); return 5; }
            });
            """) + "\nconsole.log(reduce(2));";
        Assert.Equal("set 0\nget\nset 1\nget\n14\n", TestHarness.Run(source, mode));
    }

    [Theory]
    [InlineData("alias.y = \"2\";")]
    [InlineData("alias['y'] = \"2\";")]
    [InlineData("const key = 'y'; alias[key] = '2';")]
    [InlineData("let key = 'y'; alias[key] = '2';")]
    [InlineData("const src: any = '2'; const forwarded: number = src; alias.y = forwarded;")]
    [InlineData("const second: any = alias; second.y = \"2\";")]
    [InlineData("(Date as any).now = () => '2'; alias.y = Date.now();")]
    [InlineData("Object.defineProperty(alias, 'y', { get() { return '2'; } });")]
    [InlineData("Reflect.defineProperty(alias, 'y', { value: '2' });")]
    [InlineData("Object.defineProperties(alias, { y: { value: '2' } });")]
    public void DynamicWrite_PreservesStringInDestructuredAddition(string write)
    {
        var source = AliasLoop.Replace("alias.extra = true;", write) + "\nconsole.log(reduce(3));";
        VerifyStringAddition(source);
    }

    [Theory]
    [InlineData("alias.y = input;")]
    [InlineData("alias['y'] = identity(input);")]
    public void DynamicWrite_RechecksParameterAndCallResultsAfterArgumentFlow(string write)
    {
        var source = "function identity(v: number): number { return v; }\n" +
            AliasLoop.Replace("reduce(n: number)", "reduce(n: number, input: number)")
                .Replace("alias.extra = true;", write) + "\nconsole.log(reduce(3, '2' as any));";
        VerifyStringAddition(source);
    }

    private static void VerifyStringAddition(string source)
    {
        const string expected = "021222\n";
        Assert.Equal(expected, TestHarness.Run(source, ExecutionMode.Interpreted));
        var (errors, output) = TestHarness.CompileVerifyAndRun(source);
        Assert.Empty(errors);
        Assert.Equal(expected, output);
    }
}
