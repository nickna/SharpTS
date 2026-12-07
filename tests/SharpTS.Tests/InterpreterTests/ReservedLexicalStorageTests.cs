using SharpTS.Parsing;
using SharpTS.Runtime;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;
using Xunit;

namespace SharpTS.Tests.InterpreterTests;

public class ReservedLexicalStorageTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InitializationOnlyReleasesItsOwnBinding(bool inline)
    {
        var outer = new RuntimeEnvironment();
        var owner = inline
            ? new RuntimeEnvironment(outer, "first", RuntimeValue.Undefined)
            : new RuntimeEnvironment(outer);
        var child = new RuntimeEnvironment(owner);
        var first = new Token(TokenType.IDENTIFIER, "first", null, 1);
        owner.ReserveLexical("first", replaceExisting: true);
        owner.ReserveLexical("second");

        Assert.Throws<ThrowException>(() => child.GetAt(1, "first"));
        Assert.Throws<ThrowException>(() => child.Assign(first, RuntimeValue.Undefined));
        Assert.Throws<ThrowException>(() => child.AssignAt(1, first, RuntimeValue.Undefined));
        owner.DefineRV("first", RuntimeValue.Undefined);
        Assert.True(child.Get("first").IsUndefined);
        Assert.Throws<ThrowException>(() => child.Get("second"));
        child.AssignAt(1, first, RuntimeValue.FromNumber(7));
        Assert.Equal(7d, child.Get("first").ToObject());
    }

    [Fact]
    public void ObjectBindingDefersItsGetterAndCanBeDeletedByItsInitializer()
    {
        var scope = new RuntimeEnvironment();
        var global = new SharpTSGlobalThis();
        int reads = 0;
        int writes = 0;
        scope.ReserveLexical("value");
        scope.DefineObjectBinding("value", () => { reads++; return RuntimeValue.Undefined; },
            (_, _) =>
            {
                writes++;
                Assert.True(scope.DeleteLocalBinding("value", global));
            });

        Assert.Throws<ThrowException>(() => scope.Get("value"));
        Assert.Throws<ThrowException>(() => scope.AssignAt(0,
            new Token(TokenType.IDENTIFIER, "value", null, 1), RuntimeValue.Undefined));
        Assert.Equal(0, reads);
        Assert.Equal(0, writes);
        scope.DefineRV("value", RuntimeValue.Undefined);
        Assert.Equal(1, writes);
        Assert.False(scope.IsDefinedLocally("value"));
    }
}
