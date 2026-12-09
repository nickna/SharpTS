using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class CanonicalArrayJoinNumericReceiverTests
{
    [Theory, ModeData]
    public void StringKeysJoinUsesTheMethodSelectedBeforeEvaluatingArguments(ExecutionMode mode)
    {
        const string source = """
            const keys: any = Object.keys({ 10: 1, first: 2, 2: 3, 1: 4 });
            const longSeparator = "xy".repeat(150);
            const expected = "1" + longSeparator + "2" + longSeparator + "10" + longSeparator + "first";
            console.log(keys.join(longSeparator) === expected);
            function separator() { keys.join = () => "own"; return "|"; }
            console.log(keys.join(separator()), keys.join("|"));
            delete keys.join;
            const prototype: any = Array.prototype;
            const saved = prototype.join;
            Object.defineProperty(prototype, "join", { configurable: true, get() {
                return function(this: any) { return this === keys ? "getter" : "wrong"; };
            } });
            console.log(keys.join(), saved.call({0:"a", 1:"b", length:2}, ":"));
            """;
        Assert.Equal("true\n1|2|10|first own\ngetter a:b\n", TestHarness.Run(source, mode));
    }

    [Fact]
    public void InterpreterJoinSnapshotsLengthBeforeCoercionAndReadsLaterElementsLive()
    {
        // #4012 also tracks the compiled join implementation.
        const string source = """
            const shrinking: any = ["a","b"];
            const separator = { toString() { shrinking.length = 1; return ":"; } };
            console.log(shrinking.join(separator));
            const values: any = [{ toString() { values[1] = 3; return "first"; } }, 2, null];
            console.log(values.join("|"));
            const array: any = ["a","b","c","d"];
            const parent = Object.create(Array.prototype);
            Object.defineProperty(parent, "2", { get() { return this === array ? "inherited" : "wrong"; } });
            Object.setPrototypeOf(array, parent);
            Object.defineProperty(array, "1", { get() { delete array[2]; return "getter"; } });
            delete array[3];
            console.log(array.join("|"));
            """;
        Assert.Equal("a:\nfirst|3|\na|getter|inherited|\n", TestHarness.Run(source, ExecutionMode.Interpreted));
    }

    [Fact]
    public void InterpreterJoinRendersCyclicElementsAsEmptyAndReusesDistinctChildren()
    {
        const string source = """
            const self: any = ["start", 0, "end"];
            self[1] = self;
            console.log(self.join("-"));
            const left: any = ["L"];
            const right: any = ["R", left];
            left.push(right);
            console.log(left.join("|"), right.join("|"));
            const child = [1, 2];
            console.log([[child], child].join("|"));
            const inherited: any = ["p", "q"];
            delete inherited[1];
            const proto = Object.create(Array.prototype);
            Object.defineProperty(proto, "1", { get() { return inherited; } });
            Object.setPrototypeOf(inherited, proto);
            console.log(inherited.join("|"));
            """;
        Assert.Equal("start--end\nL|R, R|L,\n1,2|1,2\np|\n",
            TestHarness.Run(source, ExecutionMode.Interpreted));
    }

    [Fact]
    public void InterpreterJoinHandlesReentryAndReleasesBothReceiversAfterAThrow()
    {
        const string source = """
            const changed: any = ["a", { toString() {
                changed[1] = "b";
                return "[" + changed.join("/") + "]";
            } }];
            console.log(changed.join("|"), changed.join("|"));
            const numbers = [1, 2];
            const separator: any = { toString() { return numbers.join("-"); } };
            console.log(numbers.join(separator));
            let fail = true;
            const marker = {};
            const child = [{ toString() { if (fail) throw marker; return "ok"; } }];
            const parent = [child, "end"];
            try { parent.join("|"); } catch (e) { console.log(e === marker); }
            fail = false;
            console.log(parent.join("|"), child.join());
            """;
        Assert.Equal("a|[] a|b\n11-22\ntrue\nok|end ok\n",
            TestHarness.Run(source, ExecutionMode.Interpreted));
    }

    [Fact]
    public void InterpreterJoinRecognizesItsReceiverWhenResumingAGenerator()
    {
        const string source = """
            let calls = 0;
            const values: any = [{ toString() {
                if (++calls > 1) return "unexpected";
                return String(iterator.next().value);
            } }];
            function* generate() { yield "ready"; yield values.join(":"); }
            const iterator = generate();
            iterator.next();
            console.log("[" + values.join() + "]", calls);
            iterator.next();
            """;
        Assert.Equal("[] 1\n", TestHarness.Run(source, ExecutionMode.Interpreted));
    }

    public static IEnumerable<object[]> Cases()
    {
        yield return ["contents-before-join", "function pack(prefix:number,...values:number[]):number[]{return values}\nconst log:string[]=[];const values:any={[Symbol.iterator](){log.push(\"iterator\");let index=0;return{next(){log.push(\"next\");return index++===0?{value:2,done:false}:{done:true}}}}};function tail(){log.push(\"tail\");return 4}const result:any=pack(0,...values,tail());console.log(result.length,result[0],result[1],result.join(\",\"),log.join(\",\"));", "2 2 4 2,4 iterator,next,next,tail\n"];
        yield return ["held-prototype-join", "function pack(prefix:number,...values:number[]):number[]{return values}const held=Array.prototype.join;const result:any=pack(0,2,4);console.log(result.join(\",\"),typeof held);", "2,4 function\n"];
        yield return ["plain-rest-join", "function pack(prefix:number,...values:number[]):number[]{return values}function take(values:number[]){return pack(0,...values,4)}const source:any=[2];const result:any=take(source);console.log(result.join(\",\"));", "2,4\n"];
        yield return ["canonical-call", "function pack(prefix:number,...values:number[]):number[]{return values}const join:any=Array.prototype.join;const result:any=pack(0,2,4);console.log(join.call(result,\"|\"));", "2|4\n"];
        yield return ["reflect-apply", "function pack(prefix:number,...values:number[]):number[]{return values}const join:any=Reflect.get(Array.prototype,\"join\");const result:any=pack(0,2,4);console.log(Reflect.apply(join,result,[\"|\"]));", "2|4\n"];
        yield return ["generic-receiver", "const join:any=Array.prototype.join;const result:any={0:\"a\",1:\"b\",length:2};console.log(join.call(result,\"|\"),result.length);", "a|b 2\n"];
        yield return ["static-inline-control", "function pack(prefix:number,...values:number[]):number[]{return values}const result:number[]=pack(0,2,4);console.log(result.join(\",\"));", "2,4\n"];
        yield return ["separator-default-null", "function pack(prefix:number,...values:number[]):number[]{return values}const join:any=Array.prototype.join;const result:any=pack(0,2,4);console.log(join.call(result),join.call(result,undefined),join.call(result,null));", "2,4 2,4 2null4\n"];
        yield return ["separator-order", "function pack(prefix:number,...values:number[]):number[]{return values}const join:any=Array.prototype.join;const result:any=pack(0,2,4);const events:string[]=[];function target(){events.push(\"target\");return result}function separator(){events.push(\"arg\");return{[Symbol.toPrimitive](hint:string){events.push(hint);return \"|\"}}}console.log(target().join(separator()),events.join(\",\"));", "2|4 target,arg,string\n"];
        yield return ["separator-abrupt", "function pack(prefix:number,...values:number[]):number[]{return values}const join:any=Array.prototype.join;const result:any=pack(0,2,4);const marker={};let calls=0;const separator:any={[Symbol.toPrimitive](){calls++;throw marker}};try{join.call(result,separator)}catch(error){console.log(error===marker,calls,result[0],result[1]);}", "true 1 2 4\n"];
    }

    public static IEnumerable<object[]> Modes() => Cases().SelectMany(row =>
        new[] { ExecutionMode.Interpreted, ExecutionMode.Compiled }.Select(mode =>
            new object[] { row[0], row[1], row[2], mode }));

    [Theory, MemberData(nameof(Modes))]
    public void CanonicalJoinConsumesActualNumericElements(string name, string source, string expected, ExecutionMode mode)
    {
        Assert.NotEmpty(name);
        if (mode == ExecutionMode.Compiled)
        {
            var (errors, output) = TestHarness.CompileVerifyAndRun(source);
            Assert.Empty(errors);
            Assert.Equal(expected, output);
        }
        else
            Assert.Equal(expected, TestHarness.Run(source, mode));
    }
}
