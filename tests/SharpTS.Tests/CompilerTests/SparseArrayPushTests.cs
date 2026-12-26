using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed class SparseArrayPushTests
{
    [Fact]
    public void NonExtensibleSparseArrayRejectsNewEntriesButKeepsExistingOnes()
    {
        const string source = """
            "use strict";
            const log: Promise<number>[] = [];
            const one = Promise.resolve(1);
            const two = Promise.resolve(1);
            log[1000001] = one;
            Object.preventExtensions(log);
            try { log.push(two); } catch (e) { console.log("blocked"); }
            console.log(log.length, log[1000001] === one, log[1000002] === two);
            log[1000001] = two;
            console.log(log[1000001] === two);
            """;
        Assert.Equal("blocked\n1000002 true false\ntrue\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void InheritedSetterCanConsumePushWithoutCreatingAnOwnIndex()
    {
        const string source = """
            const log: any[] = [];
            log[1000001] = 1;
            const proto = Object.create(Array.prototype);
            Object.defineProperty(proto, "1000002", {
                set(v: number) { console.log("set", v); }
            });
            Object.setPrototypeOf(log, proto);
            Object.preventExtensions(log);
            log.push(2);
            console.log(log.length, Object.prototype.hasOwnProperty.call(log, "1000002"));
            """;
        Assert.Equal("set 2\n1000003 false\n", TestHarness.RunCompiledStandalone(source));
    }
}
