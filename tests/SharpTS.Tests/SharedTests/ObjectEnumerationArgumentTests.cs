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
