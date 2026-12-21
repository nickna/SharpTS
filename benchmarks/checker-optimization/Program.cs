using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using SharpTS.TypeSystem;

#if DEBUG
#error Build the checker workload runner in Release.
#endif

if (args is ["list"])
{
    foreach (var name in Fixture.Names) Console.WriteLine(name);
    return;
}

if (args is ["verify", var snapshot])
{
    Save(snapshot, Correctness.Capture());
    return;
}

if (args.Length != 3 || !int.TryParse(args[2], out int samples) || samples < 0 || samples is 1 or 2)
    throw new ArgumentException("Expected workload, output file and sample count >= 3 (zero for one profiling check).");

var fixture = Fixture.Create(args[0]);
int batch = fixture.Name.EndsWith("-small", StringComparison.Ordinal) ? 16 : 1;
var cold = Measure(fixture, 1);
List<Sample> warmed = [];
if (samples > 0)
{
    for (int i = 0; i < 4; i++) Measure(fixture, batch);
    for (int i = 0; i < samples; i++) warmed.Add(Measure(fixture, batch));
}
Save(args[1], new
{
    fixture.Name, Modules = fixture.Files.Count,
    Characters = fixture.Files.Values.Sum(s => s.Length), Batch = batch,
    Runtime = RuntimeInformation.FrameworkDescription, OS = RuntimeInformation.OSDescription,
    Architecture = RuntimeInformation.ProcessArchitecture.ToString(),
    TieredCompilation = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation"),
    Cold = cold, Warm = warmed
});

static void Save(string path, object report) =>
    File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));

static Sample Measure(Fixture fixture, int count)
{
    var graphs = Enumerable.Range(0, count).Select(_ => fixture.Prepare()).ToArray();
    var checkers = new TypeChecker[count];
    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();
    long bytes = GC.GetAllocatedBytesForCurrentThread();
    long start = Stopwatch.GetTimestamp();
    for (int i = 0; i < count; i++)
    {
        var graph = graphs[i];
        checkers[i] = new TypeChecker();
        checkers[i].CheckModules(graph.Modules, graph.Resolver);
    }
    long stop = Stopwatch.GetTimestamp();
    long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
    foreach (var checker in checkers)
        if (checker.GetDiagnostics().Count > 0)
            throw new InvalidOperationException($"{fixture.Name}: {checker.GetDiagnostics()[0].Message}");
    GC.KeepAlive(graphs);
    return new(Math.Round(Stopwatch.GetElapsedTime(start, stop).TotalMilliseconds / count, 6), allocated / count);
}

internal sealed record Sample(double Milliseconds, long AllocatedBytes);
