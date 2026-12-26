using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed class ArrayReferenceOrderTests
{
    [Fact]
    public void IndexedStoreUsesTheOriginalDestinationAndKey()
    {
        const string source = """
            const one = Promise.resolve(1);
            const a: Promise<number>[] = [];
            const b: Promise<number>[] = [];
            let target = a;
            let index = 0;
            function switchTarget() { target = b; index = 3; return one; }
            target[index] = switchTarget();
            console.log(a.length, b.length, a[0] === one);
            const log: string[] = [];
            function dest() { log.push("dest"); return b; }
            function key() { log.push("key"); return 0; }
            function rhs() { log.push("rhs"); return one; }
            console.log((dest()[key()] = rhs()) === one);
            console.log(log.join(","), b[0] === one);
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("1 0 true\ntrue\ndest,key,rhs true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ThrowingKeyStopsBeforeTheRightHandSide()
    {
        const string source = """
            const out: Promise<number>[] = [];
            let calls = 0;
            function key(i: number) { if (i === 2) throw "stop"; return i; }
            function make() { calls++; return Promise.resolve(calls); }
            function fill(n: number) {
                for (let i = 0; i < n; i++) out[key(i)] = make();
            }
            try { fill(6); } catch (e) { console.log(e, calls, out.length); }
            """;
        Assert.Equal("stop 2 2\n", TestHarness.RunCompiledStandalone(source));
    }
}
