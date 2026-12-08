using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class ObjectEnumerationArgumentTests
{
    [Theory]
    [InlineData(ExecutionMode.Interpreted)]
    [InlineData(ExecutionMode.Compiled)]
    public void EvaluatesAllArgumentsBeforeEnumeratingTheFirst(ExecutionMode mode)
    {
        const string source = """
            let trace = '';
            const obj: any = { get first() { trace += 'getter'; return 1; }, second: 2 };
            function target() { trace += 'a'; return obj; }
            function mutate() { trace += 'b'; obj.third = 3; return 9; }
            function last() { trace += 'c'; return 10; }
            console.log(Object.keys(target(), mutate(), last()).join(','), trace);

            trace = '';
            function* values() { trace += 'd'; yield obj; trace += 'e'; yield 7; trace += 'f'; }
            console.log(Object.keys(...values(), last()).join(','), trace);

            trace = '';
            const marker = {};
            function fail() { trace += 'x'; throw marker; }
            try { Object.keys(null, fail(), last()); }
            catch (error) { console.log(error === marker, trace); }
            function* broken() { trace += 'y'; yield obj; fail(); }
            try { Object.keys(...broken(), last()); }
            catch (error) { console.log(error === marker, trace); }

            const keys: any = Object.keys;
            console.log(Object.keys.length, keys(obj, last()).length);
            try { Object.keys(); } catch (error) { console.log(error instanceof TypeError); }
            try { Object.keys(...[]); } catch (error) { console.log(error instanceof TypeError); }
            try { keys(); } catch (error) { console.log(error instanceof TypeError); }
            """;
        const string expected = "first,second,third abc\nfirst,second,third defc\ntrue x\ntrue xyx\n1 3\ntrue\ntrue\ntrue\n";

        AssertOutput(mode, source, expected);
    }

    [Theory]
    [InlineData(ExecutionMode.Interpreted)]
    [InlineData(ExecutionMode.Compiled)]
    public void ValuesAndEntriesReadGettersAfterArgumentsComplete(ExecutionMode mode)
    {
        const string source = """
            let trace = '';
            const obj = { get slot() { trace += 'g'; return 7; } };
            function target() { trace += 't'; return obj; }
            function extra(mark: string) { trace += mark; return 11; }
            function* tail() { trace += 's'; yield extra('1'); trace += 'e'; }
            console.log(Object.values(target(), extra('a'), extra('b')).join(','), trace);
            trace = '';
            console.log(Object.entries(target(), ...tail(), extra('b'))[0].join(','), trace);
            trace = '';
            const marker = {};
            function fail() { trace += 'x'; throw marker; }
            try { Object.values(target(), fail(), extra('b')); }
            catch (error) { console.log(error === marker, trace); }
            try { Object.entries(null, fail(), extra('c')); }
            catch (error) { console.log(error === marker, trace); }
            try { Object.values(...[]); } catch (error) { console.log(error instanceof TypeError); }
            try { Object.entries(); } catch (error) { console.log(error instanceof TypeError); }
            console.log(Object.values.length, Object.entries.length);
            """;
        const string expected = "7 tabg\nslot,7 ts1ebg\ntrue tx\ntrue txx\ntrue\ntrue\n1 1\n";
        AssertOutput(mode, source, expected);
    }

    [Fact]
    public void RepeatedKeysObserveOrderingFlagsAndResultMutations()
    {
        // #4008 tracks creation order after re-adding an accessor in compiled mode.
        const string source = """
            const record: any = { first: 1, get middle() { throw 1; } };
            record["2\u0000"] = 2;
            record["10"] = 10;
            record["1"] = 1;
            const names = Object.keys(record);
            names[0] = "edited";
            Object.defineProperty(record, "first", { enumerable: false });
            delete record.middle;
            record.middle = 9;
            const fresh = Object.keys(record);
            console.log(names.map(x => JSON.stringify(x)).join(","));
            console.log(fresh.map(x => JSON.stringify(x)).join(","));
            """;
        Assert.Equal("\"edited\",\"10\",\"first\",\"middle\",\"2\\u0000\"\n\"1\",\"10\",\"2\\u0000\",\"middle\"\n",
            TestHarness.Run(source, ExecutionMode.Interpreted));
    }

    [Theory]
    [InlineData(ExecutionMode.Interpreted)]
    [InlineData(ExecutionMode.Compiled)]
    public void ProxyDescriptorTrapLookupSeesEachKeyAndMayChangeTarget(ExecutionMode mode)
    {
        const string source = """
            const target: any = { a: 1, b: 2 };
            let calls = 0;
            const handler = {
                ownKeys() { return ["a", "b"]; },
                get getOwnPropertyDescriptor() {
                    if (++calls === 2) Object.defineProperty(target, "b", { enumerable: false });
                    return undefined;
                }
            };
            console.log(Object.keys(new Proxy(target, handler)).join(","), calls);
            """;
        AssertOutput(mode, source, "a 2\n");
    }

    [Theory]
    [InlineData(ExecutionMode.Interpreted)]
    [InlineData(ExecutionMode.Compiled)]
    public void KeysResultReadsLiveArrayPrototypeMembers(ExecutionMode mode)
    {
        const string source = """
            const keys: any = Object.keys({one: 1, two: 2});
            const prototype: any = Array.prototype;
            const parent: any = Object.prototype;
            const join = prototype.join;
            console.log(keys.join(":"), keys.join === join, keys.constructor === Array);
            Object.defineProperty(prototype, "join", {
                get() { return this === keys ? 17 : 19; },
                configurable: true
            });
            console.log(keys.join);
            Object.defineProperty(prototype, "join", {value: null, configurable: true});
            console.log(keys.join === null);
            parent.join = 42;
            delete prototype.join;
            console.log(keys.join);
            """;
        AssertOutput(mode, source, "one:two true true\n17\ntrue\n42\n");
    }

    [Theory, ModeData]
    public void NativeKeysIsCapturedBeforeArgumentsCanReplaceIt(ExecutionMode mode)
    {
        const string source = """
            const O: any = Object;
            const target = {first: 1};
            function replace() {
                O.keys = function(this: any) { return this === O ? ["new"] : []; };
                return target;
            }
            console.log(O.keys(replace()).join(), O.keys(target).join());
            Object.defineProperty(O, "keys", { configurable: true,
                get: function(this: any) {
                    const readFromOwner = this === O;
                    return function(this: any) { return [readFromOwner && this === O]; };
                }
            });
            console.log(O.keys(target).join());
            delete O.keys;
            const parent: any = Function.prototype;
            parent.keys = function(this: any) { return this === O ? ["inherited"] : []; };
            console.log(O.keys(target).join());
            """;
        AssertOutput(mode, source, "first new\ntrue\ninherited\n");
    }

    [Theory, ModeData]
    public void ReflectKeysSnapshotIncludesHiddenNamesAndSymbolsWithoutReadingAccessors(ExecutionMode mode)
    {
        const string source = """
            const record: any = { first: 0, get middle() { throw 1; } };
            const token = Symbol("s");
            Object.defineProperty(record, token, { get() { throw 2; } });
            Object.defineProperty(record, "hidden", { value: 3 });
            record["10"] = 0;
            record["2"] = 0;
            const first = Reflect.ownKeys(record);
            const proxy = new Proxy(record, { ownKeys(target) { return Reflect.ownKeys(target); } });
            first[0] = "other";
            const next = Reflect.ownKeys(proxy);
            console.log(next.length, next.slice(0, 5).join(","), next[5] === token);
            console.log(first[0], Object.keys(proxy).join(","));
            """;
        AssertOutput(mode, source, "6 2,10,first,middle,hidden true\nother 2,10,first,middle\n");
    }

    private static void AssertOutput(ExecutionMode mode, string source, string expected)
    {
        if (mode == ExecutionMode.Compiled)
        {
            var (errors, output) = TestHarness.CompileVerifyAndRun(source);
            Assert.Empty(errors);
            Assert.Equal(expected, output);
        }
        else
        {
            Assert.Equal(expected, TestHarness.Run(source, mode));
        }
    }
}
