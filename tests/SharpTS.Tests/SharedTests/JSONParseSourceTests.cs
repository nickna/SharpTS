using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class JSONParseSourceTests
{
    [Theory, ModeData]
    public void CallableReviversReceiveSourceAfterArgumentEvaluation(ExecutionMode mode)
    {
        const string source = """
            const parse = JSON.parse;
            function read(key, value, context) { return context.source; }
            const bound = read.bind({});
            console.log(parse(false, bound), parse(null, read));
            console.log(JSON.parse("2.00", new Proxy(read, {})));
            const input = { toString() { console.log("coerce"); return "3e0"; } };
            function reviver() { console.log("argument"); return read; }
            console.log(JSON.parse(input, reviver()));
            """;
        Assert.Equal("false null\n2.00\nargument\ncoerce\n3e0\n", TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void ExtractedParseForwardsContextToTheReviver(ExecutionMode mode)
    {
        const string source = """
            const parse = JSON.parse;
            const data = parse('{"n":9007199254740993}', function (key, value, context) {
                return key === 'n' ? context.source : value;
            });
            console.log(typeof data.n, data.n);
            """;
        Assert.Equal("string 9007199254740993\n", TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void NonCallableReviversAreIgnored(ExecutionMode mode)
    {
        const string source = """
            for (const reviver of [null, 0, {}, new Proxy({}, {})]) {
                console.log(JSON.parse('{"n":1.00}', reviver).n);
            }
            """;
        Assert.Equal("1\n1\n1\n1\n", TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void RootPrimitiveKeepsExactTokenWithoutSurroundingWhitespace(ExecutionMode mode)
    {
        const string source = """
            const tokens = ['1.2300E+02', '-0', 'true', 'false', 'null', '"é\\u0041\\n\\"\\/"'];
            for (const token of tokens) {
                const result = JSON.parse(' \t' + token + '\n', function (key, value, context) {
                    if (key !== '' || this[key] !== value) throw new Error('wrong holder');
                    const d = Object.getOwnPropertyDescriptor(context, 'source');
                    if (!d.enumerable || !d.configurable || !d.writable) throw new Error('wrong descriptor');
                    return context.source;
                });
                console.log(result);
            }
            """;
        Assert.Equal("1.2300E+02\n-0\ntrue\nfalse\nnull\n\"é\\u0041\\n\\\"\\/\"\n",
            TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void EachVisitGetsAFreshPlainContextAndTheFinalDuplicateWins(ExecutionMode mode)
    {
        const string source = """
            const seen = [];
            const result = JSON.parse('{"n":1,"items":[true,null,{}],"\\u006e":1.0}', function (key, value, context) {
                if (seen.includes(context) || Object.getPrototypeOf(context) !== Object.prototype)
                    throw new Error('expected a fresh ordinary object');
                seen.push(context);
                console.log(key || 'root', JSON.stringify(context), this[key] === value);
                context.source = 'edited';
                return value;
            });
            console.log(JSON.stringify(result));
            """;
        Assert.Equal("""
            n {"source":"1.0"} true
            0 {"source":"true"} true
            1 {"source":"null"} true
            2 {} true
            items {} true
            root {} true
            {"n":1,"items":[true,null,{}]}

            """.ReplaceLineEndings("\n"), TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void ForwardMutationsUseSameValueAndInvalidateReplacedSubtrees(ExecutionMode mode)
    {
        const string source = """
            const text = '{"start":0,"changed":2.0,"same":3.00,"zero":-0,"deleted":4,' +
                '"child":{"kept":5},"other":{"copy":6},"list":[]}';
            JSON.parse(text, function (key, value, context) {
                if (key === 'start') {
                    this.changed = 20;
                    this.same = 3;
                    this.zero = 0;
                    delete this.deleted;
                    this.child.added = 8;
                    this.other = { copy: 6 };
                    this.list.push(false);
                }
                if (typeof value !== 'object') console.log(key, value, JSON.stringify(context));
                return value;
            });
            """;
        Assert.Equal("""
            start 0 {"source":"0"}
            changed 20 {}
            same 3 {"source":"3.00"}
            zero 0 {}
            deleted undefined {}
            kept 5 {"source":"5"}
            added 8 {}
            copy 6 {}
            0 false {}

            """.ReplaceLineEndings("\n"), TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void DeletionCreatesArrayHolesAndChangedNullHasNoSource(ExecutionMode mode)
    {
        const string source = """
            const result = JSON.parse('[1,2,null,4]', function (key, value, context) {
                if (key) console.log(key, value, JSON.stringify(context));
                if (key === '0') {
                    delete this[1];
                    this[3] = null;
                    return undefined;
                }
                return value;
            });
            console.log(result.length, Object.keys(result).join(','));
            """;
        Assert.Equal("0 1 {\"source\":\"1\"}\n1 undefined {}\n2 null {\"source\":\"null\"}\n3 null {}\n4 2,3\n",
            TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void RawJsonRoundTripsLargeIntegersWithoutRounding(ExecutionMode mode)
    {
        const string source = """
            const parsed = JSON.parse('{"n":9007199254740993}', (key, value, { source }) =>
                key === 'n' ? BigInt(source) : value);
            console.log(parsed.n === 9007199254740993n);
            const raw = JSON.rawJSON(parsed.n);
            console.log(JSON.isRawJSON(raw), JSON.isRawJSON({ rawJSON: raw.rawJSON }), JSON.isRawJSON(parsed.n));
            console.log(Object.isFrozen(raw), Object.getPrototypeOf(raw) === null, raw.rawJSON);
            console.log(JSON.stringify(parsed, (key, value) =>
                typeof value === 'bigint' ? JSON.rawJSON(value) : value));
            """;
        Assert.Equal("true\ntrue false false\ntrue true 9007199254740993\n{\"n\":9007199254740993}\n",
            TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void RawJsonCoercesInputAndRejectsInvalidTextWithGuestErrors(ExecutionMode mode)
    {
        const string source = """
            const values = [123, true, null, '"hi"', { toString() { return '1.00'; } }];
            console.log(JSON.stringify(values.map(v => JSON.rawJSON(v))));
            const invalid = ['', ' 1', '1\t', '\ntrue', 'false\r', '01', '1 2', '{}', '[]', undefined, {}, []];
            let count = 0;
            for (const input of invalid) {
                try { JSON.rawJSON(input); }
                catch (e) { if (e instanceof SyntaxError) count++; }
            }
            console.log(count, invalid.length);
            try { JSON.rawJSON(Symbol('x')); }
            catch (e) { console.log(e instanceof TypeError); }
            """;
        Assert.Equal("[123,true,null,\"hi\",1.00]\n12 12\ntrue\n", TestHarness.RunUnchecked(source, mode));
    }
}
