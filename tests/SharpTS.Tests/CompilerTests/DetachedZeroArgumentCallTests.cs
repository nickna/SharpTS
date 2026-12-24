using System.Reflection;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class DetachedZeroArgumentCallTests
{
    private const string Caller = """
        function invokeCallback(fn: any): any { return fn(); }

        """;

    [Fact]
    public void OnlyCompiledFunctionsReuseTheEmptyArgumentVector()
    {
        const string source = Caller + """
            function capture(value: any): any { return () => value; }
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var assembly = Compile(source);
        var caller = FindFunction(assembly, "invokeCallback");
        Assert.Contains(ReadInstructions(caller), i => i.Operand is MethodInfo { Name: "Empty" } method
            && method.DeclaringType == typeof(Array));

        var invoke = caller.CreateDelegate<Func<object, object>>();
        var capture = FindFunction(assembly, "capture").CreateDelegate<Func<object, object>>();
        var value = new object();
        var callback = capture(value);
        Assert.Same(value, invoke(callback));

        // A managed callback can retain the storage passed by InvokeMethodValue.
        Func<object[], object> expose = arguments => arguments;
        var first = Assert.IsType<object[]>(invoke(expose));
        Assert.Empty(first);
        Assert.NotSame(first, invoke(expose));
        Assert.Same(value, invoke(callback));
    }

    [Fact]
    public void GuestArgumentsAndRestAreFreshAndDecoderStillChecksItsReceiver()
    {
        const string source = Caller + """
            function args(): any { return arguments; }
            function rest(...items: any[]): any { return items; }
            console.log(invokeCallback(args) === invokeCallback(args));
            const saved = invokeCallback(rest);
            saved.push(1);
            console.log(invokeCallback(rest).length);
            const decoder = new TextDecoder();
            try { invokeCallback(decoder.decode); }
            catch (error) { console.log(error instanceof TypeError); }
            """;
        Assert.Equal("false\n0\ntrue\n", TestHarness.RunCompiledStandalone(source));
    }
}
