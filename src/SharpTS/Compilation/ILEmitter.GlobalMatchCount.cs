using System.Reflection.Emit;
using SharpTS.Compilation.Emitters;
using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    // A fresh intrinsic global match yields either null or a non-empty array.
    // Its only observation here is therefore exactly Regex.Count, including zero.
    private bool TryEmitGlobalMatchCount(IReadOnlyList<Stmt> statements, int index, out int consumed)
    {
        consumed = 0;
        if (index + 1 >= statements.Count ||
            statements[index] is not Stmt.Const
            {
                Initializer: Expr.Call
                {
                    Optional: false,
                    Callee: Expr.Get { Optional: false, Object: Expr.Variable receiver, Name.Lexeme: "match" },
                    Arguments: [Expr.RegexLiteral { Flags: "g" } literal]
                }
            } matches ||
            statements[index + 1] is not Stmt.Const
            {
                TypeAnnotation: "number",
                Initializer: Expr.Ternary
                {
                    Condition: Expr.Binary { Operator.Type: TokenType.EQUAL_EQUAL_EQUAL,
                        Left: Expr.Variable test, Right: Expr.Literal { Value: null } },
                    ThenBranch: Expr.Literal { Value: 0d },
                    ElseBranch: Expr.Get { Optional: false, Object: Expr.Variable read, Name.Lexeme: "length" }
                }
            } count ||
            _ctx.TypeMap is not { } types || _ctx.ClosureAnalyzer is not { } closures ||
            !TryGetStableGlobalRegExpInput(receiver, literal, out int slot) ||
            types.GetValueBinding(matches.Name) is not { } binding ||
            types.GetValueBinding(test.Name) != binding || types.GetValueBinding(read.Name) != binding ||
            !closures.IsUncapturedFunctionBinding(test, binding, types) ||
            _ctx.CellBindingLocals.ContainsKey(count.Name.Lexeme) ||
            _ctx.LexicalCellStorageNames.ContainsKey(count.Name) ||
            _ctx.HasLoopBodyBindingAccess(count.Name.Lexeme) ||
            closures.IsVariableCaptured(count.Name.Lexeme) || _ctx.Locals.HasLocal(count.Name.Lexeme))
            return false;

        if (!HasOnlyRegExpResultUses(types, binding, matches.Name, test.Name, read.Name)) return false;

        // A string annotation can conceal null or a guest object. Only inspect
        // an ordinary argument slot, so a miss can evaluate the original code
        // without duplicating any getter, conversion or other guest effect.
        var ordinary = IL.DefineLabel();
        var fast = IL.DefineLabel();
        var done = IL.DefineLabel();
        IL.Emit(OpCodes.Br, fast);
        IL.MarkLabel(ordinary);
        EmitStatement(matches);
        EmitStatement(count);
        IL.Emit(OpCodes.Br, done);

        IL.MarkLabel(fast);
        // Keep the normal declaration emitter responsible for selecting storage.
        // Lexical cells and other special destinations must use that path too.
        if (_ctx.Locals.GetLocal(count.Name.Lexeme) is { } destination &&
            (destination.LocalType == _ctx.Types.Double || destination.LocalType == _ctx.Types.Object))
        {
            var input = IL.DeclareLocal(_ctx.Types.String);
            IL.Emit(OpCodes.Ldarg, slot);
            IL.Emit(OpCodes.Isinst, _ctx.Types.String);
            IL.Emit(OpCodes.Stloc, input);
            IL.Emit(OpCodes.Ldloc, input);
            IL.Emit(OpCodes.Brfalse, ordinary);
            var implementation = _ctx.Runtime!.RegExps.RequireImplementation();
            EmitRegexLiteral(literal);
            IL.Emit(OpCodes.Castclass, implementation.Type);
            IL.Emit(OpCodes.Ldfld, implementation.RegexField);
            IL.Emit(OpCodes.Ldloc, input);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(_ctx.Types.Regex, "Count", _ctx.Types.String));
            IL.Emit(OpCodes.Conv_R8);
            if (destination.LocalType == _ctx.Types.Object)
                IL.Emit(OpCodes.Box, _ctx.Types.Double);
            IL.Emit(OpCodes.Stloc, destination);
        }
        else
            IL.Emit(OpCodes.Br, ordinary);
        IL.MarkLabel(done);
        SetStackUnknown();
        consumed = 2;
        return true;
    }

    private bool TryGetStableGlobalRegExpInput(Expr.Variable receiver, Expr.RegexLiteral literal, out int slot)
    {
        slot = -1;
        return _ctx.RuntimeFeatures is { UsesRegExpPrototypeMutation: false, UsesStringPrototypeMutation: false,
                UsesDynamicPropertyDescriptors: false, UsesWithEnvironment: false } &&
            _ctx.Runtime?.RegexLiteralCache.Fields.ContainsKey(literal) == true &&
            literal.Flags == "g" && HasRequiredFirstCharacter(literal.Pattern) &&
            _ctx.Locals.SymbolSink == null && _staticEvalCompletionCapture == null &&
            !StringEmitter.RequiresRuntimeStringReceiver(_ctx.TypeMap, receiver) &&
            !_ctx.ParameterCaptureCells.ContainsKey(receiver.Name.Lexeme) &&
            (IsPlainParameter(receiver, _ctx.Types.String, out slot) ||
                IsPlainParameter(receiver, _ctx.Types.Object, out slot));
    }

    private static bool HasOnlyRegExpResultUses(TypeMap types, BindingSymbol binding, params Token[] tokens)
    {
        var uses = new Dictionary<BindingSymbol, HashSet<Token>>(ReferenceEqualityComparer.Instance)
        {
            [binding] = new(tokens, ReferenceEqualityComparer.Instance)
        };
        types.RemoveBindingsWithUntrackedUses(uses, tracked => tracked);
        return uses.Count != 0;
    }

    // A mandatory leading atom outside any group, with no alternate branch,
    // rules out zero-width matches. Leave unfamiliar escapes to the protocol.
    private static bool HasRequiredFirstCharacter(string pattern)
    {
        if (pattern.Length == 0 || pattern.Contains('|')) return false;
        int end = pattern[0] == '\\' ? 2 : 1;
        if (end == 2 ? pattern.Length < 2 || !"wWdDsS".Contains(pattern[1])
                     : !char.IsAsciiLetterOrDigit(pattern[0]))
            return false;
        return pattern.Length == end || pattern[end] is not ('?' or '*' or '{');
    }
}
