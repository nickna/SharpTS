using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Parsing;
using SharpTS.Parsing.Visitors;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

internal sealed record PublishedPromiseArray(
    ConstructorBuilder Constructor, FieldBuilder Observed, MethodBuilder Read);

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

    // Each publication owns the original array. Convert in place on the first
    // observable read, once per publication, before returning any references.
    private PublishedPromiseArray DefinePublishedPromiseArray()
    {
        var list = _types.ListOfObject;
        var holder = EmitTypeDefinitions.DefineType(_moduleBuilder, "<>PublishedPromiseArray",
            TypeAttributes.NotPublic | TypeAttributes.Sealed, _types.Object);
        MarkCompilerGenerated(holder);
        var items = holder.DefineField("items", list, FieldAttributes.Private | FieldAttributes.InitOnly);
        var observed = holder.DefineField("observed", _types.Boolean, FieldAttributes.Assembly);
        var length = holder.DefineField("length", _types.Int32, FieldAttributes.Private | FieldAttributes.InitOnly);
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

        // Only the first read needs a lock. Readers of the initial [] or the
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

        il = materialize.GetILGenerator();
        var body = il.DefineLabel();
        var complete = il.DefineLabel();
        var done = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, observed);
        il.Emit(OpCodes.Brtrue, done);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, items);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, length);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(list, "EnsureCapacity", _types.Int32));
        il.Emit(OpCodes.Pop);
        il.MarkLabel(body);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, items);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(list, "Count").GetGetMethod()!);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, length);
        il.Emit(OpCodes.Bge, complete);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, items);
        EmitFreshNullTask(il);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(list, "Add", _types.Object));
        il.Emit(OpCodes.Br, body);
        il.MarkLabel(complete);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Volatile);
        il.Emit(OpCodes.Stfld, observed);
        il.MarkLabel(done);
        il.Emit(OpCodes.Ret);
        holder.CreateType();
        return new(ctor, observed, read);
    }
}
