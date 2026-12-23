using System.Reflection;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class RawTaskAwaitTests
{
    private const string Source = "async function consume(p: any) { return await p; }";
    private delegate Task<object> Prepare(object? value, out bool enqueue);

    private static MethodInfo PrepareMethod(Assembly assembly) =>
        assembly.GetType("$Runtime")!.GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Single(method => method.Name == "AwaitValueToTask" && method.GetParameters().Length == 2);

    [Fact]
    public void PossiblePrototypeMutation_RetainsGeneralConstructorLookup()
    {
        var prepare = PrepareMethod(Compile(Source + """
            Object.defineProperty(Promise.prototype, "constructor", {
                get() { throw "poison"; }
            });
            """));
        var calls = ReadInstructions(prepare).Select(i => i.Operand?.Name).ToArray();
        Assert.Contains("GetProperty", calls);
        Assert.DoesNotContain("HasPropertyDescriptors", calls);
        Assert.DoesNotContain("HasPrototypeEntry", calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RawTask_RechecksLiveStorageBeforeReusingTask(bool changePrototype)
    {
        var assembly = Compile(Source);
        var method = PrepareMethod(assembly);
        var calls = ReadInstructions(method).Select(i => i.Operand?.Name).ToArray();
        Assert.Contains("HasPropertyDescriptors", calls);
        Assert.Contains("HasPrototypeEntry", calls);
        var prepare = method.CreateDelegate<Prepare>();
        var ready = Task.FromResult<object>(7d);
        Assert.Same(ready, prepare(ready, out var enqueue));
        Assert.True(enqueue);

        // Mutate after compilation, so these cases exercise the runtime guards
        // even though there is no detectable mutation in the guest.
        var store = assembly.GetType("$PropertyDescriptorStore")!;
        if (changePrototype)
        {
            store.GetMethod("SetPrototype")!.Invoke(null, [ready, null]);
        }
        else
        {
            var descriptorType = assembly.GetType("$CompiledPropertyDescriptor")!;
            foreach (string key in new[] { "constructor", "then" })
            {
                var descriptor = Activator.CreateInstance(descriptorType)!;
                descriptorType.GetProperty("Value")!.SetValue(descriptor, 0d);
                Assert.True((bool)store.GetMethod("DefineProperty")!.Invoke(null, [ready, key, descriptor])!);
            }
        }

        // A non-intrinsic constructor and non-callable then cause PromiseResolve
        // to fulfill with the object itself, not the number inside that object.
        var next = prepare(ready, out enqueue);
        Assert.True(enqueue);
        Assert.True(next.IsCompletedSuccessfully);
        Assert.Same(ready, await next);
        Assert.Null(await prepare(null, out enqueue));
        Assert.True(enqueue);
    }

    [Fact]
    public void RawTask_RejectionResumesInFifoOrder()
    {
        const string source = """
            async function fail() { throw "stop"; }
            async function run() {
                try { await fail(); } catch (error) { console.log(error); }
            }
            queueMicrotask(() => console.log("before"));
            run();
            queueMicrotask(() => console.log("after"));
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("before\nstop\nafter\n", TestHarness.RunCompiledStandalone(source));
    }
}
