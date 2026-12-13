using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Compilation;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public class Issue1486ThrowWrapperTests
{
    [Fact]
    public void FinallyForwardsALocalGuestThrowWithoutCreatingAClrCarrier()
    {
        const string source = """
            function caught(input: any): any {
                try {
                    try { throw input; } finally { input = 1; }
                } catch (value) { return value; }
            }
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assembly assembly = Compile(source);
        var method = FindFunction(assembly.GetType("$Program")!, "caught");
        Assert.DoesNotContain(StableNumericHotPathTests.ReadInstructions(method),
            i => i.Operand is MethodBase { Name: "CreateException" });
        object marker = new();
        Assert.Same(marker, method.Invoke(null, [marker]));
    }

    [Fact]
    public void OnlyExactNumberThrowersForwardIntoALocalCatch()
    {
        const string source = """
            function fail(value: number): void { throw value; }
            function caught(n: number): any {
                try { fail(n); } catch (value) { return value; }
                return undefined;
            }
            function escapes(n: number): void { fail(n); }
            function mixed(value: number): void { throw value; }
            function raw(value: any): any {
                try { mixed(value); } catch (actual) { return actual; }
                return undefined;
            }
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var program = Compile(source).GetType("$Program")!;
        var fail = FindFunction(program, "fail");
        var caught = FindFunction(program, "caught");
        var raw = FindFunction(program, "raw");
        Assert.DoesNotContain(StableNumericHotPathTests.ReadInstructions(caught), i => Equals(i.Operand, fail));
        Assert.Contains(StableNumericHotPathTests.ReadInstructions(FindFunction(program, "escapes")), i => Equals(i.Operand, fail));
        Assert.Contains(StableNumericHotPathTests.ReadInstructions(raw), i => Equals(i.Operand, FindFunction(program, "mixed")));
        Assert.Equal(BitConverter.DoubleToInt64Bits(-0d), BitConverter.DoubleToInt64Bits((double)caught.Invoke(null, [-0d])!));
        object marker = new();
        Assert.Same(marker, raw.Invoke(null, [marker]));
    }

    [Theory, ModeData]
    public void ThrowForwardingKeepsArgumentEvaluationAndReboundCallees(ExecutionMode mode)
    {
        const string source = """
            let trace = "";
            const marker = {};
            function fail(value: number): void { throw value; }
            function argument(reject: boolean): number { trace += "a"; if (reject) throw marker; return 1; }
            for (let i = 0; i < 2; i++) {
                try { fail(argument(i === 1)); }
                catch (e) { trace += e === marker ? "m" : "n"; }
            }
            function changed(target: (value: number) => void): void {
                target = (value: number): void => { trace += "r"; };
                try { target(argument(false)); } catch (e) { trace += "bad"; }
            }
            changed(fail);
            console.log(trace);
            """;
        Assert.Equal("anamar\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ConditionalVoidReturnResumesAfterAllFinallyClauses(ExecutionMode mode)
    {
        const string source = """
            function run(value: number): void {
                try {
                    try { throw value; }
                    catch (error: any) { if (error === 0) return; }
                    finally { console.log("inner"); }
                    console.log("continue");
                } finally { console.log("outer"); }
                console.log("end");
            }
            run(0);
            run(1);
            """;
        Assert.Equal("inner\nouter\ninner\ncontinue\nouter\nend\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void NestedFinallyOverridesOnlyItsOwnPendingThrow(ExecutionMode mode)
    {
        const string source = """
            const marker = {};
            let trace = "";
            try {
                try { throw marker; }
                finally {
                    for (let i = 0; i < 1; i++) {
                        try { throw "suppressed"; }
                        finally { trace += "f"; break; }
                    }
                    trace += "F";
                }
            } catch (value) { console.log(value === marker, trace); }
            try {
                try { throw "original"; } finally { throw "replacement"; }
            } catch (value) { console.log(value); }
            """;
        Assert.Equal("true fF\nreplacement\n", TestHarness.Run(source, mode));
    }

    [Fact]
    public void CreateException_UsesDedicatedCarrierWithoutEagerMessageOrMetadata()
    {
        Assembly assembly = Compile("function noop(): void { }");
        MethodInfo createException = assembly.GetType("$Runtime")!
            .GetMethod("CreateException", BindingFlags.Public | BindingFlags.Static)!;
        var probe = new ToStringProbe();

        var exception = Assert.IsAssignableFrom<Exception>(
            createException.Invoke(null, [probe]));

        Assert.Equal("$ThrownValueException", exception.GetType().Name);
        Assert.Same(probe, exception.GetType().GetProperty("Value")!.GetValue(exception));
        Assert.Equal(0, probe.CallCount);
        Assert.Empty(exception.Data);
        Assert.Equal("probe", exception.Message);
        Assert.Equal(1, probe.CallCount);
    }

    [Fact]
    public void ReflectionAndManagedHostUnwrapping_PreserveExactGuestValue()
    {
        Assembly assembly = Compile("""
            const marker: any = {};
            function getMarker(): any { return marker; }
            function fail(): void { throw marker; }
            """);
        Type program = assembly.GetType("$Program")!;
        program.GetMethod("Main", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null);
        MethodInfo getMarker = FindFunction(program, "getMarker");
        MethodInfo fail = FindFunction(program, "fail");
        object marker = getMarker.Invoke(null, null)!;
        var reflectionException = Assert.Throws<TargetInvocationException>(
            () => fail.Invoke(null, null));

        MethodInfo emittedWrap = assembly.GetType("$Runtime")!
            .GetMethod("WrapException", BindingFlags.Public | BindingFlags.Static)!;
        Assert.Same(marker, emittedWrap.Invoke(null, [reflectionException]));
        Assert.Same(marker, RuntimeTypes.WrapException(reflectionException));
    }

    [Theory]
    [InlineData("throw i;", "")]
    [InlineData("fail(i);", "")]
    [InlineData("try { throw i; } finally { sum = sum + 0; }", "")]
    [InlineData("throw i;", "finally { sum = sum + 0; }")]
    public void StrictNumericCatch_TransfersNumbersWithoutAllocating(string action, string cleanup)
    {
        string source = $$"""
            function fail(value: number): void { throw value; }
            function run(n: number): number {
                let sum: number = 0;
                for (let i: number = 0; i < n; i++) {
                    try {
                        if ((i & 1023) === 0) { {{action}} }
                        sum = sum + 1;
                    } catch (error: any) {
                        sum = sum + (error === i ? i : -1);
                    } {{cleanup}}
                }
                return sum;
            }
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assembly assembly = Compile(source);
        MethodInfo method = FindFunction(assembly.GetType("$Program")!, "run");
        Assert.DoesNotContain(StableNumericHotPathTests.ReadInstructions(method),
            i => i.OpCode == OpCodes.Box && i.Operand == typeof(double) ||
                 i.Operand is MethodBase { Name: "CreateException" });
        var run = method.CreateDelegate<Func<double, double>>();

        _ = run(100_000);
        long before = GC.GetAllocatedBytesForCurrentThread();
        double result = run(100_000);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(4_966_974, result);
        Assert.Equal(0, allocated);
    }

    [Theory, ModeData]
    public void StrictNumericCatch_DoesNotCoerceOrDiscardObservableValues(ExecutionMode mode)
    {
        const string source = """
            function fail(value: any): void { throw value; }
            function check(value: any, acrossCall: boolean): number {
                try {
                    if (acrossCall) fail(value);
                    throw value;
                } catch (error: any) { return error === 0 ? 1 : (2 !== error ? 3 : 2); }
            }
            const marker = { valueOf() { throw "unexpected coercion"; } };
            for (const value of [-0, 2, NaN, "0", null, undefined, false, 0n, marker]) {
                console.log(check(value, false), check(value, true));
            }
            function observe(value: any): any {
                try { throw value; } catch (e: any) { return e === 0 ? 1 : e; }
            }
            console.log(observe(marker) === marker);
            function compare(value: any, other: any): boolean {
                try { throw value; } catch (e: any) { return e === other; }
            }
            console.log(compare(marker, marker), compare("0", 0));
            """;
        Assert.Equal("1 1\n2 2\n" + string.Concat(Enumerable.Repeat("3 3\n", 7)) +
            "true\ntrue false\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void LocalCatchInsideFinally_PreservesAbruptCompletionAndCapturedValues(ExecutionMode mode)
    {
        const string source = """
            let trace = "";
            const marker = {};
            function run(replace: boolean): any {
                try { throw marker; }
                catch (e) { trace += "c"; return () => e; }
                finally { trace += "f"; if (replace) throw "replaced"; }
            }
            console.log(run(false)() === marker);
            try { run(true); } catch (e) { console.log(e, trace); }
            """;
        Assert.Equal("true\nreplaced cfcf\n", TestHarness.Run(source, mode));
    }

    private static Assembly Compile(string source)
    {
        var result = CompilationService.Compile(source);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return Assembly.Load(result.AssemblyBytes!);
    }

    private static MethodInfo FindFunction(Type program, string name) =>
        program.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Single(method => method.Name == name ||
                method.Name.EndsWith("_" + name, StringComparison.Ordinal));

    private sealed class ToStringProbe
    {
        public int CallCount { get; private set; }

        public override string ToString()
        {
            CallCount++;
            return "probe";
        }
    }
}
