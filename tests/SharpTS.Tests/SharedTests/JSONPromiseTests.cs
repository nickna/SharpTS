using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class JSONPromiseTests
{
    [Theory, ModeData]
    public void SerializesPendingAndFulfilledPromisesAsOrdinaryObjects(ExecutionMode mode)
    {
        const string source = """
            const p = Promise.resolve("done");
            const q = new Promise<number>(() => {});
            console.log(JSON.stringify(p), JSON.stringify(q));
            console.log(JSON.stringify([p, q]), JSON.stringify({ p, q }));
            console.log(JSON.stringify([p, p], null, 2));
            """;
        if (mode == ExecutionMode.Compiled) Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("{} {}\n[{},{}] {\"p\":{},\"q\":{}}\n[\n  {},\n  {}\n]\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ReadsSnapshottedKeysOnTheOriginalPromiseWithoutAssimilation(ExecutionMode mode)
    {
        const string source = """
            const p: any = Promise.resolve(42);
            Object.defineProperty(p, "then", { get() { throw "unexpected then read"; } });
            Object.defineProperty(p, "x", {
                enumerable: true,
                get() { p.extra = 7; return this === p; }
            });
            p.name = "yes";
            p[Symbol("secret")] = true;
            console.log(JSON.stringify(p));
            console.log(JSON.stringify(p));
            """;
        Assert.Equal("{\"x\":true,\"name\":\"yes\"}\n{\"x\":true,\"name\":\"yes\",\"extra\":7}\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void HonorsPropertyListsReplacersAndToJson(ExecutionMode mode)
    {
        const string source = """
            const p: any = Promise.resolve(42);
            p.name = "ok";
            Object.defineProperty(p, "hidden", { value: "secret" });
            console.log(JSON.stringify(p, ["hidden", "name"]));
            console.log(JSON.stringify({ p }, function(k: string, v: any) {
                if (k === "p") console.log(v === p);
                if (k === "name") console.log(this === p);
                return v;
            }));
            Object.defineProperty(p, "toJSON", {
                value: function(k: string) { console.log(k, this === p); return "converted"; }
            });
            console.log(JSON.stringify([p]));
            """;
        Assert.Equal("{\"hidden\":\"secret\",\"name\":\"ok\"}\ntrue\ntrue\n" +
            "{\"p\":{\"name\":\"ok\"}}\n0 true\n[\"converted\"]\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void CallsInheritedToJsonWithTheOriginalReceiverBeforeTheReplacer(ExecutionMode mode)
    {
        const string source = """
            const p: any = Promise.resolve(42);
            Object.defineProperty(Promise.prototype, "toJSON", {
                configurable: true,
                get() {
                    console.log("get", this === p);
                    return function(key: string) { return (this === p ? "ok-" : "wrong-") + key; };
                }
            });
            console.log(typeof p.toJSON);
            console.log(JSON.stringify(p));
            console.log(JSON.stringify([p]));
            console.log(JSON.stringify({nested: p}, function(key: string, value: any) {
                if (key === "nested") console.log("replace", value);
                return value;
            }));
            Object.defineProperty(p, "toJSON", {value: undefined});
            console.log(JSON.stringify(p));
            delete (Promise.prototype as any).toJSON;
            """;
        Assert.Equal("get true\nfunction\nget true\n\"ok-\"\nget true\n[\"ok-0\"]\n" +
            "get true\nreplace ok-nested\n{\"nested\":\"ok-nested\"}\n{}\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void PreservesIdentityAndReactionOrderAndRejectsActualCycles(ExecutionMode mode)
    {
        const string source = """
            const p: any = Promise.resolve(42);
            const q = Promise.reject("bad");
            const a = p.then((v: number) => { console.log("first", v); });
            const b = q.catch((reason: any) => { console.log("caught", reason); });
            queueMicrotask(() => console.log("tick"));
            console.log(JSON.stringify([p, q, p]), Promise.resolve(p) === p);
            const c = p.then((v: number) => { console.log("last", v); });
            p.self = p;
            try { JSON.stringify(p); } catch(e) { console.log(e instanceof TypeError); }
            console.log(p.self === p);
            """;
        Assert.Equal("[{},{},{}] true\ntrue\ntrue\nfirst 42\ncaught bad\ntick\nlast 42\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void PrettyPrintingDoesNotIndentObjectsWithNoSerializedProperties(ExecutionMode mode)
    {
        const string source = """
            const p: any = Promise.resolve(0);
            p.value = undefined;
            console.log(JSON.stringify({}, null, 2));
            console.log(JSON.stringify({x: undefined}, null, 2));
            console.log(JSON.stringify(p, null, 2));
            console.log(JSON.stringify({x: 1}, [], 2));
            """;
        Assert.Equal("{}\n{}\n{}\n{}\n", TestHarness.Run(source, mode));
    }
}
