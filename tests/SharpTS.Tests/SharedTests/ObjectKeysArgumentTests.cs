using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class ObjectKeysArgumentTests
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
