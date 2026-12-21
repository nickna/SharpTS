using SharpTS.Diagnostics;
using SharpTS.Modules;
using SharpTS.Parsing;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.TypeCheckerTests;

public class DistributiveConstraintTests
{
    private const string Pair = "type Pair<T, U extends T> = [T, U];\n";

    private static IReadOnlyList<Diagnostic> Check(string source)
    {
        var document = new SourceDocument("constraints.ts", source);
        var statements = new Parser(new Lexer(source).ScanTokens()).WithSourceDocument(document).ParseOrThrow();
        return new TypeChecker(TypeCheckerOptions.Strict).CheckWithRecovery(statements, document).Diagnostics;
    }

    [Fact]
    public void VariableAnnotationsAndOpenArgumentsRespectDependentConstraints()
    {
        var diagnostics = Check(Pair + """
            let bad: Pair<1, 0>;
            const alsoBad: Pair<1, 0> = [1, 0];
            let good: Pair<1, 1>;
            type Unbounded<A> = Pair<string, A>;
            type Bounded<A extends string> = Pair<string, A>;
            type ArraySource<A, B extends A> = A extends unknown ? Pair<A, B[]> : never;
            """);
        Assert.Equal([2, 3, 5, 7], diagnostics.Select(d => d.Line));
        Assert.All(diagnostics, d => Assert.Equal("TS2344", d.TsCode));
        Assert.Equal(18, diagnostics[0].Column);
    }

    [Fact]
    public void EarlierArgumentsAreSubstitutedBeforeCheckingDependentConstraints()
    {
        var diagnostics = Check(Pair + """
            type DirectBad = Pair<1, 0>;
            type DirectGood = Pair<1, 1>;
            type Chain<T, U extends T, V extends U> = [T, U, V];
            type BadChain = Chain<number, 1, 2>;
            type GoodChain = Chain<number, 1, 1>;
            type ArrayPair<T, U extends T[]> = [T, U];
            type BadArray = ArrayPair<string, number[]>;
            type GoodArray = ArrayPair<string, string[]>;
            """);
        Assert.Equal([2, 5, 8], diagnostics.Select(d => d.Line));
        Assert.All(diagnostics, d => Assert.Equal("TS2344", d.TsCode));
        Assert.Equal(26, diagnostics[0].Column);
    }

    [Fact]
    public void DistributedParameterRejectsAnArgumentBoundToTheWholeUnion()
    {
        var error = Assert.Single(Check(Pair + """
            type Distributed<A, B extends A> =
                A extends unknown ? Pair<A, B> : never;
            type Result = Distributed<0 | 1, 0>;
            """));
        Assert.Equal(("TS2344", 3, 33), (error.TsCode, error.Line, error.Column));
        Assert.Contains("Type 'B' does not satisfy the constraint 'A'", error.Message);
        Assert.Contains("distributed", error.Message);
    }

    [Fact]
    public void FalseBranchUsesDistributedParameterEvenWithMatchingFormalNames()
    {
        var error = Assert.Single(Check("""
            type Show<A extends number, B extends A> = `${B} extends ${A}`;

            type Issue<A extends number, B extends A> =
                A extends B ?
                    never :
                    Show<A, B>;
            """));
        Assert.Equal(("TS2344", 6, 17), (error.TsCode, error.Line, error.Column));
    }

    [Theory]
    [InlineData("A extends Pair<A, B> ? true : false")]
    [InlineData("A extends [Pair<A, B>] ? true : false")]
    [InlineData("A extends B ? Pair<A, B> : never")]
    [InlineData("A extends A ? Pair<A, B> : never")]
    [InlineData("A extends unknown ? B extends unknown ? Pair<A, B> : never : never")]
    [InlineData("A extends unknown ? B extends any ? Pair<A, B> : never : never")]
    [InlineData("A extends unknown ? B extends infer X ? Pair<A, B> : never : never")]
    [InlineData("A extends unknown ? [B] extends [infer X] ? Pair<A, B> : never : never")]
    [InlineData("B extends unknown ? A extends unknown ? Pair<A, B> : never : never")]
    [InlineData("B extends A ? A extends B ? Pair<A, B> : never : never")]
    [InlineData("A extends unknown ? [A] extends [B] ? Pair<A, B> : never : never")]
    [InlineData("A extends unknown ? <X extends Pair<A, B>>() => X : never")]
    [InlineData("A extends unknown ? <X = Pair<A, B>>() => X : never")]
    [InlineData("A extends unknown ? new <X extends Pair<A, B>>() => X : never")]
    public void ExtendsOperandAndNestedBranchesPreserveDistribution(string body)
    {
        var line = $"type Test<A, B extends A> = {body};";
        var error = Assert.Single(Check(Pair + line));
        Assert.Equal(("TS2344", 2, line.IndexOf("B>", StringComparison.Ordinal) + 1),
            (error.TsCode, error.Line, error.Column));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EachDistributedConstraintViolationIsReportedOnItsOwnArgument(bool module)
    {
        const string source = Pair + """
            type Both<A, B extends A, C extends B> =
                A extends unknown ?
                    B extends unknown ?
                        Pair<A,
                            C> :
                        Pair<B, C> :
                    never;
            """;
        IReadOnlyList<Diagnostic> diagnostics;
        if (module)
        {
            string path = Path.GetFullPath("distributed.ts");
            var resolver = new ModuleResolver(path, new Dictionary<string, string> { [path] = source },
                new TypeScriptProgramOptions { NoLib = true });
            var checker = new TypeChecker(TypeCheckerOptions.Strict);
            checker.CheckModules(resolver.GetModulesInOrder(resolver.LoadModule(path)), resolver);
            diagnostics = checker.GetDiagnostics();
        }
        else
        {
            diagnostics = Check(source);
        }
        Assert.Equal([6, 7], diagnostics.Select(d => d.Line));
        Assert.All(diagnostics, d => Assert.Equal("TS2344", d.TsCode));
    }

    [Fact]
    public void NarrowingDistributionAndInferenceStayInScope()
    {
        Assert.Empty(Check(Pair + """
            type Wrapped<A, B extends A> = [A] extends [B] ? Pair<A, B> : Pair<A, B>;
            type Source<A, B extends A> = B extends unknown ? Pair<A, B> : never;
            type Same<A> = A extends unknown ? Pair<A, A> : never;
            type Narrow<A, B> = A extends B ? B extends A ? Pair<A, B> : never : never;
            type Guard<A, B extends A> = A extends unknown ? B extends A ? Pair<A, B> : never : never;
            type InferredGuard<A, B extends A> = A extends unknown ? B extends infer X ? Pair<X, B> : never : never;
            type BoundGuard<A, B extends A> = A extends unknown ? B extends infer X extends A ? Pair<A, B> : never : never;
            type WrappedGuard<A, B extends A> = A extends unknown ? [B] extends [A] ? Pair<A, B> : never : never;
            type Filter<A, B extends A> = A extends unknown ? Pair<A, B & A> : never;
            type Infer<T> = T extends Pair<infer X, infer Y> ? Pair<X, Y> : never;
            type Sibling<A, B extends A> = [A extends unknown ? A : never, Pair<A, B>];
            type Grouped<A, B extends A> = (A) extends unknown ? Pair<A, B> : never;
            type Local<A, B extends A> = A extends unknown ? <A, B extends A>() => Pair<A, B> : never;
            type Scoped<A, B extends A> = A extends unknown ? <A, B extends A, X extends Pair<A, B>>() => X : never;
            type Shadow<T> = Pair<string, "ok">;
            type Mapped<X extends string, K> = { [K in X]: Pair<X, K> };
            type Deferred<A, B> = Pair<A, B extends A ? B : never>;
            type Index<T> = Pair<T, T[][number]>;
            """));
    }

    [Fact]
    public void RepeatedInferencesShareIdentityOnlyWithinTheirOwnClause()
    {
        var error = Assert.Single(Check(Pair + """
            type First<T> = T extends [Pair<infer X, infer Y>, infer X] ? Pair<X, Y> : never;
            type Last<T> = T extends [infer X, Pair<infer X, infer Y>] ? Pair<X, Y> : never;
            type Nested<T> = T extends Pair<infer X, infer Y> ? T extends infer X ? Pair<X, Y> : never : never;
            """));
        Assert.Equal(("TS2344", 4), (error.TsCode, error.Line));
    }

    [Fact]
    public void ShadowedParametersAndAliasDeclarationsRetainTheirOwnConstraints()
    {
        var diagnostics = Check(Pair + """
            type Bad<T, U extends T> = <T>() => Pair<T, U>;
            {
                type Pair<T, U extends string> = [T, U];
                type Scoped = Pair<1, "ok">;
            }
            type Outer = Pair<1, "wrong">;
            """);
        Assert.Equal([2, 7], diagnostics.Select(d => d.Line));
        Assert.All(diagnostics, d => Assert.Equal("TS2344", d.TsCode));
    }

    [Theory]
    [InlineData("interface Box<T, U extends T> { value: U }")]
    [InlineData("class Box<T, U extends T> {}")]
    public void InterfaceAndClassReferencesAlsoCheckDependentParameters(string declaration)
    {
        var error = Assert.Single(Check(declaration + """

            type Bad<A, B extends A> = A extends unknown ? Box<A, B> : never;
            type Good<A, B extends A> = Box<A, B>;
            """));
        Assert.Equal(("TS2344", 2), (error.TsCode, error.Line));
    }
}
