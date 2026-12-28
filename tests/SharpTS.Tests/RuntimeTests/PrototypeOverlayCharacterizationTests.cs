using SharpTS.Execution;
using SharpTS.Runtime.Types;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.RuntimeTests;

// These pin interpreter representation boundaries from extraction (#1616).
// Targeted conformance repairs update their owning characterization.
public class PrototypeOverlayCharacterizationTests
{
    [Fact]
    public void PromisePrototype_PartialDefinitionsPreserveIntrinsicMethodFlags()
    {
        const string source = """
            const proto: any = Promise.prototype;
            for (const key of ["then", "catch", "finally"]) {
                const method = proto[key];
                Object.defineProperty(proto, key, { value: method });
                const d = Object.getOwnPropertyDescriptor(proto, key)!;
                console.log(d.value === method, d.writable, d.enumerable, d.configurable, delete proto[key]);
            }
            """;
        Assert.Equal(string.Concat(Enumerable.Repeat("true true false true true\n", 3)),
            TestHarness.RunInterpreted(source));
    }

    [Fact]
    public void BuiltInAssignment_PreservesLiveConstructorFlagsAndUsesOrdinaryRecreationDefaults()
    {
        const string source = """
            const prototypes: any[] = [String.prototype, Number.prototype, Boolean.prototype,
                Array.prototype, Object.prototype, Function.prototype, Error.prototype,
                Promise.prototype, BigInt.prototype, Symbol.prototype];
            for (const p of prototypes) {
                p.constructor = 1;
                console.log(Object.getOwnPropertyDescriptor(p, "constructor").enumerable);
                delete p.constructor;
                p.constructor = 2;
                console.log(Object.getOwnPropertyDescriptor(p, "constructor").enumerable);
            }
            """;
        // #2732: replacing a live constructor retains its nonenumerable flag;
        // deleting and recreating it uses ordinary enumerable property defaults.
        Assert.Equal(string.Concat(Enumerable.Repeat("false\ntrue\n", 10)),
            TestHarness.Run(source, ExecutionMode.Interpreted));
    }

    [Fact]
    public void ArrayLength_RetainsIntrinsicDescriptorWithAnIndependentOverlay()
    {
        var prototype = new SharpTSArrayPrototype();
        Assert.True(prototype.HasOwnProperty("length"));
        Assert.Equal(0d, prototype.GetMember("length"));
        // #3337: length owns its intrinsic flags before any mutation.
        var initial = prototype.GetOwnPropertyDescriptor("length")!;
        Assert.True(initial.Writable);
        Assert.False(initial.Enumerable);
        Assert.False(initial.Configurable);
        prototype.SetExtra("7", 42d);
        Assert.Equal(0d, prototype.GetMember("length"));
        Assert.True(prototype.HasIndexedExtra(8));
        Assert.False(prototype.HasIndexedExtra(7));
        Assert.False(prototype.DeleteProperty("length"));
        Assert.True(prototype.HasOwnProperty("length"));
        Assert.Equal(0d, prototype.GetMember("length"));
        prototype.SetExtra("length", 3d);
        Assert.Equal(3d, prototype.GetMember("length"));
        var updated = prototype.GetOwnPropertyDescriptor("length")!;
        Assert.Equal(3d, updated.Value);
        Assert.True(updated.Writable);
        Assert.False(updated.Enumerable);
        Assert.False(updated.Configurable);
    }

    [Fact]
    public void PrototypeState_AndConstructorIdentity_RemainRealmOwned()
    {
        using var first = new Interpreter(TextWriter.Null, TextWriter.Null);
        using var second = new Interpreter(TextWriter.Null, TextWriter.Null);
        var a = first.GetStringPrototype();
        var b = second.GetStringPrototype();
        Assert.Same(a, first.GetStringPrototype());
        Assert.Same(first.GetStringNamespace(), a.GetMember("constructor"));
        Assert.Same(second.GetStringNamespace(), b.GetMember("constructor"));
        Assert.NotSame(a, b);
        var iterator = b.GetBySymbol(SharpTSSymbol.Iterator);
        Assert.True(a.DeleteProperty("trim"));
        Assert.True(a.DeleteBySymbolStrict(SharpTSSymbol.Iterator, false));
        a.SetExtra("overlayOnly", 42d);
        Assert.True(b.HasOwnProperty("trim"));
        Assert.Same(iterator, b.GetBySymbol(SharpTSSymbol.Iterator));
        Assert.False(b.HasExtra("overlayOnly"));
        a.DefineExtraProperty("trim", new SharpTSPropertyDescriptor { Value = 5d, HasValue = true });
        Assert.Equal(5d, a.GetMember("trim"));
        Assert.IsAssignableFrom<ISharpTSCallable>(b.GetMember("trim"));
    }

    [Fact]
    public void ClassOverlay_DoesNotMutateInheritedMethodTables()
    {
        var method = SharpTSFunctionProtoToString.Instance;
        var parent = new SharpTSClass("Parent", null, new() { ["method"] = method }, [], []);
        var child = new SharpTSClass("Child", parent, [], [], []);
        var prototype = child.Prototype;
        Assert.Same(prototype, child.Prototype);
        Assert.Same(child, prototype.GetMember("constructor"));
        Assert.Same(method, prototype.GetMember("method"));
        Assert.False(prototype.HasOwnProperty("method"));
        prototype.SetExtra("method", null);
        Assert.Null(prototype.GetMember("method"));
        Assert.True(prototype.HasOwnProperty("method"));
        Assert.True(prototype.DeleteProperty("method"));
        Assert.False(prototype.HasOwnProperty("method"));
        Assert.Same(method, prototype.GetMember("method"));
        Assert.Same(method, child.FindMethod("method"));
        Assert.Same(method, parent.Prototype.GetMember("method"));
    }

    [Fact]
    public void StringSymbolOverlay_PreservesDescriptorsDeletionAndAccessorIdentity()
    {
        using var realm = new Interpreter(TextWriter.Null, TextWriter.Null);
        var prototype = realm.GetStringPrototype();
        var key = SharpTSSymbol.Iterator;
        var original = prototype.GetOwnPropertyDescriptor(key)!;
        Assert.True(original.Writable);
        Assert.False(original.Enumerable);
        Assert.True(original.Configurable);
        Assert.True(prototype.DeleteBySymbolStrict(key, false));
        Assert.DoesNotContain(key, prototype.GetSymbolPropertyNames());
        var accessor = SharpTSFunctionProtoToString.Instance;
        Assert.True(prototype.DefineProperty(key, new SharpTSPropertyDescriptor
        {
            Get = accessor, HasGet = true, Set = accessor, HasSet = true,
            Configurable = false, HasConfigurable = true,
        }));
        var bag = (ISharpTSSymbolPropertyBag)prototype;
        Assert.True(bag.TryGetSymbolAccessor(key, out var getter, out var setter));
        Assert.Same(accessor, getter);
        Assert.Same(accessor, setter);
        Assert.False(prototype.DeleteBySymbolStrict(key, false));
        Assert.ThrowsAny<Exception>(() => prototype.DeleteBySymbolStrict(key, true));
        Assert.False(prototype.DefineProperty(key, original));
        Assert.Contains(key, prototype.GetSymbolPropertyNames());
        Assert.Empty(prototype.OwnEnumerableKeys());
    }
}
