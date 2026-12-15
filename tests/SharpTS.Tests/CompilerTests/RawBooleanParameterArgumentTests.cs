using Xunit;

namespace SharpTS.Tests.CompilerTests;

[Collection("CompilationService")]
public sealed class RawBooleanParameterArgumentTests
{
    [Fact]
    public void UnrelatedDynamicCallPreservesNativeBooleanSlots()
    {
        var assembly = StableNumericHotPathTests.Compile("""
            function regular(value: boolean): boolean { return value; }
            async function flip(value: boolean): Promise<boolean> { return !value; }
            function mixed(value: boolean): boolean { return value; }
            console.log(regular(true), mixed(false), mixed(("raw" as any) as boolean));
            flip(false).then((value: any) => console.log(value));
            """);
        var mixed = StableNumericHotPathTests.FindFunction(assembly, "mixed");
        Assert.Equal(typeof(object), mixed.GetParameters().Single().ParameterType);
        Assert.Equal(typeof(object), mixed.ReturnType);
        foreach (var (name, input) in new[] { ("regular", true), ("$asyncCore$flip", false) })
        {
            var method = StableNumericHotPathTests.FindFunction(assembly, name);
            Assert.Equal(typeof(bool), method.GetParameters().Single().ParameterType);
            Assert.Equal(typeof(bool), method.ReturnType);
            Assert.True(method.CreateDelegate<Func<bool, bool>>()(input));
        }
    }
}
