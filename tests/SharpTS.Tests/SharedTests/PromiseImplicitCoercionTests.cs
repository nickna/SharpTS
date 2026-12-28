using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class PromiseImplicitCoercionTests
{
    [Theory, ModeData]
    public void PendingAndSettledPromisesKeepTheirIdentityAndQueueOrder(ExecutionMode mode)
    {
        const string source = """
            const p = Promise.resolve(42);
            const q = new Promise<number>(() => {});
            const saved = [p, q];
            const first = p.then(n => console.log("first", n));
            console.log(String(p), [p].join(""), `${p}`, "" + p);
            console.log(`pending:${q}`, q + "", p + "-end");
            queueMicrotask(() => console.log("tick"));
            console.log(p === saved[0], q === saved[1], p !== q);
            const last = saved[0].then(n => console.log("last", n));
            """;
        if (mode == ExecutionMode.Compiled)
            Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("[object Promise] [object Promise] [object Promise] [object Promise]\n" +
            "pending:[object Promise] [object Promise] [object Promise]-end\n" +
            "true true true\nfirst 42\ntick\nlast 42\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ReadsHooksOnceWithTheOperatorHintAndOriginalReceiver(ExecutionMode mode)
    {
        const string source = """
            const p: any = Promise.resolve(1);
            const events: string[] = [];
            Object.defineProperty(p, Symbol.toPrimitive, {
                get() {
                    events.push("get");
                    return function(hint: string) {
                        events.push(this === p ? hint : "wrong");
                        return hint === "string" ? "S" : 7;
                    };
                }
            });
            function rhs() { events.push("rhs"); return "R"; }
            console.log(`${p}${rhs()}`, p + rhs(), events.join("|"));
            console.log("" + p + "!", "" + p + ":" + p + "!", p + p + "#", p + 1);
            let tmp: any = p;
            tmp += "!" + rhs();
            console.log(tmp, events.slice(-3).join("|"));
            """;
        Assert.Equal("SR 7R get|string|rhs|rhs|get|default\n7! 7:7! 14# 8\n7!R rhs|get|default\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void UsesOrdinaryConversionAndLivePrototypeMethods(ExecutionMode mode)
    {
        const string source = """
            const p: any = new Promise<number>(() => {});
            p.valueOf = function() { return this === p ? 4 : -1; };
            p.toString = function() { return this === p ? "test" : "wrong"; };
            console.log(`${p}`, p + 8, p + "", "" + p + "" + p + "!");
            const q: any = Promise.resolve(1);
            Object.setPrototypeOf(q, {
                [Symbol.toPrimitive](hint: string) { return this === q ? hint : "wrong"; }
            });
            console.log(`${q}`, "" + q);
            """;
        Assert.Equal("test 12 4 44!\nstring default\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ExhaustedConversionMethodsDoNotFallBackToPromiseDisplay(ExecutionMode mode)
    {
        const string source = """
            function check(p: any) {
                try { console.log(`${p}`); } catch(e: any) { console.log("template", e.name); }
                try { console.log("" + p); } catch(e: any) { console.log("plus", e.name); }
            }
            const p: any = Promise.resolve(1);
            p.valueOf = function() { return p; };
            p.toString = function() { return {}; };
            check(p);
            const q: any = Promise.resolve(2);
            Object.setPrototypeOf(q, null);
            check(q);
            """;
        Assert.Equal("template TypeError\nplus TypeError\ntemplate TypeError\nplus TypeError\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ThrowingConversionStopsBeforeTheNextSubstitution(ExecutionMode mode)
    {
        const string source = """
            const p: any = Promise.resolve(1);
            p[Symbol.toPrimitive] = function() { return Symbol("key"); };
            let reads = 0;
            function bump() { reads++; return "later"; }
            try { console.log(`${p}${bump()}`); } catch(e: any) { console.log(e.name, reads); }
            try { console.log("" + p); } catch(e: any) { console.log(e.name); }
            """;
        Assert.Equal("TypeError 0\nTypeError\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void BorrowedAccessorCanReplaceInheritedConversion(ExecutionMode mode)
    {
        const string source = """
            const p: any = Promise.resolve(42);
            const k: string = "__proto__";
            const target: any = ({} as any)[k];
            const define: string = "__defineGetter__";
            console.log(String(p), JSON.stringify(p));
            ({} as any)[define].call(target, "toString", function() {
                console.log("called");
                return function() { return this === p ? "custom" : "wrong"; };
            });
            console.log(String(p), "x" + p);
            """;
        Assert.Equal("[object Promise] {}\ncalled\ncalled\ncustom xcustom\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void BorrowedPrototypeSetterInvalidatesInheritedHooks(ExecutionMode mode)
    {
        // Access the prototype only through the borrowed getter. An explicit
        // Promise.prototype reference disables the compiled fast path up front.
        const string source = """
            const p: any = Promise.resolve(42);
            const get: any = ({} as any).__lookupGetter__("__proto__");
            const set: any = ({} as any).__lookupSetter__("__proto__");
            const prototype: any = get.call(p);
            const original = get.call(prototype);
            const parent = {
                get owner() { return this; },
                toString() { return this === p ? "custom" : "other"; },
                toJSON() { return this === p ? "live" : "other"; }
            };
            const before = p.then((n: number) => console.log("first", n));
            console.log(String(p), JSON.stringify(p));
            set.call(get.call(p), parent);
            console.log(String(p), "x" + p, JSON.stringify(p));
            console.log(p.owner === p, prototype.owner === prototype);
            console.log(get.call(p) === prototype, get.call(prototype) === parent);
            queueMicrotask(() => console.log("tick", Promise.resolve(p) === p));
            const after = p.then((n: number) => console.log("last", n));
            set.call(prototype, original);
            console.log(String(p), get.call(prototype) === original);
            """;
        Assert.Equal("[object Promise] {}\ncustom xcustom \"live\"\ntrue true\ntrue true\n" +
            "[object Promise] true\nfirst 42\ntick true\nlast 42\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void DotAndIndexPrototypeWritesHonorTheInheritedSetter(ExecutionMode mode)
    {
        const string source = """
            const p: any = Promise.resolve(42);
            const proto: any = Promise.prototype;
            const parent = { toString() { return "direct"; } };
            proto.__proto__ = parent;
            console.log(Object.getPrototypeOf(proto) === parent, Object.hasOwn(proto, "__proto__"), String(p));
            const key: string = "__proto__";
            proto[key] = Object.prototype;
            console.log(Reflect.getPrototypeOf(proto) === Object.prototype, proto.__proto__ === Object.prototype, String(p));
            """;
        Assert.Equal("true false direct\ntrue true [object Promise]\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void PrototypeMutationRespectsCyclesImmutableRootsAndExtensibility(ExecutionMode mode)
    {
        const string source = """
            const p: any = Promise.resolve(1);
            const proto: any = Object.getPrototypeOf(p);
            const set: any = ({} as any).__lookupSetter__("__proto__");
            console.log(Reflect.getPrototypeOf(p) === Promise.prototype, Reflect.getPrototypeOf(proto) === Object.prototype);
            try { set.call(Object.prototype, {}); } catch(e) { console.log(e instanceof TypeError); }
            try { set.call(proto, p); } catch(e) { console.log(e instanceof TypeError); }
            const parent: any = {};
            set.call(proto, parent);
            console.log(Reflect.setPrototypeOf(parent, proto));
            set.call(proto, null);
            console.log(Object.getPrototypeOf(proto) === null, typeof p.toString);
            Object.preventExtensions(proto);
            console.log(Reflect.setPrototypeOf(proto, null), Reflect.setPrototypeOf(proto, {}));
            try { set.call(proto, Object.prototype); } catch(e) { console.log(e instanceof TypeError); }
            """;
        Assert.Equal("true true\ntrue\ntrue\nfalse\ntrue undefined\ntrue false\ntrue\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void CoercesBeforeSuspendingForTheNextInterpolation(ExecutionMode mode)
    {
        const string source = """
            async function run() {
                const p: any = Promise.resolve(1);
                p[Symbol.toPrimitive] = function(hint: string) { console.log("hook", hint); return "ok"; };
                queueMicrotask(() => console.log("tick"));
                console.log(`${p}=${await p}`);
            }
            run();
            """;
        Assert.Equal("hook string\ntick\nok=1\n", TestHarness.Run(source, mode));
    }
}
