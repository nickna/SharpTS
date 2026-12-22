using System.Diagnostics;

namespace SharpTS.Testing;

internal static class TestDirectory
{
    // Synchronous fixtures and IDisposable implementations must finish cleanup
    // before returning. The retry delay below never captures the caller's context.
    public static bool TryDelete(string path)
        => TryDeleteAsync(path, Console.Error.WriteLine).GetAwaiter().GetResult();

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
