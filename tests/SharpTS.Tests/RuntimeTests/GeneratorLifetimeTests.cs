using System.Reflection;
using SharpTS.Execution;
using SharpTS.Execution.Debugging;
using SharpTS.Parsing;
using SharpTS.Runtime;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Types;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.RuntimeTests;

public class GeneratorLifetimeTests
{
    [Fact]
    public void PublicNextCapturesTheCurrentMethodBeforeEvaluatingArguments()
    {
        const string source = """
            function* range() { for (let i = 0; i < 4; i++) yield i; }
            const iter: any = range();
            const prototype: any = Object.getPrototypeOf(iter);
            const shared: any = Object.getPrototypeOf(prototype);
            const original: any = shared.next;
            let reads = 0;
            function replaceOwn() {
                iter.next = () => ({ value: 50, done: false });
                return 22;
            }
            console.log(iter.next(replaceOwn()).value, iter.next().value);
            delete iter.next;
            Object.defineProperty(prototype, "next", { configurable: true, get() {
                reads++;
                if (this !== iter) throw 99;
                return original;
            }});
            console.log(iter.next().value, reads);
            delete prototype.next;
            shared.next = () => ({value: 60, done: false});
            console.log(iter.next().value);
            shared.next = original;
            console.log(iter.next().value);
            """;
        Assert.Equal("0 50\n1 1\n60\n2\n", TestHarness.RunInterpreted(source));
    }

    [Fact]
    public void PublicNextReadsDoNotAllocateAPropertyDictionaryPerResult()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        using var range = Create(interpreter, "function* g(){ for(let i=0; i<1000000; i++) yield i; } g();");
        var samples = AllocationTestHelper.MeasureRunAllocations(() =>
        {
            double sum = 0;
            for (int i = 0; i < 1_000; i++)
            {
                var step = range.Next();
                if (!step.TryGetOrdinaryDataProperty("done", out var done) || done is not false
                    || !step.TryGetOrdinaryDataProperty("value", out var value))
                    throw new InvalidOperationException("Expected an ordinary iterator result.");
                sum += (double)value! % 1_000;
            }
            return sum;
        }, 499_500);
        Assert.True(samples.Min() < 300_000, $"Allocated {samples.Min()} bytes for 1,000 results");
    }

    [Fact]
    public void MaterializedResultFieldsKeepHostValuesAndGuestMutationsSeparate()
    {
        var result = new SharpTSIteratorResult(null, done: false);
        Assert.Null(result.GetMember("value"));
        Assert.Equal(false, result.GetProperty("done"));
        Assert.Same(SharpTSUndefined.Instance, result.GetProperty("missing"));
        var fields = result.Fields;
        result.SetProperty("done", true);
        Assert.True(result.DeleteProperty("value"));
        Assert.Same(fields, result.Fields);
        Assert.Equal(true, fields["done"]);
        Assert.Same(SharpTSUndefined.Instance, result.GetMember("value"));
        Assert.Null(result.Value);
        Assert.False(result.Done);
    }

    [Fact]
    public void PublicGeneratorConstructorObservesHostBoundChangesBetweenYields()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var source = "function* g(end: number){ for(let i=0; i<end; i++) yield i; }";
        var declaration = Assert.IsType<Stmt.Function>(Assert.Single(
            new Parser(new Lexer(source).ScanTokens()).ParseOrThrow()));
        var environment = new RuntimeEnvironment();
        environment.Define("end", 3d);
        using var generator = new SharpTSGenerator(declaration.Body!, environment, interpreter, "g", declaration);
        Assert.Equal(0d, generator.Next().Value);
        environment.Define("end", 1d);
        Assert.True(generator.Next().Done);
    }

    [Fact]
    public void AttachingDebuggerAfterRangeYieldResumesAtTheOriginalLoopIncrement()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        using var range = Create(interpreter,
            "function* g(end: number){ for(let i=0; i<end; i++) yield i; } g(3);");
        Assert.Equal(0d, range.Next().Value);
        Assert.Null(WorkerField.GetValue(range));
        using var debugHost = new InterpreterDebugHost();
        debugHost.RegisterMain(interpreter);
        Assert.Equal(1d, range.Next(55d).Value);
        var worker = Worker(range);
        Assert.Equal(2d, range.Next().Value);
        Assert.True(range.Next().Done);
        Assert.True(worker.Join(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void RangeResumptionRunsPendingTimerAfterIncrementAndBeforeTheNextYield()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        using var range = Create(interpreter, "function* g(){ for(let i=0; i<5; i++) yield i; } g();");
        Assert.Equal(0d, range.Next().Value);
        Assert.Null(WorkerField.GetValue(range));
        double observed = -1;
        interpreter.ScheduleTimer(0, 0, () =>
        {
            observed = interpreter.Environment.GetAt(0, "i").AsNumber();
            interpreter.Environment.Define("i", 4d);
        }, isInterval: false);
        Assert.Equal(4d, range.Next().Value);
        Assert.Equal(1d, observed);
        Assert.True(range.Next().Done);
        Assert.True(Worker(range).Join(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void CancellingVmAfterRangeYieldClosesTheResumedGenerator()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        using var range = Create(interpreter,
            "function* g(end: number){ for(let i=0; i<end; i++) { yield i; } } g(3);");
        Assert.Equal(0d, range.Next().Value);
        interpreter.SetVmTimeoutToken(new CancellationToken(canceled: true));
        Assert.Throws<SharpTS.Runtime.Exceptions.ThrowException>(() => range.Next());
        Assert.True(range.Next().Done);
        Assert.True(Worker(range).Join(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void AbortingSuspendedWorkerPreservesCallerUsingScope()
    {
        using var output = new StringWriter();
        using var interpreter = new Interpreter(output, TextWriter.Null);
        var generator = Create(interpreter, """
            function* values() {
                using held = { [Symbol.dispose]() { console.log("generator dispose"); } };
                yield 1;
            }
            const iterator = values();
            iterator;
            """);
        interpreter.Environment.Define("abort", new BuiltInMethod("abort", 0, (_, _, _) =>
        {
            generator.Dispose();
            Assert.True(Worker(generator).Join(TimeSpan.FromSeconds(2)));
            return null;
        }));
        interpreter.InterpretRepl(new Parser(new Lexer("""
            {
                using first = { [Symbol.dispose]() { console.log("caller first"); } };
                console.log(iterator.next().value);
                using second = { [Symbol.dispose]() { console.log("caller second"); } };
                abort();
                console.log("aborted");
            }
            """).ScanTokens()).ParseOrThrow());
        Assert.Equal("1\ngenerator dispose\naborted\ncaller second\ncaller first\n",
            output.ToString().ReplaceLineEndings("\n"));
    }

    [Fact]
    public void GeneratorDisposalStopsSuspendedWorkerAndIsIdempotent()
    {
        using var output = new StringWriter();
        using var interpreter = new Interpreter(output, TextWriter.Null);
        var generator = Create(interpreter, "function* g(){ try { yield 1; console.log('resumed'); } finally { console.log('finally'); } } g();");
        Assert.Equal(1d, generator.Next().Value);
        var worker = Worker(generator);

        generator.Dispose();
        generator.Dispose();

        Assert.True(worker.Join(TimeSpan.FromSeconds(2)));
        Assert.Empty(output.ToString());
        Assert.True(generator.Next().Done);
        Assert.Equal(42d, generator.Return(42d).Value);
        interpreter.Dispose();
    }

    [Fact]
    public void DisposalBeforeFirstResumeDoesNotStartWorker()
    {
        using var output = new StringWriter();
        using var interpreter = new Interpreter(output, TextWriter.Null);
        var generator = Create(interpreter, "function* g(){ console.log('started'); yield 1; } g();");
        generator.Dispose();
        generator.Dispose();
        Assert.True(generator.Next().Done);
        Assert.Empty(output.ToString());
    }

    [Fact]
    public void CompletedGeneratorCanBeDisposedBeforeItsInterpreter()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var generator = Create(interpreter, "function* g(){ yield 1; } g();");
        generator.Next();
        Assert.True(generator.Next().Done);
        generator.Dispose();
        interpreter.Dispose();
        Assert.True(Worker(generator).Join(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void InterpreterDisposalReleasesBothWorkersInYieldStarDelegation()
    {
        using var output = new StringWriter();
        using var interpreter = new Interpreter(output, TextWriter.Null);
        var inner = Create(interpreter, "function* child(){ yield 1; console.log('child resumed'); } const inner = child(); inner;");
        var outer = Create(interpreter, "function* parent(){ yield* inner; console.log('parent resumed'); } parent();");
        Assert.Equal(1d, outer.Next().Value);
        var innerWorker = Worker(inner);
        var outerWorker = Worker(outer);

        interpreter.Dispose();

        Assert.True(innerWorker.Join(TimeSpan.FromSeconds(2)));
        Assert.True(outerWorker.Join(TimeSpan.FromSeconds(2)));
        Assert.Empty(output.ToString());
    }

    [Fact]
    public void GeneratorCreatedBeforeInterpreterDisposalNeverStartsAfterShutdown()
    {
        using var output = new StringWriter();
        using var interpreter = new Interpreter(output, TextWriter.Null);
        var generator = Create(interpreter, "function* g(){ console.log('started'); yield 1; } g();");
        interpreter.Dispose();
        Assert.True(generator.Next().Done);
        Assert.Empty(output.ToString());
    }

    [Fact]
    public void InterpreterDisposalStopsItsSuspendedGeneratorWithoutResumingGuestCode()
    {
        using var output = new StringWriter();
        using var interpreter = new Interpreter(output, TextWriter.Null);
        var generator = Create(interpreter, "function* g(){ try { yield 1; console.log('resumed'); } finally { console.log('finally'); } } g();");
        Assert.Equal(1d, generator.Next().Value);
        var worker = Worker(generator);

        interpreter.Dispose();

        Assert.True(worker.Join(TimeSpan.FromSeconds(2)), "Generator worker survived interpreter disposal.");
        Assert.Empty(output.ToString());
        Assert.True(generator.Next().Done);
        interpreter.Dispose();
    }

    [Fact]
    public void DisposingOneInterpreterDoesNotStopAnotherInterpretersGenerator()
    {
        using var first = new Interpreter(TextWriter.Null, TextWriter.Null);
        using var second = new Interpreter(TextWriter.Null, TextWriter.Null);
        var firstGenerator = Create(first, "function* g(){ yield 1; yield 2; } g();");
        var secondGenerator = Create(second, "function* g(){ yield 3; yield 4; } g();");
        firstGenerator.Next();
        secondGenerator.Next();
        var worker = Worker(firstGenerator);

        first.Dispose();

        Assert.True(worker.Join(TimeSpan.FromSeconds(2)));
        Assert.Equal(4d, secondGenerator.Next().Value);
        Assert.True(secondGenerator.Next().Done);
    }

    private static SharpTSGenerator Create(Interpreter interpreter, string source) =>
        Assert.IsType<SharpTSGenerator>(interpreter.InterpretRepl(new Parser(new Lexer(source).ScanTokens()).ParseOrThrow()));

    private static readonly FieldInfo WorkerField = typeof(SharpTSGenerator).GetField(
        "_workerThread", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static Thread Worker(SharpTSGenerator generator) => Assert.IsType<Thread>(WorkerField.GetValue(generator));
}
