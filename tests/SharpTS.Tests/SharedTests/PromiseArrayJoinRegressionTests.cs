using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class PromiseArrayJoinRegressionTests
{
    [Theory, ModeData]
    public void JoinPreservesPromiseIdentityAndReactionOrder(ExecutionMode mode)
    {
        const string source = """
            const first = Promise.resolve(5);
            const second = Promise.resolve(5);
            let complete: any;
            const pending = new Promise<number>(resolve => { complete = resolve; });
            const log = [first, second, pending, first];
            const early = pending.then(value => console.log("early", value));
            console.log(log.join("|"));
            console.log(log[0] === log[3], log[0] !== log[1], log[2] === pending);
            queueMicrotask(() => console.log("tick"));
            complete(5);
            const late = log[2].then(value => console.log("late", value));
            """;
        Assert.Equal("[object Promise]|[object Promise]|[object Promise]|[object Promise]\n" +
            "true true true\ntick\nearly 5\nlate 5\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void JoinHonorsPromiseConversionHooks(ExecutionMode mode)
    {
        const string source = """
            const p: any = Promise.resolve(1);
            const q: any = Promise.resolve(1);
            p.toString = function() { return this === p ? "custom" : "wrong"; };
            q[Symbol.toPrimitive] = function(hint: string) { return this === q ? hint : "wrong"; };
            console.log([p, q].join(","));
            console.log(String(Promise.resolve(1)), String(p), String(q));
            """;
        Assert.Equal("custom,string\n[object Promise] custom string\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void JoinReadsTheCurrentPromiseTag(ExecutionMode mode)
    {
        const string source = """
            const p = Promise.resolve(5);
            const q = new Promise<number>(() => {});
            const log = [p, q];
            console.log((Promise.prototype as any)[Symbol.toStringTag], log.join("|"));
            Object.defineProperty(Promise.prototype, Symbol.toStringTag, { value: "custom", configurable: true });
            console.log(log.join("|"));
            Object.defineProperty(p, Symbol.toStringTag, { value: 5 });
            console.log(log.join("|"));
            delete (Promise.prototype as any)[Symbol.toStringTag];
            console.log(log.join("|"));
            """;
        Assert.Equal("Promise [object Promise]|[object Promise]\n[object custom]|[object custom]\n" +
            "[object Object]|[object custom]\n[object Object]|[object Object]\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void JoinUsesSparseLengthAndReadsThroughHolesAfterReset(ExecutionMode mode)
    {
        const string source = """
            const p = Promise.resolve(5);
            const log: Promise<number>[] = [];
            function reset(key: "length") { log[key] = 0; }
            reset("length");
            log[1026] = p;
            const parts = log.join("|").split("|");
            console.log(parts.length, parts[0] === "", parts[1025] === "", parts[1026]);
            console.log(log[1026] === p, 0 in log);
            reset("length");
            console.log(log.join(",") === "");
            """;
        Assert.Equal("1027 true true [object Promise]\ntrue false\ntrue\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void JoinRechecksSparseGapsAfterEachConversion(ExecutionMode mode)
    {
        const string source = """
            const first: any = Promise.resolve(1);
            const next = Promise.resolve(2);
            const log: any = [];
            log[1200] = first;
            log[2400] = first;
            log[3600] = next;
            first.toString = function() {
                log[1500] = next;
                log[2400] = next;
                delete log[3600];
                return "first";
            };
            const parts = log.join("::").split("::");
            console.log(parts.length, parts[1200], parts[1500], parts[2400], parts[3600] === "");
            console.log(log.join(""));
            """;
        Assert.Equal("3601 first [object Promise] [object Promise] true\n" +
            "first[object Promise][object Promise]\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void JoinSnapshotsLengthAndReadsTheSparseTailAfterConversion(ExecutionMode mode)
    {
        const string source = """
            const p = Promise.resolve(5);
            const log: any = ["first"];
            log[1026] = p;
            Object.defineProperty(log, "1025", {
                configurable: true,
                get() { console.log("getter", this === log); log.length = 1; return p; }
            });
            const parts = log.join("|").split("|");
            console.log(parts.length, parts[0], parts[1025], parts[1026] === "", log.length);
            """;
        Assert.Equal("getter true\n1027 first [object Promise] true 1\n", TestHarness.Run(source, mode));
    }
}
