using SharpTS.Execution;
using SharpTS.Runtime;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Types;
using Xunit;

namespace SharpTS.Tests.InterpreterTests;

public class RegExpReplacementTests
{
    [Fact]
    public void GlobalResetKeepsInitialLastIndexLazyUntilMutation()
    {
        using var interpreter = new Interpreter();
        var replace = StringBuiltIns.GetPrototypeMethod("replace")!;
        var regex = new SharpTSRegExp("foo", "g");
        string Replace() => replace.CallWithReceiverV2(interpreter, "foo foo",
            [RuntimeValue.FromObject(regex), RuntimeValue.FromString("bar")]).AsString();

        Assert.Equal("bar bar", Replace());
        Assert.True(regex.HasUnmaterializedLastIndex);
        regex.LastIndex = 4;
        Assert.Equal("bar bar", Replace());
        Assert.Equal(0, regex.LastIndex);
    }
}
