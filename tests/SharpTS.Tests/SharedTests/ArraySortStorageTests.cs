using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public class ArraySortStorageTests
{
    [Theory, ModeData]
    public void Sort_CollectsInheritedValuesFromForeignArrayPrototype(ExecutionMode mode)
    {
        const string source = """
            import * as vm from "node:vm";
            const a: any = vm.runInNewContext("Object.defineProperty(Array.prototype,'1',{value:2,writable:true,configurable:true}); [3,,1]");
            a.sort((x: number, y: number) => x - y);
            console.log(a[0], a[1], a[2]);
            """;
        Assert.Equal("1 2 3\n", TestHarness.RunModules(
            new Dictionary<string, string> { ["main.ts"] = source }, "main.ts", mode));
    }

    [Theory, ModeData]
    public void Sort_PreservesTiesAndSeparatesUndefinedFromHoles(ExecutionMode mode)
    {
        const string source = """
            const a: any = [undefined, "b1", , "a1", "b2", "a2"];
            const sorted = a.toSorted((x: string, y: string) => x[0] === y[0] ? NaN : (x < y ? -1 : 1));
            console.log(sorted.join(","), 5 in sorted, 2 in a);
            a.sort((x: string, y: string) => x[0] === y[0] ? 0 : (x < y ? -1 : 1));
            console.log(a.join(","), 4 in a, 5 in a);
            """;
        Assert.Equal("a1,a2,b1,b2,, true false\na1,a2,b1,b2,, true false\n", TestHarness.Run(source, mode));
    }
}
