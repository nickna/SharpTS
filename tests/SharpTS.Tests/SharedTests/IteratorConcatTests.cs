using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class IteratorConcatTests
{
    [Theory, ModeData]
    public void GlobalAliasesAndMixedInputs(ExecutionMode mode)
    {
        const string source = """
            console.log(Iterator.concat([1], [2]).toArray().join(","));
            const I: any = Iterator;
            const name: string = "concat";
            const concat: any = I[name];
            console.log(typeof Iterator, I === (globalThis as any).Iterator, typeof concat);
            console.log(concat().next().done);
            console.log(concat([], [1], new Set(["a", "b"]), [true]).toArray().join(","));
            console.log(I.concat(I.from([3, 4]), [5]).toArray().join(","));
            console.log(Iterator.from([6, 7]).toArray().join(","));
            """;
        Assert.Equal("1,2\nfunction true function\ntrue\n1,a,b,true\n3,4,5\n6,7\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void LocalIteratorBindingWins(ExecutionMode mode)
    {
        const string source = """
            function run(Iterator: any) {
                console.log(Iterator.concat([1], [2]), Iterator.from([3]));
            }
            run({ concat() { return "local"; }, from() { return "from"; } });
            console.log(Iterator.concat([4]).next().value);
            """;
        Assert.Equal("local from\n4\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void FactoriesAreCapturedOnceButOpenedOnlyOnDemand(ExecutionMode mode)
    {
        const string source = """
            function source(label) {
                return {
                    label,
                    get [Symbol.iterator]() {
                        console.log("get", this.label);
                        return function() {
                            console.log("open", this.label);
                            return [this.label].values();
                        };
                    }
                };
            }
            const a = source("a"), b = source("b");
            const joined = Iterator.concat(a, b);
            Object.defineProperty(b, Symbol.iterator, { value: () => { throw "uncaptured"; } });
            console.log("ready");
            console.log(joined.next().value);
            console.log(joined.next().value);
            console.log(joined.next().done, joined.next().done);
            """;
        Assert.Equal("get a\nget b\nready\nopen a\na\nopen b\nb\ntrue true\n",
            TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void ValidationIsEagerAndStopsAtTheFirstError(ExecutionMode mode)
    {
        const string source = """
            const marker = {};
            const first = { get [Symbol.iterator]() {
                console.log("first");
                return function() { console.log("unexpected open"); return [].values(); };
            } };
            const second = { get [Symbol.iterator]() { throw marker; } };
            try { Iterator.concat(first, second, first); }
            catch (e) { console.log(e === marker); }
            for (const item of [null, undefined, true, 42, "abc", 1n, Symbol(), {}, { [Symbol.iterator]: 0 }]) {
                try { Iterator.concat(item); }
                catch (e) { console.log(e instanceof TypeError); }
            }
            """;
        Assert.Equal("first\ntrue\n" + string.Concat(Enumerable.Repeat("true\n", 9)),
            TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void ReturnAndTakeCloseOnlyTheActiveSourceWithoutExtraPulls(ExecutionMode mode)
    {
        const string source = """
            function* input() {
                try {
                    console.log("start");
                    yield 3;
                    console.log("extra");
                    yield 4;
                } finally { console.log("close"); }
            }
            function* later() { console.log("later"); yield 5; }
            const unopened = Iterator.concat(input(), later());
            console.log(unopened.return().done);
            const joined = Iterator.concat(input(), later());
            console.log(joined.next().value);
            console.log(joined.return(99).done, joined.return().done, joined.next().done);
            console.log(Iterator.concat(input(), later()).map(x => x * 2).take(1).toArray().join(","));
            console.log(Iterator.concat(input(), later()).take(0).toArray().length);
            """;
        Assert.Equal("true\nstart\n3\nclose\ntrue true true\nstart\nclose\n6\n0\n",
            TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void HelpersContinueFromSharedCursorAndBreakClosesIt(ExecutionMode mode)
    {
        const string source = """
            const joined = Iterator.concat([1, 2], [3, 4]);
            console.log(joined.next().value);
            console.log(joined.map((v, i) => v + i).toArray().join(","));
            console.log(joined.toArray().length);
            function* values() {
                try { yield 10; yield 11; }
                finally { console.log("closed"); }
            }
            for (const item of Iterator.concat(values(), [12])) {
                console.log(item);
                break;
            }
            """;
        Assert.Equal("1\n2,4,6\n0\n10\nclosed\n", TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void WrappedGeneratorAndPartiallyConsumedHelperCloseOnce(ExecutionMode mode)
    {
        const string source = """
            function* input() {
                try { yield 1; yield 2; }
                finally { console.log("close"); }
            }
            const wrapped = Iterator.concat(Iterator.from(input()));
            console.log(wrapped.next().value);
            wrapped.return();
            const active = Iterator.concat(input());
            console.log(active.next().value);
            active.take(0).toArray();
            const mapped = Iterator.concat(input());
            console.log(mapped.next().value);
            mapped.map(v => v).return();
            console.log(typeof mapped[Symbol.iterator], mapped instanceof Iterator,
                mapped[Symbol.iterator]() === mapped);
            """;
        Assert.Equal("1\nclose\n1\nclose\n1\nclose\nfunction true true\n",
            TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void SpreadSkipsEmptySourcesAndReentrantCallsAreRejected(ExecutionMode mode)
    {
        const string source = """
            const inputs = [[], [1], [2, 3], [], [4]];
            console.log(Iterator.concat(...inputs).toArray().join(","));
            let iter;
            const source = {
                [Symbol.iterator]() {
                    return { next() {
                        try { iter.next(); } catch (e) { console.log(e instanceof TypeError); }
                        try { iter.return(); } catch (e) { console.log(e instanceof TypeError); }
                        return { done: true, get value() { throw "unexpected value"; } };
                    } };
                }
            };
            iter = Iterator.concat(source, [5]);
            console.log(iter.next().value, iter.next().done);
            """;
        Assert.Equal("1,2,3,4\ntrue\ntrue\n5 true\n", TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void InvalidCallbackClosesActiveSourceBeforeThrowing(ExecutionMode mode)
    {
        const string source = """
            function* first() { try { yield 1; } finally { console.log("closed"); } }
            const values = Iterator.concat(first(), [2]);
            console.log(values.next().value);
            try { values.map(null); } catch (e) { console.log(e.name); }
            console.log(values.next().done);
            """;
        Assert.Equal("1\nclosed\nTypeError\ntrue\n", TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void StepFailureCompletesWithoutCallingReturnOrStartingNextSource(ExecutionMode mode)
    {
        const string source = """
            const marker = {};
            const bad = { [Symbol.iterator]() { return {
                next() { return { get value() { throw marker; } }; },
                return() { console.log("unexpected return"); return {}; }
            }; }};
            const joined = Iterator.concat(bad, [1]);
            try { joined.next(); } catch (e) { console.log(e === marker); }
            console.log(joined.next().done);
            const wrong = Iterator.concat({ [Symbol.iterator]() { return 42; } });
            console.log("constructed");
            try { wrong.next(); } catch (e) { console.log(e instanceof TypeError); }
            """;
        Assert.Equal("true\ntrue\nconstructed\ntrue\n", TestHarness.RunUnchecked(source, mode));
    }
}
