using SharpTS.Tests.Infrastructure;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class AggregateErrorIterableTests
{
    [Theory, ModeData]
    public void ConstructorLengthCountsErrorsAndMessage(ExecutionMode mode)
    {
        const string source = """
            const ctor = AggregateError;
            console.log(AggregateError.length, ctor.length, Error.length);
            """;
        Assert.Equal("2 2 1\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void CopiesTheInputOnceAndAcceptsNonErrorElements(ExecutionMode mode)
    {
        const string source = """
            const first = { marker: 1 };
            const input = [first];
            const e = new AggregateError(input, "message");
            input.push({ marker: 2 });
            console.log(e.errors === input, e.errors.length, e.errors[0] === first);
            e.errors.push("extra");
            console.log(e.errors[1], input[1].marker);
            const other = AggregateError(new Set([2, 1, 2]));
            const value: number = other.errors[1];
            console.log(Array.isArray(other.errors), other.errors.length, value);
            const text = new AggregateError("x🦋");
            console.log(text.errors.length, text.errors[1]);
            const d: any = Object.getOwnPropertyDescriptor(e, "errors");
            console.log(d.value === e.errors, d.writable, d.enumerable, d.configurable);
            """;
        Assert.Equal("false 1 true\nextra 2\ntrue 2 1\n2 🦋\ntrue true false true\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ConvertsMessageAndReadsCauseBeforeAcquiringTheIterator(ExecutionMode mode)
    {
        const string source = """
            const input: any = {
                toString() { throw "coerced the iterable"; },
                get [Symbol.iterator]() {
                    console.log("iterator");
                    return function() {
                        let n = 0;
                        return { next() {
                            n++;
                            return {
                                get done() { console.log("done", n); return n > 1; },
                                get value() { console.log("value", n); return 42; }
                            };
                        } };
                    };
                }
            };
            const message: any = { toString() { console.log("message"); return "msg"; } };
            const options = { get cause() { console.log("cause"); return "why"; } };
            const e = AggregateError(input, message, options);
            console.log(e.message, e.cause, e.errors.length, e.errors[0]);
            """;
        Assert.Equal("message\ncause\niterator\ndone 1\nvalue 1\ndone 2\nmsg why 1 42\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void RejectsNoniterablesAndInvalidIteratorResults(ExecutionMode mode)
    {
        const string source = """
            const a: any = [1];
            const s: any = new Set([1]);
            a[Symbol.iterator] = undefined;
            s[Symbol.iterator] = undefined;
            const invalid: any[] = [null, undefined, true, 42, {length: 3}, a, s,
                { [Symbol.iterator]: 5 }, { [Symbol.iterator]() { return 0; } },
                { [Symbol.iterator]() { return { next() { return 1; } }; } }];
            let rejected = 0;
            for (const input of invalid) {
                try { new AggregateError(input); }
                catch (e) { if (e instanceof TypeError) rejected++; }
            }
            console.log(rejected, invalid.length);
            const ctor: any = AggregateError;
            try { ctor(); } catch (e) { console.log(e instanceof TypeError); }
            """;
        Assert.Equal("10 10\ntrue\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void CapturesNextAndKeepsGeneratorAndMapElements(ExecutionMode mode)
    {
        const string source = """
            let count = 0;
            const it: any = {
                [Symbol.iterator]() { return this; },
                next() {
                    count++;
                    this.next = () => ({ done: true });
                    return { value: count, done: count > 2 };
                }
            };
            const values = new AggregateError(it).errors;
            console.log(values.length, values[0], values[1]);
            function* items() { yield "ok"; yield "again"; }
            console.log(AggregateError(items()).errors[1]);
            const map = new Map<string, number>();
            map.set("a", 42);
            const pair = new AggregateError(map).errors[0];
            console.log(Array.isArray(pair), pair[0], pair[1]);
            """;
        Assert.Equal("2 1 2\nagain\ntrue a 42\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void PropagatesIteratorFailuresWithoutClosingOrRetrying(ExecutionMode mode)
    {
        const string source = """
            const marker = {};
            const iterable: any = {
                [Symbol.iterator]() {
                    console.log("open");
                    return {
                        next() { return { done: false, get value() { throw marker; } }; },
                        return() { console.log("close"); return {}; }
                    };
                }
            };
            try { new AggregateError(iterable); }
            catch (e) { console.log(e === marker); }
            const broken: any = { get [Symbol.iterator]() { throw marker; } };
            try { AggregateError(broken); }
            catch (e) { console.log(e === marker); }
            """;
        Assert.Equal("open\ntrue\ntrue\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void HonorsOverriddenArrayIterationAndInheritedConstructors(ExecutionMode mode)
    {
        const string source = """
            class Implicit extends AggregateError {}
            class Explicit extends AggregateError {
                constructor(values: any) { super(values, "multi", {cause: "why"}); }
            }
            const values: any = [0];
            values[Symbol.iterator] = function*() { yield 4; yield 5; };
            const a: any = new Implicit(values, "implicit");
            const b: any = new Explicit(new Set([1, 2]));
            console.log(a.message, a.errors.length, a.errors[1]);
            console.log(b.message, b.cause, b.errors[1]);
            const viaReflect: any = Reflect.construct(AggregateError, ["abc"]);
            console.log(viaReflect.errors[2]);
            """;
        Assert.Equal("implicit 2 5\nmulti why 2\nc\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void CallableObjectsCanBeIterablesAndIterators(ExecutionMode mode)
    {
        const string source = """
            function f() {}
            (f as any)[Symbol.iterator] = function* () { yield 9; };
            const arrow: any = () => 1;
            arrow[Symbol.iterator] = function* () { yield 10; };
            console.log(new AggregateError(f as any).errors[0], Array.from(f as any)[0]);
            console.log(AggregateError(arrow).errors[0]);
            const input: any = {
                [Symbol.iterator]() {
                    let done = false;
                    const it: any = function() {};
                    it.next = () => {
                        if (done) return { done: true };
                        done = true;
                        return { value: 42, done: false };
                    };
                    return it;
                }
            };
            console.log(new AggregateError(input).errors[0], Array.from(input)[0]);
            try { new AggregateError((() => 1) as any); } catch (e) { console.log(e instanceof TypeError); }
            """;
        Assert.Equal("9 9\n10\n42 42\ntrue\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ArrayIteratorsResumeAfterThrowingIndex(ExecutionMode mode)
    {
        const string source = """
            const a = [1, 2];
            Object.defineProperty(a, "0", { get() { throw "bad"; } });
            const it = a.values();
            try { it.next(); } catch (e) { console.log(e); }
            console.log(it.next().value, it.next().done);
            const pairs = a.entries();
            try { pairs.next(); } catch (e) { console.log(e); }
            const second = pairs.next();
            console.log(second.done, JSON.stringify(second.value), pairs.next().done);
            """;
        Assert.Equal("bad\n2 true\nbad\nfalse [1,2] true\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ArrayIteratorsReadAccessorsAndInheritedIndicesAtEachStep(ExecutionMode mode)
    {
        const string source = """
            const a: any[] = [1, , 3];
            Object.defineProperty(a, "0", { get() { console.log("get"); return 8; }, configurable: true });
            const proto: any = Object.create(Array.prototype);
            proto[1] = 7;
            Object.setPrototypeOf(a, proto);
            const it = a.values();
            console.log(it.next().value, it.next().value, it.next().value);
            const pairs = a.entries();
            console.log(pairs.next().value[1], pairs.next().value[1]);
            const e = new AggregateError(a);
            console.log(e.errors[0], e.errors[1], e.errors[2]);
            """;
        Assert.Equal("get\n8 7 3\nget\n8 7\nget\n8 7 3\n", TestHarness.Run(source, mode));
    }

    [Fact]
    public void AcceptsTuplesAndIterableUnionsAndRespectsShadowedConstructors()
    {
        const string source = """
            function collect(input: [number, string] | Set<number>) {
                const value: string = new AggregateError(input, undefined).errors[0];
                return value;
            }
            function useLocal(AggregateError: (input: number) => string) {
                return AggregateError(42);
            }
            """;
        var result = new TypeChecker(TypeCheckerOptions.Strict)
            .CheckWithRecovery(TestHarness.ParseOrThrow(source));
        Assert.Empty(result.Diagnostics);
    }

    [Theory]
    [InlineData("new AggregateError(42)", "TS2345")]
    [InlineData("AggregateError({length: 1})", "TS2345")]
    [InlineData("new AggregateError()", "TS2554")]
    [InlineData("AggregateError([], 42)", "TS2345")]
    [InlineData("AggregateError([], 'x', {}, {})", "TS2554")]
    [InlineData("function f(input: Set<number> | number) { new AggregateError(input); }", "TS2345")]
    public void RejectsInvalidSignatures(string source, string code)
    {
        var result = new TypeChecker(TypeCheckerOptions.Strict)
            .CheckWithRecovery(TestHarness.ParseOrThrow(source));
        Assert.Equal(code, Assert.Single(result.Diagnostics).TsCode);
    }
}
