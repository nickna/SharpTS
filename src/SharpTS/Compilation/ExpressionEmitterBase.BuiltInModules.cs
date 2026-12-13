using System.Reflection.Emit;
using SharpTS.Compilation.Emitters.Modules;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public abstract partial class ExpressionEmitterBase
{
    /// <summary>
    /// Leaves the built-in namespace on the stack. Import statements store it in a local,
    /// while require() uses the object directly as its expression result.
    /// </summary>
    private protected void EmitBuiltInModuleObject(string moduleName, IBuiltInModuleEmitter? emitter)
    {
        if (emitter == null)
        {
            IL.Emit(OpCodes.Ldnull);
            return;
        }

        var dictType = Ctx.Types.DictionaryStringObject;
        var dictCtor = Ctx.Types.GetDefaultConstructor(dictType);
        var addMethod = Ctx.Types.GetMethod(dictType, "Add", Ctx.Types.String, Ctx.Types.Object);

        IL.Emit(OpCodes.Newobj, dictCtor);

        foreach (var memberName in emitter.GetExportedMembers())
        {
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Ldstr, memberName);
            EmitBuiltInModuleMember(moduleName, emitter, memberName);
            IL.Emit(OpCodes.Callvirt, addMethod);
        }

        IL.Emit(OpCodes.Call, Ctx.Runtime!.ObjectConstruction.Create);
    }

    /// <summary>Emits a boxed export value for a namespace entry or named import.</summary>
    private protected void EmitBuiltInModuleMember(string moduleName, IBuiltInModuleEmitter emitter, string memberName)
    {
        if (!emitter.TryEmitPropertyGet(this, memberName))
        {
            // Use the registered specifier, since an alias can differ from emitter.ModuleName.
            var helperMethod = Ctx.Runtime?.BuiltInModules.GetOptional(moduleName, memberName);
            if (helperMethod != null)
            {
                IL.Emit(OpCodes.Ldnull); // Static method target
                Ctx.Types.EmitLoadMethodInfoViaHandle(IL, helperMethod);
                IL.Emit(OpCodes.Newobj, Ctx.Runtime!.FunctionConstruction.Constructor);
            }
            else
            {
                IL.Emit(OpCodes.Ldnull);
            }
        }
        EnsureBoxed();
    }

    private protected IBuiltInModuleEmitter? ResolveBuiltInModuleEmitter(Expr receiver) =>
        receiver is Expr.Variable variable &&
        Ctx.BuiltInModuleNamespaces?.TryGetValue(variable.Name.Lexeme, out var moduleName) == true
            ? Ctx.BuiltInModuleEmitterRegistry?.GetEmitter(moduleName)
            : null;

    /// <summary>Read live exports from the runtime even in async and generator bodies.</summary>
    protected bool TryEmitBuiltInModuleLivePropertyGet(Expr.Get g)
    {
        var emitter = ResolveBuiltInModuleEmitter(g.Object);
        if (emitter == null || !emitter.HasLivePropertyGet(g.Name.Lexeme) ||
            !emitter.TryEmitPropertyGet(this, g.Name.Lexeme))
            return false;

        SetStackUnknown();
        return true;
    }

    /// <summary>Write through to the runtime and leave the assigned value on the stack.</summary>
    protected bool TryEmitBuiltInModulePropertySet(Expr.Set s)
    {
        var emitter = ResolveBuiltInModuleEmitter(s.Object);
        if (emitter == null || !emitter.TryEmitPropertySet(this, s.Name.Lexeme, s.Value))
            return false;

        SetStackUnknown();
        return true;
    }
}
