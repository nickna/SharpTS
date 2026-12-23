using System.Diagnostics;

namespace SharpTS.Testing;

internal static class TestDirectory
{
    // Synchronous fixtures and IDisposable implementations must finish cleanup
    // before returning. The retry delay below never captures the caller's context.
    public static bool TryDelete(string path, Action<string>? report = null, TimeSpan? timeout = null)
        => TryDeleteAsync(path, report ?? ReportToHost, timeout).GetAwaiter().GetResult();

    // Fixtures without a test output helper must bypass the test module's
    // Console.Error proxy, which captures or discards guest program output.
    private static void ReportToHost(string message)
    {
        try
        {
            using var writer = new StreamWriter(Console.OpenStandardError());
            writer.WriteLine(message);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            // A closed testhost pipe must not obscure the original failure.
        }
    }

    /// <summary>Cleanup must never replace the test's primary exception.</summary>
    public static async Task<bool> TryDeleteAsync(string path, Action<string> report, TimeSpan? timeout = null)
    {
        var clock = Stopwatch.StartNew();
        TimeSpan budget = timeout ?? TimeSpan.FromSeconds(2);
        while (true)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return true;
            }
            catch (DirectoryNotFoundException) when (!Directory.Exists(path))
            {
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (clock.Elapsed >= budget)
                {
                    report($"Cleanup retained '{path}' after {clock.Elapsed.TotalSeconds:F2}s: {exception.Message}");
                    return false;
                }
            }
            await Task.Delay(TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);
        }
    }
}
