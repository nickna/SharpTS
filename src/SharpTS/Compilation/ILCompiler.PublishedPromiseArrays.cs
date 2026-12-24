using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Parsing;
using SharpTS.Parsing.Visitors;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

internal sealed record PublishedPromiseArray(
    ConstructorBuilder Constructor, FieldBuilder Observed, FieldBuilder Length, MethodBuilder Read,
    MethodBuilder TryReadSlot);

public partial class ILCompiler
{
    private readonly Dictionary<FieldBuilder, BindingSymbol> _promiseArrayBindings = [];
    private PublishedPromiseArray? _publishedPromiseArray;

    // Identify the exact captured fields before emitting any readers, including
    // readers defined before the producer. Never change an export's storage.
    private void RegisterPromiseArrayBindings(List<Stmt> statements, Dictionary<string, FieldBuilder>? fields)
    {
        if (fields == null || _hosted || _nativeAotProjectOutput || EmitDebugSymbols ||
            _runtime is not { Promise: not null, Vm: null } ||
            _features is not { UsesWithEnvironment: false, UsesAliasedGlobalEvaluator: false,
                UsesArrayPrototypeMutation: false, UsesDynamicPropertyDescriptors: false, UsesObjectIntegrityMutation: false })
            return;

        var candidates = new Dictionary<BindingSymbol, HashSet<Token>>(ReferenceEqualityComparer.Instance);
        foreach (var statement in statements)
        {
            if (statement is Stmt.Var { IsVar: false, IsSourceConst: false, IsDeclare: false,
                    Initializer: Expr.ArrayLiteral { Elements.Count: 0 } } declaration &&
                fields.ContainsKey(declaration.Name.Lexeme) && !_liveModuleDeclarations.Contains(declaration) &&
                _typeMap.GetValueBinding(declaration.Name) is { } binding)
                candidates[binding] = new(ReferenceEqualityComparer.Instance) { declaration.Name };
        }
        if (candidates.Count == 0) return;

        var uses = new PublicationUses(_typeMap, candidates);
        foreach (var statement in statements) uses.Visit(statement);
        if (uses.Targets.Count == 0) return;
        _typeMap.RemoveBindingsWithUntrackedUses(candidates, tokens => tokens);
        foreach (var (binding, name) in uses.Targets)
        {
            if (!candidates.ContainsKey(binding)) continue;
            _promiseArrayBindings[fields[name]] = binding;
            _publishedPromiseArray ??= DefinePublishedPromiseArray();
        }
    }

    private sealed class PublicationUses(TypeMap types, Dictionary<BindingSymbol, HashSet<Token>> candidates)
        : AstVisitorBase
    {
        public Dictionary<BindingSymbol, string> Targets { get; } = new(ReferenceEqualityComparer.Instance);

        protected override void VisitVariable(Expr.Variable expr)
        {
            if (types.GetValueBinding(expr.Name) is { } binding && candidates.TryGetValue(binding, out var tokens))
                tokens.Add(expr.Name);
        }

        protected override void VisitFunction(Stmt.Function stmt)
        {
            // Match only discarded stores immediately following a sequential fill.
            if (stmt.Body is { } body)
            {
                for (int i = 1; i < body.Count; i++)
                {
                    if (body[i] is Stmt.Expression { Expr: Expr.Assign { Value: Expr.Variable source } store } &&
                        types.GetValueBinding(store.Name) is { } binding && candidates.TryGetValue(binding, out var tokens) &&
                        body[i - 1] is Stmt.For loop && CountedIndexWriteLoopAnalyzer.TryMatch(loop, out var fill) &&
                        fill.Value is Expr.Call { Arguments.Count: 0 } && types.Get(fill.Array) is TypeSystem.TypeInfo.Array
                            { ElementType: TypeSystem.TypeInfo.Promise } &&
                        types.GetValueBinding(source.Name) == types.GetValueBinding(fill.Array.Name))
                    {
                        tokens.Add(store.Name);
                        Targets[binding] = store.Name.Lexeme;
                    }
                }
            }
            base.VisitFunction(stmt);
        }

        protected override void VisitCall(Expr.Call expr)
        {
            if (expr.Callee is Expr.Variable { Name.Lexeme: "eval" }) candidates.Clear();
            base.VisitCall(expr);
        }

        // Class captures can read a field through reflection. Leave those
        // references untracked so they disqualify the binding.
        protected override void VisitClass(Stmt.Class stmt) { }
        protected override void VisitClassExpr(Expr.ClassExpr expr) { }
    }

    // Each publication owns the original array. Individual reads can populate
    // slots while it is private. Fill the rest before exposing the array itself.
    private PublishedPromiseArray DefinePublishedPromiseArray()
    {
        var list = _types.ListOfObject;
        var holder = EmitTypeDefinitions.DefineType(_moduleBuilder, "<>PublishedPromiseArray",
            TypeAttributes.NotPublic | TypeAttributes.Sealed, _types.Object);
        MarkCompilerGenerated(holder);
        var items = holder.DefineField("items", list, FieldAttributes.Private | FieldAttributes.InitOnly);
        var observed = holder.DefineField("observed", _types.Boolean, FieldAttributes.Assembly);
        var length = holder.DefineField("length", _types.Int32, FieldAttributes.Assembly | FieldAttributes.InitOnly);
        var ctor = holder.DefineConstructor(MethodAttributes.Assembly, CallingConventions.Standard, [list, _types.Int32]);
        var il = ctor.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, _types.GetDefaultConstructor(_types.Object));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, items);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Stfld, length);
        il.Emit(OpCodes.Ret);

        // Only the first whole-array read needs a lock. Readers of the initial [] or the
        // ordinary loop fallback already have an actual array.
        var read = holder.DefineMethod("Read", MethodAttributes.Assembly | MethodAttributes.Static,
            _types.Object, [_types.Object]);
        var materialize = holder.DefineMethod("Materialize", MethodAttributes.Private, _types.Void, Type.EmptyTypes);
        materialize.SetImplementationFlags(MethodImplAttributes.Synchronized);
        il = read.GetILGenerator();
        var pending = il.DeclareLocal(holder);
        var check = il.DefineLabel();
        var ready = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, holder);
        il.Emit(OpCodes.Stloc, pending);
        il.Emit(OpCodes.Ldloc, pending);
        il.Emit(OpCodes.Brtrue, check);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(check);
        il.Emit(OpCodes.Ldloc, pending);
        il.Emit(OpCodes.Volatile);
        il.Emit(OpCodes.Ldfld, observed);
        il.Emit(OpCodes.Brtrue, ready);
        il.Emit(OpCodes.Ldloc, pending);
        il.Emit(OpCodes.Call, materialize);
        il.MarkLabel(ready);
        il.Emit(OpCodes.Ldloc, pending);
        il.Emit(OpCodes.Ldfld, items);
        il.Emit(OpCodes.Ret);

        // Before exposure the original list is private. Unfilled slots in
        // its fresh backing array contain null. A Task fulfilled with null is
        // itself non-null. Both callers hold the same per-publication lock.
        void EnsureSlots(ILGenerator body)
        {
            var allocated = body.DefineLabel();
            body.Emit(OpCodes.Ldarg_0);
            body.Emit(OpCodes.Ldfld, items);
            body.Emit(OpCodes.Callvirt, _types.GetProperty(list, "Count").GetGetMethod()!);
            body.Emit(OpCodes.Brtrue, allocated);
            body.Emit(OpCodes.Ldarg_0);
            body.Emit(OpCodes.Ldfld, items);
            body.Emit(OpCodes.Ldarg_0);
            body.Emit(OpCodes.Ldfld, length);
            body.Emit(OpCodes.Call, EmitGenerics.MakeGenericMethod(
                typeof(System.Runtime.InteropServices.CollectionsMarshal)
                    .GetMethod(nameof(System.Runtime.InteropServices.CollectionsMarshal.SetCount))!, _types.Object));
            body.MarkLabel(allocated);
        }

        void EmitReadSlot(ILGenerator body, LocalBuilder index)
        {
            var found = body.DefineLabel();
            var task = body.DeclareLocal(_types.Object);
            body.Emit(OpCodes.Ldarg_0);
            body.Emit(OpCodes.Ldfld, items);
            body.Emit(OpCodes.Ldloc, index);
            body.Emit(OpCodes.Callvirt, _types.GetMethod(list, "get_Item", _types.Int32));
            body.Emit(OpCodes.Stloc, task);
            body.Emit(OpCodes.Ldloc, task);
            body.Emit(OpCodes.Brtrue, found);
            EmitFreshNullTask(body);
            body.Emit(OpCodes.Stloc, task);
            body.Emit(OpCodes.Ldarg_0);
            body.Emit(OpCodes.Ldfld, items);
            body.Emit(OpCodes.Ldloc, index);
            body.Emit(OpCodes.Ldloc, task);
            body.Emit(OpCodes.Callvirt, _types.GetMethod(list, "set_Item", _types.Int32, _types.Object));
            body.MarkLabel(found);
            body.Emit(OpCodes.Ldloc, task);
        }

        // A miss requires ordinary property lookup outside the lock. Recheck
        // exposure here in case another reader already obtained the full array.
        var slot = holder.DefineMethod("TryReadSlot", MethodAttributes.Assembly,
            _types.Object, [_types.Double]);
        slot.SetImplementationFlags(MethodImplAttributes.Synchronized);
        il = slot.GetILGenerator();
        var miss = il.DefineLabel();
        var index = il.DeclareLocal(_types.Int32);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, observed);
        il.Emit(OpCodes.Brtrue, miss);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Stloc, index);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Bne_Un, miss);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, length);
        il.Emit(OpCodes.Bge_Un, miss);
        EnsureSlots(il);
        EmitReadSlot(il, index);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(miss);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);

        il = materialize.GetILGenerator();
        var body = il.DefineLabel();
        var complete = il.DefineLabel();
        var done = il.DefineLabel();
        var position = il.DeclareLocal(_types.Int32);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, observed);
        il.Emit(OpCodes.Brtrue, done);
        EnsureSlots(il);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, position);
        il.MarkLabel(body);
        il.Emit(OpCodes.Ldloc, position);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, length);
        il.Emit(OpCodes.Bge, complete);
        EmitReadSlot(il, position);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldloc, position);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, position);
        il.Emit(OpCodes.Br, body);
        il.MarkLabel(complete);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Volatile);
        il.Emit(OpCodes.Stfld, observed);
        il.MarkLabel(done);
        il.Emit(OpCodes.Ret);
        holder.CreateType();
        return new(ctor, observed, length, read, slot);
    }
}
