using SharpTS.Tests.Infrastructure;
using SharpTS.TypeSystem.Exceptions;
using Xunit;

namespace SharpTS.Tests.TypeCheckerTests;

public sealed class ArrayLengthIndexTests
{
    [Fact]
    public void LengthWritesThroughArrayAliasesPreserveTheRhsType()
    {
        TestHarness.RunInterpreted("""
            type Log = Promise<number>[];
            interface Sink { length: number; }
            function reset<T extends Log>(items: T, target: Log | Sink, key: "length") {
                const first: 0 = (items[key] = 0);
                const second: 0 = (target[key] = 0);
            }
            function generic<T extends Log | Sink, K extends "length">(items: T, key: K) {
                items[key] = 0;
            }
            function mixed(items: Log | { length: string }, key: "length") {
                items[key] = 0;
                items[key] = "zero";
            }
            """);
    }

    [Theory]
    [InlineData("T", "'zero'", "TS2322")]
    [InlineData("T", "items[0]", "TS2322")]
    [InlineData("T | { length: number }", "'zero'", "TS2322")]
    [InlineData("string[] | { length: string }", "false", "TS2322")]
    [InlineData("string[] | { readonly length: number }", "0", "TS2540")]
    [InlineData("string[] | readonly [number]", "0", "TS2540")]
    [InlineData("string[] | { other: number }", "0", "TS7053")]
    public void KnownLengthRequiresAWritableMemberOnEachAlias(string receiver, string value, string code)
    {
        var error = Assert.ThrowsAny<TypeCheckException>(() => TestHarness.RunInterpreted($$"""
            function reset<T extends Promise<number>[]>(items: {{receiver}}, key: "length") {
                items[key] = {{value}};
            }
            """));
        Assert.Equal(code, error.Diagnostic.TsCode);
    }

    [Theory]
    [InlineData("T extends readonly string[]", "'length'", "TS2540")]
    [InlineData("T extends string[], K extends keyof T", "K", "TS2322")]
    public void ArrayConstraintsOnlyAdmitKnownWritableLengthKeys(string parameters, string key, string code)
    {
        var error = Assert.ThrowsAny<TypeCheckException>(() => TestHarness.RunInterpreted(
            $"function reset<{parameters}>(items: T, key: {key}) {{ items[key] = 0; }}"));
        Assert.Equal(code, error.Diagnostic.TsCode);
    }

    [Fact]
    public void KnownLengthKeysAcceptNumbersAndPreserveTheAssignedType()
    {
        TestHarness.RunInterpreted("""
            function reset(items: string[] | Promise<number>[]) {
                const key = "length";
                const zero: 0 = (items[key] = 0);
            }
            function set(items: number[], key: "length" | "0") {
                items[key] = 1;
            }
            function grow<K extends "length">(items: string[], key: K) {
                items[key] = 2;
            }
            """);
    }

    [Theory]
    [InlineData("items['length'] = p")]
    [InlineData("items['length'] = '0'")]
    [InlineData("items['length'] += '1'")]
    [InlineData("items['length'] ||= p")]
    [InlineData("items['0'] = 0")]
    [InlineData("items[key] = 0")]
    [InlineData("items[key] = p")]
    public void WriteMustFitEverySelectedSlot(string write)
    {
        var error = Assert.ThrowsAny<TypeCheckException>(() => TestHarness.RunInterpreted($$"""
            function f(items: Promise<number>[], key: "length" | "0", p: Promise<number>) {
                {{write}};
            }
            """));
        Assert.Equal("TS2322", error.Diagnostic.TsCode);
    }

    [Fact]
    public void ALengthKeyCannotMakeUnknownNamesWritable()
    {
        var error = Assert.ThrowsAny<TypeCheckException>(() => TestHarness.RunInterpreted("""
            function f(items: number[], key: "length" | "missing") {
                items[key] = 0;
            }
            """));
        Assert.Equal("TS7015", error.Diagnostic.TsCode);
    }

    [Fact]
    public void LogicalAssignmentCanRetainANonNumericElement()
    {
        var error = Assert.ThrowsAny<TypeCheckException>(() => TestHarness.RunInterpreted("""
            function f(items: (number | string)[], key: "length" | "0") {
                const n: number = (items[key] ||= 1);
            }
            """));
        Assert.Equal("TS2322", error.Diagnostic.TsCode);
    }

    [Theory]
    [InlineData("readonly string[]", "items.length = 0")]
    [InlineData("ReadonlyArray<string>", "items['length'] = 0")]
    [InlineData("readonly string[]", "items['length'] -= 1")]
    [InlineData("readonly string[]", "items['length'] ||= 1")]
    [InlineData("readonly string[]", "items['length']++")]
    [InlineData("number[] | readonly string[]", "items['length'] = 0")]
    public void ReadonlyLengthRejectsWrites(string receiver, string write)
    {
        var error = Assert.ThrowsAny<TypeCheckException>(() =>
            TestHarness.RunInterpreted($"function f(items: {receiver}) {{ {write}; }}"));
        Assert.Equal("TS2540", error.Diagnostic.TsCode);
    }
}
