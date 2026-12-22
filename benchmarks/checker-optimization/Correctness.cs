using System.Security.Cryptography;
using System.Text.Json;
using SharpTS.Parsing;
using SharpTS.TypeSystem;

internal static class Correctness
{
    private sealed record Snapshot(string Name, string Diagnostics, int TypedExpressions, string Types,
        int Occurrences, int Invocations, int Members, string Editor);

    public static object Capture()
    {
        List<Snapshot> results = [];
        foreach (string name in Fixture.Names)
        {
            var fixture = Fixture.Create(name);
            var ordinary = Check(fixture, new TypeChecker(), editor: false);
            var captured = Check(fixture, new TypeChecker().WithEditorMetadata(), editor: true);
            if (ordinary.Types != captured.Types || ordinary.Diagnostics != captured.Diagnostics)
                throw new InvalidOperationException($"Editor capture changed checker results for {name}.");
            results.Add(captured);
        }

        static TypeChecker CreateChecker() =>
            new TypeChecker(TypeCheckerOptions.Strict with { RespectLoadedLibraries = true }).WithEditorMetadata();

        // Keep the same path, type alias, function and argument names across edits.
        var reused = CreateChecker();
        foreach (var fixture in Edits())
        {
            var actual = Check(fixture, reused, editor: true);
            var isolated = Check(fixture, CreateChecker(), editor: true);
            if (actual != isolated)
                throw new InvalidOperationException($"Stale results for {fixture.Name}: {actual} vs {isolated}.");
            results.Add(actual);
        }
        return results;
    }

    private static IEnumerable<Fixture> Edits()
    {
        static Fixture Edit(string name, string constraint, string id, string? error = null) =>
            new(name, new() { ["main.ts"] = $$"""
                type Key<T> = T extends { id: infer I } ? I : never;
                function choose<T extends { id: {{constraint}} }>(item: T): T { return item; }
                const input = { id: {{id}} };
                const value: Key<typeof input> = choose(input).id;
                """.ReplaceLineEndings("\n") }, ExpectedError: error);
        yield return Edit("before-edit", "number", "1");
        yield return Edit("constraint-edit", "string", "1", "TS2345");
        yield return Edit("argument-edit", "string", "'a'");
        yield return Edit("undo-edit", "number", "1");
        string arms = string.Join(" | ", Enumerable.Range(0, 16).Select(i => $"'tag{i}'"));
        foreach (var extra in new[] { "'tag1'", "'Tag1'", "number" })
        {
            yield return new($"literal-{extra}", new() { ["main.ts"] = $$"""
                type Source = {{arms}} | {{extra}};
                type Target = 'other' | {{arms}} | 'last';
                declare const source: Source;
                const target: Target = source;
                """.ReplaceLineEndings("\n") }, ExpectedError: extra == "'tag1'" ? null : "TS2322");
        }
        foreach (var lib in new[] { "es2026", "esnext", "es2026" })
            yield return new($"library-{lib}", new() { ["main.ts"] = "const value = Iterator.zip([[1], ['a']]).toArray();" },
                Library: lib, ExpectedError: lib == "esnext" ? null : "TS2339");
    }

    private static Snapshot Check(Fixture fixture, TypeChecker checker, bool editor)
    {
        var graph = fixture.Prepare(editor: true);
        var types = checker.CheckModules(graph.Modules, graph.Resolver);
        var diagnostics = checker.GetDiagnostics().Select(d => new
        {
            File = Path.GetFileName(d.FilePath), d.Line, d.Column, d.Severity, d.Code, d.TsCode, d.Message
        }).ToArray();
        var messages = JsonSerializer.Serialize(diagnostics);
        if (fixture.ExpectedError is null ? diagnostics.Length > 0 : !diagnostics.Any(d => d.TsCode == fixture.ExpectedError))
            throw new InvalidOperationException($"Unexpected diagnostics for {fixture.Name}: {messages}");

        var index = editor ? checker.EditorFacts.Freeze() : null;
        var limits = new EditorRenderLimits(MaxDepth: 32, MaxNodes: 4096, MaxCharacters: 65536);
        List<object> inferred = [], queries = [];
        int typed = 0, occurrences = 0, invocations = 0, members = 0;
        foreach (var module in graph.Modules.Where(m => !m.IsDeclarationFile))
        {
            var doc = module.Document!;
            string file = Path.GetFileName(module.Path);
            if (index is not null)
            {
                queries.Add(index.Declarations.Where(d => d.Source.Document == doc)
                    .Select(d => new { file, d.LocalName, d.Facet, d.Type, d.Availability, Start = d.Source.Name?.Start }));
            }
            foreach (var syntax in doc.EditorSyntax!.Records.Where(r => r.Node is Expr)
                .DistinctBy(r => r.Node, ReferenceEqualityComparer.Instance))
            {
                var expr = (Expr)syntax.Node;
                var site = new { file, syntax.Span.Start, syntax.Span.End, Kind = expr.GetType().Name };
                var type = types.Get(expr);
                if (type is not null) typed++;
                inferred.Add(new { site, Type = EditorTypeRenderer.Render(type, limits: limits) });
                if (index is null) continue;
                var hover = index.GetOccurrence(doc, expr);
                var call = index.GetInvocation(doc, expr);
                var receiver = index.GetReceiverMembers(doc, expr);
                if (hover is not null) occurrences++;
                if (call is not null) invocations++;
                members += receiver.Members.Count;
                queries.Add(new
                {
                    site, hover?.Type, hover?.Availability, call?.Status, call?.SelectedOrdinal,
                    call?.SelectedSignature, call?.ResultType,
                    Candidates = call?.Candidates.Select(c => new { c.Declared, c.Instantiated }),
                    receiver.IsComplete, receiver.IsTruncated,
                    Members = receiver.Members.Select(m => new { m.Name, m.Type, m.Kind, m.IsOptional, m.IsReadonly })
                });
            }
        }
        if (typed == 0 || (editor && occurrences == 0))
            throw new InvalidOperationException($"No typed expressions or editor results for {fixture.Name}.");
        if (editor && fixture.Name.StartsWith("generic-", StringComparison.Ordinal) && (invocations == 0 || members == 0))
            throw new InvalidOperationException($"Missing signature or receiver results for {fixture.Name}.");
        return new(fixture.Name, messages, typed, Digest(inferred), occurrences, invocations, members, Digest(queries));
    }

    private static string Digest(List<object> values) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values)));
}
