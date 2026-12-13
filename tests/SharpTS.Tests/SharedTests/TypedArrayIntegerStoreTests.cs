using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class TypedArrayIntegerStoreTests
{
    [Theory, ModeData]
    public void IntegralStoresWrapAtElementWidthAndMapNonFiniteNumbersToZero(ExecutionMode mode)
    {
        const string source = """
            function write(x: number) {
                const i8 = new Int8Array(1);
                const u8 = new Uint8Array(1);
                const i16 = new Int16Array(1);
                const u16 = new Uint16Array(1);
                const i32 = new Int32Array(1);
                const u32 = new Uint32Array(1);
                for (let i = 0; i < 1; i++) {
                    i8[i] = x;
                    u8[i] = x;
                    i16[i] = x;
                    u16[i] = x;
                    i32[i] = x;
                    u32[i] = x;
                }
                console.log(i8[0], u8[0], i16[0], u16[0], i32[0], u32[0]);
            }
            write(4294967297.75);
            write(-1.75);
            write(2147516544);
            write(1e50);
            write(Infinity);
            write(-Infinity);
            write(NaN);
            """;
        Assert.Equal("1 1 1 1 1 1\n-1 255 -1 65535 -1 4294967295\n" +
            "-128 128 -32640 32896 -2147450752 2147516544\n" +
            string.Concat(Enumerable.Repeat("0 0 0 0 0 0\n", 4)), TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void DynamicAndUnboxedStoresRetainOriginalValueAndClampOnlyClampedBytes(ExecutionMode mode)
    {
        const string source = """
            const view = new Uint32Array(1);
            console.log(view[0] = -1, view[0]);
            console.log(view[0] += 3, view[0]);
            const bytes: any = new Uint8Array([257, -1]);
            const clamped = new Uint8ClampedArray([257, -1]);
            console.log(bytes[0], bytes[1], clamped[0], clamped[1]);
            console.log(bytes[0] = 4294967297, bytes[0]);
            """;
        Assert.Equal("-1 4294967295\n4294967298 2\n1 255 255 0\n4294967297 1\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void MaskedUpdatesGuardPhysicalIndexAndReturnFullMaskBeforeByteStore(ExecutionMode mode)
    {
        const string source = """
            function write(index: number) {
                const a = new Uint8Array(1);
                const b = new Int8Array(1);
                b[0] = -1;
                for (let i = 0; i < 1; i++) {
                    const x = a[index] = (a[index] - 1) & 511;
                    const y = b[index] = (b[index] + 2147483647) & -1;
                    console.log(x, a[0], y, b[0]);
                }
            }
            write(-0);
            write(0.5);
            write(-1);
            write(4294967296);
            write(NaN);
            """;
        Assert.Equal("511 255 2147483646 -2\n" +
            string.Concat(Enumerable.Repeat("0 0 0 -1\n", 4)), TestHarness.Run(source, mode));
    }
}
