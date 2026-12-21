using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public class MapInsertionTests
{
    [Theory, ModeData]
    public void PresenceChecksFollowTheInsertionMethodDescriptors(ExecutionMode mode)
    {
        const string source = """
            function check(map: any) {
                console.log("getOrInsert" in map, "getOrInsertComputed" in map, Object.hasOwn(map, "getOrInsert"));
                delete Object.getPrototypeOf(map).getOrInsert;
                console.log("getOrInsert" in map, "getOrInsertComputed" in map);
            }
            check(new Map());
            check(new WeakMap());
            """;
        const string expected = "true true false\nfalse true\n";
        Assert.Equal(expected + expected, TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void TypedCallsInsertOnceAndPreservePresentUndefined(ExecutionMode mode)
    {
        const string source = """
            const map = new Map<string, number>();
            const weak = new WeakMap<object, number>();
            const key = {};
            let calls = 0;
            const a: number = map.getOrInsert("key", 1);
            const b: number = weak.getOrInsertComputed(key, (k: object) => {
                calls++;
                return k === key ? 2 : 0;
            });
            console.log(a, b, map.getOrInsertComputed("key", (k: string) => ++calls), weak.getOrInsert(key, 3), calls);
            const m: any = map;
            const w: any = weak;
            m.set("empty", undefined);
            w.set(key, undefined);
            console.log(m.getOrInsert("empty", 7), w.getOrInsert(key, 8));
            console.log(m.getOrInsertComputed("empty", () => ++calls), w.getOrInsertComputed(key, () => ++calls), calls);
            console.log(m.getOrInsert(), m.has(undefined), m.has(null), m.getOrInsert(null, null), m.size);
            """;
        Assert.Equal("1 2 1 2 1\nundefined undefined\nundefined undefined 1\nundefined true false null 4\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void CanonicalizesZeroAndUsesSameValueZeroAndObjectIdentity(ExecutionMode mode)
    {
        const string source = """
            const map: any = new Map();
            function compute(key: any) {
                'use strict';
                console.log(this === undefined, arguments.length, 1 / key);
                return 9;
            }
            console.log(map.getOrInsertComputed(-0, compute), map.getOrInsert(+0, 10));
            console.log(1 / map.keys().next().value);
            console.log(map.getOrInsert(NaN, 2), map.getOrInsertComputed(NaN, compute));
            const a = {}, b = {};
            console.log(map.getOrInsert(a, 3), map.getOrInsert(b, 4), map.getOrInsert(a, 5), map.size);
            """;
        Assert.Equal("true 1 Infinity\n9 9\nInfinity\n2 2\n3 4 3 4\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ComputedInsertionOverwritesNestedWritesButKeepsMutationsOnThrow(ExecutionMode mode)
    {
        const string source = """
            function exercise(map: any) {
                const key = {}, other = {}, thrown = {};
                const value = map.getOrInsertComputed(key, (k: any) => {
                    console.log(k === key, map.has(k));
                    map.getOrInsert(k, 1);
                    map.set(other, 2);
                    return 3;
                });
                console.log(value, map.get(key), map.get(other));
                const failed = {};
                try {
                    map.getOrInsertComputed(failed, (k: any) => { map.set(k, 4); throw thrown; });
                } catch (e) { console.log(e === thrown, map.get(failed)); }
                const absent = {};
                try {
                    map.getOrInsertComputed(absent, () => { throw thrown; });
                } catch (e) { console.log(e === thrown, map.has(absent)); }
                const empty = {};
                map.getOrInsertComputed(empty, (k: any) => { map.set(k, 5); return undefined; });
                console.log(map.has(empty), map.get(empty));
            }
            exercise(new Map());
            exercise(new WeakMap());
            const m: any = new Map();
            m.getOrInsertComputed("a", () => { m.set("a", 1); m.set("b", 2); return 3; });
            console.log([...m.keys()].join(","), [...m.values()].join(","));
            """;
        const string expected = "true false\n3 3 2\ntrue 4\ntrue false\ntrue undefined\n";
        Assert.Equal(expected + expected + "a,b 3,2\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void WeakMapHonorsConstructorEntriesAndLastDuplicateValue(ExecutionMode mode)
    {
        const string source = """
            const obj = {}, symbol = Symbol("local");
            const entries: any = [[obj, 4], [symbol, undefined], [obj, 0]];
            const weak = new WeakMap(entries);
            let calls = 0;
            console.log(weak.getOrInsert(obj, 3), weak.getOrInsertComputed(symbol, () => ++calls));
            console.log(weak.getOrInsertComputed(obj, () => ++calls), weak.getOrInsert(symbol, 3), calls);
            const bad: any = [[Symbol.for("registered"), 1]];
            try { new WeakMap(bad); } catch (e) { console.log(e instanceof TypeError); }
            """;
        Assert.Equal("0 undefined\n0 undefined 0\ntrue\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void AliasedWeakCollectionsKeepDistinctReceiversAndConstructorEntries(ExecutionMode mode)
    {
        const string source = """
            const MapCtor: any = WeakMap, SetCtor: any = WeakSet;
            const key = {};
            const map: any = new MapCtor([[key, 7]]);
            const set: any = new SetCtor();
            set.add(key);
            console.log(MapCtor === SetCtor, map.getOrInsert(key, 8), set.has(key), typeof set.getOrInsert);
            try { MapCtor.prototype.getOrInsert.call(set, key, 8); } catch (e) { console.log(e instanceof TypeError); }
            """;
        Assert.Equal("false 7 true undefined\ntrue\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void WeakKeysAdmitLocalAndWellKnownSymbolsButRejectPrimitivesAndRegisteredSymbols(ExecutionMode mode)
    {
        const string source = """
            const map: any = new WeakMap();
            const a = Symbol("a"), b = Symbol("a");
            console.log(map.getOrInsert(a, 1), map.getOrInsertComputed(b, () => 2));
            console.log(map.get(a), map.get(b), map.getOrInsert(Symbol.iterator, 3));
            let calls = 0, errors = 0;
            for (const key of [0, false, undefined, "x", null, 1n, Symbol.for("a")]) {
                try { map.getOrInsert(key, 1); } catch (e) { if (e instanceof TypeError) errors++; }
                try { map.getOrInsertComputed(key, () => ++calls); } catch (e) { if (e instanceof TypeError) errors++; }
            }
            console.log(errors, calls);
            """;
        Assert.Equal("1 2\n1 2 3\n14 0\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void PrototypeDescriptorsAndComputedReadsShareAnUnboundMethod(ExecutionMode mode)
    {
        const string source = """
            function exercise(ctor: any, map: any) {
                const proto = ctor.prototype;
                console.log(Object.getPrototypeOf(map) === proto, proto.constructor === ctor);
                for (const name of ["getOrInsert", "getOrInsertComputed"]) {
                    const descriptor: any = Object.getOwnPropertyDescriptor(proto, name);
                    const fn = map[name];
                    console.log(fn.name, fn.length, descriptor.value === fn, fn === proto[name]);
                    console.log(descriptor.writable, descriptor.enumerable, descriptor.configurable);
                }
                const key = {};
                console.log(map["getOrInsertComputed"](key, () => 8), map["getOrInsert"](key, 9));
                try { map.getOrInsertComputed(key, null); } catch (e) { console.log(e instanceof TypeError); }
                try { map.getOrInsertComputed(key); } catch (e) { console.log(e instanceof TypeError); }
            }
            exercise(Map, new Map());
            exercise(WeakMap, new WeakMap());
            """;
        const string expected = "true true\ngetOrInsert 2 true true\ntrue false true\n" +
            "getOrInsertComputed 2 true true\ntrue false true\n8 8\ntrue\ntrue\n";
        Assert.Equal(expected + expected, TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void BorrowedCallsRequireTheCorrectInternalSlot(ExecutionMode mode)
    {
        const string source = """
            function exercise(origin: any, receiver: any, wrong: any) {
                const insert = origin.getOrInsert;
                const compute = origin.getOrInsertComputed;
                const key = {};
                console.log(insert.call(receiver, key, 2), compute.apply(receiver, [key, () => 3]));
                console.log(receiver.get(key), origin.has(key), compute.call(receiver, {}, () => 4));
                let errors = 0;
                for (const other of [wrong, null, undefined, 1, {}, new Set(), new WeakSet()]) {
                    try { insert.call(other, key, 1); } catch (e) { if (e instanceof TypeError) errors++; }
                    try { compute.call(other, key, () => 1); } catch (e) { if (e instanceof TypeError) errors++; }
                }
                try { insert(key, 1); } catch (e) { if (e instanceof TypeError) errors++; }
                console.log(errors);
            }
            exercise(new Map(), new Map(), new WeakMap());
            exercise(new WeakMap(), new WeakMap(), new Map());
            """;
        const string expected = "2 2\n2 false 4\n15\n";
        Assert.Equal(expected + expected, TestHarness.Run(source, mode));
    }
}
