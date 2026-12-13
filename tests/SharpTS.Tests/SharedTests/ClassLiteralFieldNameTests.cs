using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class ClassLiteralFieldNameTests
{
    [Theory, ModeData]
    public void InstanceFieldsUseDecodedStringAndNumericKeys(ExecutionMode mode)
    {
        const string source = """
            class Declared {
                "two\u0020words": number = 1;
                1e2 = 2;
            }
            const Anonymous = class {
                "two\u0020words": number = 3;
                1e2 = 4;
            };
            const a = new Declared(), b = new Anonymous();
            console.log(a["two words"], a[100], a["100"]);
            console.log(b["two words"], b[100], b["100"]);
            """;

        Assert.Equal("1 2 2\n3 4 4\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void StaticFieldsInitializeOnceInSourceOrderAroundBlocks(ExecutionMode mode)
    {
        const string source = """
            function mark(value: number) { console.log(value); return value; }
            class Declared {
                static 'first key' = mark(1);
                static { console.log("block"); }
                static 42: number = mark(2);
            }
            const Anonymous = class {
                static 'first key' = mark(3);
                static { console.log("block"); }
                static 42: number = mark(4);
            };
            console.log(Declared["first key"], Declared[42]);
            console.log(Anonymous["first key"], Anonymous[42]);
            """;

        Assert.Equal("1\nblock\n2\n3\nblock\n4\n1 2\n3 4\n", TestHarness.Run(source, mode));
    }
}
