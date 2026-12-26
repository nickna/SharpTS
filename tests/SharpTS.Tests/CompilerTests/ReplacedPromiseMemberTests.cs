using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed class ReplacedPromiseMemberTests
{
    private const string Setup = """
        const a = Promise.resolve(1);
        const b = Promise.resolve(2);
        class Holder { p: Promise<number> = a; read() { return this.p; } }
        const h = new Holder();
        const alias: any = h;
        let calls = 0;

        """;

    [Theory]
    [InlineData("alias.read")]
    [InlineData("alias['read']")]
    [InlineData("alias[key()]")]
    [InlineData("(Holder.prototype as any)[key()]")]
    [InlineData("(Holder as any)[prototypeKey()][key()]")]
    [InlineData("ctor[prototypeKey()][key()]")]
    [InlineData("Holder.prototype.read")]
    public void TypedCallUsesReplacementAndOriginalThis(string member)
    {
        string source = Setup + $$"""
            const ctor: any = Holder;
            function key() { return "read"; }
            function prototypeKey() { return "prototype"; }
            function count(n: number) {
                let matches = 0;
                for (let i = 0; i < n; i++) if (h.read() === b) matches++;
                return matches;
            }
            console.log(count(2), calls);
            {{member}} = function() { calls++; return this.p === a ? b : a; };
            console.log(count(3), calls);
            async function check() { console.log(await h.read(), calls); }
            check();
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("0 0\n3 3\n2 4\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory]
    [InlineData("Object.assign(alias, { read: replacement });")]
    [InlineData("const copy = Object.assign; copy(alias, { read: replacement });")]
    [InlineData("const copy = Object[operation()]; copy(alias, { read: replacement });")]
    [InlineData("const obj: any = Object; obj[operation()](alias, { read: replacement });")]
    [InlineData("alias.read &&= replacement;")]
    [InlineData("alias[key()] &&= replacement;")]
    [InlineData("Object.defineProperty(alias, key(), { value: replacement, configurable: true });")]
    public void AssignedMethodCanChangeItsResultOnEveryCall(string install)
    {
        string source = Setup + $$"""
            function key() { return "read"; }
            function operation() { return "assign"; }
            function replacement() { calls++; return calls % 2 === 0 ? a : b; }
            function matches(n: number) {
                let count = 0;
                for (let i = 0; i < n; i++) if (h.read() === a) count++;
                return count;
            }
            console.log(matches(3), calls);
            {{install}}
            console.log(matches(5), calls);
            delete alias.read;
            console.log(matches(3), calls);
            """;
        Assert.Equal("3 0\n2 5\n3 5\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void SetterInstalledByRightHandSideObservesEveryWriteAndMayThrow()
    {
        const string source = Setup + """
            let current = a;
            function install() {
                Object.defineProperty(alias, "p", {
                    configurable: true,
                    get() { return current; },
                    set(value: Promise<number>) {
                        calls++;
                        if (calls === 3) throw "third";
                        current = value;
                    }
                });
                return b;
            }
            console.log((h.p = install()) === b, h.p === b, calls);
            try {
                for (let i = 0; i < 4; i++) {
                    h.p = (i & 1) === 0 ? a : b;
                }
            } catch (e) { console.log(e, calls, h.p === a, alias.p === a); }
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("true true 1\nthird 3 true true\n", TestHarness.RunCompiledStandalone(source));
    }
}
