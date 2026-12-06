using System.Reflection;
using SharpTS.Compilation;
using SharpTS.Parsing;
using SharpTS.Tests.Infrastructure;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

[Collection("CompilationService")]
public sealed class RawNumericParameterArgumentTests
{
    [Theory]
    [InlineData("")]
    [InlineData("const v: any = 1; const x: number = v;")]
    [InlineData("const v: any = 1; const x: number = v; console.log(x);")]
    public void UnrelatedDynamicValuesDoNotWidenDirectRecursion(string suffix)
    {
        var method = CompileFunction("""
            function fib(n: number): number {
                if (n <= 1) return n;
                return fib(n - 1) + fib(n - 2);
            }
            console.log(fib(10));
            """ + suffix, "fib");
        Assert.Equal(typeof(double), method.GetParameters().Single().ParameterType);
        Assert.Equal(typeof(double), method.ReturnType);
        Assert.Equal(55d, method.Invoke(null, [10d]));
    }

    [Theory]
    [InlineData("console.log(identity(value));")]
    [InlineData("const alias = identity; console.log(alias(value));")]
    [InlineData("const holder = { call: identity }; console.log(holder.call(value));")]
    public void ActualDynamicInputStillWidens(string call)
    {
        var method = CompileFunction("""
            function identity(n: number): number { return n; }
            const raw: any = "text";
            const value: number = raw;
            console.log(identity(1));
            """ + call, "identity");
        Assert.Equal(typeof(object), method.GetParameters().Single().ParameterType);
        Assert.Equal("text", method.Invoke(null, ["text"]));
    }

    [Fact]
    public void IndexedInputsKeepRuntimeValuesAcrossDirectCalls()
    {
        const string source = """
            function next(n: number): number { return n + 1; }
            const values: number[] = [1, 2];
            const alias: any = values;
            alias[0] = "s";
            const copy: number = values[0];
            function read(): number { return values[0]; }
            console.log(next(copy), next(values[5]), next(values[0] ?? 0), next(read()));
            const record: { n: number } = { n: 1 };
            (record as any).n = "r";
            console.log(next(record.n));
            """;
        Assert.Equal("s1 NaN s1 s1\nr1\n", TestHarness.Run(source, ExecutionMode.Compiled));
    }

    [Theory]
    [InlineData("return values[0];")]
    [InlineData("const copy = values[0]; return copy;")]
    public void RecursiveBaseCasePreservesAliasedElements(string baseCase)
    {
        var source = $$"""
            const values: number[] = [1];
            const alias: any = values;
            alias[0] = "raw";
            function read(n: number): number {
                if (n > 0) return read(n - 1);
                {{baseCase}}
            }
            console.log(read(2));
            """;
        Assert.Equal("raw\n", TestHarness.Run(source, ExecutionMode.Compiled));
    }

    [Theory]
    [InlineData("function next(n: number): number { return n + 1; } for (const n of values) console.log(next(n));")]
    [InlineData("function next(n: number): number { return n + 1; } let n = 0; for (n of values) {} console.log(next(n));")]
    [InlineData("function next(...ns: number[]): number { return ns[0] + 1; } for (const n of values) console.log(next(n));")]
    [InlineData("function next(n: number = values[0]): number { return n + 1; } console.log(next());")]
    [InlineData("const copy = values[0]; function next(n: number = copy): number { return n + 1; } console.log(next());")]
    public void IterationAndDefaultArgumentsPreserveActualValues(string call)
    {
        const string setup = """
            const values: number[] = [1];
            const alias: any = values;
            alias[0] = "raw";
            """;
        Assert.Equal("raw1\n", TestHarness.Run(setup + call, ExecutionMode.Compiled));
    }

    [Theory]
    [InlineData("function read(s: string): number { return s.charCodeAt(0); } for (const s of names) console.log(read(s));")]
    [InlineData("function read(s: string = names[0]): number { return s.charCodeAt(0); } console.log(read());")]
    public void IterationAndDefaultArgumentsPreserveStringReceivers(string call)
    {
        const string setup = """
            const names: string[] = ["ok"];
            const alias: any = names;
            alias[0] = { charCodeAt: () => 777 };
            """;
        Assert.Equal("777\n", TestHarness.Run(setup + call, ExecutionMode.Compiled));
    }

    [Theory]
    [InlineData("values[\"pop\"]();", "1", "NaN\n")]
    [InlineData("values.length++;", "i", "2\n3\nNaN\n")]
    [InlineData("delete (values as any)[0];", "i", "NaN\n3\n")]
    public void MutatingLiteralArraysInvalidatesBounds(string mutation, string index, string expected)
    {
        var source = $$"""
            function next(n: number): number { return n + 1; }
            const values: number[] = [1, 2];
            {{mutation}}
            for (let i = 0; i < values.length; i++) console.log(next(values[{{index}}]));
            """;
        Assert.Equal(expected, TestHarness.Run(source, ExecutionMode.Compiled));
    }

    [Fact]
    public void StableDateAndMathResultsDoNotWidenAccumulators()
    {
        var method = CompileFunction("""
            function accumulate(n: number): number {
                const date = new Date(0);
                let sum = 0;
                for (let i = 0; i < n; i++) {
                    date.setTime(i);
                    sum = sum + date.getTime() + Math.max(i);
                }
                return sum;
            }
            const raw: any = 1;
            const unrelated: number = raw;
            console.log(accumulate(3), unrelated);
            """, "accumulate");
        Assert.Equal(typeof(double), method.ReturnType);
        Assert.Equal(6d, method.Invoke(null, [3d]));
    }

    [Fact]
    public void ProvenNumericArgumentsKeepNativeSignature()
    {
        const string source = "function update(input:number):number{return input+1}console.log(update(7));";
        var method = CompileFunction(source, "update");
        Assert.Equal(typeof(double), method.GetParameters().Single().ParameterType);
        Assert.Equal(typeof(double), method.ReturnType);
        Assert.Equal(8d, method.Invoke(null, new object[] { 7d }));
    }

    private static MethodInfo CompileFunction(string source, string name)
    {
        var statements = new Parser(new Lexer(source).ScanTokens()).ParseOrThrow();
        var typeMap = new TypeChecker().Check(statements);
        var compiler = new ILCompiler($"numeric_argument_3324_{Guid.NewGuid():N}");
        compiler.Compile(statements, typeMap, new DeadCodeAnalyzer(typeMap).Analyze(statements));
        var assembly = Assembly.Load(compiler.SaveToBytes());
        return assembly.GetType("$Program")!.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Single(candidate => candidate.Name == name);
    }
}
