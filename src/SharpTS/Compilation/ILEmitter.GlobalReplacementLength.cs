using System.Reflection.Emit;
using System.Text.RegularExpressions;
using SharpTS.Compilation.Emitters;
using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    private Dictionary<Expr.Get, LocalBuilder>? _replacementLengths;

    // Compute at the declaration, even if other statements separate it from
    // the length read. Neither the string nor its identity may escape.
    private bool TryEmitGlobalReplacementLength(IReadOnlyList<Stmt> statements, int index, out int consumed)
    {
        consumed = 0;
        if (index + 1 >= statements.Count ||
            statements[index] is not Stmt.Const
            {
                Initializer: Expr.Call
                {
                    Optional: false,
                    Callee: Expr.Get { Optional: false, Object: Expr.Variable receiver, Name.Lexeme: "replace" },
                    Arguments: [Expr.RegexLiteral literal, Expr.Literal { Value: string replacement }]
                }
            } declaration ||
            replacement.Length > 1 || replacement == "$" ||
            // Leave different-width plain-text patterns on ordinal String.Replace.
            (literal.Pattern.Length != replacement.Length && StringEmitter.IsOrdinalRegExpPattern(literal.Pattern)) ||
            statements[^1] is not Stmt.Return { Value: { } result } ||
            _ctx.TypeMap is not { } types || _ctx.ClosureAnalyzer is not { } closures ||
            !TryGetStableGlobalRegExpInput(receiver, literal, out int slot) ||
            types.GetValueBinding(declaration.Name) is not { } binding ||
            FindLength(result) is not { Object: Expr.Variable value } read ||
            types.Get(value) is not (TypeInfo.String or TypeInfo.StringLiteral) ||
            !closures.IsUncapturedFunctionBinding(value, binding, types) ||
            !HasOnlyRegExpResultUses(types, binding, declaration.Name, value.Name))
            return false;

        var input = IL.DeclareLocal(_ctx.Types.String);
        var length = IL.DeclareLocal(_ctx.Types.Int32);
        var fast = IL.DefineLabel();
        var done = IL.DefineLabel();
        IL.Emit(OpCodes.Ldarg, slot);
        IL.Emit(OpCodes.Isinst, _ctx.Types.String);
        IL.Emit(OpCodes.Stloc, input);
        IL.Emit(OpCodes.Ldloc, input);
        IL.Emit(OpCodes.Brtrue, fast);
        // Preserve the original call and defer the ordinary property lookup
        // until its source location if a string annotation hid a guest value.
        EmitStatement(declaration);
        IL.Emit(OpCodes.Ldc_I4_M1);
        IL.Emit(OpCodes.Stloc, length);
        IL.Emit(OpCodes.Br, done);

        IL.MarkLabel(fast);
        EmitReplacementLength(input, literal, replacement.Length, length);
        IL.MarkLabel(done);
        (_replacementLengths ??= new(ReferenceEqualityComparer.Instance))[read] = length;
        SetStackUnknown();
        consumed = 1;
        return true;

        Expr.Get? FindLength(Expr expression) => expression switch
        {
            Expr.Get { Optional: false, Defaulted: false, Name.Lexeme: "length", Object: Expr.Variable target } get
                when types.GetValueBinding(target.Name) == binding => get,
            Expr.Binary binary => FindLength(binary.Left) ?? FindLength(binary.Right),
            _ => null
        };
    }

    private bool TryEmitGlobalReplacementLengthRead(Expr.Get get)
    {
        if (_replacementLengths == null || !_replacementLengths.TryGetValue(get, out var length))
            return false;

        var ordinary = IL.DefineLabel();
        var done = IL.DefineLabel();
        IL.Emit(OpCodes.Ldloc, length);
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Blt, ordinary);
        IL.Emit(OpCodes.Ldloc, length);
        IL.Emit(OpCodes.Conv_R8);
        IL.Emit(OpCodes.Br, done);
        IL.MarkLabel(ordinary);
        StringEmitter.TryEmitPrimitiveStringLengthGet(this, get);
        IL.MarkLabel(done);
        SetStackType(StackType.Double);
        return true;
    }

    private void EmitReplacementLength(LocalBuilder input, Expr.RegexLiteral literal,
        int replacementLength, LocalBuilder length)
    {
        IL.Emit(OpCodes.Ldloc, input);
        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetProperty(_ctx.Types.String, "Length").GetMethod!);
        IL.Emit(OpCodes.Stloc, length);
        // The mandatory first atom is a single ASCII letter or digit here.
        // Replacing it with one code unit preserves length on every input.
        if (literal.Pattern.Length == 1 && replacementLength == 1) return;
        if (literal.Pattern is @"\d+" or @"\D+" or @"\w+" or @"\W+")
        {
            EmitRunReplacementLength(input, literal.Pattern[1], replacementLength, length);
            return;
        }

        var implementation = _ctx.Runtime!.RegExps.RequireImplementation();
        var enumerate = typeof(Regex).GetMethod("EnumerateMatches", [typeof(ReadOnlySpan<char>)])!;
        var matches = IL.DeclareLocal(enumerate.ReturnType);
        var current = _ctx.Types.GetProperty(matches.LocalType, "Current").GetMethod!;
        var match = IL.DeclareLocal(current.ReturnType);
        EmitRegexLiteral(literal);
        IL.Emit(OpCodes.Castclass, implementation.Type);
        IL.Emit(OpCodes.Ldfld, implementation.RegexField);
        IL.Emit(OpCodes.Ldloc, input);
        IL.Emit(OpCodes.Call, typeof(MemoryExtensions).GetMethod("AsSpan", [_ctx.Types.String])!);
        IL.Emit(OpCodes.Callvirt, enumerate);
        IL.Emit(OpCodes.Stloc, matches);

        // Every match consumes at least one UTF-16 code unit and each literal
        // replacement contributes at most one. The length stays in [0, input.Length].
        var next = IL.DefineLabel();
        var done = IL.DefineLabel();
        IL.MarkLabel(next);
        IL.Emit(OpCodes.Ldloca, matches);
        IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(matches.LocalType, "MoveNext"));
        IL.Emit(OpCodes.Brfalse, done);
        IL.Emit(OpCodes.Ldloca, matches);
        IL.Emit(OpCodes.Call, current);
        IL.Emit(OpCodes.Stloc, match);
        IL.Emit(OpCodes.Ldloc, length);
        IL.Emit(OpCodes.Ldloca, match);
        IL.Emit(OpCodes.Call, _ctx.Types.GetProperty(match.LocalType, "Length").GetMethod!);
        IL.Emit(OpCodes.Sub);
        if (replacementLength == 1)
        {
            IL.Emit(OpCodes.Ldc_I4_1);
            IL.Emit(OpCodes.Add);
        }
        IL.Emit(OpCodes.Stloc, length);
        IL.Emit(OpCodes.Br, next);
        IL.MarkLabel(done);
    }

    // For a greedy run, an empty replacement removes every matching code
    // unit. A one-unit replacement removes only matches adjacent to a prior
    // match. With just the g flag the JS digit and word sets are ASCII.
    private void EmitRunReplacementLength(LocalBuilder input, char shorthand,
        int replacementLength, LocalBuilder length)
    {
        var index = IL.DeclareLocal(_ctx.Types.Int32);
        var matches = IL.DeclareLocal(_ctx.Types.Boolean);
        var previous = replacementLength == 1 ? IL.DeclareLocal(_ctx.Types.Boolean) : null;
        var check = IL.DefineLabel();
        var body = IL.DefineLabel();
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stloc, index);
        if (previous != null)
        {
            IL.Emit(OpCodes.Ldc_I4_0);
            IL.Emit(OpCodes.Stloc, previous);
        }
        IL.Emit(OpCodes.Br, check);
        IL.MarkLabel(body);
        IL.Emit(OpCodes.Ldloc, input);
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(_ctx.Types.String, "get_Chars", _ctx.Types.Int32));
        if (shorthand is 'w' or 'W')
        {
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Ldc_I4, (int)'_');
            IL.Emit(OpCodes.Ceq);
            IL.Emit(OpCodes.Stloc, matches);
            IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(_ctx.Types.Char, nameof(char.IsAsciiLetterOrDigit), _ctx.Types.Char));
            IL.Emit(OpCodes.Ldloc, matches);
            IL.Emit(OpCodes.Or);
        }
        else
            IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(_ctx.Types.Char, nameof(char.IsAsciiDigit), _ctx.Types.Char));
        if (shorthand is 'D' or 'W')
        {
            IL.Emit(OpCodes.Ldc_I4_1);
            IL.Emit(OpCodes.Xor);
        }
        IL.Emit(OpCodes.Stloc, matches);
        IL.Emit(OpCodes.Ldloc, length);
        IL.Emit(OpCodes.Ldloc, matches);
        if (previous != null)
        {
            IL.Emit(OpCodes.Ldloc, previous);
            IL.Emit(OpCodes.And);
            IL.Emit(OpCodes.Ldloc, matches);
            IL.Emit(OpCodes.Stloc, previous);
        }
        IL.Emit(OpCodes.Sub);
        IL.Emit(OpCodes.Stloc, length);
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, index);
        IL.MarkLabel(check);
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Ldloc, input);
        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetProperty(_ctx.Types.String, "Length").GetMethod!);
        IL.Emit(OpCodes.Blt, body);
    }
}
