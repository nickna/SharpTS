using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

/// <summary>
/// Tests for DataView API: constructor, properties, getter/setter methods, and endianness.
/// </summary>
public class DataViewTests
{
    [Theory, ModeData]
    public void DataView_IntegerSettersWrapAndMapNonFiniteNumbersToZero(ExecutionMode mode)
    {
        const string source = """
            const view = new DataView(new ArrayBuffer(16), 1);
            view.setUint8(0, 4294967297.75);
            view.setInt8(1, -4294967297.75);
            view.setInt16(2, 4295000064, true);
            view.setUint16(4, -4294967298);
            console.log(view.getUint8(0), view.getInt8(1), view.getInt16(2, true), view.getUint16(4));
            console.log(view.getUint8(2), view.getUint8(3), view.getUint8(4), view.getUint8(5));
            view.setInt32(6, Infinity);
            view.setUint32(10, 1e50, true);
            console.log(view.getInt32(6), view.getUint32(10, true));
            view.setInt32(6, 4294967298, true);
            view.setUint32(10, -1.75);
            console.log(view.getInt32(6, true), view.getUint32(10));
            """;
        Assert.Equal("1 -1 -32768 65534\n0 128 255 254\n0 0\n2 4294967295\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void DataView_CanBeLoggedAfterBufferTransfer(ExecutionMode mode)
    {
        const string source = """
            const buffer = new ArrayBuffer(4);
            const view = new DataView(buffer, 1, 2);
            structuredClone(buffer, { transfer: [buffer] });
            console.log(view);
            console.log('continued');
            """;
        Assert.EndsWith("continued\n", TestHarness.RunUnchecked(source, mode));
    }

    #region Constructor Tests

    [Theory, ModeData]
    public void DataView_ConstructorRejectsAlreadyDetachedArrayBuffer(ExecutionMode mode)
    {
        const string source = """
            const buffer = new ArrayBuffer(4);
            const transferred = structuredClone(buffer, { transfer: [buffer] });
            for (const construct of [() => new DataView(buffer), () => new DataView(buffer, 0, 0),
                                     () => new DataView(buffer, 1), () => new DataView(buffer, 0, -1)]) {
                try { construct(); console.log('constructed'); }
                catch (error) { console.log(error.name, error instanceof TypeError); }
            }
            try { new DataView(buffer, -1); }
            catch (error) { console.log(error.name, error instanceof RangeError); }
            console.log(new DataView(transferred).byteLength, new DataView(new ArrayBuffer(0)).byteLength);
            """;
        const string expected = "TypeError true\nTypeError true\nTypeError true\nTypeError true\nRangeError true\n4 0\n";
        Assert.Equal(expected, TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void DataView_Constructor_CreatesViewOverArrayBuffer(ExecutionMode mode)
    {
        var source = @"
            let ab = new ArrayBuffer(16);
            let dv = new DataView(ab);
            console.log(dv.byteLength);
            console.log(dv.byteOffset);
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("16\n0\n", output);
    }

    [Theory, ModeData]
    public void DataView_Constructor_WithByteOffset(ExecutionMode mode)
    {
        var source = @"
            let ab = new ArrayBuffer(16);
            let dv = new DataView(ab, 4);
            console.log(dv.byteLength);
            console.log(dv.byteOffset);
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("12\n4\n", output);
    }

    [Theory, ModeData]
    public void DataView_Constructor_WithByteOffsetAndLength(ExecutionMode mode)
    {
        var source = @"
            let ab = new ArrayBuffer(16);
            let dv = new DataView(ab, 4, 8);
            console.log(dv.byteLength);
            console.log(dv.byteOffset);
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("8\n4\n", output);
    }

    [Theory, ModeData]
    public void DataView_Constructor_OverSharedArrayBuffer(ExecutionMode mode)
    {
        var source = @"
            let sab = new SharedArrayBuffer(16);
            let dv = new DataView(sab);
            console.log(dv.byteLength);
            console.log(dv.byteOffset);
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("16\n0\n", output);
    }

    [Theory, ModeData]
    public void DataView_Constructor_InvalidOffset_ThrowsRangeError(ExecutionMode mode)
    {
        var source = @"
            try {
                let ab = new ArrayBuffer(8);
                let dv = new DataView(ab, 16);
                console.log('no error');
            } catch (e) {
                console.log('error');
            }
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("error\n", output);
    }

    [Theory, ModeData]
    public void DataView_Constructor_InvalidLength_ThrowsRangeError(ExecutionMode mode)
    {
        var source = @"
            try {
                let ab = new ArrayBuffer(8);
                let dv = new DataView(ab, 4, 8);
                console.log('no error');
            } catch (e) {
                console.log('error');
            }
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("error\n", output);
    }

    #endregion

    [Theory, ModeData]
    public void DataView_RejectsMetadataAndElementAccessAfterTransfer(ExecutionMode mode)
    {
        const string source = """
            const buffer = new ArrayBuffer(12);
            const view = new DataView(buffer, 1, 8);
            view.setUint8(0, 23);
            const received = structuredClone(buffer, { transfer: [buffer] });
            const operations = [
                () => view.byteOffset, () => view.byteLength,
                () => view.getUint8(0), () => view.getUint32(20), () => view.getBigInt64(0),
                () => view.setUint8(0, 42), () => view.setFloat64(0, 1), () => view.setBigUint64(0, 1n)
            ];
            for (const operation of operations) {
                try { operation(); console.log('accepted'); }
                catch (error) { console.log(error.name, error instanceof TypeError); }
            }
            console.log(view.buffer === buffer, new DataView(received).getUint8(1));
            """;
        var errors = string.Concat(Enumerable.Repeat("TypeError true\n", 8));
        Assert.Equal(errors + "true 23\n", TestHarness.RunUnchecked(source, mode));
    }

    #region Buffer Property Tests

    [Theory, ModeData]
    public void DataView_Buffer_ReturnsUnderlyingArrayBuffer(ExecutionMode mode)
    {
        var source = @"
            let ab = new ArrayBuffer(16);
            let dv = new DataView(ab);
            console.log(dv.buffer === ab);
            console.log(dv.buffer.byteLength);
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("true\n16\n", output);
    }

    #endregion

    #region Int8/Uint8 Tests

    [Theory, ModeData]
    public void DataView_SetGetInt8(ExecutionMode mode)
    {
        var source = @"
            let ab = new ArrayBuffer(4);
            let dv = new DataView(ab);
            dv.setInt8(0, 127);
            dv.setInt8(1, -128);
            console.log(dv.getInt8(0));
            console.log(dv.getInt8(1));
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("127\n-128\n", output);
    }

    [Theory, ModeData]
    public void DataView_SetGetUint8(ExecutionMode mode)
    {
        var source = @"
            let ab = new ArrayBuffer(4);
            let dv = new DataView(ab);
            dv.setUint8(0, 255);
            dv.setUint8(1, 0);
            console.log(dv.getUint8(0));
            console.log(dv.getUint8(1));
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("255\n0\n", output);
    }

    #endregion

    #region Int16/Uint16 Tests

    [Theory, ModeData]
    public void DataView_SetGetInt16_BigEndian(ExecutionMode mode)
    {
        var source = @"
            let ab = new ArrayBuffer(4);
            let dv = new DataView(ab);
            dv.setInt16(0, 0x1234, false);
            console.log(dv.getInt16(0, false));
            console.log(dv.getUint8(0));
            console.log(dv.getUint8(1));
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("4660\n18\n52\n", output); // 0x1234 = 4660, big-endian: [0x12, 0x34]
    }

    [Theory, ModeData]
    public void DataView_SetGetInt16_LittleEndian(ExecutionMode mode)
    {
        var source = @"
            let ab = new ArrayBuffer(4);
            let dv = new DataView(ab);
            dv.setInt16(0, 0x1234, true);
            console.log(dv.getInt16(0, true));
            console.log(dv.getUint8(0));
            console.log(dv.getUint8(1));
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("4660\n52\n18\n", output); // 0x1234 = 4660, little-endian: [0x34, 0x12]
    }

    [Theory, ModeData]
    public void DataView_SetGetUint16(ExecutionMode mode)
    {
        var source = @"
            let ab = new ArrayBuffer(4);
            let dv = new DataView(ab);
            dv.setUint16(0, 65535, false);
            console.log(dv.getUint16(0, false));
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("65535\n", output);
    }

    #endregion

    #region Int32/Uint32 Tests

    [Theory, ModeData]
    public void DataView_SetGetInt32_BigEndian(ExecutionMode mode)
    {
        var source = @"
            let ab = new ArrayBuffer(8);
            let dv = new DataView(ab);
            dv.setInt32(0, 0x12345678, false);
            console.log(dv.getInt32(0, false));
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("305419896\n", output); // 0x12345678 = 305419896
    }

    [Theory, ModeData]
    public void DataView_SetGetInt32_LittleEndian(ExecutionMode mode)
    {
        var source = @"
            let ab = new ArrayBuffer(8);
            let dv = new DataView(ab);
            dv.setInt32(0, 0x12345678, true);
            console.log(dv.getInt32(0, true));
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("305419896\n", output);
    }

    [Theory, ModeData]
    public void DataView_SetGetUint32(ExecutionMode mode)
    {
        var source = @"
            let ab = new ArrayBuffer(8);
            let dv = new DataView(ab);
            dv.setUint32(0, 4294967295, false);
            console.log(dv.getUint32(0, false));
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("4294967295\n", output);
    }

    [Theory, ModeData]
    public void DataView_NegativeInt32(ExecutionMode mode)
    {
        var source = @"
            let ab = new ArrayBuffer(8);
            let dv = new DataView(ab);
            dv.setInt32(0, -1, false);
            console.log(dv.getInt32(0, false));
            console.log(dv.getUint32(0, false));
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("-1\n4294967295\n", output);
    }

    #endregion

    #region Float32/Float64 Tests

    [Theory, ModeData]
    public void DataView_SetGetFloat32(ExecutionMode mode)
    {
        var source = @"
            let ab = new ArrayBuffer(8);
            let dv = new DataView(ab);
            dv.setFloat32(0, 3.14, false);
            let val = dv.getFloat32(0, false);
            console.log(val > 3.13 && val < 3.15);
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("true\n", output);
    }

    [Theory, ModeData]
    public void DataView_SetGetFloat64(ExecutionMode mode)
    {
        var source = @"
            let ab = new ArrayBuffer(16);
            let dv = new DataView(ab);
            dv.setFloat64(0, 3.141592653589793, false);
            let val = dv.getFloat64(0, false);
            console.log(Math.abs(val - 3.141592653589793) < 0.0000000000001);
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("true\n", output);
    }

    [Theory, ModeData]
    public void DataView_Float64_Endianness(ExecutionMode mode)
    {
        var source = @"
            let ab = new ArrayBuffer(16);
            let dv = new DataView(ab);
            dv.setFloat64(0, 1.234, true);
            dv.setFloat64(8, 1.234, false);
            // Reading with same endianness should give same result
            console.log(dv.getFloat64(0, true) === dv.getFloat64(8, false));
            // Reading with different endianness should give different result
            console.log(dv.getFloat64(0, false) !== dv.getFloat64(0, true));
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("true\ntrue\n", output);
    }

    #endregion

    #region BigInt64/BigUint64 Tests

    [Theory, ModeData]
    public void DataView_SetGetBigInt64(ExecutionMode mode)
    {
        var source = @"
            let ab = new ArrayBuffer(16);
            let dv = new DataView(ab);
            dv.setBigInt64(0, 9007199254740993n, false);
            let val = dv.getBigInt64(0, false);
            console.log(val === 9007199254740993n);
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("true\n", output);
    }

    [Theory, ModeData]
    public void DataView_SetGetBigUint64(ExecutionMode mode)
    {
        var source = @"
            let ab = new ArrayBuffer(16);
            let dv = new DataView(ab);
            dv.setBigUint64(0, 18446744073709551615n, false);
            let val = dv.getBigUint64(0, false);
            console.log(val === 18446744073709551615n);
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("true\n", output);
    }

    [Theory, ModeData]
    public void DataView_NegativeBigInt64(ExecutionMode mode)
    {
        var source = @"
            let ab = new ArrayBuffer(16);
            let dv = new DataView(ab);
            dv.setBigInt64(0, -1n, false);
            let val = dv.getBigInt64(0, false);
            console.log(val === -1n);
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("true\n", output);
    }

    #endregion

    #region Out of Bounds Tests

    [Theory, ModeData]
    public void DataView_GetInt8_OutOfBounds_ThrowsRangeError(ExecutionMode mode)
    {
        var source = @"
            try {
                let ab = new ArrayBuffer(4);
                let dv = new DataView(ab);
                dv.getInt8(4);
                console.log('no error');
            } catch (e) {
                console.log('error');
            }
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("error\n", output);
    }

    [Theory, ModeData]
    public void DataView_GetInt32_OutOfBounds_ThrowsRangeError(ExecutionMode mode)
    {
        var source = @"
            try {
                let ab = new ArrayBuffer(4);
                let dv = new DataView(ab);
                dv.getInt32(1);
                console.log('no error');
            } catch (e) {
                console.log('error');
            }
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("error\n", output);
    }

    [Theory, ModeData]
    public void DataView_SetFloat64_OutOfBounds_ThrowsRangeError(ExecutionMode mode)
    {
        var source = @"
            try {
                let ab = new ArrayBuffer(8);
                let dv = new DataView(ab);
                dv.setFloat64(1, 3.14);
                console.log('no error');
            } catch (e) {
                console.log('error');
            }
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("error\n", output);
    }

    #endregion

    #region ArrayBuffer.isView Tests

    [Theory, ModeData]
    public void ArrayBuffer_IsView_ReturnsTrueForDataView(ExecutionMode mode)
    {
        var source = @"
            let ab = new ArrayBuffer(16);
            let dv = new DataView(ab);
            console.log(ArrayBuffer.isView(dv));
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("true\n", output);
    }

    #endregion

    #region Shared Memory Tests

    [Theory, ModeData]
    public void DataView_SharesMemoryWithTypedArray(ExecutionMode mode)
    {
        var source = @"
            let ab = new ArrayBuffer(4);
            let dv = new DataView(ab);
            let u8 = new Uint8Array(ab);

            dv.setInt32(0, 0x12345678, false);
            console.log(u8[0]);
            console.log(u8[1]);
            console.log(u8[2]);
            console.log(u8[3]);
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("18\n52\n86\n120\n", output); // 0x12, 0x34, 0x56, 0x78
    }

    [Theory, ModeData]
    public void DataView_WithOffset_SharesMemory(ExecutionMode mode)
    {
        var source = @"
            let ab = new ArrayBuffer(8);
            let dv1 = new DataView(ab, 0, 4);
            let dv2 = new DataView(ab, 4, 4);

            dv1.setInt32(0, 100, false);
            dv2.setInt32(0, 200, false);

            console.log(dv1.getInt32(0, false));
            console.log(dv2.getInt32(0, false));

            // Full view should see both
            let fullDv = new DataView(ab);
            console.log(fullDv.getInt32(0, false));
            console.log(fullDv.getInt32(4, false));
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("100\n200\n100\n200\n", output);
    }

    #endregion

    #region Default Endianness Tests

    [Theory, ModeData]
    public void DataView_DefaultEndianness_IsBigEndian(ExecutionMode mode)
    {
        var source = @"
            let ab = new ArrayBuffer(4);
            let dv = new DataView(ab);
            dv.setInt16(0, 0x0102);  // No endianness = big-endian
            console.log(dv.getUint8(0));  // Should be 0x01
            console.log(dv.getUint8(1));  // Should be 0x02
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("1\n2\n", output);
    }


    #endregion

    #region Numeric Setter Coercion Tests

    [Theory, ModeData]
    public void DataView_IntegerSettersCoerceStringsAndObjects(ExecutionMode mode)
    {
        // Issue #4103: the interpreted DataView setters passed the raw argument to
        // the runtime, so a numeric string or an object with valueOf became 0.
        // ECMA-262 ToNumber coercion (strings, ToPrimitive/valueOf) must be applied
        // before the integer truncation, matching Node and the compiled backend.
        const string source = """
            const v = new DataView(new ArrayBuffer(16));
            v.setUint8(0, "255" as any);
            v.setUint8(1, "  42  " as any);
            v.setUint8(2, "0x10" as any);
            v.setUint8(3, "" as any);
            v.setUint8(4, "abc" as any);
            let calls = 0;
            const o: any = { valueOf() { calls++; return 123; } };
            v.setUint16(6, o);
            console.log(v.getUint8(0), v.getUint8(1), v.getUint8(2), v.getUint8(3), v.getUint8(4));
            console.log(v.getUint16(6), calls);
            """;
        Assert.Equal("255 42 16 0 0\n123 1\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void DataView_SettersUseValueOfBeforeToStringForObjects(ExecutionMode mode)
    {
        // A Number-hint ToPrimitive runs valueOf first, then toString; a valueOf
        // returning an object falls through to toString; a throwing valueOf propagates.
        const string source = """
            const v = new DataView(new ArrayBuffer(8));
            let log: string[] = [];
            const a: any = { valueOf() { log.push("valueOf"); return 7; }, toString() { log.push("toString"); return "9"; } };
            v.setUint8(0, a);
            console.log(v.getUint8(0), log.join(","));
            let log2: string[] = [];
            const b: any = { valueOf() { log2.push("valueOf"); return {}; }, toString() { log2.push("toString"); return "11"; } };
            v.setUint8(1, b);
            console.log(v.getUint8(1), log2.join(","));
            const boom: any = { valueOf() { throw new Error("boom"); } };
            try { v.setUint8(2, boom); console.log("no-throw"); }
            catch (e: any) { console.log("throw", e.message); }
            """;
        Assert.Equal("7 valueOf\n11 valueOf,toString\nthrow boom\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void DataView_IntegerSettersCoercePrimitivesAndRejectBigInt(ExecutionMode mode)
    {
        // Booleans/null/undefined coerce to 0/1/NaN(->0); BigInt is a TypeError for
        // a number setter (ToNumber of a BigInt throws per ECMA-262).
        const string source = """
            const v = new DataView(new ArrayBuffer(8));
            v.setUint8(0, true as any);
            v.setUint8(1, null as any);
            v.setUint8(2, undefined as any);
            console.log(v.getUint8(0), v.getUint8(1), v.getUint8(2));
            try { v.setUint8(3, 5n as any); console.log("no-throw"); }
            catch (e: any) { console.log(e.name); }
            """;
        Assert.Equal("1 0 0\nTypeError\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void DataView_FloatSettersCoerceStrings(ExecutionMode mode)
    {
        // The same ToNumber path must apply to the float setters.
        const string source = """
            const v = new DataView(new ArrayBuffer(12));
            v.setFloat64(0, "3.5" as any);
            v.setFloat32(8, "  -2.25 " as any);
            console.log(v.getFloat64(0), v.getFloat32(8));
            """;
        Assert.Equal("3.5 -2.25\n", TestHarness.Run(source, mode));
    }

    #endregion
}
