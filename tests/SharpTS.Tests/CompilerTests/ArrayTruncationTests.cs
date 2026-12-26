using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed class ArrayTruncationTests
{
    [Fact]
    public void StrictAssignmentDeletesHigherIndicesBeforeRejecting()
    {
        const string source = """
            "use strict";
            const items = [1, 2, 3, 4];
            Object.defineProperty(items, "1", { configurable: false });
            try { items.length = 0; } catch (e) { console.log(e instanceof TypeError); }
            console.log(items.length, items[1], 2 in items, 3 in items);
            items.push(5);
            try { items["length"] = 1; } catch (e) { console.log(e instanceof TypeError); }
            console.log(items.length, items[1], 2 in items);
            """;
        Assert.Equal("true\n2 2 false false\ntrue\n2 2 false\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void SloppyAssignmentKeepsProtectedElementsAndCanShrinkNonExtensibleArrays()
    {
        const string source = """
            const sealed = [1, 2, 3];
            Object.seal(sealed);
            sealed.length = 0;
            console.log(sealed.length, sealed[2]);
            const items = [1, 2, 3];
            Object.defineProperty(items, "1", { configurable: false });
            items.length = 0;
            console.log(items.length, items[1], 2 in items);
            const locked = [1, 2];
            Object.preventExtensions(locked);
            locked.length = 0;
            console.log(locked.length, 0 in locked);
            """;
        Assert.Equal("3 3\n2 2 false\n0 false\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void SealedArrayCanDropTrailingHolesButNotUndefined()
    {
        const string source = """
            "use strict";
            const items: any[] = [1, undefined];
            items.length = 7;
            Object.seal(items);
            items.length = 5;
            console.log(items.length, 1 in items, 2 in items);
            try { items.length = 0; } catch (e) { console.log(e instanceof TypeError); }
            console.log(items.length, items[0], 1 in items);
            items.length = 12;
            console.log(items.length);
            """;
        Assert.Equal("5 true false\ntrue\n2 1 true\n12\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void SealedSparseArrayRetainsHighestIndexRegardlessOfInsertionOrder()
    {
        const string source = """
            "use strict";
            const items: any[] = [1];
            items[3000000001] = "a";
            items[1000001] = "b";
            items.length = 4000000000;
            Object.seal(items);
            try { items.length = 0; } catch (e) { console.log(e instanceof TypeError); }
            console.log(items.length, items[0], items[1000001], items[3000000001]);
            """;
        Assert.Equal("true\n3000000002 1 b a\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void SealedDescriptorBlocksTruncationWithoutInvokingGetter()
    {
        const string source = """
            "use strict";
            let gets = 0;
            const items: any[] = [];
            Object.defineProperty(items, "1000001", { configurable: true, get() { gets++; return 4; } });
            items.length = 2000000;
            Object.seal(items);
            try { items.length = 0; } catch (e) { console.log(e instanceof TypeError); }
            console.log(items.length, gets, 1000001 in items);
            """;
        Assert.Equal("true\n1000002 0 true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void SparseHolesKeepTheirLengthUntilTheDensePrefixCoversIt()
    {
        const string source = """
            const items: any[] = [];
            items.length = 2000000;
            items.length = 100;
            console.log(items.length, 0 in items, 99 in items);
            items.length = 0;
            items.push(1);
            console.log(items.length, items[0]);
            """;
        Assert.Equal("100 false false\n1 1\n", TestHarness.RunCompiledStandalone(source));
    }
}
