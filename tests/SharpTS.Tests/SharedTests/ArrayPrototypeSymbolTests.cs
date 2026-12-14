using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class ArrayPrototypeSymbolTests
{
    [Theory, ModeData]
    public void AssignmentAndDescriptorSnapshotsIncludeOwnSymbols(ExecutionMode mode)
    {
        const string source = """
            const proto: any = Array.prototype;
            const key = Symbol("extra");
            Object.defineProperty(proto, key, { value: 7, enumerable: true, configurable: true });
            const copy: any = Object.assign({}, proto);
            const descriptors: any = Object.getOwnPropertyDescriptors(proto);
            console.log(copy[key], descriptors[key].value, descriptors[key].enumerable);
            console.log(copy[Symbol.iterator] === undefined);
            """;
        Assert.Equal("7 7 true\ntrue\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ReplacementFactoryCanOverrideNextOnANativeIterator(ExecutionMode mode)
    {
        const string source = """
            const proto: any = Array.prototype;
            const savedValues: any = proto[Symbol.iterator];
            proto[Symbol.iterator] = function () {
                const iterator: any = savedValues.call(this);
                Object.defineProperty(iterator, "next", { value: function () { return { done: true }; } });
                return iterator;
            };
            console.log(Array.from([1, 2]).length);
            """;
        Assert.Equal("0\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void WritableOnlyRedefinitionPreservesIteratorAndIteration(ExecutionMode mode)
    {
        const string source = """
            const proto: any = Array.prototype;
            const key = Symbol.iterator;
            const original = proto[key];
            Object.defineProperty(proto, key, { writable: false });
            const desc: any = Object.getOwnPropertyDescriptor(proto, key);
            console.log(typeof desc.value, desc.value === original, proto[key] === original);
            console.log(desc.writable, desc.enumerable, desc.configurable);
            const values: number[] = [2, 7];
            console.log(Math.max(...values));
            let total = 0;
            for (const value of values) total += value;
            console.log(total);
            """;
        Assert.Equal("function true true\nfalse false true\n7\n9\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void SymbolDescriptorsControlEnumerationAndDeletion(ExecutionMode mode)
    {
        const string source = """
            const proto: any = Array.prototype;
            const removable = Symbol("removable");
            const fixed = Symbol("fixed");
            Object.defineProperty(proto, removable, { value: 3, enumerable: true, configurable: true });
            Object.defineProperty(proto, fixed, { value: 7, writable: true });
            const first: any = Object.getOwnPropertyDescriptor(proto, removable);
            const second: any = Object.getOwnPropertyDescriptor(proto, fixed);
            console.log(first.value, first.writable, first.enumerable, first.configurable);
            console.log(second.value, second.writable, second.enumerable, second.configurable);
            const before = Object.getOwnPropertySymbols(proto);
            console.log(before.includes(removable), before.includes(fixed));
            console.log(Reflect.deleteProperty(proto, removable), Reflect.deleteProperty(proto, fixed));
            const after = Object.getOwnPropertySymbols(proto);
            console.log(after.includes(removable), after.includes(fixed));
            console.log(Object.getOwnPropertyDescriptor(proto, removable) === undefined, proto[fixed]);
            """;
        Assert.Equal("3 false true true\n7 true false false\ntrue true\ntrue false\nfalse true\ntrue 7\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void DeletingIteratorRemovesOwnSymbolAndRejectsSpreadAndForOf(ExecutionMode mode)
    {
        const string source = """
            const proto: any = Array.prototype;
            const key = Symbol.iterator;
            console.log(Object.getOwnPropertySymbols(proto).includes(key));
            console.log(delete proto[key]);
            console.log(proto[key] === undefined, Object.getOwnPropertyDescriptor(proto, key) === undefined);
            console.log(Object.getOwnPropertySymbols(proto).includes(key));
            const values: number[] = [2, 7];
            try { console.log(Math.max(...values)); } catch (e) { console.log(e instanceof TypeError); }
            try { for (const value of values) console.log(value); } catch (e) { console.log(e instanceof TypeError); }
            """;
        Assert.Equal("true\ntrue\ntrue true\nfalse\ntrue\ntrue\n", TestHarness.Run(source, mode));
    }
}
