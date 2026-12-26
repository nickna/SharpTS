using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.InterpreterTests;

public sealed class ArrayTruncationTests
{
    [Fact]
    public void StrictAssignmentThrowsAfterDeletingTheConfigurableTail()
    {
        const string source = """
            "use strict";
            const items = [1, 2, 3, 4];
            Object.defineProperty(items, "1", { configurable: false });
            try { items.length = 0; } catch (e) {
                console.log(e instanceof TypeError, items.length, items[1], 2 in items, 3 in items);
            }
            items.push(5);
            try { items["length"] = 1; } catch (e) {
                console.log(e instanceof TypeError, items.length, items[1], 2 in items);
            }
            """;
        Assert.Equal("true 2 2 false false\ntrue 2 2 false\n", TestHarness.RunInterpreted(source));
    }

    [Fact]
    public void SloppyAssignmentReturnsTheRequestedLengthAfterPartialTruncation()
    {
        const string source = """
            const items = [1, 2, 3];
            Object.defineProperty(items, "1", { configurable: false });
            console.log(items.length = 0, items.length, 2 in items);
            items.push(4);
            console.log(items["length"] = 1, items.length, 2 in items);
            """;
        Assert.Equal("0 2 false\n1 2 false\n", TestHarness.RunInterpreted(source));
    }

    [Fact]
    public void SealedArrayOnlyLosesTrailingHoles()
    {
        const string source = """
            "use strict";
            const items: any[] = [1, undefined];
            items.length = 7;
            Object.seal(items);
            items["length"] = 5;
            console.log(items.length, 2 in items);
            try { items["length"] = 0; } catch (e) { console.log(e instanceof TypeError); }
            console.log(items.length, 1 in items);
            """;
        Assert.Equal("5 false\ntrue\n2 true\n", TestHarness.RunInterpreted(source));
    }

    [Fact]
    public void SealedSparseArrayStopsAtHighestPresentSlotWithoutReadingGetters()
    {
        const string source = """
            "use strict";
            const items: any[] = [];
            let gets = 0;
            Object.defineProperty(items, "3000000001", {
                configurable: true, get() { gets++; return 1; }
            });
            items[1000001] = 2;
            items.length = 4000000000;
            Object.seal(items);
            try { items["length"] = 0; } catch (e) { console.log(e instanceof TypeError); }
            console.log(items.length, gets, 3000000001 in items, items[1000001]);
            """;
        Assert.Equal("true\n3000000002 0 true 2\n", TestHarness.RunInterpreted(source));
    }

    [Fact]
    public void StrictAssignmentAcceptsSparseLengthsAboveInt32()
    {
        const string source = """
            "use strict";
            const items = [1];
            items.length = 3000000000;
            items["length"] = 2500000000;
            console.log(items.length, items[0]);
            """;
        Assert.Equal("2500000000 1\n", TestHarness.RunInterpreted(source));
    }
}
