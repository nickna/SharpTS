using SharpTS.Execution;
using SharpTS.Runtime;
using SharpTS.Runtime.Types;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.InterpreterTests;

public class RegExpTestAllocationTests
{
    [Theory]
    [InlineData("abcdefghij", 1_000, "")]
    [InlineData("abcdefghij!", 0, "")]
    [InlineData("abcdefghij", 1_000, "const f = RegExp.prototype.test; try { f(...['x']); } catch (e) {}")]
    [InlineData("abcdefghij", 1_000, "const f = RegExp.prototype.exec; try { f(...['x']); } catch (e) {}")]
    public void ImmediateTestAllocatesOnlyTheFreshRegExpPerIteration(string input, int expected, string prelude)
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        // Detached spread calls exercise the boxed adapter without changing
        // the prototype. The unchanged intrinsics must still be recognized.
        var statements = TestHarness.ParseOrThrow(prelude + """
            function validate(input: string, n: number): number {
                let valid = 0;
                for (let i = 0; i < n; i++) {
                    if (/^[a-z]+$/.test(input)) valid++;
                }
                return valid;
            }
            validate;
            """);
        new VariableResolver(interpreter).Resolve(statements);
        var validate = Assert.IsType<SharpTSFunction>(interpreter.InterpretRepl(statements));
        RuntimeValue[] arguments = [RuntimeValue.FromString(input), RuntimeValue.FromNumber(1_000)];
        long allocated = AllocationTestHelper.MeasureRunAllocations(
            () => validate.CallV2(interpreter, arguments).AsNumber(), expected).Min();

        // Allow space for the literal and fixed call overhead, but not a bound
        // method and its weak-table entry for each new receiver (#4140).
        Assert.True(allocated < 120_000, $"Allocated {allocated} bytes for 1,000 immediate tests");
    }
}
