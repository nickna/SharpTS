using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public class ArraySortStorageTests
{
    [Theory, ModeData]
    public void Sort_DenseRecordsExcludeUndefinedAndKeepStableNaNTies(ExecutionMode mode)
    {
        const string source = """
            interface Item { key: number; }
            const first: Item = { key: Infinity };
            const second: Item = { key: Infinity };
            const small: Item = { key: 1 };
            const rows: Item[] = [undefined as any, first, small, undefined as any, second];
            rows.sort((a: Item, b: Item): number => a.key - b.key);
            console.log(rows[0] === small, rows[1] === first, rows[2] === second);
            console.log(rows.length, rows[3] === undefined, rows[4] === undefined, 3 in rows, 4 in rows);
            """;
        Assert.Equal("true true true\n5 true true true true\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void Sort_UsesOriginalRecordSnapshotAndSkipsWriteBackOnThrow(ExecutionMode mode)
    {
        const string source = """
            interface Item { key: number; }
            const high: Item = { key: 3 };
            const low: Item = { key: 1 };
            const mid: Item = { key: 2 };
            const rows: Item[] = [high, low, mid];
            rows.sort((a: Item, b: Item): number => {
                rows[2] = high;
                return a.key - b.key;
            });
            console.log(rows[0] === low, rows[1] === mid, rows[2] === high);
            try {
                rows.sort((a: Item, b: Item): number => {
                    rows[1] = low;
                    throw high;
                });
            } catch (error) {
                console.log(error === high, rows[0] === low, rows[1] === low, rows[2] === high);
            }
            """;
        Assert.Equal("true true true\ntrue true true true\n", TestHarness.Run(source, mode));
    }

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
