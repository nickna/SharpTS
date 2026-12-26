using SharpTS.Tests.Infrastructure;
using SharpTS.TypeSystem.Exceptions;
using Xunit;

namespace SharpTS.Tests.TypeCheckerTests;

public sealed class ArrayLengthIndexTests
{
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
