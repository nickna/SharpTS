using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;
using static SharpTS.Tests.SharedTests.RemainderStringConcatTests;

namespace SharpTS.Tests.CompilerTests;

public class BoundedRemainderConcatTests
{
    [Fact]
    public void PrefixAndSuffixUseSeparateLookupTables()
    {
        var methods = Compile(PrefixAndSuffixSource).GetType("$Program")!.GetMethods(BindingFlags.Static |
            BindingFlags.Public | BindingFlags.NonPublic).Where(m => m.Name.Contains("labels", StringComparison.Ordinal));
        Assert.Contains(methods, m => ReadInstructions(m).Count(i =>
            i.OpCode == OpCodes.Newarr && i.Operand == typeof(string)) >= 2);
    }

    [Theory]
    [InlineData(PrefixAndSuffixSource)]
    [InlineData(IncrementingOperandSource)]
    public void EmittedConcatPassesIlVerification(string source) =>
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
}
