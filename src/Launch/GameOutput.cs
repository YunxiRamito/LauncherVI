namespace LauncherVI;

internal static class GameOutput
{
    // stdout and stderr can arrive concurrently. Report each broken sink once per run.
    internal static Action<string> Route(ModuleLifetime lifetime,
        params (string Name, Action<string>? Read)[] sinks)
    {
        var reported = new int[sinks.Length];
        var token = lifetime.Token;
        return line =>
        {
            for (int i = 0; i < sinks.Length && !token.IsCancellationRequested; i++)
            {
                try { sinks[i].Read?.Invoke(line); }
                catch (Exception error)
                {
                    if (Interlocked.Exchange(ref reported[i], 1) == 0)
                        lifetime.Report(sinks[i].Name, error);
                }
            }
        };
    }
}
