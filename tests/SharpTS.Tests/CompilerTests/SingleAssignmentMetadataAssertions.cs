using System.Reflection;
using System.Reflection.Emit;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

internal static class SingleAssignmentMetadataAssertions
{
    internal static void Verify(
        object owner, string feature, string missingName, Action completeEmission, Func<bool> isComplete)
    {
        var assembly = new PersistedAssemblyBuilder(new AssemblyName($"{feature}_contract_{Guid.NewGuid():N}"), typeof(object).Assembly);
        var module = assembly.DefineDynamicModule("main");
        var declarations = owner.GetType().GetProperties()
            .Where(property => property.Name != "IsComplete")
            .ToDictionary(property => property, property => DefineHandle(module, property));

        void DeclareOnce(PropertyInfo property)
        {
            var handle = declarations[property];
            property.SetValue(owner, handle);
            var duplicate = AccessThrows<InvalidOperationException>(() => property.SetValue(owner, handle));
            Assert.Contains($"{feature} metadata '{property.Name}'", duplicate.Message);
            Assert.Same(handle, property.GetValue(owner));
        }

        var missing = Assert.Single(declarations.Keys, property => property.Name == missingName);
        foreach (var property in declarations.Keys)
        {
            var undeclared = AccessThrows<InvalidOperationException>(() => property.GetValue(owner));
            Assert.Contains($"{feature} metadata '{property.Name}'", undeclared.Message);
            AccessThrows<ArgumentNullException>(() => property.SetValue(owner, null));
            if (property != missing)
                DeclareOnce(property);
        }

        var incomplete = Assert.Throws<InvalidOperationException>(completeEmission);
        Assert.Contains($"{feature} metadata '{missingName}'", incomplete.Message);
        Assert.False(isComplete());

        DeclareOnce(missing);
        completeEmission();
        Assert.True(isComplete());
        var repeated = Assert.Throws<InvalidOperationException>(completeEmission);
        Assert.Contains($"{feature} metadata emission is already complete", repeated.Message);
        Assert.True(isComplete());
        foreach (var (property, handle) in declarations)
        {
            var frozen = AccessThrows<InvalidOperationException>(() => property.SetValue(owner, handle));
            Assert.Equal(repeated.Message, frozen.Message);
            Assert.Same(handle, property.GetValue(owner));
        }
    }

    private static T AccessThrows<T>(Action access) where T : Exception =>
        Assert.IsType<T>(Assert.Throws<TargetInvocationException>(access).InnerException);

    private static MemberInfo DefineHandle(ModuleBuilder module, PropertyInfo property)
    {
        var type = module.DefineType(property.Name);
        if (property.PropertyType == typeof(Type) || property.PropertyType == typeof(TypeBuilder))
            return type;
        if (property.PropertyType == typeof(ConstructorBuilder))
            return type.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, Type.EmptyTypes);
        return type.DefineMethod(property.Name, MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
    }
}
