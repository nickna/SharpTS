using SharpTS.Execution;
using SharpTS.Runtime;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Types;
using Xunit;

namespace SharpTS.Tests.RuntimeTests;

public sealed class ObjectKeyEnumerationTests
{
    [Fact]
    public void OrdinaryKeysAllocateTheResultWithoutDescriptorsForEveryProperty()
    {
        const int count = 512;
        var fields = new Dictionary<string, object?>(count);
        for (int i = 0; i < count; i++) fields.Add($"field{i}", i);
        RuntimeValue[] args = [RuntimeValue.FromObject(new SharpTSObject(fields))];
        var keys = Assert.IsType<BuiltInMethod>(ObjectBuiltIns.GetStaticMethod("keys"));
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        keys.CallV2(interpreter, args);

        long before = GC.GetAllocatedBytesForCurrentThread();
        var result = keys.CallV2(interpreter, args).AsObject<SharpTSArray>();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(count, result.Length);
        Assert.Equal("field0", result[0]);
        Assert.Equal("field511", result[count - 1]);
        // Allow result buffer growth and enumerators on both 32- and 64-bit hosts.
        Assert.InRange(allocated, 0L, count * 40L);
    }
}
