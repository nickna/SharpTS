using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class SparseArrayLookupRegressionTests
{
    [Theory, ModeData]
    public void SparseLookupsDistinguishHolesAndEqualValuedPromises(ExecutionMode mode)
    {
        const string source = """
            const p = Promise.resolve(5);
            const q = Promise.resolve(5);
            const log: Promise<number>[] = [q];
            log[4096] = p;
            console.log(log.at(-1) === p, log.includes(p), log.includes(q, 1), log.includes(undefined as any));
            console.log(log.includes(undefined as any, 4096), log.includes(p, 4097), log.includes(p, -1));
            delete (log as any)[4096];
            console.log(log.length, log.at(-1) === undefined, log.includes(p), log.includes(undefined as any, -1));
            log[1027] = p;
            console.log(log.includes(p, 1027), log.includes(p, 1028), log.at(-3070) === p);
            """;
        Assert.Equal("true true false true\nfalse false true\n4097 true false true\ntrue false true\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void BorrowedAndDynamicMethodsReadTheFullArray(ExecutionMode mode)
    {
        const string source = """
            const p = Promise.resolve(5);
            const q = Promise.resolve(5);
            const log: Promise<number>[] = [q];
            log[1026] = p;
            const a: any = Array.prototype;
            const alias: any = log;
            console.log(alias.at(-1) === p, alias.includes(p), alias.includes(q, 1), alias.includes(undefined));
            console.log(a.at.call(log, -1) === p, a.includes.call(log, p, 1));
            console.log(log.at(1) === undefined, log.at(1027) === undefined, log.at(-1028) === undefined);
            """;
        Assert.Equal("true true false true\ntrue true\ntrue true true\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void CaptureLengthBeforeCoercingTheOffset(ExecutionMode mode)
    {
        const string source = """
            const p = Promise.resolve(5);
            const q = Promise.resolve(5);
            const log: Promise<number>[] = [q];
            log[3000] = p;
            const offset: any = { valueOf() { console.log("from", log.length); delete (log as any)[3000]; log[2000] = p; return -1001.5; } };
            console.log(log.includes(p, offset));
            log[3000] = q;
            console.log(log.at(offset) === p);
            console.log(log.includes(p, NaN), log.includes(p, Infinity), log.includes(p, -Infinity));
            console.log(log.at(Infinity) === undefined, log.at(-Infinity) === undefined, log.at(NaN) === q);
            """;
        Assert.Equal("from 3001\ntrue\nfrom 3001\ntrue\ntrue false true\ntrue true true\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void AtAndIncludesReadInheritedGetters(ExecutionMode mode)
    {
        const string source = """
            const p = Promise.resolve(5);
            const q = Promise.resolve(5);
            const log: Promise<number>[] = [q];
            log[2048] = q;
            let reads = 0;
            Object.defineProperty(Array.prototype, "1030", { get() { reads++; return p; }, configurable: true });
            console.log(log.includes(p), log.at(1030) === p, reads, Object.keys(log).join(","));
            delete (Array.prototype as any)[1030];
            """;
        Assert.Equal("true true 2 0,2048\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void KeysRespectDescriptorsWithoutInvokingGetters(ExecutionMode mode)
    {
        const string source = """
            const p = Promise.resolve(5);
            const q = Promise.resolve(5);
            const log: Promise<number>[] = [q];
            log[5000] = q;
            log[2048] = p;
            log[3] = q;
            log[1234] = p;
            console.log(Object.keys(log).join(","));
            delete (log as any)[2048];
            log[2049] = p;
            console.log(Object.keys(log).join(","), Object.getOwnPropertyNames(log).join(","));
            let reads = 0;
            Object.defineProperty(log, "1234", { enumerable: false });
            Object.defineProperty(log, "5000", { get() { reads++; return p; }, enumerable: true });
            console.log(Object.keys(log).join(","), reads);
            console.log(log.at(-1) === p, log.includes(p, 5000), reads);
            """;
        Assert.Equal("0,3,1234,2048,5000\n0,3,1234,2049,5000 0,3,1234,2049,5000,length\n0,3,2049,5000 0\ntrue true 2\n",
            TestHarness.Run(source, mode));
    }

    [Fact]
    public void SparseScansVisitInheritedAndOwnGettersAboveInt32MaxValue()
    {
        const string source = """
            const p = Promise.resolve(5);
            const log: Promise<number>[] = [];
            log.length = 4294967295;
            let reads = 0;
            Object.defineProperty(Array.prototype, "2147483648", {
                get() { reads++; return p; }, configurable: true
            });
            Object.defineProperty(log, "4294967294", {
                get() { reads++; return p; }, configurable: true
            });
            console.log(log.includes(p), reads);
            const result = log.map((value, index) => {
                console.log(index, value === p, reads);
                return value;
            });
            console.log(result.length, result[4294967294] === p, reads);
            delete (Array.prototype as any)[2147483648];
            """;
        // Bound a regression that would visit all four billion holes.
        Assert.Equal("true 1\n2147483648 true 2\n4294967294 true 3\n4294967295 true 3\n",
            TestHarness.RunCompiledStandalone(source));
    }

    [Theory, ModeData]
    public void ArrayLookupsUseUnsignedIndicesAndSignedRelativeOffsets(ExecutionMode mode)
    {
        const string source = """
            const p = Promise.resolve(5);
            const q = Promise.resolve(5);
            const log: Promise<number>[] = [q];
            log[4294967294] = p;
            log[2147483648] = q;
            console.log(log.length, log.at(4294967294) === p, log.at(-1) === p, log.at(-2147483647) === q);
            console.log(log.at(4294967295) === undefined, log.at(-4294967295) === q);
            console.log(log.includes(p, 4294967294), log.includes(p, 4294967295), log.includes(q, -1));
            console.log(Object.keys(log).join(","), Object.getOwnPropertyNames(log).join(","));
            """;
        Assert.Equal("4294967295 true true true\ntrue true\ntrue false false\n0,2147483648,4294967294 0,2147483648,4294967294,length\n",
            TestHarness.Run(source, mode));
    }
}
