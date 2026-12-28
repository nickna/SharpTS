using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

/// <summary>
/// A union-typed parameter holds the argument itself, whatever its runtime type and however the call
/// reaches the callee. Compiled class methods and constructors used to receive an empty union. (#4333)
/// </summary>
[Collection("CompilationService")]
public sealed class UnionParameterValueTests
{
    private const string Same = """
        const values: any[] = [
            Buffer.of(65), "text", 7, true, null, 7n, [1, 2], { a: 1 }, new Date(0), new Map(), () => 7, Symbol("s"),
        ];
        const same = (read: (value: any) => any): boolean => values.every(value => read(value) === value);

        """;

    public static IEnumerable<object[]> Cases()
    {
        yield return ["buffer-list-element", """
            class Joiner {
                static join(chunk: Buffer | string): void {
                    if (typeof chunk !== 'string') console.log(Buffer.concat([chunk]).length);
                }
            }
            Joiner.join(Buffer.of(65));
            """, "1\n"];
        yield return ["union-variable", """
            class Kinds {
                static kind(value: number | string): string { return typeof value + ":" + value; }
            }
            const inputs: (number | string)[] = [7, "text"];
            for (const input of inputs) console.log(Kinds.kind(input));
            """, "number:7\nstring:text\n"];
        yield return ["function", Same + """
            function read(value: Buffer | number | string): any { return value; }
            console.log(same(value => read(value)));
            """, "true\n"];
        yield return ["static-method", Same + """
            class Reader { static read(value: Buffer | number | string): any { return value; } }
            console.log(same(value => Reader.read(value)));
            """, "true\n"];
        yield return ["instance-method", Same + """
            class Reader { read(value: Buffer | number | string): any { return value; } }
            const reader = new Reader();
            console.log(same(value => reader.read(value)));
            """, "true\n"];
        yield return ["override", Same + """
            class Base { read(value: number | string): any { return "base"; } }
            class Derived extends Base { read(value: number | string | boolean): any { return value; } }
            const reader: Base = new Derived();
            console.log(same(value => reader.read(value)));
            """, "true\n"];
        yield return ["constructor", Same + """
            class Holder {
                held: any;
                constructor(value: Buffer | number | string) { this.held = value; }
            }
            console.log(same(value => new Holder(value).held));
            """, "true\n"];
        yield return ["parameter-property", """
            class Holder {
                kept: number | string;
                constructor(public held: number | string) { this.kept = held; }
            }
            const show = (holder: Holder): void =>
                console.log(typeof holder.held, holder.held, typeof holder.kept, holder.kept);
            show(new Holder(7));
            show(new Holder("text"));
            const inputs: (number | string)[] = [7, "text"];
            for (const input of inputs) show(new Holder(input));
            """, "number 7 number 7\nstring text string text\nnumber 7 number 7\nstring text string text\n"];
        yield return ["parameter-property-any", Same + """
            class Holder { constructor(public held: Buffer | number | string) { } }
            console.log(same(value => new Holder(value).held));
            """, "true\n"];
        yield return ["assigned-parameter", """
            class Writer {
                static write(value: number | string): string { value = "other"; return typeof value + ":" + value; }
            }
            console.log(Writer.write(7));
            """, "string:other\n"];
    }

    public static IEnumerable<object[]> ModeCases() => Cases()
        .SelectMany(row => new[] { ExecutionMode.Interpreted, ExecutionMode.Compiled }
            .Select(mode => new object[] { row[0], row[1], row[2], mode }));

    [Theory, MemberData(nameof(ModeCases))]
    public void UnionParametersHoldTheArgument(string name, string source, string expected, ExecutionMode mode)
    {
        Assert.NotEmpty(name);
        if (mode == ExecutionMode.Compiled)
        {
            var (errors, output) = TestHarness.CompileVerifyAndRun(source);
            Assert.Empty(errors);
            Assert.Equal(expected, output);
        }
        else
        {
            Assert.Equal(expected, TestHarness.RunInterpreted(source));
        }
    }
}
