using SharpTS.Configuration;
using SharpTS.Modules;

internal sealed record Graph(ModuleResolver Resolver, List<ParsedModule> Modules);

internal sealed record Fixture(string Name, Dictionary<string, string> Files, string Entry = "main.ts",
    string? Library = null, string? ExpectedError = null)
{
    public static readonly string[] Names = ["union", "switch", "equality", "conditional", "generic-repeat",
        "generic-distinct", "project", "union-small", "switch-small", "equality-small", "conditional-small",
        "generic-repeat-small", "generic-distinct-small"];

    public Graph Prepare(bool editor = false)
    {
        var root = Path.Combine(Path.GetTempPath(), "SharpTS-checker-workloads");
        var sources = Files.ToDictionary(file => Path.Combine(root, file.Key), file => file.Value);
        var path = Path.Combine(root, Entry);
        var options = Library is null ? new TypeScriptProgramOptions { NoLib = true, Types = [] }
            : TypeScriptProgramOptions.Default with { Lib = [Library], Types = [] };
        var resolver = new ModuleResolver(path, ModuleResolutionOptions.Default, sources, options)
            { CaptureEditorSyntax = editor };
        return new(resolver, resolver.GetModulesInOrder(resolver.LoadProgram(path)));
    }

    public static Fixture Create(string name)
    {
        bool small = name.EndsWith("-small", StringComparison.Ordinal);
        var size = small ? 4 : 48;
        var calls = small ? 4 : 180;
        if (name == "project")
        {
            var files = new[] { "document.ts", "demo.ts", "document.tests.ts" }.ToDictionary(file => file,
                file => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SharpPaint", file)).ReplaceLineEndings("\n"));
            return new(name, files, "document.tests.ts");
        }
        string text = (small ? name[..^6] : name) switch
        {
            "union" => Unions(small ? 8 : 256, small ? 2 : 4),
            "switch" => Narrow(size, useSwitch: true),
            "equality" => Narrow(size, useSwitch: false),
            "conditional" => Conditional(calls),
            "generic-repeat" => Generic(calls, distinct: false),
            "generic-distinct" => Generic(calls, distinct: true),
            _ => throw new ArgumentException(name)
        };
        return new(name, new() { ["main.ts"] = text.ReplaceLineEndings("\n") });
    }

    private static string Lines(int n, Func<int, string> line, string separator = "\n") =>
        string.Join(separator, Enumerable.Range(0, n).Select(line));

    private static string Unions(int arms, int copies) =>
        Lines(copies, i => $"type Names{i} = {Lines(arms, j => $"'k{(j + i) % arms}'", " | ")};") +
        "\ndeclare const input: Names0;\n" +
        Lines(copies, i => $"const names{i}: Names{i} = input;");

    private static string Narrow(int arms, bool useSwitch)
    {
        var variants = Lines(arms, i => $"{{ tag: 't{i}'; value: {i} }}", " | ");
        var body = useSwitch
            ? "switch (item.tag) {\n" + Lines(arms, i => $"case 't{i}': {{ const v: {i} = item.value; return v; }}") + "\n}"
            : Lines(arms, i => $"if (item.tag === 't{i}') {{ const v: {i} = item.value; return v; }}");
        return $"type Item = {variants};\nfunction read(item: Item) {{\n{body}\n}}";
    }

    private static string Conditional(int count) => """
        type Key<T> = T extends { kind: infer K } ? K : never;
        type Item = { kind: 'a' } | { kind: 'b' } | { other: boolean };

        """ + Lines(count, i => $"const key{i}: Key<Item> = 'a';");

    private static string Generic(int count, bool distinct) => """
        function select<T extends { key: string }>(item: T): { entry: T; fixed: { id: number; label: string } } {
            return { entry: item, fixed: { id: 1, label: "name" } };
        }

        """ + Lines(count, i => $"const item{i} = {{ key: 'k', extra{i}: {i} }};") + "\n" +
        Lines(count, i => $"const value{i} = select(item{(distinct ? i : 0)}).entry;");
}
