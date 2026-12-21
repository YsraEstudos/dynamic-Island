namespace SysGuard.Tests;

using SysGuard;

/// <summary>Executor falso: registra as chamadas e devolve o resultado configurado.</summary>
internal sealed class RecordingCommandRunner : ICommandRunner
{
    public List<(string FileName, string Arguments)> Calls { get; } = [];

    public CommandResult Result { get; set; } = new(0, string.Empty);

    public CommandResult Run(string fileName, string arguments, int timeoutMs = 30_000)
    {
        Calls.Add((fileName, arguments));
        return Result;
    }
}

internal static class TestPaths
{
    public static string NewDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "SysGuard-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    public static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Deixa para o %TEMP%.
        }
    }

    public static string Encode(string value) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(value));
}

/// <summary>
/// Await helpers with explicit timeouts for tests that coordinate several tasks. Keep the
/// timeout/assertion behavior of Task.Wait/Task.WaitAll without blocking the test thread (xUnit1031).
/// </summary>
internal static class TestWait
{
    /// <summary>Awaits <paramref name="task"/> and returns false if it does not finish within the timeout.</summary>
    public static async Task<bool> Completes(Task task, TimeSpan timeout)
    {
        try
        {
            await task.WaitAsync(timeout).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>Awaits all tasks; throws TimeoutException with <paramref name="message"/> if the deadline passes.</summary>
    public static async Task WhenAll(TimeSpan timeout, string? message, params Task[] tasks)
    {
        try
        {
            await Task.WhenAll(tasks).WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException(message ?? $"As tarefas não terminaram em {timeout}.", ex);
        }
    }
}
