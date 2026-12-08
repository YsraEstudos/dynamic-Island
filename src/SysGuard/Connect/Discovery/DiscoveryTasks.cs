namespace SysGuard.Connect;

internal static class DiscoveryTasks
{
    public static void Join(Task? receive, Task? announce, CancellationTokenSource stop)
    {
        var completion = Task.WhenAll(receive ?? Task.CompletedTask, announce ?? Task.CompletedTask);
        _ = completion.ContinueWith(task =>
        {
            stop.Dispose();
            if (task.Exception is { } error)
                ConnectLog.Error("Connect: laço de descoberta encerrou com erro.", error);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        try { completion.Wait(TimeSpan.FromSeconds(2)); }
        catch (AggregateException) { /* Cancelamento esperado ou erro registrado acima. */ }
    }
}
