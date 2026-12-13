using System.Collections;
using System.Reflection.Emit;
using SharpTS.Compilation;
using SharpTS.Compilation.Emitters.Modules;
using SharpTS.Runtime.BuiltIns.Modules;
using SharpTS.Runtime.BuiltIns.Modules.Interpreter;
using SharpTS.Runtime.Types;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public class ModuleExportCatalogTests
{
    [Fact]
    public void CryptoExportsMatchInterpreterValuesAndTypeChecker()
    {
        var emitter = BuiltInModuleEmitterRegistry.CreateDefault().GetEmitter("crypto")!;
        var values = BuiltInModuleValues.GetModuleExports("crypto");
        var types = BuiltInModuleTypes.GetModuleTypes("crypto")!;
        var names = emitter.GetExportedMembers().Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(values.Keys.Order(StringComparer.Ordinal), names);
        Assert.Equal(types.Keys.Order(StringComparer.Ordinal), names);
        foreach (var name in names)
        {
            Assert.Equal(values[name] is not ISharpTSCallable, emitter.IsExportedProperty(name));
            Assert.Equal(name is "webcrypto" or "subtle", emitter.HasLivePropertyGet(name));
        }
    }

    [Fact]
    public void DnsConstantsKeepTheirOrderValuesAndTypes()
    {
        var emitter = BuiltInModuleEmitterRegistry.CreateDefault().GetEmitter("primitive:dns")!;
        var values = DnsModuleInterpreter.GetPrimitiveExports();
        var types = BuiltInModuleTypes.GetPrimitiveTypes("dns")!;
        var module = AssemblyBuilder.DefineDynamicAssembly(new("DnsConstantsTest"), AssemblyBuilderAccess.RunAndCollect)
            .DefineDynamicModule("main");
        var mapper = new TypeMapper(module);

        Assert.Equal(DnsConstants.Values.Keys, emitter.GetExportedMembers().Where(DnsConstants.Values.ContainsKey));
        foreach (var (name, value) in DnsConstants.Values)
        {
            Assert.True(emitter.IsExportedProperty(name));
            Assert.Equal(value, values[name]);
            TypeInfo expected = value is double ? TypeInfo.Primitive.Number : TypeInfo.String.Shared;
            Assert.Equal(expected, types[name]);

            // The public TypeScript facade defines literals, so exercise the primitive IL directly.
            var read = new DynamicMethod(name, typeof(object), Type.EmptyTypes, module);
            var il = read.GetILGenerator();
            var context = new CompilationContext(il, mapper, [], [], null, null);
            Assert.True(emitter.TryEmitPropertyGet(new ILEmitter(context), name));
            il.Emit(OpCodes.Ret);
            Assert.Equal(value, read.CreateDelegate<Func<object>>()());
        }
    }

    [Theory]
    [InlineData("primitive:dns", "promises", "Resolver")]
    [InlineData("primitive:dns", "ADDRCONFIG", "lookup")]
    [InlineData("primitive:dns", "NOTFOUND", "resolve")]
    [InlineData("primitive:os", "EOL", "platform")]
    [InlineData("primitive:fs", "constants", "readFileSync")]
    [InlineData("primitive:fs", "promises", "writeFileSync")]
    [InlineData("primitive:fs/promises", "constants", "readFile")]
    public void PrimitiveExportsDistinguishPropertiesFromFunctions(string key, string property, string function)
    {
        var emitter = BuiltInModuleEmitterRegistry.CreateDefault().GetEmitter(key)!;
        Assert.Contains(property, emitter.GetExportedMembers());
        Assert.Contains(function, emitter.GetExportedMembers());
        Assert.True(emitter.IsExportedProperty(property));
        Assert.False(emitter.HasLivePropertyGet(property));
        Assert.False(emitter.IsExportedProperty(function));
    }

    [Fact]
    public void CatalogRejectsDuplicateNamesEvenAcrossKinds()
    {
        Assert.Throws<ArgumentException>(() => new ModuleExportCatalog("name", ModuleExport.Property("name")));
    }

    [Fact]
    public void OnlyDeclaredFunctionsMatchFunctionDispatch()
    {
        var catalog = new ModuleExportCatalog("call", ModuleExport.Property("value"), ModuleExport.LiveProperty("live"));
        Assert.True(catalog.IsFunction("call"));
        Assert.False(catalog.IsFunction("Call"));
        Assert.False(catalog.IsFunction("value"));
        Assert.False(catalog.IsFunction("live"));
    }

    [Theory]
    [MemberData(nameof(BuiltInModuleEmitterRegistryTests.DefaultModules), MemberType = typeof(BuiltInModuleEmitterRegistryTests))]
    public void ExportListsCannotChangeAnotherCompilerStrategy(string key, Type expectedType)
    {
        var first = BuiltInModuleEmitterRegistry.CreateDefault();
        var second = BuiltInModuleEmitterRegistry.CreateDefault();
        var emitter = first.GetEmitter(key)!;
        Assert.IsType(expectedType, emitter);
        var exports = emitter.GetExportedMembers();
        var expected = exports.ToArray();
        Assert.NotEmpty(expected);
        var list = Assert.IsAssignableFrom<IList<string>>(exports);
        Assert.True(list.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => list[0] = "__corrupted_export__");
        Assert.Throws<NotSupportedException>(() => list.Add("__injected_export__"));
        Assert.Throws<NotSupportedException>(() => list.RemoveAt(0));
        Assert.Throws<NotSupportedException>(list.Clear);
        var untyped = Assert.IsAssignableFrom<IList>(exports);
        Assert.Throws<NotSupportedException>(() => untyped[0] = "__corrupted_export__");
        Assert.Equal(expected, emitter.GetExportedMembers());
        Assert.Equal(expected, second.GetEmitter(key)!.GetExportedMembers());
        Assert.Same(exports, emitter.GetExportedMembers());
        Assert.Same(exports, second.GetEmitter(key)!.GetExportedMembers());
    }

    [Fact]
    public void HttpsKeepsHttpExportOrderAndPropertyClassification()
    {
        var http = new HttpModuleEmitter();
        var https = new HttpsModuleEmitterProxy();
        Assert.Same(http.GetExportedMembers(), https.GetExportedMembers());
        foreach (var name in http.GetExportedMembers())
            Assert.Equal(http.IsExportedProperty(name), https.IsExportedProperty(name));
    }

    [Theory]
    [InlineData("isPrimary")]
    [InlineData("isWorker")]
    [InlineData("isMaster")]
    [InlineData("workers")]
    [InlineData("worker")]
    [InlineData("settings")]
    [InlineData("schedulingPolicy")]
    [InlineData("SCHED_NONE")]
    [InlineData("SCHED_RR")]
    public void ClusterPropertiesRemainOrdinalAndOnlySchedulingPolicyIsLive(string name)
    {
        var emitter = new ClusterModuleEmitter();
        Assert.True(emitter.IsExportedProperty(name));
        Assert.False(emitter.IsExportedProperty(name + "!"));
        Assert.False(emitter.IsExportedProperty("fork"));
        Assert.Equal(name == "schedulingPolicy", emitter.HasLivePropertyGet(name));
    }
}
