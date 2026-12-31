using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using SharpTS.Compilation;
using SharpTS.Parsing;
using SharpTS.Tests.Infrastructure;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

[Collection(GarbageCollectionTestsCollection.Name)]
public sealed class CompiledSymbolStorageInteropTests
{
    private const string ProbeSource = """
        function probe(ctor: any): boolean {
            const promise: any = Promise;
            return promise !== undefined && Object.getOwnPropertyDescriptor(ctor, Symbol.iterator) !== undefined;
        }
        function defineIterator(ctor: any): void {
            Object.defineProperty(ctor, Symbol.iterator, { value: 1, configurable: true });
        }
        """;

    [Fact]
    public void ParallelSymbolDescriptorReadsAcrossTypesDoNotCorruptStorage()
    {
        Assembly assembly = Compile(ProbeSource);
        MethodInfo probe = FindFunction(assembly, "probe");
        Type[] types = typeof(object).Assembly.GetTypes();
        for (int pass = 0; pass < 3; pass++)
        {
            Parallel.ForEach(
                types,
                new ParallelOptions { MaxDegreeOfParallelism = 12 },
                type => Assert.False(InvokeProbe(probe, type)));
        }
    }

    [Fact]
    public void TypeSymbolLookupDoesNotRootAnotherCollectibleLoadContext()
    {
        Assembly assembly = Compile(ProbeSource);
        MethodInfo probe = FindFunction(assembly, "probe");
        WeakReference context = LookupTypeInCollectibleContextAndUnload(probe);
        for (int i = 0; i < 15 && context.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Thread.Sleep(20);
        }

        GC.KeepAlive(probe);
        Assert.False(context.IsAlive, "A symbol lookup rooted another collectible load context.");
    }

    [Fact]
    public void DistinctTypeDelegatorInstancesHaveIndependentSymbolStorage()
    {
        Assembly assembly = Compile(ProbeSource);
        MethodInfo probe = FindFunction(assembly, "probe");
        MethodInfo defineIterator = FindFunction(assembly, "defineIterator");
        var first = new TypeDelegator(typeof(string));
        var second = new TypeDelegator(typeof(string));

        Assert.False(InvokeProbe(probe, first));
        Assert.False(InvokeProbe(probe, second));
        defineIterator.Invoke(null, [first]);
        Assert.True(InvokeProbe(probe, first));
        Assert.False(InvokeProbe(probe, second));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference LookupTypeInCollectibleContextAndUnload(MethodInfo probe)
    {
        var context = new AssemblyLoadContext($"symbol_lookup_{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            Assembly assembly = context.LoadFromAssemblyPath(typeof(Enumerable).Assembly.Location);
            Type type = assembly.GetType("System.Linq.Enumerable", throwOnError: true)!;
            Assert.False(InvokeProbe(probe, type));
            context.Unload();
        }
        catch
        {
            context.Unload();
            throw;
        }

        return new WeakReference(context);
    }

    private static bool InvokeProbe(MethodInfo probe, object value) =>
        Assert.IsType<bool>(probe.Invoke(null, [value]));

    private static Assembly Compile(string source)
    {
        var statements = new Parser(new Lexer(source).ScanTokens()).ParseOrThrow();
        var typeMap = new TypeChecker().Check(statements);
        var compiler = new ILCompiler($"symbol_storage_{Guid.NewGuid():N}");
        compiler.Compile(statements, typeMap, new DeadCodeAnalyzer(typeMap).Analyze(statements));
        return Assembly.Load(compiler.SaveToBytes());
    }

    private static MethodInfo FindFunction(Assembly assembly, string name) => assembly.GetType("$Program")!
        .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
        .Single(method => method.Name.EndsWith(name, StringComparison.Ordinal));
}
