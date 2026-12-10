using System.IO.Pipes;
using System.Security.Principal;
using System.Text;

namespace SysGuard.Connect;

/// <summary>Encaminha abertura de janela e envio do Explorer à instância do mesmo usuário.</summary>
internal static class ConnectActivationPipe
{
    private const int MaxCommandBytes = 32 * 1024;
    private const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;

    public static string NameForCurrentSession()
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return "GuardionConnect." + identity.User!.Value + "." + process.SessionId;
    }

    public static bool Send(string name, string? path)
    {
        if (path?.IndexOfAny(['\r', '\n', '\0']) >= 0) return false;
        byte[] message = Encoding.UTF8.GetBytes(path is null ? "OPEN\n" : "SEND " + path + "\n");
        if (message.Length - 1 > MaxCommandBytes) return false;

        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, Options);
            pipe.ConnectAsync(deadline.Token).GetAwaiter().GetResult();
            pipe.WriteAsync(message, deadline.Token).AsTask().GetAwaiter().GetResult();
            var result = new byte[1];
            int read = pipe.ReadAsync(result, deadline.Token).AsTask().GetAwaiter().GetResult();
            return read == 1 && result[0] == 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return false;
        }
    }

    public static async Task ListenAsync(string name, Action<string?> activate, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, Options);
                await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                var command = await BoundedLineReader.ReadLineAsync(pipe, MaxCommandBytes, deadline.Token).ConfigureAwait(false);
                if (command.Status != BoundedLineStatus.Line) continue;
                string? path = null;
                if (command.Line.StartsWith("SEND ", StringComparison.Ordinal))
                {
                    path = command.Line[5..];
                    // Arquivo ou pasta: o envio de pasta vira ZIP na outra ponta.
                    if (!Path.IsPathFullyQualified(path) || (!File.Exists(path) && !Directory.Exists(path))) continue;
                }
                else if (!string.Equals(command.Line, "OPEN", StringComparison.Ordinal))
                {
                    continue;
                }

                activate(path);
                await pipe.WriteAsync(new byte[] { 1 }, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException
                                        or InvalidOperationException)
            {
                if (stop.IsCancellationRequested) break;
                await Task.Delay(100).ConfigureAwait(false);
            }
        }
    }
}
