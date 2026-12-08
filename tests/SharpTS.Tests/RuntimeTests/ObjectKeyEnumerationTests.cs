using SharpTS.Execution;
using SharpTS.Runtime;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Types;
using Xunit;

namespace SharpTS.Tests.RuntimeTests;

public sealed class ObjectKeyEnumerationTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(511)]
    public void OrdinaryKeysAllocateInProportionToTheVisibleResult(int hiddenCount)
    {
        const int count = 512;
        var fields = new Dictionary<string, object?>(count);
        for (int i = 0; i < count; i++) fields.Add($"field{i}", i);
        var record = new SharpTSObject(fields);
        for (int i = 0; i < hiddenCount; i++) record.MarkNonEnumerable($"field{i}");
        RuntimeValue[] args = [RuntimeValue.FromObject(record)];
        var keys = Assert.IsType<BuiltInMethod>(ObjectBuiltIns.GetStaticMethod("keys"));
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        keys.CallV2(interpreter, args);

        long before = GC.GetAllocatedBytesForCurrentThread();
        var result = keys.CallV2(interpreter, args).AsObject<SharpTSArray>();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        int visibleCount = count - hiddenCount;
        Assert.Equal(visibleCount, result.Length);
        Assert.Equal($"field{hiddenCount}", result[0]);
        Assert.Equal("field511", result[visibleCount - 1]);
        // One result backing buffer, plus fixed object and enumerator overhead.
        Assert.InRange(allocated, 0L, visibleCount * IntPtr.Size + 1024);
    }
}
