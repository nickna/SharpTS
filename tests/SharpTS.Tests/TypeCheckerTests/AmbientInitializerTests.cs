using SharpTS.Diagnostics;
using SharpTS.Parsing;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.TypeCheckerTests;

/// <summary>An ambient const may take its type from a literal or an enum member.</summary>
public class AmbientInitializerTests
{
    [Theory]
    [InlineData("declare const id = 1; const same: 1 = id;")]
    [InlineData("declare const id = -1; const same: -1 = id;")]
    [InlineData("declare const id = 'a'; const same: 'a' = id;")]
    [InlineData("declare const id = `a`; const same: 'a' = id;")]
    [InlineData("declare const id = 1n; const same: 1n = id;")]
    [InlineData("declare const id = -1n; const same: bigint = id;")]
    [InlineData("declare const id = true; const same: true = id;")]
    [InlineData("declare const first = 1, second = 2; const same: 2 = second;")]
    [InlineData("declare enum Kind { First = 1, Second = 2 } declare const id = Kind.Second; const same: Kind = id;")]
    [InlineData("declare enum Kind { First = 1, Second = 2 } declare const id = Kind['Second']; const same: Kind = id;")]
    [InlineData("declare namespace Ids { const id = 1; } const same: 1 = Ids.id;")]
    [InlineData("declare const id = Kind.First; declare enum Kind { First = 1 }")]
    [InlineData("declare module \"ids\" { const id = Kind.First; enum Kind { First = 1 } }")]
    [InlineData("declare module \"ids\" { export const id = Kind.First; export enum Kind { First = 1 } }")]
    [InlineData("declare namespace Ids { const id = Kind.First; enum Kind { First = 1 } }")]
    [InlineData("declare const id = 1; let copy = id; copy = 2;")]
    [InlineData("declare namespace Ids { enum Kind { First = 1 } } declare const id = Ids.Kind.First; const same: Ids.Kind = id;")]
    [InlineData("declare const box: { kind: Kind }; declare enum Kind { First = 1 } declare const id = box.kind;")]
    [InlineData("declare const id = 1; declare module \"ids\" { const id = 'a'; } let copy = id; copy = 2;")]
    [InlineData("export {}; declare global { const id = Kind.First; enum Kind { First = 1 } } const same: Kind = id;")]
    [InlineData("export {}; declare global { const id = Ids.Kind.First; namespace Ids { enum Kind { First = 1 } } }")]
    [InlineData("declare const id = Ids.Kind.First; declare namespace Ids { enum Kind { First = 1 } } const same: Ids.Kind = id;")]
    [InlineData("declare const id = Ids.Kind['First']; declare namespace Ids { enum Kind { First = 1 } } const same: Ids.Kind = id;")]
    [InlineData("declare const id = A.B.Kind.First; declare namespace A { namespace B { enum Kind { First = 1 } } } const same: A.B.Kind = id;")]
    [InlineData("declare const id = A.B.Kind.First; declare namespace A.B { export enum Kind { First = 1 } } const same: A.B.Kind = id;")]
    [InlineData("declare namespace Ids { enum Other { First = 1 } } declare const id = Ids.Kind.First; declare namespace Ids { enum Kind { First = 1 } } const same: Ids.Kind = id;")]
    [InlineData("declare namespace Uses { const id = Ids.Kind.First; } declare namespace Ids { enum Kind { First = 1 } } const same: Ids.Kind = Uses.id;")]
    [InlineData("declare const id = Ids.Kind.Second; declare namespace Ids { enum Kind { First = 1 } } declare namespace Ids { enum Kind { Second = 2 } } const same: Ids.Kind = id;")]
    [InlineData("export {}; declare global { const first = 1, second = 2; } const same: 2 = second;")]
    [InlineData("declare namespace Ids { const first = 1, second = 2; } const same: 2 = Ids.second;")]
    [InlineData("declare namespace Ids { export const first = 1, second = 2; export {}; } const same: 2 = Ids.second;")]
    public void GivesTheConstItsLiteralType(string source) => Assert.Empty(Check(source));

    [Theory]
    [InlineData("declare const id = -1; const wrong: 1 = id;", "TS2322")]
    [InlineData("declare const id = 'a'; const wrong: number = id;", "TS2322")]
    [InlineData("declare let id = 1;", "TS1039")]
    [InlineData("declare var id = 1;", "TS1039")]
    [InlineData("declare const id: number = 1;", "TS1039")]
    [InlineData("declare const id: unique symbol = Symbol();", "TS1039")]
    [InlineData("declare const id = 1 + 1;", "TS1254")]
    [InlineData("declare const id = (1);", "TS1254")]
    [InlineData("declare const id = null;", "TS1254")]
    [InlineData("declare const id = `a${1}`;", "TS1254")]
    [InlineData("declare const box: { value: number }; declare const id = box.value;", "TS1254")]
    [InlineData("declare const box: any; declare const id = box.value;", "TS1254")]
    [InlineData("declare const box: any; declare const id = box['value'];", "TS1254")]
    [InlineData("declare const id = Missing.value;", "TS2304")]
    [InlineData("declare namespace Ids { enum Kind { First = 1 } } declare const id = Ids.Kind;", "TS1254")]
    [InlineData("declare const id = 1; declare module \"ids\" { const id = 'a'; } let copy = id; copy = 'b';", "TS2322")]
    [InlineData("export {}; declare global { const id = Missing.value; }", "TS2304")]
    [InlineData("export {}; declare global { const id = Kind.First; enum Kind { First = 1 } } const wrong: string = id;", "TS2322")]
    [InlineData("declare const id = Ids.Kind.First; declare namespace Ids { enum Kind { First = 1 } } const wrong: string = id;", "TS2322")]
    [InlineData("declare const id = Ids.Kind.First; const wrong: string = id; declare namespace Ids { enum Kind { First = 1 } }", "TS2322")]
    [InlineData("declare namespace Uses { const id = Ids.Kind.First; } declare namespace Ids { enum Kind { First = 1 } } const wrong: string = Uses.id;", "TS2322")]
    [InlineData("export {}; declare global { const id = Ids.Kind.First; namespace Ids { enum Kind { First = 1 } } } const wrong: string = id;", "TS2322")]
    [InlineData("declare const id = Ids.Kind; declare namespace Ids { enum Kind { First = 1 } }", "TS1254")]
    [InlineData("declare const id = Ids.Kind.Missing; declare namespace Ids { enum Kind { First = 1 } }", "TS2339")]
    [InlineData("export {}; declare global { const first = 1, second = 1 + 1; }", "TS1254")]
    [InlineData("export {}; declare global { const first = 1, second = 2; } const wrong: string = second;", "TS2322")]
    [InlineData("declare namespace Ids { const first = 1, second = 2; } const wrong: string = Ids.second;", "TS2322")]
    [InlineData("declare namespace Ids { const id = 1 + 1; }", "TS1254")]
    [InlineData("declare module \"ids\" { const id = 1 + 1; }", "TS1254")]
    public void ReportsWhatTypeScriptDoesNotAllow(string source, string code) =>
        Assert.Equal(code, Assert.Single(Check(source)).TsCode);

    internal static List<Diagnostic> Check(string source)
    {
        var parsed = new Parser(new Lexer(source).ScanTokens()).Parse();
        Assert.True(parsed.IsSuccess, string.Join(Environment.NewLine, parsed.Diagnostics));
        return new TypeChecker(maxErrors: 50).CheckWithRecovery(parsed.Statements).Diagnostics
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToList();
    }
}
